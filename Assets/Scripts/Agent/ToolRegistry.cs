using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Claudio.Gemini;
using Claudio.Json;
using Claudio.Native;

namespace Claudio.Agent
{
    /// <summary>
    /// Builds the agent's tool set bound to an <see cref="IDesktopController"/> and
    /// dispatches model function calls to them.
    ///
    /// Coordinate model: the model gives coordinates in the pixel space of the LAST
    /// screenshot it saw. take_screenshot records that image's size vs. the full
    /// display pixel size as a ratio; click/drag/etc. scale model coords -> full
    /// display pixels before handing off to the desktop controller (which then maps
    /// full pixels -> OS points via the Retina scale).
    /// </summary>
    public class ToolRegistry
    {
        private readonly IDesktopController _desktop;
        private readonly Dictionary<string, AgentTool> _tools = new Dictionary<string, AgentTool>();

        // (srcPng, srcW, srcH, maxEdge) -> (displayed png, w, h). Default: identity.
        public Func<byte[], int, int, int, (byte[] png, int w, int h)> Downscale;
        public int MaxEdge = 1568;

        // Last screenshot coordinate context.
        private int _displayIndex = 0;
        private double _ratioX = 1.0, _ratioY = 1.0;

        public ToolRegistry(IDesktopController desktop)
        {
            _desktop = desktop;
            Downscale = (png, w, h, max) => (png, w, h); // identity until a Unity scaler is injected
            BuildTools();
        }

        public IReadOnlyList<AgentTool> Tools => new List<AgentTool>(_tools.Values);

        public List<ToolDeclaration> Declarations()
        {
            var list = new List<ToolDeclaration>();
            foreach (var t in _tools.Values)
                list.Add(new ToolDeclaration { Name = t.Name, Description = t.Description, Parameters = t.Parameters });
            return list;
        }

        public async Task<ToolResult> Dispatch(string name, JObject args)
        {
            if (!_tools.TryGetValue(name, out var tool))
                return ToolResult.Error($"Unknown tool '{name}'.");
            try { return await tool.ExecuteAsync(args ?? new JObject()); }
            catch (Exception e) { return ToolResult.Error($"{name} threw: {e.Message}"); }
        }

        /// <summary>Captures a screenshot, updates the coordinate ratio, and returns (response, displayedImage).</summary>
        public (JObject response, byte[] image) CaptureForModel(int displayIndex)
        {
            _displayIndex = displayIndex;
            var cap = _desktop.CaptureScreen(displayIndex);
            if (!cap.IsValid)
            {
                _ratioX = _ratioY = 1.0;
                return (new JObject().Set("error", "screenshot failed (is Screen Recording permission granted?)"), null);
            }
            var (png, w, h) = Downscale(cap.png, cap.widthPx, cap.heightPx, MaxEdge);
            _ratioX = w > 0 ? (double)cap.widthPx / w : 1.0;
            _ratioY = h > 0 ? (double)cap.heightPx / h : 1.0;

            var resp = new JObject()
                .Set("display", displayIndex)
                .Set("image_width", w)
                .Set("image_height", h)
                .Set("note", "Coordinates you pass to click/drag/move_mouse must be pixels within this image (origin top-left).");
            return (resp, png);
        }

        private void MapToFullPx(double imgX, double imgY, out double fx, out double fy)
        {
            fx = imgX * _ratioX;
            fy = imgY * _ratioY;
        }

        private void BuildTools()
        {
            Add(new AgentTool
            {
                Name = "take_screenshot",
                Description = "Capture the current screen so you can see its state. Returns image dimensions and attaches the image.",
                Parameters = Schema.Object(
                    ("display", Schema.Prop(Schema.INT, "Display index (default 0 = main display)."), false)),
                ExecuteAsync = args =>
                {
                    int d = args["display"].AsInt(0);
                    var (resp, img) = CaptureForModel(d);
                    return Task.FromResult(ToolResult.WithImage(resp, img));
                }
            });

            Add(new AgentTool
            {
                Name = "list_windows",
                Description = "List on-screen windows with their app name, title, pid, and bounds (in points).",
                Parameters = Schema.Object(),
                ExecuteAsync = _ =>
                {
                    var arr = new JArray();
                    foreach (var w in _desktop.ListWindows())
                    {
                        arr.Add(new JObject()
                            .Set("pid", w.pid).Set("id", w.id)
                            .Set("app", w.app).Set("title", w.title)
                            .Set("x", w.x).Set("y", w.y).Set("w", w.w).Set("h", w.h));
                    }
                    return Task.FromResult(ToolResult.Data(new JObject().Set("windows", arr)));
                }
            });

            Add(new AgentTool
            {
                Name = "focus_window",
                Description = "Bring an application's windows to the front, by process id (pid).",
                Parameters = Schema.Object(
                    ("pid", Schema.Prop(Schema.INT, "Process id from list_windows."), true)),
                ExecuteAsync = args =>
                {
                    bool ok = _desktop.FocusApp(args["pid"].AsLong(0));
                    return Task.FromResult(ok ? ToolResult.Ok("focused") : ToolResult.Error("could not focus app"));
                }
            });

            Add(new AgentTool
            {
                Name = "move_window",
                Description = "Move a window to (x, y) in points. Uses the app's pid and window index.",
                Parameters = Schema.Object(
                    ("pid", Schema.Prop(Schema.INT, "Process id."), true),
                    ("x", Schema.Prop(Schema.NUM, "New top-left X in points."), true),
                    ("y", Schema.Prop(Schema.NUM, "New top-left Y in points."), true),
                    ("window_index", Schema.Prop(Schema.INT, "Which window of the app (default 0)."), false)),
                ExecuteAsync = args =>
                {
                    bool ok = _desktop.SetWindowBounds(args["pid"].AsLong(0), args["window_index"].AsInt(0),
                        args["x"].AsDouble(0), args["y"].AsDouble(0), 0, 0);
                    return Task.FromResult(ok ? ToolResult.Ok("moved") : ToolResult.Error("move failed (needs Accessibility permission)"));
                }
            });

            Add(new AgentTool
            {
                Name = "resize_window",
                Description = "Move and resize a window. Position (x,y) and size (w,h) in points.",
                Parameters = Schema.Object(
                    ("pid", Schema.Prop(Schema.INT, "Process id."), true),
                    ("x", Schema.Prop(Schema.NUM, "Top-left X in points."), true),
                    ("y", Schema.Prop(Schema.NUM, "Top-left Y in points."), true),
                    ("w", Schema.Prop(Schema.NUM, "Width in points."), true),
                    ("h", Schema.Prop(Schema.NUM, "Height in points."), true),
                    ("window_index", Schema.Prop(Schema.INT, "Which window of the app (default 0)."), false)),
                ExecuteAsync = args =>
                {
                    bool ok = _desktop.SetWindowBounds(args["pid"].AsLong(0), args["window_index"].AsInt(0),
                        args["x"].AsDouble(0), args["y"].AsDouble(0), args["w"].AsDouble(0), args["h"].AsDouble(0));
                    return Task.FromResult(ok ? ToolResult.Ok("resized") : ToolResult.Error("resize failed (needs Accessibility permission)"));
                }
            });

            Add(new AgentTool
            {
                Name = "move_mouse",
                Description = "Move the cursor to image pixel (x, y).",
                Parameters = Schema.Object(
                    ("x", Schema.Prop(Schema.NUM, "Pixel X in the last screenshot."), true),
                    ("y", Schema.Prop(Schema.NUM, "Pixel Y in the last screenshot."), true)),
                ExecuteAsync = args =>
                {
                    MapToFullPx(args["x"].AsDouble(0), args["y"].AsDouble(0), out var fx, out var fy);
                    _desktop.MouseMove(fx, fy, _displayIndex);
                    return Task.FromResult(ToolResult.Ok("moved"));
                }
            });

            Add(new AgentTool
            {
                Name = "click",
                Description = "Click at image pixel (x, y). button 0=left, 1=right. Set double=true for a double-click.",
                Parameters = Schema.Object(
                    ("x", Schema.Prop(Schema.NUM, "Pixel X in the last screenshot."), true),
                    ("y", Schema.Prop(Schema.NUM, "Pixel Y in the last screenshot."), true),
                    ("button", Schema.Prop(Schema.INT, "0=left (default), 1=right."), false),
                    ("double", Schema.Prop(Schema.BOOL, "Double-click if true."), false)),
                ExecuteAsync = args =>
                {
                    MapToFullPx(args["x"].AsDouble(0), args["y"].AsDouble(0), out var fx, out var fy);
                    int clicks = args["double"].AsBool(false) ? 2 : 1;
                    _desktop.Click(fx, fy, args["button"].AsInt(0), clicks, _displayIndex);
                    return Task.FromResult(ToolResult.Ok("clicked"));
                }
            });

            Add(new AgentTool
            {
                Name = "drag",
                Description = "Press at (x1,y1) and release at (x2,y2) in image pixels. button 0=left, 1=right.",
                Parameters = Schema.Object(
                    ("x1", Schema.Prop(Schema.NUM, "Start pixel X."), true),
                    ("y1", Schema.Prop(Schema.NUM, "Start pixel Y."), true),
                    ("x2", Schema.Prop(Schema.NUM, "End pixel X."), true),
                    ("y2", Schema.Prop(Schema.NUM, "End pixel Y."), true),
                    ("button", Schema.Prop(Schema.INT, "0=left (default), 1=right."), false)),
                ExecuteAsync = args =>
                {
                    MapToFullPx(args["x1"].AsDouble(0), args["y1"].AsDouble(0), out var fx1, out var fy1);
                    MapToFullPx(args["x2"].AsDouble(0), args["y2"].AsDouble(0), out var fx2, out var fy2);
                    _desktop.Drag(fx1, fy1, fx2, fy2, args["button"].AsInt(0), _displayIndex);
                    return Task.FromResult(ToolResult.Ok("dragged"));
                }
            });

            Add(new AgentTool
            {
                Name = "scroll",
                Description = "Scroll at image pixel (x, y) by (dx, dy) pixels. Positive dy scrolls up.",
                Parameters = Schema.Object(
                    ("x", Schema.Prop(Schema.NUM, "Pixel X."), true),
                    ("y", Schema.Prop(Schema.NUM, "Pixel Y."), true),
                    ("dx", Schema.Prop(Schema.INT, "Horizontal scroll amount."), false),
                    ("dy", Schema.Prop(Schema.INT, "Vertical scroll amount."), false)),
                ExecuteAsync = args =>
                {
                    MapToFullPx(args["x"].AsDouble(0), args["y"].AsDouble(0), out var fx, out var fy);
                    _desktop.Scroll(fx, fy, args["dx"].AsInt(0), args["dy"].AsInt(0), _displayIndex);
                    return Task.FromResult(ToolResult.Ok("scrolled"));
                }
            });

            Add(new AgentTool
            {
                Name = "type_text",
                Description = "Type Unicode text at the current keyboard focus.",
                Parameters = Schema.Object(
                    ("text", Schema.Prop(Schema.STR, "The text to type."), true)),
                ExecuteAsync = args =>
                {
                    _desktop.TypeText(args["text"].AsString(""));
                    return Task.FromResult(ToolResult.Ok("typed"));
                }
            });

            Add(new AgentTool
            {
                Name = "press_keys",
                Description = "Press a key combo, e.g. 'cmd+c', 'cmd+space', 'enter', 'cmd+shift+4'.",
                Parameters = Schema.Object(
                    ("keys", Schema.Prop(Schema.STR, "Combo joined by '+', modifiers cmd/shift/alt/ctrl."), true)),
                ExecuteAsync = args =>
                {
                    _desktop.PressKeys(args["keys"].AsString(""));
                    return Task.FromResult(ToolResult.Ok("pressed"));
                }
            });

            Add(new AgentTool
            {
                Name = "wait",
                Description = "Wait for the UI to settle. Provide milliseconds (max 5000).",
                Parameters = Schema.Object(
                    ("ms", Schema.Prop(Schema.INT, "Milliseconds to wait."), true)),
                ExecuteAsync = async args =>
                {
                    int ms = Math.Clamp(args["ms"].AsInt(500), 0, 5000);
                    await Task.Delay(ms);
                    return ToolResult.Ok($"waited {ms}ms");
                }
            });

            Add(new AgentTool
            {
                Name = "finish",
                Description = "Call when the task is complete. Provide a short summary of what you did for the user.",
                Parameters = Schema.Object(
                    ("summary", Schema.Prop(Schema.STR, "Short summary of the result."), true)),
                ExecuteAsync = args => Task.FromResult(ToolResult.Finish(args["summary"].AsString("Done.")))
            });
        }

        private void Add(AgentTool t) => _tools[t.Name] = t;
    }
}

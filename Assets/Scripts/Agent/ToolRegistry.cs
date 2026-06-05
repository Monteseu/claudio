using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using Claudio.Diagnostics;
using Claudio.Gemini;
using Claudio.Json;
using Claudio.Memory;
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

        /// <summary>If set, every captured screenshot is also written here as a PNG.</summary>
        public string ScreenshotDir;
        private int _shotCounter;

        /// <summary>PNG → small grayscale thumbnail (for wait_for_change diffing). Injected by Unity.</summary>
        public Func<byte[], byte[]> Thumbnail;

        /// <summary>UI grounding call (Gemini). (png, mime, imgW, imgH, description) → normalized 0..1000 point.
        /// Injected by Unity; powers the high-reliability `click_target` tool.</summary>
        public Func<byte[], string, int, int, string, Task<GroundResult>> GroundPoint;

        /// <summary>Crop a sub-rect (in displayed-image px, top-left origin) and upscale by `zoom`.
        /// (png, x, y, w, h, zoom) → (png, outW, outH). Injected by Unity. Enables coarse-to-fine grounding.</summary>
        public Func<byte[], int, int, int, int, int, (byte[] png, int w, int h)> CropUpscale;

        /// <summary>Durable cross-session memory; the `remember` tool appends to it.</summary>
        public LongTermMemory LongTerm;

        private byte[] _lastSentThumb; // fingerprint of the last screenshot actually sent

        // Coordinate context of the last screenshot the model received. Lets us map a
        // pixel in that image back to a GLOBAL POINT (works for a display OR a window
        // capture, which may live on another Space/monitor).
        private double _capOriginX, _capOriginY; // global point origin of the captured region
        private double _capScale = 1.0;          // source pixels per point
        private double _imgToSrcX = 1.0, _imgToSrcY = 1.0; // source px per displayed px

        public ToolRegistry(IDesktopController desktop)
        {
            _desktop = desktop;
            Downscale = (png, w, h, max) => (png, w, h); // identity until a Unity scaler is injected
            BuildTools();
        }

        public IReadOnlyList<AgentTool> Tools => new List<AgentTool>(_tools.Values);

        private readonly List<string> _externalNames = new List<string>();
        private readonly List<string> _externalHints = new List<string>();

        /// <summary>Add a free-text usage hint for an integration (shown in the system prompt).</summary>
        public void AddIntegrationHint(string hint)
        {
            if (!string.IsNullOrWhiteSpace(hint)) _externalHints.Add(hint.Trim());
        }

        /// <summary>Register a tool from an external source (e.g. an MCP server). Last one wins on name clash.</summary>
        public void RegisterExternal(AgentTool tool)
        {
            if (tool == null || string.IsNullOrEmpty(tool.Name)) return;
            if (!_tools.ContainsKey(tool.Name)) _externalNames.Add(tool.Name);
            _tools[tool.Name] = tool;
        }

        /// <summary>A system-prompt addendum listing currently-available integration (MCP) tools,
        /// so the model uses them instead of screen control. Empty until servers connect.</summary>
        public string ExternalToolsNote()
        {
            if (_externalNames.Count == 0) return "";
            var sb = new StringBuilder();
            sb.Append("\n\n=== Integration tools available right now — PREFER THESE ===\n");
            sb.Append("You have direct API access to these apps. When the user's request is about one of them, " +
                      "you MUST use these tools to read/act, and MUST NOT open, screenshot, or click that app's UI:\n");
            foreach (var n in _externalNames)
            {
                if (!_tools.TryGetValue(n, out var t)) continue;
                string d = t.Description ?? "";
                if (d.Length > 120) d = d.Substring(0, 120) + "…";
                sb.Append("- ").Append(n).Append(": ").Append(d).Append('\n');
            }
            if (_externalHints.Count > 0)
            {
                sb.Append("Usage notes:\n");
                foreach (var h in _externalHints) sb.Append("- ").Append(h).Append('\n');
            }
            return sb.ToString();
        }

        public List<ToolDeclaration> Declarations()
        {
            var list = new List<ToolDeclaration>();
            foreach (var t in _tools.Values)
                list.Add(new ToolDeclaration { Name = t.Name, Description = t.Description, Parameters = t.Parameters });
            return list;
        }

        // Tools that synthesize mouse/keyboard input — useless without Accessibility permission.
        private static readonly HashSet<string> _inputTools = new HashSet<string>
        { "click", "drag", "move_mouse", "scroll", "type_text", "press_keys",
          "list_ui_elements", "press_element", "set_element_text" };

        public async Task<ToolResult> Dispatch(string name, JObject args)
        {
            if (!_tools.TryGetValue(name, out var tool))
                return ToolResult.Error($"Unknown tool '{name}'.");

            args ??= new JObject();

            // Validate required arguments against the tool's schema before running it.
            string missing = MissingRequired(tool, args);
            if (missing != null)
                return ToolResult.Error($"Missing required argument(s) for {name}: {missing}.");

            ToolResult result;
            try { result = await tool.ExecuteAsync(args); }
            catch (Exception e) { return ToolResult.Error($"{name} threw: {e.Message}"); }

            // Don't hard-block on the permission check (it reads stale until the app is
            // relaunched after granting). Attempt the action regardless; if the check still
            // says off, annotate so the model verifies and can advise the user if needed.
            if (_inputTools.Contains(name) && result.Response != null && !result.Response.Has("error")
                && !_desktop.HasAccessibilityPermission)
            {
                result.Response.Set("warning",
                    "Accessibility permission reads as OFF, so this action may have had no effect. " +
                    "Take a screenshot to check. If nothing changed, tell the user to enable Claudio (or Unity, if testing in the editor) under " +
                    "System Settings → Privacy & Security → Accessibility AND fully quit & relaunch the app (macOS applies it only on relaunch), then finish.");
            }
            return result;
        }

        private static string ExpandPath(string p)
        {
            if (string.IsNullOrEmpty(p)) return p;
            if (p == "~" || p.StartsWith("~/"))
                p = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) + p.Substring(1);
            return p;
        }

        private static double ThumbDiff(byte[] a, byte[] b)
        {
            if (a == null || b == null || a.Length == 0 || a.Length != b.Length) return 999;
            long sum = 0;
            for (int i = 0; i < a.Length; i++) sum += Math.Abs(a[i] - b[i]);
            return (double)sum / a.Length;
        }

        // Returns a comma-separated list of missing required args, or null if all present.
        private static string MissingRequired(AgentTool tool, JObject args)
        {
            var req = tool.Parameters?["required"] as JArray;
            if (req == null) return null;
            string missing = null;
            for (int i = 0; i < req.Count; i++)
            {
                string key = req[i].AsString("");
                if (string.IsNullOrEmpty(key)) continue;
                if (!args.Has(key) || args[key].IsNull)
                    missing = missing == null ? key : missing + ", " + key;
            }
            return missing;
        }

        /// <summary>Capture a whole display for the model. Returns (response, displayedImage).</summary>
        public (JObject response, byte[] image) CaptureForModel(int displayIndex)
            => BuildCapture(_desktop.CaptureScreen(displayIndex), new JObject().Set("source", $"display {displayIndex}"));

        /// <summary>Capture a single window (by id from list_windows) — works even across Spaces/monitors.</summary>
        public (JObject response, byte[] image) CaptureWindowForModel(long windowId)
            => BuildCapture(_desktop.CaptureWindow(windowId), new JObject().Set("source", $"window {windowId}"));

        // Make this capture the active coordinate context (so click/drag map correctly to it).
        private void SetContext(ScreenCapture cap, int w, int h)
        {
            _capOriginX = cap.originX;
            _capOriginY = cap.originY;
            _capScale = cap.scale > 0 ? cap.scale : 1.0;
            _imgToSrcX = w > 0 ? (double)cap.widthPx / w : 1.0;
            _imgToSrcY = h > 0 ? (double)cap.heightPx / h : 1.0;
        }

        // Capture EVERY active display and return one image per display (in index order). Sets the
        // coordinate context to the main display (0); to click on another display, take_screenshot
        // that display index first, then click. Falls back to a single capture for one-monitor setups.
        public (JObject response, System.Collections.Generic.List<byte[]> images) CaptureAllForModel()
        {
            var displays = _desktop.GetDisplays();
            int count = displays != null ? displays.Count : 0;
            var images = new System.Collections.Generic.List<byte[]>();
            if (count <= 1)
            {
                var (resp1, img1) = CaptureForModel(0);
                if (img1 != null) images.Add(img1);
                return (resp1, images);
            }

            var labels = new System.Collections.Generic.List<string>();
            ScreenCapture firstValid = default; int firstW = 0, firstH = 0; bool haveFirst = false;
            for (int i = 0; i < count; i++)
            {
                var cap = _desktop.CaptureScreen(i);
                if (!cap.IsValid) continue;
                var (png, w, h) = Downscale(cap.png, cap.widthPx, cap.heightPx, MaxEdge);
                images.Add(png);
                labels.Add($"display {i} ({w}x{h})");
                SaveScreenshot(png);
                if (!haveFirst) { firstValid = cap; firstW = w; firstH = h; haveFirst = true; }
            }

            var resp = new JObject();
            if (images.Count == 0) { resp.Set("error", "capture failed (Screen Recording permission?)."); return (resp, images); }
            if (haveFirst) SetContext(firstValid, firstW, firstH); // default click target = main display

            resp.Set("source", $"{images.Count} displays")
                .Set("note", $"Captured {images.Count} screens — the attached images are, in order: {string.Join(", ", labels)}. " +
                    "Click/drag coordinates are pixels within a SINGLE display's image and currently map to display 0. " +
                    "To act on another display, call take_screenshot with that display's index first, then click.");
            return (resp, images);
        }

        private (JObject response, byte[] image) BuildCapture(ScreenCapture cap, JObject resp)
        {
            if (!cap.IsValid)
            {
                _capScale = 1.0; _imgToSrcX = _imgToSrcY = 1.0; _capOriginX = _capOriginY = 0;
                resp.Set("error", "capture failed (Screen Recording permission, or the window has no image).");
                return (resp, null);
            }
            var (png, w, h) = Downscale(cap.png, cap.widthPx, cap.heightPx, MaxEdge);
            SetContext(cap, w, h);

            // Don't re-send a screenshot that's visually identical to the last one we sent —
            // the model already has it in context. Saves a lot of tokens/latency on re-captures.
            byte[] thumb = Thumbnail?.Invoke(cap.png);
            if (_lastSentThumb != null && thumb != null && ThumbDiff(_lastSentThumb, thumb) < 3.0)
            {
                resp.Set("image_width", w).Set("image_height", h)
                    .Set("note", "Screen is unchanged since the last screenshot, so it was not re-sent. Coordinates still refer to that image.");
                return (resp, null);
            }
            if (thumb != null) _lastSentThumb = thumb;
            SaveScreenshot(png);

            resp.Set("image_width", w).Set("image_height", h)
                .Set("note", "Coordinates you pass to click/drag/move_mouse are pixels within THIS image (origin top-left).");
            return (resp, png);
        }

        private void SaveScreenshot(byte[] png)
        {
            if (string.IsNullOrEmpty(ScreenshotDir) || png == null || png.Length == 0) return;
            try
            {
                Directory.CreateDirectory(ScreenshotDir);
                _shotCounter++;
                string file = Path.Combine(ScreenshotDir, $"shot_{DateTime.Now:yyyyMMdd_HHmmss}_{_shotCounter:000}.png");
                File.WriteAllBytes(file, png);
                ClaudioLog.Log("shot", "saved " + file);
            }
            catch (Exception e) { ClaudioLog.Log("shot", "save failed: " + e.Message); }
        }

        // Largest on-screen window belonging to a pid (its main window).
        private long FindMainWindowIdForPid(long pid)
        {
            long best = 0; double bestArea = -1;
            foreach (var w in _desktop.ListWindows())
            {
                if (w.pid != pid) continue;
                double area = w.w * w.h;
                if (area > bestArea) { bestArea = area; best = w.id; }
            }
            return best;
        }

        // Capture a display/window, downscale it, and update the coordinate-mapping context so
        // ImgToPoint works against the returned image. Returns (null,0,0) if capture failed.
        // Unlike CaptureForModel this never dedups — grounding always needs the real bytes.
        private (byte[] png, int w, int h) CaptureDisplayed(long windowId, int display)
        {
            var cap = windowId > 0 ? _desktop.CaptureWindow(windowId) : _desktop.CaptureScreen(display);
            if (!cap.IsValid)
            {
                _capScale = 1.0; _imgToSrcX = _imgToSrcY = 1.0; _capOriginX = _capOriginY = 0;
                return (null, 0, 0);
            }
            var (png, w, h) = Downscale(cap.png, cap.widthPx, cap.heightPx, MaxEdge);
            _capOriginX = cap.originX;
            _capOriginY = cap.originY;
            _capScale = cap.scale > 0 ? cap.scale : 1.0;
            _imgToSrcX = w > 0 ? (double)cap.widthPx / w : 1.0;
            _imgToSrcY = h > 0 ? (double)cap.heightPx / h : 1.0;
            return (png, w, h);
        }

        private static int Clamp(int v, int lo, int hi) => v < lo ? lo : (v > hi ? hi : v);

        // Map a pixel in the last image the model saw to a global point (top-left origin).
        private void ImgToPoint(double imgX, double imgY, out double x, out double y)
        {
            double srcX = imgX * _imgToSrcX;
            double srcY = imgY * _imgToSrcY;
            x = _capOriginX + srcX / _capScale;
            y = _capOriginY + srcY / _capScale;
        }

        private void BuildTools()
        {
            Add(new AgentTool
            {
                Name = "take_screenshot",
                Description = "See the screen. With NO args, captures EVERY active display (one image per monitor, in order) — " +
                    "use this to see everything. Pass `display` to capture just one monitor (and make it the click target). " +
                    "Pass `window_id` from list_windows to capture a specific window directly (works across Spaces/monitors). " +
                    "Only the currently-visible desktop/Space is captured per display.",
                Parameters = Schema.Object(
                    ("window_id", Schema.Prop(Schema.INT, "Capture this specific window (id from list_windows). Works across Spaces/monitors."), false),
                    ("display", Schema.Prop(Schema.INT, "Capture just this display index (0 = main). Omit to capture all displays."), false)),
                ExecuteAsync = args =>
                {
                    long wid = args["window_id"].AsLong(0);
                    if (wid > 0)
                    {
                        var (wresp, wimg) = CaptureWindowForModel(wid);
                        return Task.FromResult(ToolResult.WithImage(wresp, wimg));
                    }
                    if (args.Has("display"))
                    {
                        var (dresp, dimg) = CaptureForModel(args["display"].AsInt(0));
                        return Task.FromResult(ToolResult.WithImage(dresp, dimg));
                    }
                    var (resp, imgs) = CaptureAllForModel();
                    return Task.FromResult(ToolResult.WithImages(resp, imgs));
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
                Description = "Bring an app to the front by pid AND return a fresh image of its window (captured directly, so it works even if the window is on another Space/monitor). Use this to SEE an app.",
                Parameters = Schema.Object(
                    ("pid", Schema.Prop(Schema.INT, "Process id from list_windows."), true)),
                ExecuteAsync = args =>
                {
                    long pid = args["pid"].AsLong(0);
                    bool ok = _desktop.FocusApp(pid);
                    long wid = FindMainWindowIdForPid(pid);
                    if (wid > 0)
                    {
                        var (resp, img) = CaptureWindowForModel(wid);
                        resp.Set("focused", ok);
                        return Task.FromResult(ToolResult.WithImage(resp, img));
                    }
                    return Task.FromResult(ok ? ToolResult.Ok("focused (no window found to capture)") : ToolResult.Error("could not focus app"));
                }
            });

            Add(new AgentTool
            {
                Name = "open_app",
                Description = "Open or activate an application by name (e.g. 'Slack', 'Safari'). Reliable — use this to launch apps instead of Spotlight.",
                Parameters = Schema.Object(
                    ("name", Schema.Prop(Schema.STR, "Application name, e.g. 'Slack'."), true)),
                ExecuteAsync = args =>
                {
                    _desktop.OpenApp(args["name"].AsString(""));
                    return Task.FromResult(ToolResult.Ok($"opening {args["name"].AsString("")}"));
                }
            });

            Add(new AgentTool
            {
                Name = "quit_app",
                Description = "Gracefully quit/close an application by its process id (pid). This is the reliable way to close an app — prefer it over menus or Cmd+Q.",
                Parameters = Schema.Object(
                    ("pid", Schema.Prop(Schema.INT, "Process id from list_windows."), true)),
                ExecuteAsync = args =>
                {
                    bool ok = _desktop.QuitApp(args["pid"].AsLong(0));
                    return Task.FromResult(ok ? ToolResult.Ok("quit requested") : ToolResult.Error("could not quit app (pid not found?)"));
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
                    ImgToPoint(args["x"].AsDouble(0), args["y"].AsDouble(0), out var x, out var y);
                    _desktop.MouseMove(x, y);
                    return Task.FromResult(ToolResult.Ok("moved"));
                }
            });

            Add(new AgentTool
            {
                Name = "click_target",
                Description = "PREFERRED way to click. Describe WHAT to click in plain words (e.g. \"the 'Penguin' " +
                    "row in the Hierarchy\", \"the red Send button\") and Claudio locates it visually and clicks it. " +
                    "Far more reliable than guessing pixel coordinates with `click`. Captures a fresh screenshot " +
                    "itself, so call it directly — no need to take_screenshot first. If the target isn't on screen, " +
                    "it returns an error (scroll it into view, then retry). Use `click` only for blank areas with no " +
                    "describable element.",
                Parameters = Schema.Object(
                    ("description", Schema.Prop(Schema.STR, "What to click, described visually and unambiguously."), true),
                    ("window_id", Schema.Prop(Schema.INT, "Optional: ground within this window (id from list_windows). Default: main display."), false),
                    ("display", Schema.Prop(Schema.INT, "Optional display index when no window_id (default 0)."), false),
                    ("button", Schema.Prop(Schema.INT, "0=left (default), 1=right."), false),
                    ("double", Schema.Prop(Schema.BOOL, "Double-click if true."), false)),
                ExecuteAsync = async args =>
                {
                    string desc = args["description"].AsString("");
                    if (string.IsNullOrWhiteSpace(desc)) return ToolResult.Error("description is required");
                    if (GroundPoint == null) return ToolResult.Error("visual grounding unavailable; use click with explicit pixels");

                    long wid = args["window_id"].AsLong(0);
                    var (png, w, h) = CaptureDisplayed(wid, args["display"].AsInt(0));
                    if (png == null)
                        return ToolResult.Error("capture failed (Screen Recording permission, or window has no image).");

                    var g = await GroundPoint(png, "image/png", w, h, desc);
                    if (g == null || !g.Valid)
                        return ToolResult.Error($"could not locate \"{desc}\" on screen" +
                            (string.IsNullOrEmpty(g?.Error) ? "" : $" ({g.Error})") +
                            ". Scroll it into view (or focus the right window) and retry, or use click with explicit pixels.");

                    double imgX = g.NormX / 1000.0 * w;
                    double imgY = g.NormY / 1000.0 * h;

                    // Coarse-to-fine: crop a region around the coarse hit, upscale, and re-ground for
                    // sub-row precision on dense UIs (Unity panels, file lists, etc.).
                    if (CropUpscale != null)
                    {
                        int cw = Math.Max(60, w / 4), ch = Math.Max(60, h / 4);
                        int cx = Clamp((int)imgX - cw / 2, 0, Math.Max(0, w - cw));
                        int cy = Clamp((int)imgY - ch / 2, 0, Math.Max(0, h - ch));
                        const int zoom = 4;
                        var (zpng, zw, zh) = CropUpscale(png, cx, cy, cw, ch, zoom);
                        if (zpng != null && zw > 0 && zh > 0)
                        {
                            var g2 = await GroundPoint(zpng, "image/png", zw, zh, desc);
                            if (g2 != null && g2.Valid)
                            {
                                imgX = cx + (g2.NormX / 1000.0 * zw) / zoom;
                                imgY = cy + (g2.NormY / 1000.0 * zh) / zoom;
                            }
                        }
                    }

                    ImgToPoint(imgX, imgY, out var gx, out var gy);
                    int clicks = args["double"].AsBool(false) ? 2 : 1;
                    _desktop.MouseMove(gx, gy);
                    _desktop.Click(gx, gy, args["button"].AsInt(0), clicks);
                    ClaudioLog.Log("tool", $"click_target \"{desc}\" -> img({imgX:0},{imgY:0}) pt({gx:0},{gy:0})");
                    return ToolResult.Data(new JObject()
                        .Set("result", "clicked")
                        .Set("target", string.IsNullOrEmpty(g.Label) ? desc : g.Label)
                        .Set("image_x", Math.Round(imgX)).Set("image_y", Math.Round(imgY)));
                }
            });

            Add(new AgentTool
            {
                Name = "click",
                Description = "Click at an exact image pixel (x, y). Prefer click_target (describe what to click) — " +
                    "use this only when you must click a precise blank coordinate. button 0=left, 1=right. double=true for double-click.",
                Parameters = Schema.Object(
                    ("x", Schema.Prop(Schema.NUM, "Pixel X in the last screenshot."), true),
                    ("y", Schema.Prop(Schema.NUM, "Pixel Y in the last screenshot."), true),
                    ("button", Schema.Prop(Schema.INT, "0=left (default), 1=right."), false),
                    ("double", Schema.Prop(Schema.BOOL, "Double-click if true."), false)),
                ExecuteAsync = args =>
                {
                    ImgToPoint(args["x"].AsDouble(0), args["y"].AsDouble(0), out var x, out var y);
                    int clicks = args["double"].AsBool(false) ? 2 : 1;
                    _desktop.Click(x, y, args["button"].AsInt(0), clicks);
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
                    ImgToPoint(args["x1"].AsDouble(0), args["y1"].AsDouble(0), out var x1, out var y1);
                    ImgToPoint(args["x2"].AsDouble(0), args["y2"].AsDouble(0), out var x2, out var y2);
                    _desktop.Drag(x1, y1, x2, y2, args["button"].AsInt(0));
                    return Task.FromResult(ToolResult.Ok("dragged"));
                }
            });

            Add(new AgentTool
            {
                Name = "scroll",
                Description = "Scroll at image pixel (x, y) by wheel notches. Positive dy scrolls UP, negative scrolls DOWN (e.g. dy=-5). Use this to read through message lists, chat history, or long pages — point (x,y) inside the scrollable area first.",
                Parameters = Schema.Object(
                    ("x", Schema.Prop(Schema.NUM, "Pixel X inside the area to scroll."), true),
                    ("y", Schema.Prop(Schema.NUM, "Pixel Y inside the area to scroll."), true),
                    ("dy", Schema.Prop(Schema.INT, "Vertical notches: negative=down, positive=up. ~3-10 is a normal scroll."), false),
                    ("dx", Schema.Prop(Schema.INT, "Horizontal notches (rarely needed)."), false)),
                ExecuteAsync = args =>
                {
                    ImgToPoint(args["x"].AsDouble(0), args["y"].AsDouble(0), out var x, out var y);
                    _desktop.Scroll(x, y, args["dx"].AsInt(0), args["dy"].AsInt(0));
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
                Name = "list_ui_elements",
                Description = "List the clickable/labeled UI elements (buttons, text fields, links, menu items…) of an app's focused window via Accessibility, each with an id, role, name, and value. PREFER this + press_element/set_element_text over guessing pixel coordinates — it's far more reliable.",
                Parameters = Schema.Object(
                    ("pid", Schema.Prop(Schema.INT, "Process id of the app (from list_windows)."), true)),
                ExecuteAsync = args =>
                {
                    string json = _desktop.GetUIElements(args["pid"].AsLong(0));
                    JNode.TryParse(json, out var elements);
                    return Task.FromResult(ToolResult.Data(new JObject().Set("elements", elements ?? new JArray())));
                }
            });

            Add(new AgentTool
            {
                Name = "press_element",
                Description = "Activate (click) a UI element by its id from the most recent list_ui_elements call. Reliable for buttons, links, menu items, checkboxes.",
                Parameters = Schema.Object(
                    ("element_id", Schema.Prop(Schema.INT, "id from list_ui_elements."), true)),
                ExecuteAsync = args =>
                {
                    bool ok = _desktop.PressElement(args["element_id"].AsInt(-1));
                    return Task.FromResult(ok ? ToolResult.Ok("pressed") : ToolResult.Error("could not press element (re-run list_ui_elements; ids change between calls)"));
                }
            });

            Add(new AgentTool
            {
                Name = "set_element_text",
                Description = "Set the text of a text field/area element by id (from list_ui_elements), e.g. to fill a search box or form field. Then press the submit button or press_keys 'enter'.",
                Parameters = Schema.Object(
                    ("element_id", Schema.Prop(Schema.INT, "id from list_ui_elements."), true),
                    ("text", Schema.Prop(Schema.STR, "Text to set."), true)),
                ExecuteAsync = args =>
                {
                    bool ok = _desktop.SetElementText(args["element_id"].AsInt(-1), args["text"].AsString(""));
                    return Task.FromResult(ok ? ToolResult.Ok("set") : ToolResult.Error("could not set element text (is it an editable field? re-run list_ui_elements)"));
                }
            });

            Add(new AgentTool
            {
                Name = "speak",
                Description = "Talk out loud in the pet's voice (macOS text-to-speech). Use this to answer or chat with the user, or whenever asked to say something.",
                Parameters = Schema.Object(
                    ("text", Schema.Prop(Schema.STR, "What to say out loud."), true)),
                ExecuteAsync = args =>
                {
                    _desktop.Speak(args["text"].AsString(""));
                    return Task.FromResult(ToolResult.Ok("spoke"));
                }
            });

            Add(new AgentTool
            {
                Name = "read_clipboard",
                Description = "Read the current text contents of the system clipboard.",
                Parameters = Schema.Object(),
                ExecuteAsync = _ => Task.FromResult(ToolResult.Data(new JObject().Set("text", _desktop.ReadClipboard() ?? "")))
            });

            Add(new AgentTool
            {
                Name = "write_clipboard",
                Description = "Put text onto the system clipboard (so the user can paste it).",
                Parameters = Schema.Object(("text", Schema.Prop(Schema.STR, "Text to copy."), true)),
                ExecuteAsync = args => { _desktop.WriteClipboard(args["text"].AsString("")); return Task.FromResult(ToolResult.Ok("copied")); }
            });

            Add(new AgentTool
            {
                Name = "read_file",
                Description = "Read a text file from disk (supports '~'). Returns up to ~8000 chars.",
                Parameters = Schema.Object(("path", Schema.Prop(Schema.STR, "Absolute or ~-relative file path."), true)),
                ExecuteAsync = args =>
                {
                    try
                    {
                        string path = ExpandPath(args["path"].AsString(""));
                        if (!File.Exists(path)) return Task.FromResult(ToolResult.Error("file not found: " + path));
                        string text = File.ReadAllText(path);
                        var o = new JObject().Set("path", path);
                        if (text.Length > 8000) { o.Set("content", text.Substring(0, 8000)).Set("truncated", true); }
                        else o.Set("content", text);
                        return Task.FromResult(ToolResult.Data(o));
                    }
                    catch (Exception e) { return Task.FromResult(ToolResult.Error(e.Message)); }
                }
            });

            Add(new AgentTool
            {
                Name = "list_dir",
                Description = "List the files and folders in a directory (supports '~').",
                Parameters = Schema.Object(("path", Schema.Prop(Schema.STR, "Directory path."), true)),
                ExecuteAsync = args =>
                {
                    try
                    {
                        string path = ExpandPath(args["path"].AsString(""));
                        if (!Directory.Exists(path)) return Task.FromResult(ToolResult.Error("directory not found: " + path));
                        var entries = new JArray();
                        foreach (var d in Directory.GetDirectories(path)) { if (entries.Count >= 200) break; entries.Add(Path.GetFileName(d) + "/"); }
                        foreach (var f in Directory.GetFiles(path)) { if (entries.Count >= 200) break; entries.Add(Path.GetFileName(f)); }
                        return Task.FromResult(ToolResult.Data(new JObject().Set("path", path).Set("entries", entries)));
                    }
                    catch (Exception e) { return Task.FromResult(ToolResult.Error(e.Message)); }
                }
            });

            Add(new AgentTool
            {
                Name = "open_path",
                Description = "Open a file, folder, or URL in its default application / Finder.",
                Parameters = Schema.Object(("path", Schema.Prop(Schema.STR, "File path, folder, or URL."), true)),
                ExecuteAsync = args => { _desktop.OpenPath(ExpandPath(args["path"].AsString(""))); return Task.FromResult(ToolResult.Ok("opened")); }
            });

            Add(new AgentTool
            {
                Name = "wait_for_change",
                Description = "Wait until the screen visibly changes (e.g. after clicking, for a page to load), up to a timeout. Better than a fixed wait.",
                Parameters = Schema.Object(("timeout_ms", Schema.Prop(Schema.INT, "Max wait in ms (default 5000)."), false)),
                ExecuteAsync = async args =>
                {
                    int timeout = Math.Clamp(args["timeout_ms"].AsInt(5000), 500, 15000);
                    if (Thumbnail == null) { await Task.Delay(timeout); return ToolResult.Ok($"waited {timeout}ms"); }
                    byte[] baseT = Thumbnail(_desktop.CaptureScreen(0).png);
                    int elapsed = 0;
                    while (elapsed < timeout)
                    {
                        await Task.Delay(400); elapsed += 400;
                        byte[] t = Thumbnail(_desktop.CaptureScreen(0).png);
                        if (ThumbDiff(baseT, t) > 6.0) return ToolResult.Ok($"screen changed after ~{elapsed}ms");
                    }
                    return ToolResult.Ok($"no significant change after {timeout}ms");
                }
            });

            Add(new AgentTool
            {
                Name = "remember",
                Description = "Save a short, durable fact or preference about the user to long-term memory (persists across sessions). Use sparingly for genuinely useful, lasting info.",
                Parameters = Schema.Object(("fact", Schema.Prop(Schema.STR, "A concise fact to remember, e.g. 'Prefers replies in Spanish'."), true)),
                ExecuteAsync = args => { LongTerm?.Add(args["fact"].AsString("")); return Task.FromResult(ToolResult.Ok("remembered")); }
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

            Add(new AgentTool
            {
                Name = "keep_watching",
                Description = "WATCHER MODE ONLY: call this when the condition you are watching for is NOT yet met. " +
                    "It ends this check without acting; you'll be asked again at the next interval. Give a brief reason " +
                    "for what you observed. Do NOT perform the action and do NOT also call finish.",
                Parameters = Schema.Object(
                    ("reason", Schema.Prop(Schema.STR, "One line: what you observed / why it's not met yet."), false)),
                ExecuteAsync = args => Task.FromResult(ToolResult.KeepWatching(args["reason"].AsString("")))
            });
        }

        private void Add(AgentTool t) => _tools[t.Name] = t;
    }
}

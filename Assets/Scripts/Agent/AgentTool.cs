using System;
using System.Threading.Tasks;
using Claudio.Json;

namespace Claudio.Agent
{
    /// <summary>Outcome of running a tool. Becomes the functionResponse sent back to the model.</summary>
    public class ToolResult
    {
        public JObject Response;        // functionResponse.response payload
        public byte[] Image;            // optional screenshot to attach in the same turn
        public System.Collections.Generic.List<byte[]> Images; // optional multiple images (e.g. one per display)
        public bool IsFinish;           // true when the 'finish' tool was called
        public bool Watching;           // true when 'keep_watching' ended the run (watcher: not met yet)
        public string FinishSummary;

        public static ToolResult Ok(string msg = "ok")
            => new ToolResult { Response = new JObject().Set("result", msg) };

        public static ToolResult Error(string msg)
            => new ToolResult { Response = new JObject().Set("error", msg) };

        public static ToolResult Data(JObject o)
            => new ToolResult { Response = o ?? new JObject() };

        public static ToolResult WithImage(JObject o, byte[] image)
            => new ToolResult { Response = o ?? new JObject(), Image = image };

        public static ToolResult WithImages(JObject o, System.Collections.Generic.List<byte[]> images)
            => new ToolResult { Response = o ?? new JObject(), Images = images };

        public static ToolResult Finish(string summary)
            => new ToolResult { IsFinish = true, FinishSummary = summary, Response = new JObject().Set("result", "finished") };

        public static ToolResult KeepWatching(string reason)
            => new ToolResult { IsFinish = true, Watching = true, FinishSummary = reason, Response = new JObject().Set("result", "watching") };
    }

    /// <summary>A callable tool: a Gemini function declaration plus its executor.</summary>
    public class AgentTool
    {
        public string Name;
        public string Description;
        public JObject Parameters;                          // OpenAPI-subset schema (UPPERCASE types)
        public Func<JObject, Task<ToolResult>> ExecuteAsync; // args -> result
    }

    /// <summary>Helpers for building Gemini-style parameter schemas.</summary>
    public static class Schema
    {
        public static JObject Prop(string type, string description)
            => new JObject().Set("type", type).Set("description", description);

        public static JObject Object(params (string name, JObject prop, bool required)[] props)
        {
            var properties = new JObject();
            var required = new JArray();
            foreach (var (name, prop, req) in props)
            {
                properties.Set(name, prop);
                if (req) required.Add(name);
            }
            var o = new JObject().Set("type", "OBJECT").Set("properties", properties);
            if (required.Count > 0) o.Set("required", required);
            return o;
        }

        public const string INT = "INTEGER";
        public const string NUM = "NUMBER";
        public const string STR = "STRING";
        public const string BOOL = "BOOLEAN";
    }
}

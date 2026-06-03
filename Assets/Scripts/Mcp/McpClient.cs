using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Claudio.Diagnostics;
using Claudio.Json;

namespace Claudio.Mcp
{
    /// <summary>One MCP tool advertised by a server.</summary>
    public class McpToolDef
    {
        public string name;
        public string description;
        public JObject inputSchema;
    }

    /// <summary>
    /// A client for a single MCP server spoken over stdio with newline-delimited JSON-RPC 2.0.
    /// Handles the initialize handshake, tools/list and tools/call. A background thread reads
    /// the server's stdout and completes pending requests by id; awaits resume on the Unity
    /// main thread via the captured SynchronizationContext.
    /// </summary>
    public class McpClient
    {
        public string Name { get; }
        public List<McpToolDef> Tools { get; } = new List<McpToolDef>();
        public bool IsReady { get; private set; }

        private Process _proc;
        private Thread _reader, _errReader;
        private int _nextId;
        private readonly object _writeLock = new object();
        private readonly Dictionary<int, TaskCompletionSource<JNode>> _pending = new Dictionary<int, TaskCompletionSource<JNode>>();

        public McpClient(string name) { Name = name; }

        public async Task<bool> StartAsync(string command, string[] args, Dictionary<string, string> env)
        {
            try
            {
                if (string.IsNullOrEmpty(command)) { ClaudioLog.Log("mcp", $"{Name}: no command configured"); return false; }

                var psi = new ProcessStartInfo(command)
                {
                    UseShellExecute = false,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true,
                };
                if (args != null) foreach (var a in args) psi.ArgumentList.Add(a);
                if (env != null) foreach (var kv in env) psi.Environment[kv.Key] = kv.Value;

                // GUI apps get a minimal PATH; make sure the launcher's own dir (e.g. node/npx)
                // is on PATH so a wrapper like npx can find node.
                string dir = Path.GetDirectoryName(command);
                if (!string.IsNullOrEmpty(dir))
                {
                    string path = psi.Environment.ContainsKey("PATH") ? psi.Environment["PATH"] : Environment.GetEnvironmentVariable("PATH") ?? "";
                    if (!path.Contains(dir)) psi.Environment["PATH"] = dir + ":" + path;
                }

                _proc = Process.Start(psi);
                if (_proc == null) { ClaudioLog.Log("mcp", $"{Name}: failed to start process"); return false; }
                ClaudioLog.Log("mcp", $"{Name}: started '{command}' (pid {_proc.Id})");

                _reader = new Thread(ReaderLoop) { IsBackground = true, Name = "mcp-" + Name };
                _reader.Start();
                _errReader = new Thread(StderrLoop) { IsBackground = true, Name = "mcp-err-" + Name };
                _errReader.Start();

                // initialize
                var initParams = new JObject()
                    .Set("protocolVersion", "2025-06-18")
                    .Set("capabilities", new JObject())
                    .Set("clientInfo", new JObject().Set("name", "Claudio").Set("version", "1.0"));
                var init = await WithTimeout(SendRequest("initialize", initParams), 45000);
                if (init == null || init["error"] is JObject)
                {
                    ClaudioLog.Log("mcp", $"{Name}: initialize failed: {init?["error"].ToJson() ?? "timeout"}");
                    return false;
                }
                WriteMessage(new JObject().Set("jsonrpc", "2.0").Set("method", "notifications/initialized"));

                // tools/list
                var list = await WithTimeout(SendRequest("tools/list", new JObject()), 30000);
                var tools = list?["result"]?["tools"];
                if (tools != null)
                {
                    for (int i = 0; i < tools.Count; i++)
                    {
                        var t = tools[i];
                        Tools.Add(new McpToolDef
                        {
                            name = t["name"].AsString(""),
                            description = t["description"].AsString(""),
                            inputSchema = t["inputSchema"] as JObject ?? new JObject(),
                        });
                    }
                }
                IsReady = true;
                ClaudioLog.Log("mcp", $"{Name}: ready, {Tools.Count} tools");
                return true;
            }
            catch (Exception e)
            {
                ClaudioLog.Log("mcp", $"{Name}: start exception: {e.Message}");
                return false;
            }
        }

        public async Task<string> CallToolAsync(string toolName, JObject arguments)
        {
            if (!IsReady) return "ERROR: MCP server not connected.";
            var prms = new JObject().Set("name", toolName).Set("arguments", arguments ?? new JObject());
            var resp = await WithTimeout(SendRequest("tools/call", prms), 60000);
            if (resp == null) return "ERROR: tool call timed out.";
            if (resp["error"] is JObject err) return "ERROR: " + err["message"].AsString("call failed");

            var result = resp["result"];
            var content = result["content"];
            var sb = new StringBuilder();
            for (int i = 0; i < content.Count; i++)
            {
                var part = content[i];
                if (part["type"].AsString("") == "text") sb.Append(part["text"].AsString(""));
            }
            string text = sb.Length > 0 ? sb.ToString() : result.ToJson();
            return result["isError"].AsBool(false) ? "ERROR: " + text : text;
        }

        // --- transport ---
        private Task<JNode> SendRequest(string method, JObject prms)
        {
            int id = Interlocked.Increment(ref _nextId);
            var tcs = new TaskCompletionSource<JNode>();
            lock (_pending) _pending[id] = tcs;
            var msg = new JObject().Set("jsonrpc", "2.0").Set("id", id).Set("method", method);
            if (prms != null) msg.Set("params", prms);
            WriteMessage(msg);
            return tcs.Task;
        }

        private void WriteMessage(JObject msg)
        {
            try
            {
                string line = msg.ToJson(); // compact, single line
                lock (_writeLock) { _proc.StandardInput.Write(line); _proc.StandardInput.Write('\n'); _proc.StandardInput.Flush(); }
            }
            catch (Exception e) { ClaudioLog.Log("mcp", $"{Name}: write failed: {e.Message}"); }
        }

        private void ReaderLoop()
        {
            try
            {
                string line;
                while ((line = _proc.StandardOutput.ReadLine()) != null)
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    if (!JNode.TryParse(line, out var msg)) continue; // skip non-JSON noise
                    var idNode = msg["id"];
                    if (idNode.IsNull) continue; // notification — ignore
                    int id = idNode.AsInt(-1);
                    TaskCompletionSource<JNode> tcs = null;
                    lock (_pending) { if (_pending.TryGetValue(id, out tcs)) _pending.Remove(id); }
                    tcs?.TrySetResult(msg);
                }
            }
            catch (Exception e) { ClaudioLog.Log("mcp", $"{Name}: reader ended: {e.Message}"); }

            IsReady = false;
            lock (_pending)
            {
                foreach (var kv in _pending) kv.Value.TrySetResult(null);
                _pending.Clear();
            }
        }

        private void StderrLoop()
        {
            try
            {
                string line;
                while ((line = _proc.StandardError.ReadLine()) != null)
                    if (!string.IsNullOrWhiteSpace(line)) ClaudioLog.Log("mcp", $"{Name} stderr: {line}");
            }
            catch { /* ignore */ }
        }

        private static async Task<JNode> WithTimeout(Task<JNode> task, int ms)
        {
            if (await Task.WhenAny(task, Task.Delay(ms)) != task) return null;
            return await task;
        }

        public void Dispose()
        {
            try { if (_proc != null && !_proc.HasExited) _proc.Kill(); } catch { }
            try { _proc?.Dispose(); } catch { }
            IsReady = false;
        }
    }
}

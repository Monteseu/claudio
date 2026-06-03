using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Claudio.Agent;
using Claudio.Diagnostics;
using Claudio.Json;

namespace Claudio.Mcp
{
    /// <summary>
    /// Reads the `mcpServers` config block, connects to each server, and registers their tools
    /// into the agent's <see cref="ToolRegistry"/> so Gemini can call them like any built-in
    /// tool. Tool names are prefixed with the server key (e.g. "slack_conversations_history")
    /// to avoid clashes and signal provenance.
    /// </summary>
    public class McpManager
    {
        private readonly List<McpClient> _clients = new List<McpClient>();

        /// <summary>Fired (on the main thread) after a server connects, with server name + tool count.</summary>
        public Action<string, int> OnServerReady;
        public Action<string, string> OnServerFailed;

        public async Task ConnectAllAsync(JObject mcpServers, ToolRegistry registry)
        {
            if (mcpServers == null || mcpServers.Count == 0) return;
            foreach (var key in mcpServers.Keys)
            {
                var def = mcpServers[key] as JObject;
                if (def == null) continue;
                try { await ConnectOne(key, def, registry); }
                catch (Exception e) { ClaudioLog.Log("mcp", $"{key}: connect threw: {e.Message}"); OnServerFailed?.Invoke(key, e.Message); }
            }
        }

        private async Task ConnectOne(string key, JObject def, ToolRegistry registry)
        {
            string command = def["command"].AsString("");
            var argsArr = def["args"] as JArray;
            var args = new List<string>();
            if (argsArr != null) for (int i = 0; i < argsArr.Count; i++) args.Add(argsArr[i].AsString(""));

            var env = new Dictionary<string, string>();
            if (def["env"] is JObject envObj)
                foreach (var ek in envObj.Keys) env[ek] = envObj[ek].AsString("");

            var client = new McpClient(key);
            _clients.Add(client);

            bool ok = await client.StartAsync(command, args.ToArray(), env);
            if (!ok) { OnServerFailed?.Invoke(key, "failed to start/handshake — check command path, tokens, and Get Log."); return; }

            foreach (var t in client.Tools)
            {
                string toolName = Sanitize($"{key}_{t.name}");
                string original = t.name;
                var schema = GeminiSchema.Convert(t.inputSchema);
                registry.RegisterExternal(new AgentTool
                {
                    Name = toolName,
                    Description = t.description,
                    Parameters = schema,
                    ExecuteAsync = async a =>
                    {
                        string r = await client.CallToolAsync(original, a);
                        return r != null && r.StartsWith("ERROR")
                            ? ToolResult.Error(r)
                            : ToolResult.Data(new JObject().Set("result", r ?? ""));
                    }
                });
            }
            // Optional free-text usage hint from config, surfaced in the system prompt.
            registry.AddIntegrationHint(def["hint"].AsString(""));
            OnServerReady?.Invoke(key, client.Tools.Count);
        }

        // Gemini function names allow [A-Za-z0-9_.-]; replace anything else with '_'.
        private static string Sanitize(string s)
        {
            var chars = s.ToCharArray();
            for (int i = 0; i < chars.Length; i++)
            {
                char c = chars[i];
                bool ok = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '_' || c == '.' || c == '-';
                if (!ok) chars[i] = '_';
            }
            return new string(chars);
        }

        public void Dispose()
        {
            foreach (var c in _clients) c.Dispose();
            _clients.Clear();
        }
    }
}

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

            // Optional allow-list: register only these tools from the server. Servers like Notion
            // expose ~19 tools; every schema is sent on EVERY model call, so trimming to the ones
            // we actually use cuts token cost and latency a lot. Matching is case-insensitive and
            // ignores a leading "API-" prefix so config can say "post-search" or "API-post-search".
            HashSet<string> allow = null;
            if (def["tools"] is JArray allowArr && allowArr.Count > 0)
            {
                allow = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < allowArr.Count; i++) allow.Add(NormalizeToolKey(allowArr[i].AsString("")));
            }

            int registered = 0, skipped = 0;
            foreach (var t in client.Tools)
            {
                if (allow != null && !allow.Contains(NormalizeToolKey(t.name))) { skipped++; continue; }
                registered++;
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
                        if (r != null && r.StartsWith("ERROR")) return ToolResult.Error(r);
                        // Cap huge results (e.g. Slack channel CSVs) to keep token cost down.
                        const int maxChars = 6000;
                        if (r != null && r.Length > maxChars)
                            r = r.Substring(0, maxChars) + $"\n…[truncated {r.Length - maxChars} more chars; refine the query or use a smaller limit]";
                        return ToolResult.Data(new JObject().Set("result", r ?? ""));
                    }
                });
            }
            // Optional free-text usage hint from config, surfaced in the system prompt.
            registry.AddIntegrationHint(def["hint"].AsString(""));
            if (allow != null)
                ClaudioLog.Log("mcp", $"{key}: registered {registered} tool(s), skipped {skipped} via allow-list.");
            OnServerReady?.Invoke(key, registered);
        }

        // Normalize an MCP tool name for allow-list matching: lower-case, strip a leading "API-".
        private static string NormalizeToolKey(string name)
        {
            string s = (name ?? "").Trim();
            if (s.StartsWith("API-", StringComparison.OrdinalIgnoreCase)) s = s.Substring(4);
            return s.ToLowerInvariant();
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

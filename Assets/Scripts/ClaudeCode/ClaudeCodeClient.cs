using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using Claudio.Diagnostics;
using Claudio.Json;

namespace Claudio.ClaudeCode
{
    public enum CcEventType { Init, AssistantText, Thinking, ToolUse, ToolResult, Status, Result, Error, Exited }

    /// <summary>One decoded event from the Claude Code stream-json stdout.</summary>
    public class CcEvent
    {
        public CcEventType Type;
        public string Text;        // assistant/thinking text, tool input summary, result text, error
        public string ToolName;    // for ToolUse
        public string SessionId;   // from init/result
        public string KeySource;   // from init: "none" = subscription/OAuth; anything else = an API key
        public double CostUsd;     // from result
        public bool IsError;       // from result
    }

    /// <summary>
    /// Drives a single Claude Code session as a long-lived subprocess in headless streaming mode:
    ///   claude -p --output-format stream-json --input-format stream-json --include-partial-messages
    ///          --verbose --permission-mode acceptEdits  [--resume &lt;id&gt;]
    /// Prompts are written to stdin as stream-json user messages; the process emits newline-delimited
    /// JSON events on stdout (init / assistant / user(tool_result) / system / result), which a background
    /// reader decodes into <see cref="CcEvent"/>s and enqueues for the main thread to drain and render.
    /// This mirrors exactly what the Claude Code CLI shows.
    /// </summary>
    public class ClaudeCodeClient
    {
        public string SessionId { get; private set; }
        public string Workspace { get; private set; }
        public bool IsRunning => _proc != null && !_exited;
        public bool Busy { get; private set; } // a turn is in flight (prompt sent, no result yet)

        private readonly string _claudePath;
        private Process _proc;
        private Thread _reader, _errReader;
        private volatile bool _exited;
        private readonly object _writeLock = new object();
        private readonly ConcurrentQueue<CcEvent> _events = new ConcurrentQueue<CcEvent>();

        public ClaudeCodeClient(string claudePath) { _claudePath = claudePath; }

        /// <summary>Drain decoded events (call on the Unity main thread).</summary>
        public bool TryDequeue(out CcEvent e) => _events.TryDequeue(out e);

        public bool Start(string workspace, string resumeSessionId = null)
        {
            try
            {
                if (string.IsNullOrEmpty(_claudePath) || !File.Exists(_claudePath))
                { Enqueue(CcEventType.Error, $"claude CLI not found at '{_claudePath}'. Install Claude Code or set its path."); return false; }
                if (string.IsNullOrEmpty(workspace) || !Directory.Exists(workspace))
                { Enqueue(CcEventType.Error, "No valid Claude workspace set. Right-click → Set Claude Workspace."); return false; }

                Workspace = workspace;
                SessionId = resumeSessionId; // confirmed/overwritten by the init event

                var psi = new ProcessStartInfo(_claudePath)
                {
                    UseShellExecute = false,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true,
                    WorkingDirectory = workspace,
                };
                foreach (var a in BuildArgs(resumeSessionId)) psi.ArgumentList.Add(a);

                // Force SUBSCRIPTION auth, never per-token API billing: scrub any API-key env vars
                // from the child so `claude` falls back to the logged-in OAuth/keychain credentials.
                // (We also never pass --bare, which would disable OAuth/keychain reads.)
                psi.Environment.Remove("ANTHROPIC_API_KEY");
                psi.Environment.Remove("ANTHROPIC_AUTH_TOKEN");

                // GUI apps inherit a minimal PATH; ensure the CLI's own dir is present so any
                // node/helpers it shells out to are found.
                string dir = Path.GetDirectoryName(_claudePath);
                if (!string.IsNullOrEmpty(dir))
                {
                    string path = Environment.GetEnvironmentVariable("PATH") ?? "";
                    if (!path.Contains(dir)) psi.Environment["PATH"] = dir + ":" + path;
                }

                _exited = false;
                _proc = Process.Start(psi);
                if (_proc == null) { Enqueue(CcEventType.Error, "failed to start claude process"); return false; }
                ClaudioLog.Log("cc", $"started claude (pid {_proc.Id}) in {workspace}{(resumeSessionId != null ? $" resume {resumeSessionId}" : "")}");

                _reader = new Thread(ReaderLoop) { IsBackground = true, Name = "cc-reader" };
                _reader.Start();
                _errReader = new Thread(StderrLoop) { IsBackground = true, Name = "cc-err" };
                _errReader.Start();
                return true;
            }
            catch (Exception e)
            {
                Enqueue(CcEventType.Error, "start exception: " + e.Message);
                ClaudioLog.Log("cc", "start exception: " + e.Message);
                return false;
            }
        }

        private static string[] BuildArgs(string resume)
        {
            var l = new List<string>
            {
                "-p",
                "--output-format", "stream-json",
                "--input-format", "stream-json",
                "--include-partial-messages",
                "--verbose",
                "--permission-mode", "acceptEdits",
            };
            if (!string.IsNullOrEmpty(resume)) { l.Add("--resume"); l.Add(resume); }
            return l.ToArray();
        }

        /// <summary>Send a plain-text user turn (stream-json input envelope).</summary>
        public void SendPrompt(string text) => Send(new JString(text ?? ""));

        /// <summary>Send a user turn with rich content blocks (text + base64 image blocks).</summary>
        public void SendPrompt(JArray contentBlocks) => Send((JNode)contentBlocks ?? new JString(""));

        private void Send(JNode content)
        {
            if (!IsRunning) { Enqueue(CcEventType.Error, "Claude session is not running."); return; }
            Busy = true;
            var msg = new JObject()
                .Set("type", "user")
                .Set("message", new JObject().Set("role", "user").Set("content", content));
            WriteLine(msg.ToJson());
        }

        private void WriteLine(string line)
        {
            try { lock (_writeLock) { _proc.StandardInput.Write(line); _proc.StandardInput.Write('\n'); _proc.StandardInput.Flush(); } }
            catch (Exception e) { ClaudioLog.Log("cc", "write failed: " + e.Message); }
        }

        private void ReaderLoop()
        {
            try
            {
                string line;
                while ((line = _proc.StandardOutput.ReadLine()) != null)
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    if (!JNode.TryParse(line, out var m)) continue; // skip non-JSON noise
                    Decode(m);
                }
            }
            catch (Exception e) { ClaudioLog.Log("cc", "reader ended: " + e.Message); }
            _exited = true;
            Busy = false;
            Enqueue(CcEventType.Exited, null);
        }

        private void Decode(JNode m)
        {
            string type = m["type"].AsString("");
            switch (type)
            {
                case "system":
                    if (m["subtype"].AsString("") == "init")
                    {
                        SessionId = m["session_id"].AsString(SessionId);
                        _events.Enqueue(new CcEvent
                        {
                            Type = CcEventType.Init,
                            Text = m["model"].AsString(""),
                            SessionId = SessionId,
                            KeySource = m["apiKeySource"].AsString("none"),
                        });
                    }
                    break;

                case "assistant":
                {
                    var content = m["message"]["content"];
                    for (int i = 0; i < content.Count; i++)
                    {
                        var b = content[i];
                        string bt = b["type"].AsString("");
                        if (bt == "text")
                        {
                            string t = b["text"].AsString("");
                            if (!string.IsNullOrEmpty(t)) Enqueue(CcEventType.AssistantText, t);
                        }
                        else if (bt == "thinking")
                        {
                            string t = b["thinking"].AsString("");
                            if (!string.IsNullOrEmpty(t)) Enqueue(CcEventType.Thinking, t);
                        }
                        else if (bt == "tool_use")
                        {
                            Enqueue(CcEventType.ToolUse, ToolSummary(b), toolName: b["name"].AsString("tool"));
                        }
                    }
                    break;
                }

                case "user":
                {
                    // tool_result blocks echoed back as a user turn
                    var content = m["message"]["content"];
                    for (int i = 0; i < content.Count; i++)
                    {
                        var b = content[i];
                        if (b["type"].AsString("") == "tool_result")
                        {
                            string t = ResultText(b["content"]);
                            Enqueue(CcEventType.ToolResult, t);
                        }
                    }
                    break;
                }

                case "result":
                {
                    SessionId = m["session_id"].AsString(SessionId);
                    Busy = false;
                    Enqueue(new CcEvent
                    {
                        Type = CcEventType.Result,
                        Text = m["result"].AsString(""),
                        SessionId = SessionId,
                        CostUsd = m["total_cost_usd"].AsDouble(0),
                        IsError = m["is_error"].AsBool(false),
                    });
                    break;
                }
            }
        }

        // "stream_event" partial deltas are intentionally not enqueued; we render whole
        // assistant blocks for a clean bubble. (Partials arrive as type "stream_event".)

        private static string ToolSummary(JNode toolUse)
        {
            var input = toolUse["input"];
            // Surface the most useful field per common tool, else a compact JSON snippet.
            string cmd = input["command"].AsString(null);
            if (cmd != null) return cmd;
            string file = input["file_path"].AsString(input["path"].AsString(null));
            if (file != null) return file;
            string pattern = input["pattern"].AsString(null);
            if (pattern != null) return pattern;
            string s = input.ToJson();
            return s.Length > 160 ? s.Substring(0, 160) + "…" : s;
        }

        private static string ResultText(JNode content)
        {
            if (content == null) return "";
            if (content.Count > 0) // array of blocks
            {
                var sb = new System.Text.StringBuilder();
                for (int i = 0; i < content.Count; i++)
                {
                    var b = content[i];
                    if (b["type"].AsString("") == "text") sb.Append(b["text"].AsString(""));
                }
                if (sb.Length > 0) return sb.ToString();
            }
            return content.AsString("");
        }

        private void StderrLoop()
        {
            try
            {
                string line;
                while ((line = _proc.StandardError.ReadLine()) != null)
                    if (!string.IsNullOrWhiteSpace(line)) ClaudioLog.Log("cc", "stderr: " + line);
            }
            catch { /* ignore */ }
        }

        private void Enqueue(CcEventType type, string text, string toolName = null, string sessionId = null)
            => _events.Enqueue(new CcEvent { Type = type, Text = text, ToolName = toolName, SessionId = sessionId });

        private void Enqueue(CcEvent e) => _events.Enqueue(e);

        public void Dispose()
        {
            try { if (_proc != null && !_proc.HasExited) { try { _proc.StandardInput.Close(); } catch { } _proc.Kill(); } } catch { }
            try { _proc?.Dispose(); } catch { }
            _exited = true; Busy = false;
        }
    }
}

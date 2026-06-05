using System;
using System.Collections.Generic;
using System.IO;
using Claudio.Diagnostics;
using Claudio.Json;

namespace Claudio.ClaudeCode
{
    /// <summary>A discovered Claude Code session on disk.</summary>
    public class CcSessionInfo
    {
        public string SessionId;
        public string Workspace;   // true cwd, read from inside the transcript
        public string Label;       // first human prompt (or summary), truncated
        public DateTime Modified;
    }

    /// <summary>
    /// Reads Claude Code's on-disk session store (~/.claude/projects/&lt;encoded-cwd&gt;/&lt;id&gt;.jsonl)
    /// so the pet can offer "resume a session", grouped by workspace. The encoded directory name is
    /// lossy, so we read the authoritative `cwd` field from inside each transcript instead of decoding it.
    /// </summary>
    public static class ClaudeSessions
    {
        public static string ProjectsDir =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude", "projects");

        /// <summary>All sessions, newest first. Scans cheaply (reads only the head of each transcript).</summary>
        public static List<CcSessionInfo> ListAll(int max = 60)
        {
            var result = new List<CcSessionInfo>();
            try
            {
                if (!Directory.Exists(ProjectsDir)) return result;
                var files = new List<string>(Directory.GetFiles(ProjectsDir, "*.jsonl", SearchOption.AllDirectories));
                files.Sort((a, b) => File.GetLastWriteTimeUtc(b).CompareTo(File.GetLastWriteTimeUtc(a)));
                foreach (var f in files)
                {
                    if (result.Count >= max) break;
                    var info = ReadHead(f);
                    if (info != null) result.Add(info);
                }
            }
            catch (Exception e) { ClaudioLog.Log("cc", "ListAll failed: " + e.Message); }
            return result;
        }

        /// <summary>Sessions for one workspace, newest first.</summary>
        public static List<CcSessionInfo> ForWorkspace(string workspace, int max = 30)
        {
            var all = ListAll(300);
            var hits = new List<CcSessionInfo>();
            string ws = Normalize(workspace);
            foreach (var s in all)
            {
                if (Normalize(s.Workspace) == ws) { hits.Add(s); if (hits.Count >= max) break; }
            }
            return hits;
        }

        private static string Normalize(string p) => string.IsNullOrEmpty(p) ? "" : p.TrimEnd('/');

        // Read the first records of a transcript to recover its cwd + a human-readable label.
        private static CcSessionInfo ReadHead(string file)
        {
            try
            {
                var info = new CcSessionInfo
                {
                    SessionId = Path.GetFileNameWithoutExtension(file),
                    Modified = File.GetLastWriteTime(file),
                };
                int scanned = 0;
                foreach (var line in File.ReadLines(file))
                {
                    if (++scanned > 80) break;
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    if (!JNode.TryParse(line, out var m)) continue;

                    if (info.Workspace == null)
                    {
                        string cwd = m["cwd"].AsString(null);
                        if (!string.IsNullOrEmpty(cwd)) info.Workspace = cwd;
                    }
                    if (info.Label == null)
                    {
                        if (m["type"].AsString("") == "summary")
                        {
                            string s = m["summary"].AsString(null);
                            if (!string.IsNullOrEmpty(s)) info.Label = s;
                        }
                        else if (m["type"].AsString("") == "user")
                        {
                            string t = UserText(m["message"]);
                            if (!string.IsNullOrEmpty(t)) info.Label = t;
                        }
                    }
                    if (info.Workspace != null && info.Label != null) break;
                }
                if (string.IsNullOrEmpty(info.Label)) info.Label = "(no prompt)";
                info.Label = Truncate(info.Label.Replace("\n", " ").Trim(), 60);
                return info;
            }
            catch { return null; }
        }

        // Extract a human prompt from a user record's message; skip tool_result-only turns.
        private static string UserText(JNode message)
        {
            var content = message["content"];
            if (content is JString) return content.AsString("");
            if (content != null && content.Count > 0)
            {
                for (int i = 0; i < content.Count; i++)
                {
                    var b = content[i];
                    if (b["type"].AsString("") == "text") return b["text"].AsString("");
                    if (b["type"].AsString("") == "tool_result") return null; // tool echo, not a prompt
                }
            }
            return null;
        }

        private static string Truncate(string s, int n)
            => string.IsNullOrEmpty(s) ? "" : (s.Length <= n ? s : s.Substring(0, n) + "…");
    }
}

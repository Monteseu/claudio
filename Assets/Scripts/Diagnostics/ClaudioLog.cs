using System;
using System.Collections.Generic;
using System.Text;

namespace Claudio.Diagnostics
{
    /// <summary>
    /// In-memory ring-buffer log of everything the program does. Captures explicit
    /// agent events plus (via AgentManager hooking Application.logMessageReceived) all
    /// Unity Debug logs. Copied to the clipboard via right-click → Get Log.
    /// </summary>
    public static class ClaudioLog
    {
        private static readonly object _lock = new object();
        private static readonly List<string> _entries = new List<string>();
        private const int MaxEntries = 4000;

        public static int Count { get { lock (_lock) return _entries.Count; } }

        public static void Log(string category, string message)
        {
            string line = $"[{DateTime.Now:HH:mm:ss.fff}] [{category}] {message}";
            lock (_lock)
            {
                _entries.Add(line);
                if (_entries.Count > MaxEntries) _entries.RemoveRange(0, _entries.Count - MaxEntries);
            }
        }

        public static void Log(string message) => Log("info", message);

        public static string GetText()
        {
            lock (_lock)
            {
                var sb = new StringBuilder();
                sb.Append("=== Claudio log (").Append(_entries.Count).Append(" entries) ===\n");
                foreach (var e in _entries) sb.Append(e).Append('\n');
                return sb.ToString();
            }
        }

        public static void Clear() { lock (_lock) _entries.Clear(); }
    }
}

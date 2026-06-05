using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Claudio.Json;
using UnityEngine;

namespace Claudio.Memory
{
    /// <summary>
    /// Durable, cross-session memory: short facts/preferences the agent chose to remember.
    /// Persisted to {persistentDataPath}/claudio/memory.json and injected into the system
    /// prompt each session so Claudio "remembers" the user over time.
    /// </summary>
    public class LongTermMemory
    {
        private readonly List<string> _facts = new List<string>();
        private const int MaxFacts = 200;

        public static string Path =>
            System.IO.Path.Combine(Application.persistentDataPath, "claudio", "memory.json");

        public int Count => _facts.Count;

        public void Load()
        {
            try
            {
                if (!File.Exists(Path)) return;
                if (!JNode.TryParse(File.ReadAllText(Path), out var root)) return;
                _facts.Clear();
                var arr = root["facts"];
                for (int i = 0; i < arr.Count; i++)
                {
                    string f = arr[i].AsString("");
                    if (!string.IsNullOrWhiteSpace(f)) _facts.Add(f);
                }
            }
            catch (Exception e) { Debug.LogWarning($"[Claudio] long-term memory load failed: {e.Message}"); }
        }

        public void Add(string fact)
        {
            if (string.IsNullOrWhiteSpace(fact)) return;
            fact = fact.Trim();
            if (_facts.Contains(fact)) return;
            _facts.Add(fact);
            while (_facts.Count > MaxFacts) _facts.RemoveAt(0);
            Save();
        }

        public void Save()
        {
            try
            {
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path));
                var arr = new JArray();
                foreach (var f in _facts) arr.Add(f);
                File.WriteAllText(Path, new JObject().Set("facts", arr).ToJson(true));
            }
            catch (Exception e) { Debug.LogWarning($"[Claudio] long-term memory save failed: {e.Message}"); }
        }

        /// <summary>System-prompt addendum with remembered facts (empty if none).</summary>
        public string PromptBlock()
        {
            if (_facts.Count == 0) return "";
            var sb = new StringBuilder();
            sb.Append("\n\n=== Long-term memory (things you remembered about the user) ===\n");
            foreach (var f in _facts) sb.Append("- ").Append(f).Append('\n');
            return sb.ToString();
        }
    }
}

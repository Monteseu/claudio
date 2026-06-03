using System;
using System.Collections.Generic;
using System.IO;
using Claudio.Gemini;
using Claudio.Json;
using UnityEngine;

namespace Claudio.Memory
{
    /// <summary>
    /// Holds the conversation the agent reasons over. Within a session every turn
    /// (user prompts, model thoughts/calls, tool responses) is appended to a single
    /// history list, so follow-up requests retain prior context. The full history is
    /// sent to the model each call (trim/summarize hook below for cost control).
    ///
    /// Persistence: serialized to {persistentDataPath}/claudio/sessions/&lt;id&gt;.json.
    /// Image bytes are dropped on persistence (replaced with a placeholder) since they
    /// are large and not useful to reload.
    /// </summary>
    public class MemoryStore
    {
        private readonly List<ChatContent> _history = new List<ChatContent>();
        private readonly string _sessionId;

        /// <summary>Keep at most this many of the most recent turns in the live context.</summary>
        public int MaxTurns = 60;

        public MemoryStore(string sessionId = null)
        {
            _sessionId = string.IsNullOrEmpty(sessionId)
                ? DateTime.Now.ToString("yyyyMMdd_HHmmss")
                : sessionId;
        }

        public IReadOnlyList<ChatContent> History => _history;

        /// <summary>The turns to send to the model (most recent window).</summary>
        public List<ChatContent> Contents()
        {
            if (_history.Count <= MaxTurns) return new List<ChatContent>(_history);
            // Keep the most recent MaxTurns turns. (Summarization of the dropped prefix
            // can be inserted here later.)
            return _history.GetRange(_history.Count - MaxTurns, MaxTurns);
        }

        public void Add(ChatContent c) { if (c != null) _history.Add(c); }
        public void Clear() => _history.Clear();

        public int RequestCount
        {
            get
            {
                int n = 0;
                foreach (var c in _history)
                    if (c.Role == "user" && HasPlainText(c)) n++;
                return n;
            }
        }

        private static bool HasPlainText(ChatContent c)
        {
            foreach (var p in c.Parts) if (p.Kind == PartKind.Text) return true;
            return false;
        }

        // --- Persistence ---
        public string SessionPath =>
            Path.Combine(Application.persistentDataPath, "claudio", "sessions", _sessionId + ".json");

        public void Save()
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(SessionPath));
                var turns = new JArray();
                foreach (var c in _history) turns.Add(SerializeTurn(c));
                var root = new JObject().Set("sessionId", _sessionId).Set("turns", turns);
                File.WriteAllText(SessionPath, root.ToJson(true));
            }
            catch (Exception e) { Debug.LogWarning($"[Claudio] memory save failed: {e.Message}"); }
        }

        public void Load()
        {
            try
            {
                if (!File.Exists(SessionPath)) return;
                if (!JNode.TryParse(File.ReadAllText(SessionPath), out var root)) return;
                _history.Clear();
                var turns = root["turns"];
                for (int i = 0; i < turns.Count; i++)
                {
                    var c = DeserializeTurn(turns[i]);
                    if (c != null) _history.Add(c);
                }
            }
            catch (Exception e) { Debug.LogWarning($"[Claudio] memory load failed: {e.Message}"); }
        }

        private static JObject SerializeTurn(ChatContent c)
        {
            var parts = new JArray();
            foreach (var p in c.Parts)
            {
                switch (p.Kind)
                {
                    case PartKind.Text:
                        parts.Add(new JObject().Set("k", "text").Set("text", p.Text ?? "")); break;
                    case PartKind.Image:
                        parts.Add(new JObject().Set("k", "text").Set("text", "[screenshot]")); break;
                    case PartKind.FunctionCall:
                        parts.Add(new JObject().Set("k", "call").Set("name", p.FunctionName).Set("args", p.FunctionArgs ?? new JObject())); break;
                    case PartKind.FunctionResponse:
                        parts.Add(new JObject().Set("k", "resp").Set("name", p.FunctionName).Set("response", p.FunctionResponse ?? new JObject())); break;
                }
            }
            return new JObject().Set("role", c.Role).Set("parts", parts);
        }

        private static ChatContent DeserializeTurn(JNode n)
        {
            var c = new ChatContent(n["role"].AsString("user"));
            var parts = n["parts"];
            for (int i = 0; i < parts.Count; i++)
            {
                var p = parts[i];
                switch (p["k"].AsString(""))
                {
                    case "text": c.Add(ChatPart.MakeText(p["text"].AsString(""))); break;
                    case "call": c.Add(ChatPart.MakeFunctionCall(p["name"].AsString(""), p["args"] as JObject ?? new JObject())); break;
                    case "resp": c.Add(ChatPart.MakeFunctionResponse(p["name"].AsString(""), p["response"] as JObject ?? new JObject())); break;
                }
            }
            return c.Parts.Count > 0 ? c : null;
        }
    }
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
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

        /// <summary>Soft cap on turns kept in the live context (the window may extend back to
        /// the nearest user prompt so it always starts on a valid boundary).</summary>
        public int MaxTurns = 120;

        public MemoryStore(string sessionId = null)
        {
            _sessionId = string.IsNullOrEmpty(sessionId)
                ? DateTime.Now.ToString("yyyyMMdd_HHmmss")
                : sessionId;
        }

        public IReadOnlyList<ChatContent> History => _history;

        // --- Rolling summarization ---
        /// <summary>Condensed summary of turns that have been dropped from the live window.</summary>
        public string RollingSummary { get; private set; } = "";

        /// <summary>True when history is long enough to warrant summarizing the oldest turns.</summary>
        public bool NeedsSummarize(int threshold) => _history.Count > threshold;

        /// <summary>The oldest turns (the prefix that would be summarized), keeping the most recent ones.</summary>
        public List<ChatContent> PrefixToSummarize(int keepRecent)
        {
            int n = _history.Count - keepRecent;
            return n > 0 ? _history.GetRange(0, n) : new List<ChatContent>();
        }

        /// <summary>Drop the oldest turns (keeping the most recent) and set the rolling summary.</summary>
        public void CompactKeepingRecent(int keepRecent, string newSummary)
        {
            int n = _history.Count - keepRecent;
            if (n > 0) _history.RemoveRange(0, n);
            if (!string.IsNullOrWhiteSpace(newSummary)) RollingSummary = newSummary.Trim();
        }

        /// <summary>System-prompt addendum carrying the rolling summary (empty if none).</summary>
        public string SummaryNote()
            => string.IsNullOrWhiteSpace(RollingSummary) ? "" : "\n\n=== Summary of earlier conversation ===\n" + RollingSummary;

        /// <summary>Render turns as plain text (for feeding to the summarizer).</summary>
        public static string RenderTurns(List<ChatContent> turns)
        {
            var sb = new StringBuilder();
            foreach (var c in turns)
            {
                foreach (var p in c.Parts)
                {
                    switch (p.Kind)
                    {
                        case PartKind.Text: if (!string.IsNullOrWhiteSpace(p.Text)) sb.Append(c.Role).Append(": ").Append(p.Text).Append('\n'); break;
                        case PartKind.FunctionCall: sb.Append("assistant called ").Append(p.FunctionName).Append('(').Append(p.FunctionArgs?.ToJson() ?? "").Append(")\n"); break;
                        case PartKind.FunctionResponse: sb.Append("tool ").Append(p.FunctionName).Append(" -> ").Append(Trunc(p.FunctionResponse?.ToJson() ?? "", 300)).Append('\n'); break;
                        case PartKind.Image: sb.Append("[screenshot]\n"); break;
                    }
                }
            }
            return sb.ToString();
        }

        private static string Trunc(string s, int n) => string.IsNullOrEmpty(s) || s.Length <= n ? s : s.Substring(0, n) + "…";

        /// <summary>The turns to send to the model (most recent window).</summary>
        public List<ChatContent> Contents()
        {
            if (_history.Count <= MaxTurns) return new List<ChatContent>(_history);
            // The window MUST begin on a genuine user prompt, or the API rejects it (a
            // function-call turn must follow a user/response turn, and a response turn must
            // follow a call turn). Scan backward from the cap to the nearest user prompt.
            int start = _history.Count - MaxTurns;
            while (start > 0 && !IsUserPrompt(_history[start])) start--;
            return _history.GetRange(start, _history.Count - start);
        }

        // A real user message: role "user", has text, and is NOT a tool-response turn.
        private static bool IsUserPrompt(ChatContent c)
        {
            if (c.Role != "user") return false;
            bool hasText = false;
            foreach (var p in c.Parts)
            {
                if (p.Kind == PartKind.FunctionResponse) return false;
                if (p.Kind == PartKind.Text) hasText = true;
            }
            return hasText;
        }

        public void Add(ChatContent c)
        {
            if (c == null) return;
            // Keep only the most recent screenshot in context: when a new turn carries an
            // image, drop image parts from all earlier turns (huge payload + the agent only
            // ever acts on the latest screenshot anyway).
            bool hasImage = c.Parts.Exists(p => p.Kind == PartKind.Image);
            if (hasImage)
                foreach (var prev in _history)
                    prev.Parts.RemoveAll(p => p.Kind == PartKind.Image);
            _history.Add(c);
        }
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
                var root = new JObject().Set("sessionId", _sessionId).Set("summary", RollingSummary ?? "").Set("turns", turns);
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
                RollingSummary = root["summary"].AsString("");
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
                        parts.Add(WithSig(new JObject().Set("k", "text").Set("text", p.Text ?? ""), p)); break;
                    case PartKind.Image:
                        parts.Add(new JObject().Set("k", "text").Set("text", "[screenshot]")); break;
                    case PartKind.FunctionCall:
                        parts.Add(WithSig(new JObject().Set("k", "call").Set("name", p.FunctionName).Set("args", p.FunctionArgs ?? new JObject()), p)); break;
                    case PartKind.FunctionResponse:
                        parts.Add(new JObject().Set("k", "resp").Set("name", p.FunctionName).Set("response", p.FunctionResponse ?? new JObject())); break;
                }
            }
            return new JObject().Set("role", c.Role).Set("parts", parts);
        }

        private static JObject WithSig(JObject o, ChatPart p)
        {
            if (!string.IsNullOrEmpty(p.ThoughtSignature)) o.Set("sig", p.ThoughtSignature);
            return o;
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
                    case "text":
                    {
                        var cp = ChatPart.MakeText(p["text"].AsString(""));
                        cp.ThoughtSignature = p["sig"].AsString(null);
                        c.Add(cp); break;
                    }
                    case "call":
                    {
                        var cp = ChatPart.MakeFunctionCall(p["name"].AsString(""), p["args"] as JObject ?? new JObject());
                        cp.ThoughtSignature = p["sig"].AsString(null);
                        c.Add(cp); break;
                    }
                    case "resp": c.Add(ChatPart.MakeFunctionResponse(p["name"].AsString(""), p["response"] as JObject ?? new JObject())); break;
                }
            }
            return c.Parts.Count > 0 ? c : null;
        }
    }
}

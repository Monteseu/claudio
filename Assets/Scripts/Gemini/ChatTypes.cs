using System;
using System.Collections.Generic;
using Claudio.Json;

namespace Claudio.Gemini
{
    public enum PartKind { Text, Image, FunctionCall, FunctionResponse }

    /// <summary>One piece of a conversation turn (text, image, or a tool call/result).</summary>
    public class ChatPart
    {
        public PartKind Kind;

        public string Text;                 // Text
        public byte[] ImageBytes;           // Image
        public string ImageMime = "image/png";

        public string FunctionName;         // FunctionCall / FunctionResponse
        public JObject FunctionArgs;        // FunctionCall args
        public JObject FunctionResponse;    // FunctionResponse payload

        // Gemini 3+: opaque signature attached to model-produced parts. Must be echoed
        // back verbatim when the model's turn is resent, or the API rejects the request.
        public string ThoughtSignature;

        // True when this text part is the model's internal "thinking" (parts[].thought == true),
        // not a user-facing reply. Such parts must not be shown as the answer.
        public bool IsThought;

        public static ChatPart MakeText(string t) => new ChatPart { Kind = PartKind.Text, Text = t };
        public static ChatPart MakeImage(byte[] png, string mime = "image/png")
            => new ChatPart { Kind = PartKind.Image, ImageBytes = png, ImageMime = mime };
        public static ChatPart MakeFunctionCall(string name, JObject args)
            => new ChatPart { Kind = PartKind.FunctionCall, FunctionName = name, FunctionArgs = args ?? new JObject() };
        public static ChatPart MakeFunctionResponse(string name, JObject response)
            => new ChatPart { Kind = PartKind.FunctionResponse, FunctionName = name, FunctionResponse = response ?? new JObject() };
    }

    /// <summary>A turn in the conversation. Role is "user" or "model".</summary>
    public class ChatContent
    {
        public string Role;
        public List<ChatPart> Parts = new List<ChatPart>();

        public ChatContent(string role) { Role = role; }
        public ChatContent Add(ChatPart p) { Parts.Add(p); return this; }

        public static ChatContent User() => new ChatContent("user");
        public static ChatContent Model() => new ChatContent("model");
    }

    /// <summary>A tool the model may call. Parameters is an OpenAPI-subset schema object.</summary>
    public class ToolDeclaration
    {
        public string Name;
        public string Description;
        public JObject Parameters; // {"type":"object","properties":{...},"required":[...]}
    }

    /// <summary>Parsed result of one generateContent call.</summary>
    /// <summary>Result of a single-shot UI grounding call (see GeminiClient.GroundAsync).</summary>
    public class GroundResult
    {
        public bool Found;
        public double NormX, NormY;  // 0..1000 normalized center of the target
        public string Label;
        public string Error;

        public bool Valid => Found && NormX >= 0 && NormY >= 0 && NormX <= 1000 && NormY <= 1000;

        /// <summary>
        /// Parse a grounding model's JSON reply ({found,x,y,label}). Shared by every provider so the
        /// grounding contract stays identical. Defensive against ```json fences the model may add.
        /// </summary>
        public static GroundResult Parse(string text)
        {
            string s = (text ?? "").Trim();
            if (s.StartsWith("```"))
            {
                int nl = s.IndexOf('\n');
                if (nl >= 0) s = s.Substring(nl + 1);
                if (s.EndsWith("```")) s = s.Substring(0, s.Length - 3);
                s = s.Trim();
            }
            if (!Claudio.Json.JNode.TryParse(s, out var o))
                return new GroundResult { Found = false, Error = "unparseable grounding response: " + (s.Length <= 200 ? s : s.Substring(0, 200) + "...") };
            return new GroundResult
            {
                Found = o["found"].AsBool(true),
                NormX = o["x"].AsDouble(-1),
                NormY = o["y"].AsDouble(-1),
                Label = o["label"].AsString(""),
            };
        }
    }

    public class GeminiResponse
    {
        public bool Ok;
        public string Error;
        public string FinishReason;
        public List<ChatPart> Parts = new List<ChatPart>();

        /// <summary>User-facing reply text (excludes internal "thinking" parts).</summary>
        public string GetText()
        {
            var sb = new System.Text.StringBuilder();
            foreach (var p in Parts)
                if (p.Kind == PartKind.Text && !p.IsThought && !string.IsNullOrEmpty(p.Text)) sb.Append(p.Text);
            return sb.ToString();
        }

        /// <summary>The model's internal reasoning (thought parts), for logging only.</summary>
        public string GetReasoning()
        {
            var sb = new System.Text.StringBuilder();
            foreach (var p in Parts)
                if (p.Kind == PartKind.Text && p.IsThought && !string.IsNullOrEmpty(p.Text)) sb.Append(p.Text);
            return sb.ToString();
        }

        public List<ChatPart> GetFunctionCalls()
        {
            var list = new List<ChatPart>();
            foreach (var p in Parts) if (p.Kind == PartKind.FunctionCall) list.Add(p);
            return list;
        }
    }
}

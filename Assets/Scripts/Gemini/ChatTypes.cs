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
    public class GeminiResponse
    {
        public bool Ok;
        public string Error;
        public string FinishReason;
        public List<ChatPart> Parts = new List<ChatPart>();

        public string GetText()
        {
            var sb = new System.Text.StringBuilder();
            foreach (var p in Parts) if (p.Kind == PartKind.Text && !string.IsNullOrEmpty(p.Text)) sb.Append(p.Text);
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

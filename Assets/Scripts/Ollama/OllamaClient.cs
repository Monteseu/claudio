using System;
using System.Collections.Generic;
using System.Text;
using System.Threading.Tasks;
using Claudio.Diagnostics;
using Claudio.Gemini;
using Claudio.Json;
using UnityEngine;
using UnityEngine.Networking;

namespace Claudio.Ollama
{
    /// <summary>
    /// Local LLM brain backed by Ollama (https://ollama.com) via its native /api/chat endpoint,
    /// with tool calling and (for vision models) inline images. Implements the same
    /// <see cref="IChatProvider"/> seam as <see cref="GeminiClient"/> so the agent loop is unchanged.
    ///
    /// The conversation is translated from Claudio's Gemini-shaped model to Ollama's message list:
    ///   • a "model" turn → one assistant message (content + tool_calls)
    ///   • a "user" turn  → zero+ "tool" messages (one per function response) followed by an
    ///                       optional user message carrying text + screenshot images
    /// Must be called from the Unity main thread (UnityWebRequest).
    /// </summary>
    public class OllamaClient : IChatProvider
    {
        private readonly GeminiConfig _cfg;

        public OllamaClient(GeminiConfig cfg) { _cfg = cfg; }

        public bool IsConfigured =>
            !string.IsNullOrWhiteSpace(_cfg.ollamaEndpoint) && !string.IsNullOrWhiteSpace(_cfg.ollamaModel);

        public string NotConfiguredError =>
            $"Ollama provider needs an endpoint and model. Set ollamaEndpoint and ollamaModel in {GeminiConfig.ConfigPath} " +
            "(e.g. http://localhost:11434 and a tool- and vision-capable model like qwen2.5vl), then make sure `ollama serve` is running.";

        public async Task<GeminiResponse> GenerateAsync(
            string systemInstruction, List<ChatContent> contents, List<ToolDeclaration> tools)
        {
            if (!IsConfigured) return new GeminiResponse { Ok = false, Error = NotConfiguredError };

            var root = new JObject()
                .Set("model", _cfg.ollamaModel)
                .Set("stream", false)
                .Set("messages", BuildMessages(systemInstruction, contents))
                .Set("options", new JObject().Set("temperature", _cfg.temperature));

            if (tools != null && tools.Count > 0)
            {
                var arr = new JArray();
                foreach (var t in tools)
                {
                    var fn = new JObject().Set("name", t.Name).Set("description", t.Description ?? "");
                    fn.Set("parameters", t.Parameters ?? new JObject().Set("type", "object").Set("properties", new JObject()));
                    arr.Add(new JObject().Set("type", "function").Set("function", fn));
                }
                root.Set("tools", arr);
            }

            byte[] raw = Encoding.UTF8.GetBytes(root.ToJson());
            var (ok, body, err) = await PostAsync("/api/chat", raw, $"{contents.Count} turns");
            if (!ok) return new GeminiResponse { Ok = false, Error = err };
            return ParseChatResponse(body);
        }

        public async Task<GroundResult> GroundAsync(byte[] png, string mime, int imgW, int imgH, string description)
        {
            if (!IsConfigured) return new GroundResult { Found = false, Error = "ollama not configured" };
            if (png == null || png.Length == 0) return new GroundResult { Found = false, Error = "no image" };

            const string sys =
                "You are a precise GUI visual-grounding engine. You receive one screenshot and a target " +
                "description. Locate the single best UI element to click for that target and return ONLY a " +
                "JSON object: {\"found\": boolean, \"x\": number, \"y\": number, \"label\": string}. " +
                "x and y are the CENTER of the element, normalized to 0..1000 (x: 0=left edge, 1000=right edge; " +
                "y: 0=top edge, 1000=bottom edge of the image). Be exact. If the target is not visible, set found=false.";

            var messages = new JArray();
            messages.Add(new JObject().Set("role", "system").Set("content", sys));
            messages.Add(new JObject()
                .Set("role", "user")
                .Set("content", $"The screenshot is {imgW}x{imgH} pixels. Target to click: {description}")
                .Set("images", new JArray().Add(Convert.ToBase64String(png))));

            var root = new JObject()
                .Set("model", _cfg.ollamaModel)
                .Set("stream", false)
                .Set("format", "json")
                .Set("messages", messages)
                .Set("options", new JObject().Set("temperature", 0.0));

            byte[] raw = Encoding.UTF8.GetBytes(root.ToJson());
            var (ok, body, err) = await PostAsync("/api/chat", raw, "ground");
            if (!ok) return new GroundResult { Found = false, Error = err };
            if (!JNode.TryParse(body, out var n)) return new GroundResult { Found = false, Error = "unparseable ground response" };
            return GroundResult.Parse(n["message"]["content"].AsString(""));
        }

        // --- Request building: Claudio (Gemini-shaped) turns → Ollama messages ---
        private static JArray BuildMessages(string systemInstruction, List<ChatContent> contents)
        {
            var messages = new JArray();
            if (!string.IsNullOrEmpty(systemInstruction))
                messages.Add(new JObject().Set("role", "system").Set("content", systemInstruction));

            foreach (var c in contents)
            {
                bool isModel = c.Role == "model";
                if (isModel) { AddAssistantMessage(messages, c); continue; }

                // user turn: function responses become standalone "tool" messages first…
                foreach (var p in c.Parts)
                    if (p.Kind == PartKind.FunctionResponse)
                        messages.Add(new JObject()
                            .Set("role", "tool")
                            .Set("tool_name", p.FunctionName ?? "")
                            .Set("content", (p.FunctionResponse ?? new JObject()).ToJson()));

                // …then any text + screenshots become a user message (so vision models still see them).
                var text = new StringBuilder();
                var images = new JArray();
                foreach (var p in c.Parts)
                {
                    if (p.Kind == PartKind.Text && !string.IsNullOrEmpty(p.Text)) text.Append(p.Text);
                    else if (p.Kind == PartKind.Image && p.ImageBytes != null && p.ImageBytes.Length > 0)
                        images.Add(Convert.ToBase64String(p.ImageBytes));
                }
                if (text.Length > 0 || images.Count > 0)
                {
                    var msg = new JObject().Set("role", "user")
                        .Set("content", images.Count > 0 && text.Length == 0 ? "(screenshot attached)" : text.ToString());
                    if (images.Count > 0) msg.Set("images", images);
                    messages.Add(msg);
                }
            }
            return messages;
        }

        private static void AddAssistantMessage(JArray messages, ChatContent c)
        {
            var text = new StringBuilder();
            var toolCalls = new JArray();
            foreach (var p in c.Parts)
            {
                if (p.Kind == PartKind.Text && !p.IsThought && !string.IsNullOrEmpty(p.Text)) text.Append(p.Text);
                else if (p.Kind == PartKind.FunctionCall)
                    toolCalls.Add(new JObject().Set("function",
                        new JObject().Set("name", p.FunctionName ?? "")
                                     .Set("arguments", p.FunctionArgs ?? new JObject())));
            }
            if (text.Length == 0 && toolCalls.Count == 0) return; // nothing to echo
            var msg = new JObject().Set("role", "assistant").Set("content", text.ToString());
            if (toolCalls.Count > 0) msg.Set("tool_calls", toolCalls);
            messages.Add(msg);
        }

        // --- Response parsing: Ollama message → GeminiResponse parts ---
        private static GeminiResponse ParseChatResponse(string body)
        {
            var resp = new GeminiResponse();
            if (!JNode.TryParse(body, out var root))
            { resp.Ok = false; resp.Error = "Unparseable response: " + Truncate(body, 300); return resp; }

            if (root["error"] is JString || root["error"] is JObject)
            { resp.Ok = false; resp.Error = root["error"].AsString(root["error"]["message"].AsString("Ollama error")); return resp; }

            var msg = root["message"];
            if (!(msg is JObject))
            { resp.Ok = false; resp.Error = "No message in Ollama response."; return resp; }

            resp.FinishReason = root["done_reason"].AsString("");

            string content = msg["content"].AsString("");
            if (!string.IsNullOrEmpty(content)) resp.Parts.Add(ChatPart.MakeText(content));

            var calls = msg["tool_calls"];
            for (int i = 0; i < calls.Count; i++)
            {
                var fn = calls[i]["function"];
                if (!(fn is JObject)) continue;
                string name = fn["name"].AsString("");
                if (string.IsNullOrEmpty(name)) continue;
                // Ollama returns arguments as a JSON object; tolerate a stringified object too.
                JObject args = fn["arguments"] as JObject;
                if (args == null)
                {
                    string s = fn["arguments"].AsString("");
                    if (!string.IsNullOrEmpty(s) && JNode.TryParse(s, out var parsed)) args = parsed as JObject;
                }
                resp.Parts.Add(ChatPart.MakeFunctionCall(name, args ?? new JObject()));
            }

            resp.Ok = true;
            return resp;
        }

        /// <summary>
        /// List the models installed on an Ollama server (GET /api/tags). Static + endpoint-parameterized
        /// so the Settings panel can query whatever endpoint is currently typed in, before it's saved.
        /// Must be called from the Unity main thread.
        /// </summary>
        public static async Task<(bool ok, List<string> models, string err)> ListModelsAsync(string endpoint, int timeoutSeconds = 10)
        {
            var models = new List<string>();
            if (string.IsNullOrWhiteSpace(endpoint)) return (false, models, "no endpoint");
            string url = endpoint.TrimEnd('/') + "/api/tags";
            using (var req = UnityWebRequest.Get(url))
            {
                req.timeout = timeoutSeconds;
                ClaudioLog.Log("ollama", "GET /api/tags");
                await SendAsync(req);
                if (req.result != UnityWebRequest.Result.Success)
                    return (false, models, (int)req.responseCode == 0
                        ? $"Can't reach Ollama at {endpoint}. Is `ollama serve` running?"
                        : $"HTTP {(int)req.responseCode} {req.error}");
                if (!JNode.TryParse(req.downloadHandler.text, out var n))
                    return (false, models, "unparseable /api/tags response");
                var arr = n["models"];
                for (int i = 0; i < arr.Count; i++)
                {
                    string name = arr[i]["name"].AsString("");
                    if (!string.IsNullOrEmpty(name)) models.Add(name);
                }
                ClaudioLog.Log("ollama", $"/api/tags -> {models.Count} model(s)");
                return (true, models, null);
            }
        }

        // Shared POST + retry/backoff (mirrors GeminiClient: retry on network / 5xx).
        private async Task<(bool ok, string body, string err)> PostAsync(string path, byte[] raw, string logTag)
        {
            string url = _cfg.ollamaEndpoint.TrimEnd('/') + path;
            const int maxAttempts = 3;
            string lastErr = "request failed";
            for (int attempt = 1; attempt <= maxAttempts; attempt++)
            {
                using (var req = new UnityWebRequest(url, "POST"))
                {
                    req.uploadHandler = new UploadHandlerRaw(raw);
                    req.downloadHandler = new DownloadHandlerBuffer();
                    req.SetRequestHeader("Content-Type", "application/json");
                    req.timeout = _cfg.requestTimeoutSeconds;

                    ClaudioLog.Log("ollama", $"POST {path} model={_cfg.ollamaModel} ({raw.Length}B, {logTag}, attempt {attempt})");
                    await SendAsync(req);

                    if (req.result == UnityWebRequest.Result.Success)
                    {
                        ClaudioLog.Log("ollama", $"response {(int)req.responseCode} ({req.downloadHandler.text?.Length ?? 0}B)");
                        return (true, req.downloadHandler.text, null);
                    }

                    int code = (int)req.responseCode;
                    lastErr = code == 0
                        ? $"Can't reach Ollama at {_cfg.ollamaEndpoint} ({req.error}). Is `ollama serve` running?"
                        : $"HTTP {code} {req.error}: {Truncate(req.downloadHandler?.text, 500)}";
                    bool transient = code == 0 || code == 429 || code >= 500;
                    ClaudioLog.Log("ollama", $"request failed ({(transient ? "transient" : "fatal")}): {lastErr}");
                    if (!transient || attempt == maxAttempts) break;
                }
                await Task.Delay(500 * (1 << (attempt - 1)));
            }
            return (false, null, lastErr);
        }

        private static Task SendAsync(UnityWebRequest req)
        {
            var tcs = new TaskCompletionSource<bool>();
            var op = req.SendWebRequest();
            op.completed += _ => tcs.TrySetResult(true);
            return tcs.Task;
        }

        private static string Truncate(string s, int n)
            => string.IsNullOrEmpty(s) ? "" : (s.Length <= n ? s : s.Substring(0, n) + "...");
    }
}

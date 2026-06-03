using System;
using System.Collections.Generic;
using System.Text;
using System.Threading.Tasks;
using Claudio.Diagnostics;
using Claudio.Json;
using UnityEngine;
using UnityEngine.Networking;

namespace Claudio.Gemini
{
    /// <summary>
    /// REST client for the Gemini generateContent API with function calling and
    /// multimodal (inline image) support. Async via UnityWebRequest; must be called
    /// from the Unity main thread.
    /// </summary>
    public class GeminiClient
    {
        private readonly GeminiConfig _cfg;

        public GeminiClient(GeminiConfig cfg) { _cfg = cfg; }

        public async Task<GeminiResponse> GenerateAsync(
            string systemInstruction,
            List<ChatContent> contents,
            List<ToolDeclaration> tools)
        {
            if (!_cfg.HasApiKey)
                return new GeminiResponse { Ok = false, Error = $"No Gemini API key. Set it in {GeminiConfig.ConfigPath} or GEMINI_API_KEY." };

            string url = $"{_cfg.endpoint}/models/{_cfg.model}:generateContent?key={_cfg.apiKey}";
            byte[] raw = Encoding.UTF8.GetBytes(BuildRequestJson(systemInstruction, contents, tools));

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

                    ClaudioLog.Log("gemini", $"POST {_cfg.model}:generateContent ({raw.Length}B, {contents.Count} turns, attempt {attempt})");
                    await SendAsync(req);

                    if (req.result == UnityWebRequest.Result.Success)
                    {
                        ClaudioLog.Log("gemini", $"response {(int)req.responseCode} ({req.downloadHandler.text?.Length ?? 0}B)");
                        return ParseResponse(req.downloadHandler.text);
                    }

                    int code = (int)req.responseCode;
                    lastErr = $"HTTP {code} {req.error}: {Truncate(req.downloadHandler?.text, 500)}";
                    bool transient = code == 0 || code == 429 || code >= 500; // network / rate-limit / server
                    ClaudioLog.Log("gemini", $"request failed ({(transient ? "transient" : "fatal")}): {lastErr}");
                    if (!transient || attempt == maxAttempts) break;
                }
                await Task.Delay(500 * (1 << (attempt - 1))); // 0.5s, 1s backoff
            }
            return new GeminiResponse { Ok = false, Error = lastErr };
        }

        private static Task SendAsync(UnityWebRequest req)
        {
            var tcs = new TaskCompletionSource<bool>();
            var op = req.SendWebRequest();
            op.completed += _ => tcs.TrySetResult(true);
            return tcs.Task;
        }

        // --- Request building ---
        private string BuildRequestJson(string systemInstruction, List<ChatContent> contents, List<ToolDeclaration> tools)
        {
            var root = new JObject();

            if (!string.IsNullOrEmpty(systemInstruction))
            {
                var sysParts = new JArray();
                sysParts.Add(new JObject().Set("text", systemInstruction));
                root.Set("system_instruction", new JObject().Set("parts", sysParts));
            }

            var contentsArr = new JArray();
            foreach (var c in contents) contentsArr.Add(SerializeContent(c));
            root.Set("contents", contentsArr);

            if (tools != null && tools.Count > 0)
            {
                var decls = new JArray();
                foreach (var t in tools)
                {
                    var d = new JObject().Set("name", t.Name).Set("description", t.Description ?? "");
                    if (t.Parameters != null) d.Set("parameters", t.Parameters);
                    decls.Add(d);
                }
                var toolsArr = new JArray();
                toolsArr.Add(new JObject().Set("functionDeclarations", decls));
                root.Set("tools", toolsArr);
            }

            root.Set("generationConfig", new JObject().Set("temperature", _cfg.temperature));
            return root.ToJson();
        }

        private static JObject SerializeContent(ChatContent c)
        {
            var parts = new JArray();
            foreach (var p in c.Parts) parts.Add(SerializePart(p));
            return new JObject().Set("role", c.Role).Set("parts", parts);
        }

        private static JObject SerializePart(ChatPart p)
        {
            switch (p.Kind)
            {
                case PartKind.Text:
                    return WithSignature(new JObject().Set("text", p.Text ?? ""), p);
                case PartKind.Image:
                    var inline = new JObject()
                        .Set("mime_type", p.ImageMime)
                        .Set("data", Convert.ToBase64String(p.ImageBytes ?? Array.Empty<byte>()));
                    return new JObject().Set("inline_data", inline);
                case PartKind.FunctionCall:
                    var fc = new JObject().Set("name", p.FunctionName).Set("args", p.FunctionArgs ?? new JObject());
                    return WithSignature(new JObject().Set("functionCall", fc), p);
                case PartKind.FunctionResponse:
                    var fr = new JObject().Set("name", p.FunctionName).Set("response", p.FunctionResponse ?? new JObject());
                    return new JObject().Set("functionResponse", fr);
                default:
                    return new JObject().Set("text", "");
            }
        }

        private static JObject WithSignature(JObject part, ChatPart p)
        {
            if (!string.IsNullOrEmpty(p.ThoughtSignature)) part.Set("thoughtSignature", p.ThoughtSignature);
            return part;
        }

        // --- Response parsing ---
        private static GeminiResponse ParseResponse(string text)
        {
            var resp = new GeminiResponse();
            if (!JNode.TryParse(text, out var root))
            {
                resp.Ok = false; resp.Error = "Unparseable response: " + Truncate(text, 300);
                return resp;
            }

            // API-level error object
            if (root["error"] is JObject)
            {
                resp.Ok = false;
                resp.Error = root["error"]["message"].AsString("API error");
                return resp;
            }

            var candidates = root["candidates"];
            if (candidates.Count == 0)
            {
                // Could be a safety block in promptFeedback.
                var pf = root["promptFeedback"]["blockReason"].AsString(null);
                resp.Ok = false;
                resp.Error = pf != null ? $"Blocked: {pf}" : "No candidates returned.";
                return resp;
            }

            var cand = candidates[0];
            resp.FinishReason = cand["finishReason"].AsString("");
            var parts = cand["content"]["parts"];
            for (int i = 0; i < parts.Count; i++)
            {
                var part = parts[i];
                string sig = part["thoughtSignature"].AsString(part["thought_signature"].AsString(null));
                if (part["text"] is JString)
                {
                    var cp = ChatPart.MakeText(part["text"].AsString(""));
                    cp.ThoughtSignature = sig;
                    cp.IsThought = part["thought"].AsBool(false);
                    resp.Parts.Add(cp);
                }
                else if (part["functionCall"] is JObject fc)
                {
                    var args = fc["args"] as JObject ?? new JObject();
                    var cp = ChatPart.MakeFunctionCall(fc["name"].AsString(""), args);
                    cp.ThoughtSignature = sig;
                    resp.Parts.Add(cp);
                }
            }
            resp.Ok = true;
            return resp;
        }

        private static string Truncate(string s, int n)
            => string.IsNullOrEmpty(s) ? "" : (s.Length <= n ? s : s.Substring(0, n) + "...");
    }
}

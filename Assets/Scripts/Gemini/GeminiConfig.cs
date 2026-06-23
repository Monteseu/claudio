using System;
using System.IO;
using Claudio.Json;
using UnityEngine;

namespace Claudio.Gemini
{
    /// <summary>
    /// Runtime config for the agent. Loaded (in priority order) from:
    ///   1. GEMINI_API_KEY environment variable (for the key only)
    ///   2. {persistentDataPath}/claudio/agentconfig.json
    ///   3. Resources/agentconfig.json  (optional TextAsset, gitignored)
    /// If no config file exists, a template is written to persistentDataPath.
    /// </summary>
    [Serializable]
    public class GeminiConfig
    {
        public string apiKey = "";
        public string model = "gemini-3.5-flash";
        public string endpoint = "https://generativelanguage.googleapis.com/v1beta";

        // Which agent "brain" backs the Gemini-style loop: "gemini" (cloud) or "ollama" (local).
        // The Claude Code brain (useClaudeCode) is independent and takes priority when enabled.
        public string provider = "gemini";
        // Local Ollama (https://ollama.com). The model must support tool calling, and for the
        // screen-control loop it should also be vision-capable (e.g. qwen2.5vl) since every turn
        // carries screenshots.
        public string ollamaEndpoint = "http://localhost:11434";
        public string ollamaModel = "qwen2.5vl";
        public string systemPrompt = ""; // editable persona; empty = use built-in default
        public float temperature = 0.4f; // lower = steadier tool use, fewer degenerate completions
        public int maxToolIterations = 50;
        public int screenshotMaxEdge = 1568;   // downscale long edge before sending
        public int requestTimeoutSeconds = 120;
        public float textScale = 1.0f;         // UI font multiplier (input/output bubbles)
        public float petScale = 1.0f;          // pet size multiplier
        public string ttsVoice = "";           // macOS `say` voice name; empty = system default
        public int ttsRate = 0;                // speaking rate (words/min); 0 = default
        public bool ttsEnabled = true;         // speak responses aloud; false = silent (text only)
        public float ttsVolume = 1.0f;         // voice volume 0..1 (applied via `say` [[volm]]) when enabled

        // Claude Code "brain" mode (drive the `claude` CLI from the pet).
        public bool useClaudeCode = false;     // route prompts to Claude Code instead of the Gemini agent
        public string claudeWorkspace = "";    // working directory for the Claude Code session
        public string claudePath = "";         // path to the `claude` binary; empty = auto-detect

        // Slack DM announcer: poll unread DMs and speak new ones aloud.
        public bool announceSlackDms = false;
        public int slackDmPollSeconds = 60;    // gentle by default (xoxp does ~1 API call/channel)

        // Reactive mode: glance at the screen on a random interval and proactively offer help.
        public bool reactiveMode = false;
        public int reactiveMinSeconds = 15;
        public int reactiveMaxSeconds = 30;

        // Gravity: when dropped, the pet falls to the nearest window/panel edge below it (or the screen bottom).
        public bool gravity = false;

        // Raw MCP server definitions (Claude-Desktop-style). Kept as a JSON object so we can
        // round-trip it untouched; parsed by McpManager. Example:
        //   "mcpServers": { "slack": { "command": "/abs/npx", "args": [...], "env": {...} } }
        [System.NonSerialized] public Claudio.Json.JObject mcpServers;

        public bool HasApiKey => !string.IsNullOrWhiteSpace(apiKey);
        public bool ProviderIsOllama => string.Equals(provider, "ollama", StringComparison.OrdinalIgnoreCase);

        public static string ConfigPath =>
            Path.Combine(Application.persistentDataPath, "claudio", "agentconfig.json");

        public static GeminiConfig Load()
        {
            var cfg = new GeminiConfig();

            // From file (persistentDataPath wins over Resources).
            string json = null;
            try
            {
                if (File.Exists(ConfigPath)) json = File.ReadAllText(ConfigPath);
                else
                {
                    var ta = Resources.Load<TextAsset>("agentconfig");
                    if (ta != null) json = ta.text;
                }
            }
            catch (Exception e) { Debug.LogWarning($"[Claudio] config read failed: {e.Message}"); }

            if (!string.IsNullOrEmpty(json) && JNode.TryParse(json, out var n))
            {
                cfg.apiKey = n["apiKey"].AsString(cfg.apiKey);
                cfg.model = n["model"].AsString(cfg.model);
                cfg.endpoint = n["endpoint"].AsString(cfg.endpoint);
                cfg.provider = n["provider"].AsString(cfg.provider);
                cfg.ollamaEndpoint = n["ollamaEndpoint"].AsString(cfg.ollamaEndpoint);
                cfg.ollamaModel = n["ollamaModel"].AsString(cfg.ollamaModel);
                cfg.systemPrompt = n["systemPrompt"].AsString(cfg.systemPrompt);
                cfg.temperature = (float)n["temperature"].AsDouble(cfg.temperature);
                cfg.maxToolIterations = n["maxToolIterations"].AsInt(cfg.maxToolIterations);
                cfg.screenshotMaxEdge = n["screenshotMaxEdge"].AsInt(cfg.screenshotMaxEdge);
                cfg.requestTimeoutSeconds = n["requestTimeoutSeconds"].AsInt(cfg.requestTimeoutSeconds);
                cfg.textScale = UnityEngine.Mathf.Clamp((float)n["textScale"].AsDouble(cfg.textScale), 0.6f, 2.5f);
                cfg.petScale = UnityEngine.Mathf.Clamp((float)n["petScale"].AsDouble(cfg.petScale), 0.3f, 3f);
                cfg.ttsVoice = n["ttsVoice"].AsString(cfg.ttsVoice);
                cfg.ttsRate = n["ttsRate"].AsInt(cfg.ttsRate);
                cfg.ttsEnabled = n["ttsEnabled"].AsBool(cfg.ttsEnabled);
                cfg.ttsVolume = UnityEngine.Mathf.Clamp01((float)n["ttsVolume"].AsDouble(cfg.ttsVolume));
                cfg.useClaudeCode = n["useClaudeCode"].AsBool(cfg.useClaudeCode);
                cfg.claudeWorkspace = n["claudeWorkspace"].AsString(cfg.claudeWorkspace);
                cfg.claudePath = n["claudePath"].AsString(cfg.claudePath);
                cfg.announceSlackDms = n["announceSlackDms"].AsBool(cfg.announceSlackDms);
                cfg.slackDmPollSeconds = n["slackDmPollSeconds"].AsInt(cfg.slackDmPollSeconds);
                cfg.reactiveMode = n["reactiveMode"].AsBool(cfg.reactiveMode);
                cfg.reactiveMinSeconds = n["reactiveMinSeconds"].AsInt(cfg.reactiveMinSeconds);
                cfg.reactiveMaxSeconds = n["reactiveMaxSeconds"].AsInt(cfg.reactiveMaxSeconds);
                cfg.gravity = n["gravity"].AsBool(cfg.gravity);
                cfg.mcpServers = n["mcpServers"] as JObject;
            }
            else
            {
                WriteTemplate();
            }

            // Env var override for the key (handy in the Editor / CI).
            var env = Environment.GetEnvironmentVariable("GEMINI_API_KEY");
            if (!string.IsNullOrWhiteSpace(env)) cfg.apiKey = env;

            return cfg;
        }

        /// <summary>Persist the current values to ConfigPath, creating/overwriting the file.</summary>
        public void Save()
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(ConfigPath));
                var o = new JObject()
                    .Set("apiKey", apiKey)
                    .Set("model", model)
                    .Set("endpoint", endpoint)
                    .Set("provider", provider)
                    .Set("ollamaEndpoint", ollamaEndpoint)
                    .Set("ollamaModel", ollamaModel)
                    .Set("systemPrompt", systemPrompt)
                    .Set("temperature", temperature)
                    .Set("maxToolIterations", maxToolIterations)
                    .Set("screenshotMaxEdge", screenshotMaxEdge)
                    .Set("requestTimeoutSeconds", requestTimeoutSeconds)
                    .Set("textScale", textScale)
                    .Set("petScale", petScale)
                    .Set("ttsVoice", ttsVoice)
                    .Set("ttsRate", ttsRate)
                    .Set("ttsEnabled", ttsEnabled)
                    .Set("ttsVolume", ttsVolume)
                    .Set("useClaudeCode", useClaudeCode)
                    .Set("claudeWorkspace", claudeWorkspace)
                    .Set("claudePath", claudePath)
                    .Set("announceSlackDms", announceSlackDms)
                    .Set("slackDmPollSeconds", slackDmPollSeconds)
                    .Set("reactiveMode", reactiveMode)
                    .Set("reactiveMinSeconds", reactiveMinSeconds)
                    .Set("reactiveMaxSeconds", reactiveMaxSeconds)
                    .Set("gravity", gravity);
                if (mcpServers != null) o.Set("mcpServers", mcpServers); // round-trip untouched
                File.WriteAllText(ConfigPath, o.ToJson(true));
            }
            catch (Exception e) { Debug.LogWarning($"[Claudio] config save failed: {e.Message}"); }
        }

        private static void WriteTemplate()
        {
            try
            {
                if (!File.Exists(ConfigPath))
                {
                    new GeminiConfig().Save();
                    Debug.LogWarning($"[Claudio] Wrote config template. Add your Gemini API key at: {ConfigPath}");
                }
            }
            catch (Exception e) { Debug.LogWarning($"[Claudio] could not write config template: {e.Message}"); }
        }
    }
}

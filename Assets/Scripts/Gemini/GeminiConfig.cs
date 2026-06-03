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
        public float temperature = 0.7f;
        public int maxToolIterations = 15;
        public int screenshotMaxEdge = 1568;   // downscale long edge before sending
        public int requestTimeoutSeconds = 120;

        public bool HasApiKey => !string.IsNullOrWhiteSpace(apiKey);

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
                cfg.temperature = (float)n["temperature"].AsDouble(cfg.temperature);
                cfg.maxToolIterations = n["maxToolIterations"].AsInt(cfg.maxToolIterations);
                cfg.screenshotMaxEdge = n["screenshotMaxEdge"].AsInt(cfg.screenshotMaxEdge);
                cfg.requestTimeoutSeconds = n["requestTimeoutSeconds"].AsInt(cfg.requestTimeoutSeconds);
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

        private static void WriteTemplate()
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(ConfigPath));
                if (!File.Exists(ConfigPath))
                {
                    var t = new GeminiConfig();
                    var o = new JObject()
                        .Set("apiKey", t.apiKey)
                        .Set("model", t.model)
                        .Set("endpoint", t.endpoint)
                        .Set("temperature", t.temperature)
                        .Set("maxToolIterations", t.maxToolIterations)
                        .Set("screenshotMaxEdge", t.screenshotMaxEdge)
                        .Set("requestTimeoutSeconds", t.requestTimeoutSeconds);
                    File.WriteAllText(ConfigPath, o.ToJson(true));
                    Debug.LogWarning($"[Claudio] Wrote config template. Add your Gemini API key at: {ConfigPath}");
                }
            }
            catch (Exception e) { Debug.LogWarning($"[Claudio] could not write config template: {e.Message}"); }
        }
    }
}

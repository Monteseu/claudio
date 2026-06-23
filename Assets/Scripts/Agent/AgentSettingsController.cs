using System;
using System.Threading.Tasks;
using Claudio.Diagnostics;
using Claudio.Gemini;
using Claudio.Json;
using Claudio.Native;
using Claudio.UI;
using UnityEngine;

public sealed class AgentSettingsController
{
    private readonly GeminiConfig _config;
    private readonly IDesktopController _desktop;
    private readonly ISettingsPanel _settings;
    private readonly ThoughtBubble _thought;
    private readonly Action _rebuildLoop;
    private readonly Action<float> _applyTextScale;
    private readonly Action<float> _applyPetScale;
    private readonly Action<int> _setMaxImageEdge;

    public AgentSettingsController(
        GeminiConfig config,
        IDesktopController desktop,
        ISettingsPanel settings,
        ThoughtBubble thought,
        Action rebuildLoop,
        Action<float> applyTextScale,
        Action<float> applyPetScale,
        Action<int> setMaxImageEdge)
    {
        _config = config;
        _desktop = desktop;
        _settings = settings;
        _thought = thought;
        _rebuildLoop = rebuildLoop;
        _applyTextScale = applyTextScale;
        _applyPetScale = applyPetScale;
        _setMaxImageEdge = setMaxImageEdge;
    }

    public void Open()
    {
        _settings.Open(new SettingsData
        {
            apiKey = _config.apiKey,
            provider = _config.provider,
            ollamaEndpoint = _config.ollamaEndpoint,
            ollamaModel = _config.ollamaModel,
            ttsEnabled = _config.ttsEnabled,
            ttsVolume = _config.ttsVolume,
            systemPrompt = _config.systemPrompt,
            ttsVoice = _config.ttsVoice,
            textScale = _config.textScale,
            petScale = _config.petScale,
            slackToken = GetServerToken("slack", "SLACK_MCP_XOXP_TOKEN"),
            notionToken = GetServerToken("notion", "NOTION_TOKEN"),
            gcalCreds = GetServerEnv("gcal", "GOOGLE_OAUTH_CREDENTIALS"),
            reactiveInterval = $"{_config.reactiveMinSeconds}-{_config.reactiveMaxSeconds}",
            gravity = _config.gravity,
        });
    }

    public void Save(SettingsData d)
    {
        _config.apiKey = d.apiKey;
        // Provider fields are null when the panel doesn't expose them (legacy uGUI) — keep current then.
        if (!string.IsNullOrWhiteSpace(d.provider)) _config.provider = d.provider.Trim();
        if (d.ollamaEndpoint != null && d.ollamaEndpoint.Trim().Length > 0) _config.ollamaEndpoint = d.ollamaEndpoint.Trim();
        if (d.ollamaModel != null && d.ollamaModel.Trim().Length > 0) _config.ollamaModel = d.ollamaModel.Trim();
        if (d.ttsEnabled.HasValue) _config.ttsEnabled = d.ttsEnabled.Value;
        if (d.ttsVolume.HasValue) _config.ttsVolume = Mathf.Clamp01(d.ttsVolume.Value);
        _config.systemPrompt = d.systemPrompt;
        _config.ttsVoice = d.ttsVoice;
        _config.textScale = d.textScale;
        _config.petScale = d.petScale;
        if (!string.IsNullOrEmpty(d.slackToken)) SetServerEnv("slack", "SLACK_MCP_XOXP_TOKEN", d.slackToken);
        if (!string.IsNullOrEmpty(d.notionToken)) SetServerEnv("notion", "NOTION_TOKEN", d.notionToken);
        if (!string.IsNullOrEmpty(d.gcalCreds)) SetServerEnv("gcal", "GOOGLE_OAUTH_CREDENTIALS", d.gcalCreds);
        ParseReactiveInterval(d.reactiveInterval);
        _config.gravity = d.gravity;
        _config.Save();

        _rebuildLoop?.Invoke();
        _setMaxImageEdge?.Invoke(_config.screenshotMaxEdge);
        _applyTextScale?.Invoke(d.textScale);
        _applyPetScale?.Invoke(d.petScale);
        _desktop.SetVoiceSettings(_config.ttsVoice, _config.ttsRate, _config.ttsEnabled, _config.ttsVolume);

        ClaudioLog.Log("ui", "settings saved");
        _thought.Notify("<color=#9ad>Settings saved. Integration changes apply on next launch.</color>");
    }

    // Fetch the models installed on the given Ollama endpoint and hand them to the panel's dropdown.
    // Uses the endpoint currently typed in the panel (may differ from saved config until Save).
    public async void RefreshOllamaModels(string endpoint)
    {
        string ep = string.IsNullOrWhiteSpace(endpoint) ? _config.ollamaEndpoint : endpoint.Trim();
        var (ok, models, err) = await Claudio.Ollama.OllamaClient.ListModelsAsync(ep);
        if (ok) _settings.SetOllamaModels(models.ToArray(), null);
        else { ClaudioLog.Log("ollama", "model list failed: " + err); _settings.SetOllamaModels(new string[0], err); }
    }

    public async void PickGcalCredsAsync()
    {
        var f = await Task.Run(() => _desktop.PickFiles("Select Google OAuth credentials (.json)"));
        if (f != null && f.Length > 0) _settings.SetPickedFile(f[0]);
    }

    public void AuthorizeGcal(string credsPath)
    {
        if (string.IsNullOrWhiteSpace(credsPath) || !System.IO.File.Exists(credsPath))
        {
            _thought.Notify("<color=#fb6>Pick your Google OAuth credentials .json first (Choose…).</color>");
            return;
        }

        SetServerEnv("gcal", "GOOGLE_OAUTH_CREDENTIALS", credsPath);
        _config.Save();
        try
        {
            string npx = NpxPath();
            var psi = new System.Diagnostics.ProcessStartInfo(npx) { UseShellExecute = false, CreateNoWindow = true };
            psi.ArgumentList.Add("-y");
            psi.ArgumentList.Add("@cocal/google-calendar-mcp@2.6.2");
            psi.ArgumentList.Add("auth");
            psi.Environment["GOOGLE_OAUTH_CREDENTIALS"] = credsPath;
            string dir = System.IO.Path.GetDirectoryName(npx);
            if (!string.IsNullOrEmpty(dir))
                psi.Environment["PATH"] = dir + ":" + (System.Environment.GetEnvironmentVariable("PATH") ?? "");
            System.Diagnostics.Process.Start(psi);
            _thought.Notify("<color=#9ad>Opening Google sign-in in your browser — grant access, then relaunch Claudio.</color>");
            ClaudioLog.Log("gcal", "launched auth flow");
        }
        catch (Exception e)
        {
            _thought.ShowError("Google auth launch failed: " + e.Message);
        }
    }

    private string GetServerEnv(string server, string key)
    {
        if (_config.mcpServers == null) return "";
        return _config.mcpServers[server]?["env"]?[key].AsString("") ?? "";
    }

    private string GetServerToken(string server, string key)
    {
        string v = GetServerEnv(server, key);
        return (v != null && v.StartsWith("PASTE_", StringComparison.Ordinal)) ? "" : v;
    }

    private void SetServerEnv(string server, string key, string value)
    {
        if (_config.mcpServers == null) _config.mcpServers = new JObject();
        var block = (_config.mcpServers[server] as JObject) ?? BuildServerTemplate(server);
        _config.mcpServers.Set(server, block);
        var env = (block["env"] as JObject) ?? new JObject();
        env.Set(key, value);
        block.Set("env", env);
        ClaudioLog.Log("ui", $"set {server}.{key}");
    }

    private string NpxPath()
    {
        if (_config.mcpServers != null)
            foreach (var k in _config.mcpServers.Keys)
            {
                string c = (_config.mcpServers[k] as JObject)?["command"].AsString("") ?? "";
                if (c.Contains("npx")) return c;
            }
        return "/opt/homebrew/bin/npx";
    }

    private JObject BuildServerTemplate(string server)
    {
        var block = new JObject().Set("command", NpxPath());
        var args = new JArray();
        if (server == "slack")
        {
            args.Add("-y");
            args.Add("slack-mcp-server@latest");
            args.Add("--transport");
            args.Add("stdio");
        }
        else if (server == "notion")
        {
            args.Add("-y");
            args.Add("@notionhq/notion-mcp-server@2.2.1");
            args.Add("--transport");
            args.Add("stdio");
        }
        else if (server == "gcal")
        {
            args.Add("-y");
            args.Add("@cocal/google-calendar-mcp@2.6.2");
        }
        block.Set("args", args).Set("env", new JObject());
        return block;
    }

    private void ParseReactiveInterval(string s)
    {
        if (string.IsNullOrWhiteSpace(s)) return;
        var parts = s.Split('-');
        if (parts.Length < 1 || !int.TryParse(parts[0].Trim(), out int lo)) return;

        int hi = lo;
        if (parts.Length >= 2 && int.TryParse(parts[1].Trim(), out int h)) hi = h;
        _config.reactiveMinSeconds = Mathf.Max(5, lo);
        _config.reactiveMaxSeconds = Mathf.Max(_config.reactiveMinSeconds, hi);
    }
}

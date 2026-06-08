using System.Threading;
using System.Threading.Tasks;
using Claudio.Agent;
using System.Collections.Generic;
using Claudio.Automation;
using Claudio.ClaudeCode;
using Claudio.Diagnostics;
using Claudio.Json;
using Claudio.Gemini;
using Claudio.Mcp;
using Claudio.Memory;
using Claudio.Native;
using Claudio.Slack;
using Claudio.UI;
using UnityEngine;
using UnityEngine.InputSystem;
using DisplayInfo = Claudio.Native.DisplayInfo;

/// <summary>
/// Top-level controller on the pet GameObject. Bootstraps the desktop controller,
/// Gemini client, tool registry, memory, and agent loop; builds the runtime UI;
/// wires pet gestures; and renders the agent's progress. Implements
/// <see cref="IAgentObserver"/> so loop callbacks update the thought bubble directly
/// (they resume on the Unity main thread thanks to Unity's SynchronizationContext).
/// </summary>
public class AgentManager : MonoBehaviour, IAgentObserver
{
    [Tooltip("Which display to screenshot / act on (0 = main).")]
    public int captureDisplayIndex = 0;

    private GeminiConfig _config;
    private IDesktopController _desktop;
    private GeminiClient _client;
    private ToolRegistry _tools;
    private MemoryStore _memory;
    private LongTermMemory _longTerm;
    private AgentLoop _loop;
    private McpManager _mcp;

    private Canvas _uiCanvas;
    private ThoughtBubble _thought;
    private ThinkingDots _dots;
    private InputBubble _input;
    private Claudio.UI.ContextMenu _menu;
    private const bool UseUITKSettings = true; // flip to false to fall back to the legacy uGUI panel
    private ISettingsPanel _settings;
    private PetInteractionController _interaction;
    private PetAnimator _petAnim;

    private CancellationTokenSource _cts;
    private Camera _cam;
    private Renderer[] _renderers;
    private Vector3 _petBaseScale = Vector3.one;
    private Quaternion _petBaseRotation = Quaternion.identity; // pet orientation before screen-position lean
    private Component _uniWin;                                  // UniWindowController (for window desktop rect)
    private System.Reflection.PropertyInfo _winPosProp, _winSizeProp;
    private System.Collections.Generic.List<DisplayInfo> _displaysCache;
    private float _displaysCacheAt = -999f;
    private const float PetLeanMaxDeg = 10f;
    // Gravity (fall to a surface on drop).
    private bool _wasWindowDragging;
    private bool _falling;
    private float _fallVel, _fallTargetCocoaY;
    private const float GravityAccel = 5200f;   // points/s²
    private const float GravityMaxVel = 7000f;  // points/s
    private bool _hidden;
    private bool _permWarned;
    private bool _producedOutput;
    private bool _busy; // an agent run is in progress
    private bool _suppressAbortMessage; // double-click clear: don't show "Stopped." on the resulting abort
    private ClaudeCodeClient _cc; // Claude Code "brain" (drives the `claude` CLI)
    private AttachmentBar _attachBar; // dropped-file icons next to the pet
    private List<Recipe> _recipes;    // saved/triggered tasks
    private readonly List<(float due, string prompt)> _timers = new List<(float, string)>(); // one-shot "run in N min"
    private Recipe _runningRecipe;    // recipe whose run is currently in flight (for completion notify)

    // Watchers: re-check a condition every N seconds; act + stop once it's met.
    private class Watcher { public string prompt; public float intervalSec; public float nextDue; public int checks; public bool active = true; }
    private readonly List<Watcher> _watchers = new List<Watcher>();
    private Watcher _runningWatcher;
    private const int WatcherMaxChecks = 720; // safety cap so a watcher can't loop forever

    // Slack DM announcer (polls unread DMs directly via the Slack MCP; speaks new ones — no LLM).
    private float _dmNextPoll;
    private bool _dmPolling;       // a poll is in flight
    private bool _dmSeeded;        // seeded the "already seen" set on first poll (avoids backlog spam)
    private readonly HashSet<string> _seenDmIds = new HashSet<string>();

    // Reactive mode: glance at the screen on a random interval and proactively offer help.
    private float _reactiveNextAt;
    private bool _reactiveRunning;     // a reactive scan's agent run is in flight
    private byte[] _lastReactiveThumb; // last screen thumbnail (skip scans when nothing changed)
    private string _lastPrompt = "";  // last interactive prompt (for "save as recipe")
    private float _nextRecipeCheck;   // scheduler tick gate
    private static string RecipesPath => System.IO.Path.Combine(
        System.IO.Path.GetDirectoryName(GeminiConfig.ConfigPath), "recipes.json");
    private readonly List<string> _attachments = new List<string>(); // file paths attached for the next prompt
    private readonly Dictionary<string, Texture2D> _thumbs = new Dictionary<string, Texture2D>(); // image thumbnails by path

    private static string ScreenshotsDir =>
        System.IO.Path.Combine(System.IO.Path.GetTempPath(), "claudio_screenshots");

    private void Start()
    {
        Application.logMessageReceived += OnUnityLog; // capture all Unity logs into the internal log
        Application.runInBackground = true; // keep updating/handling input (and agent work) when unfocused
        ClaudioLog.Log("app", "Claudio starting");
        _cam = Camera.main;

        // --- Core wiring ---
        _config = GeminiConfig.Load();
        _desktop = DesktopControllerFactory.Create();
        _memory = new MemoryStore();
        _longTerm = new LongTermMemory();
        _longTerm.Load();
        _tools = new ToolRegistry(_desktop) { MaxEdge = _config.screenshotMaxEdge };
        _tools.Downscale = UnityDownscale;
        _tools.ScreenshotDir = ScreenshotsDir;
        _tools.Thumbnail = ScreenThumbnail;
        _tools.LongTerm = _longTerm;
        _client = new GeminiClient(_config);
        _tools.GroundPoint = (png, mime, w, h, desc) => _client.GroundAsync(png, mime, w, h, desc);
        _tools.CropUpscale = UnityCropUpscale;
        BuildLoop();
        _cc = new ClaudeCodeClient(ResolveClaudePath());
        _recipes = RecipeStore.Load(RecipesPath);
        ClaudioLog.Log("recipe", $"loaded {_recipes.Count} recipe(s)");
        ScheduleNextReactive(); // first reactive glance (if reactive mode is enabled)

        // Diagnostics: which process needs the Accessibility grant, and current status.
        ClaudioLog.Log("perm", $"screen={_desktop.HasScreenPermission} accessibility={_desktop.HasAccessibilityPermission}");
        try { ClaudioLog.Log("perm", "process: " + System.Diagnostics.Process.GetCurrentProcess().MainModule?.FileName); }
        catch (System.Exception e) { ClaudioLog.Log("perm", "process path unavailable: " + e.Message); }

        // --- Drop model rotation/translation; native handles window dragging now, so disable
        //     Kirurobo's EventSystem drag handle to avoid double-moving the window. ---
        foreach (var mb in GetComponentsInChildren<MonoBehaviour>(true))
            if (mb != null && mb.GetType().Name == "ModelController") mb.enabled = false;
        foreach (var mb in FindObjectsByType<MonoBehaviour>(FindObjectsSortMode.None))
        {
            if (mb == null) continue;
            string n = mb.GetType().Name;
            if (n == "UniWindowMoveHandle") mb.enabled = false;
            else if (n == "UniWindowController")
            {
                _uniWin = mb; var t = mb.GetType();
                _winPosProp = t.GetProperty("windowPosition");
                _winSizeProp = t.GetProperty("windowSize");
            }
        }
        _petBaseRotation = transform.localRotation; // lean is applied relative to this

        // --- UI ---
        BuildUi();

        // --- Gestures ---
        _interaction = gameObject.AddComponent<PetInteractionController>();
        _interaction.cam = _cam;
        _interaction.OnTap = OnPetTap;
        _interaction.OnDoubleClick = OnPetDoubleClick;
        _interaction.OnRightClick = OnPetRightClick;
        // Block the click that interacts with the menu from also counting as a pet tap.
        // Grace window covers the frame where the menu closes (Update order independent).
        _interaction.BlockTaps = () => (_settings != null && _settings.IsOpen) ||
            (_menu != null && (_menu.IsOpen || Time.unscaledTime - _menu.LastInteractionTime < 0.4f)) ||
            (_attachBar != null && _attachBar.PointerOverItem());

        _renderers = GetComponentsInChildren<Renderer>(true);
        _petBaseScale = transform.localScale;
        ApplyTextScale(_config.textScale);
        ApplyPetScale(_config.petScale);
        _desktop.SetVoiceSettings(_config.ttsVoice, _config.ttsRate);

        // Pet state animations (body + face).
        _petAnim = gameObject.AddComponent<PetAnimator>();
        _petAnim.Init(GetComponentInChildren<Animator>(true));

        // Drag the pet without needing to click-to-focus first.
        _desktop.EnableDragWhenUnfocused();

        // Accept files dropped from Finder onto the pet (attached as context for the next prompt).
        _desktop.EnableFileDrop();

        // --- Menu-bar item + global hotkey (Cmd+Shift+P) for show/hide ---
        _desktop.InstallStatusItem();
        _desktop.InstallHotkey();

        CheckPermissionsAndKey();

        // Connect MCP servers (e.g. Slack) in the background; their tools register into the
        // ToolRegistry as each server becomes ready, so Gemini can call them.
        _mcp = new McpManager();
        _mcp.OnServerReady = (name, count) =>
        {
            ClaudioLog.Log("mcp", $"{name}: {count} tools registered");
            _thought.Notify($"<color=#9ad>Connected {name} ({count} tools).</color>");
        };
        _mcp.OnServerFailed = (name, why) => ClaudioLog.Log("mcp", $"{name} failed: {why}");
        _ = _mcp.ConnectAllAsync(_config.mcpServers, _tools);
    }

    private void BuildUi()
    {
        var canvasGo = new GameObject("ClaudioUICanvas",
            typeof(Canvas), typeof(UnityEngine.UI.CanvasScaler), typeof(UnityEngine.UI.GraphicRaycaster));
        _uiCanvas = canvasGo.GetComponent<Canvas>();
        _uiCanvas.renderMode = RenderMode.ScreenSpaceOverlay;
        _uiCanvas.sortingOrder = 10000;

        var font = UiFactory.BuiltinFont();
        _thought = canvasGo.AddComponent<ThoughtBubble>();
        _thought.Build(canvasGo.transform, font);
        _dots = canvasGo.AddComponent<ThinkingDots>();
        _dots.Build(canvasGo.transform, font);

        _attachBar = canvasGo.AddComponent<AttachmentBar>();
        _attachBar.Build(canvasGo.transform, font);
        _attachBar.OnRemove = RemoveAttachment;
        _input = canvasGo.AddComponent<InputBubble>();
        _input.Build(canvasGo.transform, font);
        _input.OnSubmit = SubmitPrompt;
        _input.OnCancel = () => { };

        _settings = UseUITKSettings
            ? (ISettingsPanel)canvasGo.AddComponent<SettingsPanelUITK>()
            : canvasGo.AddComponent<SettingsPanel>();
        _settings.Build(canvasGo.transform, font);
        _settings.OnSave = OnSettingsSave;
        _settings.OnPreview = (ts, ps) => { ApplyTextScale(ts); ApplyPetScale(ps); };
        _settings.OnPickFile = PickGcalCredsAsync;
        _settings.OnAuthorizeGcal = AuthorizeGcal;

        _menu = canvasGo.AddComponent<Claudio.UI.ContextMenu>();
        _menu.Build(canvasGo.transform, font, MainMenuItems());
    }

    private System.Collections.Generic.List<(string, System.Action)> MainMenuItems()
    {
        string brain = _config.useClaudeCode ? "✓ Claude Code" : "Use Claude Code";
        string ws = string.IsNullOrEmpty(_config.claudeWorkspace)
            ? "Set Claude Workspace…"
            : "Workspace: " + ShortPath(_config.claudeWorkspace);
        return new System.Collections.Generic.List<(string, System.Action)>
        {
            ("Recipes…", ShowRecipesMenu),
            ("Set Timer…", SetTimer),
            ("Watcher…", ShowWatcherMenu),
            (_config.announceSlackDms ? "✓ Announce Slack DMs" : "Announce Slack DMs", ToggleSlackDms),
            (_config.reactiveMode ? "✓ Reactive mode" : "Reactive mode", ToggleReactive),
            ("Attach Files…", AttachFilesViaPicker),
            (brain, ToggleClaudeBrain),
            (ws, SetClaudeWorkspace),
            ("Claude Sessions…", ShowClaudeSessions),
            ("Settings", OpenSettings),
            ("Open Screenshots", OpenScreenshotsFolder),
            ("Get Log", CopyLog),
            ("Hide", () => SetHidden(true)),
            ("Quit", QuitSelf),
        };
    }

    private static string ShortPath(string p)
    {
        if (string.IsNullOrEmpty(p)) return "";
        var name = System.IO.Path.GetFileName(p.TrimEnd('/'));
        return string.IsNullOrEmpty(name) ? p : name;
    }

    private void BuildLoop()
    {
        string prompt = AgentPrompt.Compose(_config.systemPrompt);
        _loop = new AgentLoop(_client, _tools, _memory, _config, prompt, _longTerm);
    }

    // PNG -> 32x32 grayscale bytes, for wait_for_change screen diffing.
    private byte[] ScreenThumbnail(byte[] png)
    {
        if (png == null || png.Length == 0) return null;
        var src = new Texture2D(2, 2, TextureFormat.RGBA32, false);
        if (!src.LoadImage(png)) { Destroy(src); return null; }
        const int n = 32;
        var rt = RenderTexture.GetTemporary(n, n, 0, RenderTextureFormat.ARGB32);
        Graphics.Blit(src, rt);
        var prev = RenderTexture.active; RenderTexture.active = rt;
        var dst = new Texture2D(n, n, TextureFormat.RGBA32, false);
        dst.ReadPixels(new Rect(0, 0, n, n), 0, 0); dst.Apply();
        RenderTexture.active = prev; RenderTexture.ReleaseTemporary(rt);
        var px = dst.GetPixels32();
        var outb = new byte[px.Length];
        for (int i = 0; i < px.Length; i++) outb[i] = (byte)((px[i].r + px[i].g + px[i].b) / 3);
        Destroy(src); Destroy(dst);
        return outb;
    }

    private void OpenSettings()
    {
        _input.Hide();
        _settings.Open(new SettingsData
        {
            apiKey = _config.apiKey,
            systemPrompt = _config.systemPrompt,
            ttsVoice = _config.ttsVoice,
            textScale = _config.textScale,
            petScale = _config.petScale,
            slackToken = GetServerToken("slack", "SLACK_MCP_XOXP_TOKEN"),
            notionToken = GetServerToken("notion", "NOTION_TOKEN"),
            gcalCreds = GetServerEnv("gcal", "GOOGLE_OAUTH_CREDENTIALS"), // a file path, not a secret
            reactiveInterval = $"{_config.reactiveMinSeconds}-{_config.reactiveMaxSeconds}",
            gravity = _config.gravity,
        });
    }

    private void OnSettingsSave(SettingsData d)
    {
        _config.apiKey = d.apiKey;
        _config.systemPrompt = d.systemPrompt;
        _config.ttsVoice = d.ttsVoice;
        _config.textScale = d.textScale;
        _config.petScale = d.petScale;
        // Integrations → mcpServers (only overwrite when the user typed something).
        if (!string.IsNullOrEmpty(d.slackToken)) SetServerEnv("slack", "SLACK_MCP_XOXP_TOKEN", d.slackToken);
        if (!string.IsNullOrEmpty(d.notionToken)) SetServerEnv("notion", "NOTION_TOKEN", d.notionToken);
        if (!string.IsNullOrEmpty(d.gcalCreds)) SetServerEnv("gcal", "GOOGLE_OAUTH_CREDENTIALS", d.gcalCreds);
        ParseReactiveInterval(d.reactiveInterval);
        _config.gravity = d.gravity;
        _config.Save();
        BuildLoop(); // apply the new system instructions immediately
        ApplyTextScale(d.textScale);
        ApplyPetScale(d.petScale);
        _desktop.SetVoiceSettings(_config.ttsVoice, _config.ttsRate);
        ClaudioLog.Log("ui", "settings saved");
        _thought.Notify("<color=#9ad>Settings saved. Integration changes apply on next launch.</color>");
    }

    // --- Integration config (mcpServers env) ---

    private string GetServerEnv(string server, string key)
    {
        if (_config.mcpServers == null) return "";
        return _config.mcpServers[server]?["env"]?[key].AsString("") ?? "";
    }

    // Like GetServerEnv but hides "PASTE_…" placeholders so the field shows blank.
    private string GetServerToken(string server, string key)
    {
        string v = GetServerEnv(server, key);
        return (v != null && v.StartsWith("PASTE_", System.StringComparison.Ordinal)) ? "" : v;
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

    // Minimal server block for a fresh user (existing users already have full blocks in config).
    private JObject BuildServerTemplate(string server)
    {
        var block = new JObject().Set("command", NpxPath());
        var args = new JArray();
        if (server == "slack") { args.Add("-y"); args.Add("slack-mcp-server@latest"); args.Add("--transport"); args.Add("stdio"); }
        else if (server == "notion") { args.Add("-y"); args.Add("@notionhq/notion-mcp-server@2.2.1"); args.Add("--transport"); args.Add("stdio"); }
        else if (server == "gcal") { args.Add("-y"); args.Add("@cocal/google-calendar-mcp@2.6.2"); }
        block.Set("args", args).Set("env", new JObject());
        return block;
    }

    // Async file pick for the Settings "Choose .json…" button (keeps the app responsive).
    private async void PickGcalCredsAsync()
    {
        var f = await Task.Run(() => _desktop.PickFiles("Select Google OAuth credentials (.json)"));
        if (f != null && f.Length > 0) _settings.SetPickedFile(f[0]);
    }

    // One-time Google Calendar OAuth: persist the creds path, then launch the browser auth flow.
    private void AuthorizeGcal(string credsPath)
    {
        if (string.IsNullOrWhiteSpace(credsPath) || !System.IO.File.Exists(credsPath))
        { _thought.Notify("<color=#fb6>Pick your Google OAuth credentials .json first (Choose…).</color>"); return; }

        SetServerEnv("gcal", "GOOGLE_OAUTH_CREDENTIALS", credsPath);
        _config.Save();
        try
        {
            string npx = NpxPath();
            var psi = new System.Diagnostics.ProcessStartInfo(npx) { UseShellExecute = false, CreateNoWindow = true };
            psi.ArgumentList.Add("-y"); psi.ArgumentList.Add("@cocal/google-calendar-mcp@2.6.2"); psi.ArgumentList.Add("auth");
            psi.Environment["GOOGLE_OAUTH_CREDENTIALS"] = credsPath;
            string dir = System.IO.Path.GetDirectoryName(npx);
            if (!string.IsNullOrEmpty(dir))
                psi.Environment["PATH"] = dir + ":" + (System.Environment.GetEnvironmentVariable("PATH") ?? "");
            System.Diagnostics.Process.Start(psi);
            _thought.Notify("<color=#9ad>Opening Google sign-in in your browser — grant access, then relaunch Claudio.</color>");
            ClaudioLog.Log("gcal", "launched auth flow");
        }
        catch (System.Exception e) { _thought.ShowError("Google auth launch failed: " + e.Message); }
    }

    private void ApplyTextScale(float s) { _input?.SetFontScale(s); _thought?.SetFontScale(s); }
    private void ApplyPetScale(float s) { transform.localScale = _petBaseScale * Mathf.Max(0.05f, s); }

    private void OnUnityLog(string condition, string stackTrace, LogType type)
    {
        ClaudioLog.Log(type.ToString().ToLower(), condition);
        if (type == LogType.Exception && !string.IsNullOrEmpty(stackTrace)) ClaudioLog.Log("trace", stackTrace);
    }

    private void CopyLog()
    {
        GUIUtility.systemCopyBuffer = ClaudioLog.GetText();
        _thought.Notify($"<color=#9ad>Log copied to clipboard ({ClaudioLog.Count} entries).</color>");
    }

    private void OpenScreenshotsFolder()
    {
        try
        {
            System.IO.Directory.CreateDirectory(ScreenshotsDir);
            var psi = new System.Diagnostics.ProcessStartInfo("/usr/bin/open") { UseShellExecute = false, CreateNoWindow = true };
            psi.ArgumentList.Add(ScreenshotsDir);
            System.Diagnostics.Process.Start(psi);
            ClaudioLog.Log("ui", "opened screenshots folder: " + ScreenshotsDir);
            _thought.Notify("<color=#9ad>Opened screenshots folder.</color>");
        }
        catch (System.Exception e) { ClaudioLog.Log("ui", "open screenshots failed: " + e.Message); }
    }

    private void QuitSelf()
    {
        ClaudioLog.Log("app", "quit requested");
#if UNITY_EDITOR
        UnityEditor.EditorApplication.isPlaying = false;
#else
        Application.Quit();
#endif
    }

    private void CheckPermissionsAndKey()
    {
        if (!_desktop.IsSupported) { _thought.ShowError("Desktop control is only supported on macOS in this build."); return; }

        bool screen = _desktop.HasScreenPermission;
        bool ax = _desktop.HasAccessibilityPermission;
        if (!screen) _desktop.RequestScreenPermission();
        if (!ax) _desktop.RequestAccessibilityPermission();
        if (!screen || !ax)
            _thought.ShowError("Grant Screen Recording + Accessibility to Claudio in System Settings, then relaunch.");
        if (!_config.HasApiKey)
            _thought.ShowError($"Add your Gemini API key at:\n{GeminiConfig.ConfigPath}");
    }

    // --- Gestures ---
    private void OnPetTap()
    {
        if (_hidden || _settings.IsOpen) return;
        _petAnim?.OneShotBody("Spin"); // a little spin on click
        if (_busy) return; // ignore taps while an action is in progress (use double-click / Esc to abort)
        // Click to show the prompt; click again to hide it.
        _input.Toggle();
    }

    private void OnPetDoubleClick()
    {
        // Double-click stops any running agent and clears the on-screen chat bubbles.
        // This only wipes the visible textboxes — conversation memory is untouched.
        if (_loop != null && _loop.IsRunning) { _suppressAbortMessage = true; _cts?.Cancel(); }
        _busy = false;
        _dots.SetActive(false);
        _thought.SetWorking(false);
        _thought.Clear();
    }

    private void OnPetRightClick()
    {
        if (_hidden || _settings.IsOpen) return;
        var mouse = Mouse.current;
        Vector2 pos = mouse != null ? mouse.position.ReadValue() : new Vector2(Screen.width * 0.5f, Screen.height * 0.5f);
        _menu.Rebuild(MainMenuItems());
        _menu.Open(pos);
    }

    private void SubmitPrompt(string text)
    {
        _lastPrompt = text;
        if (_config.useClaudeCode) { SubmitToClaude(text); return; }
        RunGemini(text, useAttachments: true);
    }

    // Run a prompt through the Gemini desktop-control agent. Returns false if it couldn't start.
    private bool RunGemini(string text, bool useAttachments)
    {
        if (_loop.IsRunning) return false;
        if (!_config.HasApiKey) { _thought.ShowError($"No Gemini API key. See {GeminiConfig.ConfigPath}"); return false; }

        ClaudioLog.Log("ui", "submit prompt: " + text);
        _producedOutput = false;
        _busy = true;
        _thought.Clear();
        _thought.SetWorking(true);
        _dots.SetActive(true);

        // Proactively warn (once) if a permission is missing. Screen Recording is the big
        // one: without it, macOS blanks other apps from screenshots so the pet can't SEE
        // them; without Accessibility it can't click/type.
        bool screen = _desktop.HasScreenPermission;
        bool ax = _desktop.HasAccessibilityPermission;
        if (screen && ax)
        {
            _permWarned = false;
        }
        else if (!_permWarned)
        {
            _permWarned = true;
            if (!screen) _desktop.RequestScreenPermission();
            if (!ax) _desktop.RequestAccessibilityPermission();
            string need = (!screen && !ax) ? "Screen Recording and Accessibility"
                        : (!screen ? "Screen Recording" : "Accessibility");
            ClaudioLog.Log("perm", $"missing: screen={!screen} accessibility={!ax}");
            _thought.AddSpeech($"I need {need} permission. Without Screen Recording I can't see your other apps (screenshots come back blank); without Accessibility I can't click or type. Enable Claudio in System Settings → Privacy & Security, then fully quit and relaunch me.");
            _desktop.Speak($"I need {need} permission. Please enable Claudio in System Settings, Privacy and Security, then quit and relaunch me.");
        }

        // Attachments dropped onto the pet become part of this turn's context, then clear.
        // (Skipped for recipe runs so a scheduled task doesn't consume the user's pending files.)
        List<ChatPart> attachParts = null;
        if (useAttachments)
        {
            var atts = LoadAttachmentsForSend();
            attachParts = BuildGeminiAttachmentParts(atts);
            ClearAttachments();
        }

        // Capture ALL active displays for the first turn (one image per monitor); this also sets
        // the coordinate context to the main display.
        var (_, displayImgs) = _tools.CaptureAllForModel();
        if (displayImgs != null && displayImgs.Count > 0)
        {
            var parts = new List<ChatPart>();
            parts.Add(ChatPart.MakeText(displayImgs.Count > 1
                ? $"Here are my {displayImgs.Count} screens (display 0…{displayImgs.Count - 1}, in order):"
                : "Here is my screen:"));
            foreach (var im in displayImgs) parts.Add(ChatPart.MakeImage(im));
            if (attachParts != null) parts.AddRange(attachParts);
            attachParts = parts;
        }

        _cts = new CancellationTokenSource();
        _ = _loop.RunAsync(text, null, this, _cts.Token, attachParts);
        return true;
    }

    // --- Claude Code brain ---

    private string ResolveClaudePath()
    {
        if (!string.IsNullOrEmpty(_config.claudePath) && System.IO.File.Exists(_config.claudePath)) return _config.claudePath;
        string home = System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile);
        string[] candidates =
        {
            System.IO.Path.Combine(home, ".local/bin/claude"),
            "/opt/homebrew/bin/claude",
            "/usr/local/bin/claude",
            System.IO.Path.Combine(home, ".claude/local/claude"),
        };
        foreach (var c in candidates) if (System.IO.File.Exists(c)) return c;
        return candidates[0]; // best guess; ClaudeCodeClient surfaces a clear error if missing
    }

    private void SubmitToClaude(string text)
    {
        if (_cc != null && _cc.Busy) return; // a turn is already running
        if (string.IsNullOrEmpty(_config.claudeWorkspace))
        {
            _thought.ShowError("No Claude workspace set. Right-click → Set Claude Workspace.");
            return;
        }

        ClaudioLog.Log("ui", "submit (claude): " + text);
        _busy = true;
        _producedOutput = false;
        _thought.Clear();
        _thought.SetWorking(true);
        _dots.SetActive(true);

        if (!_cc.IsRunning)
        {
            if (!_cc.Start(_config.claudeWorkspace)) { _busy = false; _dots.SetActive(false); _thought.SetWorking(false); return; }
        }

        var atts = LoadAttachmentsForSend();
        ClearAttachments();
        if (atts.Count > 0) _cc.SendPrompt(BuildClaudeContent(text, atts));
        else _cc.SendPrompt(text);
    }

    // Restart the Claude session for a (possibly new) workspace, optionally resuming a session id.
    private void RestartClaude(string workspace, string resumeId)
    {
        _cc?.Dispose();
        _cc = new ClaudeCodeClient(ResolveClaudePath());
        _busy = false; _dots.SetActive(false); _thought.SetWorking(false);
        if (string.IsNullOrEmpty(workspace)) return;
        if (_cc.Start(workspace, resumeId))
            _thought.Notify($"<color=#9ad>Claude ready in {ShortPath(workspace)}{(resumeId != null ? " (resumed)" : "")}.</color>");
    }

    // Pump decoded Claude events to the bubble (main thread). Called from Update.
    private void DrainClaudeEvents()
    {
        if (_cc == null) return;
        while (_cc.TryDequeue(out var e))
        {
            switch (e.Type)
            {
                case CcEventType.Init:
                {
                    string ks = string.IsNullOrEmpty(e.KeySource) ? "none" : e.KeySource;
                    ClaudioLog.Log("cc", $"session {e.SessionId} model={e.Text} auth={ks}");
                    // "none" = logged-in subscription (what we want). Anything else means an API key
                    // is in play (per-token billing) — warn so it's never a silent surprise.
                    if (ks != "none")
                        _thought.Notify($"<color=#fb6>Heads-up: Claude Code is using an API key (apiKeySource={ks}), not your subscription. Unset ANTHROPIC_API_KEY to use the subscription.</color>");
                    break;
                }
                case CcEventType.AssistantText:
                    _producedOutput = true;
                    _thought.AddSpeech(e.Text);
                    break;
                case CcEventType.Thinking:
                    _thought.AddThought($"<color=#8ab>{Trunc(e.Text, 280)}</color>");
                    break;
                case CcEventType.ToolUse:
                    _thought.AddAction(e.ToolName, Trunc(e.Text, 120));
                    break;
                case CcEventType.ToolResult:
                    if (!string.IsNullOrWhiteSpace(e.Text))
                        _thought.AddThought($"<color=#7a8>{Trunc(e.Text, 200)}</color>");
                    break;
                case CcEventType.Result:
                    _busy = false; _dots.SetActive(false);
                    if (e.IsError) { _petAnim?.OneShotFace("Eyes_Trauma"); _thought.ShowError(Trunc(e.Text, 400)); }
                    else
                    {
                        if (!_producedOutput && !string.IsNullOrWhiteSpace(e.Text)) { _thought.AddSpeech(e.Text); _desktop.Speak(e.Text); }
                        _thought.ShowFinal(string.IsNullOrWhiteSpace(e.Text) ? "Done." : e.Text);
                    }
                    FinishRecipeIfRunning(!e.IsError, e.Text);
                    break;
                case CcEventType.Error:
                    _busy = false; _dots.SetActive(false); _petAnim?.OneShotFace("Eyes_Trauma");
                    _thought.ShowError(e.Text ?? "Claude error.");
                    FinishRecipeIfRunning(false, e.Text);
                    break;
                case CcEventType.Exited:
                    if (_busy) { _busy = false; _dots.SetActive(false); _thought.ShowError("Claude session ended."); FinishRecipeIfRunning(false, "Claude session ended."); }
                    break;
            }
        }
    }

    private static string Trunc(string s, int n)
        => string.IsNullOrEmpty(s) ? "" : (s.Length <= n ? s : s.Substring(0, n) + "…");

    // --- Attachments (drag files onto the pet) ---

    private struct Attach { public string path; public string name; public bool isImage; public byte[] bytes; public string mime; public string text; }

    private void RefreshAttachmentBar() => _attachBar?.SetItems(new List<string>(_attachments), LoadThumbnail);

    // Reliable alternative to drag-and-drop: pick files via a native dialog (off the main thread).
    private async void AttachFilesViaPicker()
    {
        var paths = await Task.Run(() => _desktop.PickFiles("Attach files for Claudio"));
        if (paths == null || paths.Length == 0) return;
        foreach (var p in paths) if (!string.IsNullOrEmpty(p) && !_attachments.Contains(p)) _attachments.Add(p);
        RefreshAttachmentBar();
    }

    // --- Recipes (saved / triggered tasks) ---

    // --- One-shot timers ("run this prompt in N minutes") ---

    private async void SetTimer()
    {
        string minsStr = await Task.Run(() => _desktop.PromptText("Run a prompt in how many minutes?", "10"));
        if (string.IsNullOrWhiteSpace(minsStr)) return;
        if (!double.TryParse(minsStr.Trim(), System.Globalization.NumberStyles.Any,
                             System.Globalization.CultureInfo.InvariantCulture, out double mins) || mins <= 0)
        { _thought.Notify("<color=#fb6>Enter a number of minutes.</color>"); return; }

        string prompt = await Task.Run(() => _desktop.PromptText("Prompt to run then:", _lastPrompt ?? ""));
        if (string.IsNullOrWhiteSpace(prompt)) return;

        float due = Time.unscaledTime + (float)(mins * 60.0);
        _timers.Add((due, prompt.Trim()));
        _desktop.Notify("Claudio timer set", $"In {mins:0.#} min: {Trunc(prompt, 60)}");
        _thought.Notify($"<color=#9ad>⏱ Timer set — running in {mins:0.#} min.</color>");
        ClaudioLog.Log("timer", $"set +{mins}min: {Trunc(prompt, 80)}");
    }

    private void TickTimers()
    {
        if (_timers.Count == 0) return;
        if (_busy || (_cc != null && _cc.Busy)) return; // wait until free
        float now = Time.unscaledTime;
        for (int i = 0; i < _timers.Count; i++)
            if (now >= _timers[i].due)
            {
                string p = _timers[i].prompt;
                _timers.RemoveAt(i);
                ClaudioLog.Log("timer", "firing: " + Trunc(p, 80));
                RunPromptViaBrain(p);
                break; // one at a time; the rest fire once we're free again
            }
    }

    // Route a prompt to whichever brain is active (used by timers).
    private void RunPromptViaBrain(string prompt)
    {
        _lastPrompt = prompt;
        if (_config.useClaudeCode)
        {
            if (string.IsNullOrEmpty(_config.claudeWorkspace))
            { _thought.ShowError("Timer: set a Claude workspace first (right-click → Set Claude Workspace)."); return; }
            if (!_cc.IsRunning && !_cc.Start(_config.claudeWorkspace)) return;
            _busy = true; _producedOutput = false; _thought.Clear(); _thought.SetWorking(true); _dots.SetActive(true);
            _cc.SendPrompt(prompt);
        }
        else
        {
            RunGemini(prompt, useAttachments: false);
        }
    }

    // --- Watchers ("every N seconds, check a condition; act + stop when met") ---

    private void ShowWatcherMenu()
    {
        var items = new List<(string, System.Action)>();
        foreach (var w in _watchers)
            if (w.active) { var snap = w; items.Add(($"⏹ Stop: {Trunc(w.prompt, 28)} (every {w.intervalSec:0}s)", () => StopWatcher(snap))); }
        items.Add(("＋ New watcher…", NewWatcher));
        items.Add(("‹ Back", () => { _menu.Rebuild(MainMenuItems()); ReopenMenuAtMouse(); }));
        _menu.Rebuild(items);
        ReopenMenuAtMouse();
    }

    private async void NewWatcher()
    {
        string prompt = await Ask("Watch for, then do what?\n(e.g. \"when the progress bar finishes, send me a Slack message\")", _lastPrompt ?? "");
        if (string.IsNullOrWhiteSpace(prompt)) return;
        string sec = await Ask("Check every how many seconds?", "10");
        if (!double.TryParse((sec ?? "").Trim(), System.Globalization.NumberStyles.Any,
                             System.Globalization.CultureInfo.InvariantCulture, out double s) || s <= 0)
        { _thought.Notify("<color=#fb6>Enter a number of seconds.</color>"); return; }

        var w = new Watcher { prompt = prompt.Trim(), intervalSec = (float)s, nextDue = Time.unscaledTime, active = true };
        _watchers.Add(w);
        _desktop.Notify("Claudio watcher started", $"Every {s:0}s: {Trunc(prompt, 60)}");
        _thought.Notify($"<color=#9ad>👀 Watching every {s:0}s — I'll act when it's met.</color>");
        ClaudioLog.Log("watcher", $"start every {s}s: {Trunc(prompt, 80)}");
    }

    private void StopWatcher(Watcher w)
    {
        if (w == null) return;
        w.active = false;
        _watchers.Remove(w);
        if (_runningWatcher == w) _runningWatcher = null;
        _thought.Notify("<color=#9ad>Watcher stopped.</color>");
        ClaudioLog.Log("watcher", "stopped: " + Trunc(w.prompt, 60));
    }

    private void TickWatchers()
    {
        if (_watchers.Count == 0) return;
        if (_busy || (_cc != null && _cc.Busy)) return;
        float now = Time.unscaledTime;
        foreach (var w in _watchers)
        {
            if (!w.active) continue;
            if (now >= w.nextDue) { RunWatcherTick(w); break; }
        }
    }

    private void RunWatcherTick(Watcher w)
    {
        w.checks++;
        w.nextDue = Time.unscaledTime + w.intervalSec; // pre-schedule the next check (cleared if it finishes)
        if (w.checks > WatcherMaxChecks)
        {
            w.active = false; _watchers.Remove(w);
            _desktop.Notify("Claudio watcher stopped", "Reached the check limit.");
            _thought.Notify($"<color=#fb6>Watcher stopped after {WatcherMaxChecks} checks.</color>");
            return;
        }
        _runningWatcher = w;
        ClaudioLog.Log("watcher", $"check #{w.checks}: {Trunc(w.prompt, 60)}");
        if (!RunGemini(WatcherWrapper(w.prompt), useAttachments: false)) _runningWatcher = null; // couldn't start
    }

    private static string WatcherWrapper(string task) =>
        "You are running as a periodic WATCHER (re-run automatically on a timer). Watch task: \"" + task + "\".\n" +
        "Determine RIGHT NOW whether the described trigger/condition has occurred — take a screenshot or use tools to inspect the current state.\n" +
        "• If it is NOT yet met: call the keep_watching tool with a one-line reason, and do nothing else (do not perform the action).\n" +
        "• If it IS met: perform the requested action ONCE, then call finish with a short summary.\n" +
        "Only act when you are confident the condition is genuinely met. Never call both keep_watching and finish.";

    // --- Slack DM announcer (speaks new DMs aloud; polls the Slack MCP directly, no LLM) ---

    private void ToggleSlackDms()
    {
        _config.announceSlackDms = !_config.announceSlackDms;
        _config.Save();
        if (_config.announceSlackDms)
        {
            _dmSeeded = false;            // first poll seeds without announcing the backlog
            _dmNextPoll = Time.unscaledTime + 1f;
            _thought.Notify($"<color=#9ad>🔔 I'll announce new Slack DMs (checking every {Mathf.Max(15, _config.slackDmPollSeconds)}s).</color>");
        }
        else _thought.Notify("<color=#9ad>Slack DM announcements off.</color>");
    }

    private void TickSlackDms()
    {
        if (!_config.announceSlackDms || _dmPolling) return;
        if (Time.unscaledTime < _dmNextPoll) return;
        _dmNextPoll = Time.unscaledTime + Mathf.Max(15, _config.slackDmPollSeconds);
        _ = PollSlackDmsAsync();
    }

    private async Task PollSlackDmsAsync()
    {
        _dmPolling = true;
        try
        {
            var args = new JObject()
                .Set("channel_types", "dm")
                .Set("include_messages", true)
                .Set("max_channels", 25)
                .Set("max_messages_per_channel", 5);
            var res = await _tools.Dispatch("slack_conversations_unreads", args);
            string csv = res?.Response?["result"].AsString("") ?? "";
            if (res?.Response != null && res.Response.Has("error"))
            { ClaudioLog.Log("slackdm", "poll error: " + res.Response["error"].AsString("")); return; }

            var dms = SlackUnreads.Parse(csv);
            if (!_dmSeeded)
            {
                // First poll after enabling: remember current unreads but don't announce the backlog.
                foreach (var d in dms) _seenDmIds.Add(d.id);
                _dmSeeded = true;
                ClaudioLog.Log("slackdm", $"seeded {dms.Count} existing unread(s)");
                return;
            }

            foreach (var d in dms)
            {
                if (string.IsNullOrEmpty(d.id) || _seenDmIds.Contains(d.id)) continue;
                _seenDmIds.Add(d.id);
                string spoken = string.IsNullOrWhiteSpace(d.text)
                    ? $"{d.sender} sent you a message."
                    : $"New message from {d.sender}: {d.text}";
                ClaudioLog.Log("slackdm", "announce: " + Trunc(spoken, 80));
                _desktop.Speak(spoken);
                _thought.AddSpeech($"💬 {d.sender}: {Trunc(d.text, 200)}");
                _desktop.Notify($"Slack · {d.sender}", Trunc(d.text, 120));
            }

            // Keep the dedup set bounded.
            if (_seenDmIds.Count > 800) _seenDmIds.Clear();
        }
        catch (System.Exception e) { ClaudioLog.Log("slackdm", "poll exception: " + e.Message); }
        finally { _dmPolling = false; }
    }

    // --- Reactive mode (proactive screen glances) ---

    private void ToggleReactive()
    {
        _config.reactiveMode = !_config.reactiveMode;
        _config.Save();
        if (_config.reactiveMode)
        {
            ScheduleNextReactive();
            _thought.Notify($"<color=#9ad>👀 Reactive mode on — I'll glance at your screen every {_config.reactiveMinSeconds}-{_config.reactiveMaxSeconds}s.</color>");
        }
        else _thought.Notify("<color=#9ad>Reactive mode off.</color>");
    }

    private void ScheduleNextReactive()
    {
        int lo = Mathf.Max(5, _config.reactiveMinSeconds);
        int hi = Mathf.Max(lo, _config.reactiveMaxSeconds);
        _reactiveNextAt = Time.unscaledTime + UnityEngine.Random.Range(lo, hi + 1);
    }

    private void ParseReactiveInterval(string s)
    {
        if (string.IsNullOrWhiteSpace(s)) return;
        var parts = s.Split('-');
        if (parts.Length >= 1 && int.TryParse(parts[0].Trim(), out int lo))
        {
            int hi = lo;
            if (parts.Length >= 2 && int.TryParse(parts[1].Trim(), out int h)) hi = h;
            _config.reactiveMinSeconds = Mathf.Max(5, lo);
            _config.reactiveMaxSeconds = Mathf.Max(_config.reactiveMinSeconds, hi);
        }
    }

    private void TickReactive()
    {
        if (!_config.reactiveMode || _reactiveRunning) return;
        if (_busy || (_cc != null && _cc.Busy)) return;          // don't interrupt real work
        if (_hidden || _settings.IsOpen || _menu.IsOpen) return;  // stay out of the way
        if (Time.unscaledTime < _reactiveNextAt) return;
        ScheduleNextReactive();

        // Skip the (costly) LLM call when the screen hasn't meaningfully changed since last glance.
        if (!ScreenChangedForReactive()) { ClaudioLog.Log("reactive", "screen unchanged, skipping"); return; }
        if (!_config.HasApiKey) return;

        _petAnim?.OneShotBody("Spin"); // visual cue: the pet glances
        _reactiveRunning = true;
        ClaudioLog.Log("reactive", "glancing");
        if (!RunGemini(ReactivePrompt, useAttachments: false)) _reactiveRunning = false;
    }

    private const string ReactivePrompt =
        "You are in REACTIVE mode: you glanced at the user's screen unprompted (they did NOT ask anything). " +
        "Look at the screenshot. If — and ONLY if — you can add genuine value, say ONE short, friendly sentence: a helpful " +
        "observation, a tip, or an offer to help with what they appear to be doing, using the `speak` tool. If nothing " +
        "useful comes to mind, stay completely silent (do not speak). Then call `finish`. Do NOT click, type, open apps, " +
        "scroll, or take ANY action — only observe and optionally speak. Never be repetitive, obvious, or annoying.";

    // True if ANY display changed enough since the last reactive glance to be worth commenting on.
    private bool ScreenChangedForReactive()
    {
        try
        {
            var displays = _desktop.GetDisplays();
            int count = Mathf.Max(1, displays != null ? displays.Count : 1);
            var parts = new List<byte[]>();
            for (int i = 0; i < count; i++)
            {
                var cap = _desktop.CaptureScreen(i);
                if (cap.png == null || cap.png.Length == 0) continue;
                var t = ScreenThumbnail(cap.png);
                if (t != null) parts.Add(t);
            }
            if (parts.Count == 0) return true; // can't tell → allow

            int total = 0; foreach (var t in parts) total += t.Length;
            var thumb = new byte[total]; int o = 0;
            foreach (var t in parts) { System.Array.Copy(t, 0, thumb, o, t.Length); o += t.Length; }

            byte[] prev = _lastReactiveThumb;
            _lastReactiveThumb = thumb;
            if (prev == null || prev.Length != thumb.Length) return true; // first run or monitor count changed
            long sum = 0;
            for (int i = 0; i < thumb.Length; i++) sum += System.Math.Abs(thumb[i] - prev[i]);
            return (sum / (double)thumb.Length) > 6.0; // mean abs grayscale diff (0..255)
        }
        catch { return true; }
    }

    private void TickRecipes()
    {
        if (_recipes == null || _recipes.Count == 0) return;
        if (Time.unscaledTime < _nextRecipeCheck) return;
        _nextRecipeCheck = Time.unscaledTime + 5f;
        if (_busy || (_cc != null && _cc.Busy)) return; // one task at a time; retry next tick
        var now = System.DateTime.Now;
        foreach (var r in _recipes)
            if (r.IsDue(now)) { RunRecipe(r); break; }
    }

    private void RunRecipe(Recipe r)
    {
        if (r == null || _busy || (_cc != null && _cc.Busy)) return;
        r.lastRun = System.DateTime.Now;
        _runningRecipe = r;
        ClaudioLog.Log("recipe", $"running \"{r.name}\" ({r.brain})");
        _thought.Notify($"<color=#9ad>▶ Recipe: {r.name}</color>");

        if (r.IsClaude)
        {
            string ws = string.IsNullOrEmpty(r.workspace) ? _config.claudeWorkspace : r.workspace;
            if (string.IsNullOrEmpty(ws))
            {
                _runningRecipe = null;
                _thought.ShowError($"Recipe \"{r.name}\" needs a Claude workspace (set one in recipes.json).");
                return;
            }
            if (!_cc.IsRunning || (!string.IsNullOrEmpty(r.workspace) && _cc.Workspace != ws)) RestartClaude(ws, null);
            _busy = true; _producedOutput = false; _thought.SetWorking(true); _dots.SetActive(true);
            _cc.SendPrompt(r.prompt);
        }
        else
        {
            if (!RunGemini(r.prompt, useAttachments: false)) _runningRecipe = null;
        }
    }

    // Called from the completion callbacks (OnFinal/OnError, Claude Result/Error) to close out a recipe run.
    private void FinishRecipeIfRunning(bool ok, string summary)
    {
        var r = _runningRecipe;
        if (r == null) return;
        _runningRecipe = null;
        if (r.notify) _desktop.Notify($"Claudio · {r.name}", ok ? Trunc(summary, 120) : "Failed — see Claudio.");
        if (r.speak && ok && !string.IsNullOrWhiteSpace(summary)) _desktop.Speak(summary);
        ClaudioLog.Log("recipe", $"\"{r.name}\" done ok={ok}");
    }

    private void ShowRecipesMenu()
    {
        var items = new List<(string, System.Action)>();
        if (_recipes == null || _recipes.Count == 0)
            items.Add(("(no recipes yet)", () => { }));
        else
            foreach (var r in _recipes) { var snap = r; items.Add(($"{TriggerGlyph(r)} {r.name}", () => ShowRecipeActions(snap))); }
        items.Add(("＋ New recipe…", NewRecipe));
        items.Add(("＋ Save last prompt as Recipe…", SaveLastPromptAsRecipe));
        items.Add(("⟳ Reload recipes", () => { _recipes = RecipeStore.Load(RecipesPath); _thought.Notify($"<color=#9ad>Reloaded {_recipes.Count} recipe(s).</color>"); }));
        items.Add(("‹ Back", () => { _menu.Rebuild(MainMenuItems()); ReopenMenuAtMouse(); }));
        _menu.Rebuild(items);
        ReopenMenuAtMouse();
    }

    private static string TriggerGlyph(Recipe r)
        => r.trigger == "daily" ? "🕘" : (r.trigger == "interval" ? "🔁" : "▸");

    // Per-recipe action submenu: run / edit / delete.
    private void ShowRecipeActions(Recipe r)
    {
        var items = new List<(string, System.Action)>
        {
            ($"▶ Run “{r.name}” now", () => RunRecipe(r)),
            ("✎ Edit…", () => EditRecipe(r)),
            ("🗑 Delete", () => DeleteRecipe(r)),
            ("‹ Back", ShowRecipesMenu),
        };
        _menu.Rebuild(items);
        ReopenMenuAtMouse();
    }

    private async void EditRecipe(Recipe r)
    {
        if (await EditRecipeFields(r))
        { RecipeStore.Save(RecipesPath, _recipes); _thought.Notify($"<color=#9ad>Saved recipe “{r.name}”.</color>"); }
    }

    private async void NewRecipe()
    {
        var r = new Recipe
        {
            brain = _config.useClaudeCode ? "claudecode" : "gemini",
            workspace = _config.useClaudeCode ? _config.claudeWorkspace : "",
            trigger = "manual", enabled = true, prompt = "",
        };
        if (await EditRecipeFields(r))
        { _recipes.Add(r); RecipeStore.Save(RecipesPath, _recipes); _thought.Notify($"<color=#9ad>Created recipe “{r.name}”.</color>"); }
    }

    private async void DeleteRecipe(Recipe r)
    {
        bool ok = await Task.Run(() => _desktop.Confirm($"Delete recipe “{r.name}”?", "Delete"));
        if (!ok) return;
        _recipes.Remove(r);
        RecipeStore.Save(RecipesPath, _recipes);
        _thought.Notify($"<color=#9ad>Deleted recipe “{r.name}”.</color>");
    }

    // Walk the user through editing a recipe's fields via native dialogs. Returns false if cancelled.
    private async Task<bool> EditRecipeFields(Recipe r)
    {
        string name = await Ask("Recipe name:", r.name ?? "");
        if (string.IsNullOrWhiteSpace(name)) return false;
        string prompt = await Ask("Prompt to run:", string.IsNullOrEmpty(r.prompt) ? (_lastPrompt ?? "") : r.prompt);
        if (string.IsNullOrWhiteSpace(prompt)) return false;

        string curBrain = string.IsNullOrEmpty(r.brain) ? "gemini" : r.brain;
        string brain = await Choose("Brain (gemini = screen control, claudecode = coding in a workspace):", new[] { "gemini", "claudecode" }, curBrain);
        if (string.IsNullOrEmpty(brain)) brain = curBrain;
        string ws = r.workspace;
        if (brain == "claudecode" && string.IsNullOrEmpty(ws)) ws = _config.claudeWorkspace;

        string curTrig = string.IsNullOrEmpty(r.trigger) ? "manual" : r.trigger;
        string trigger = await Choose("Trigger:", new[] { "manual", "daily", "interval" }, curTrig);
        if (string.IsNullOrEmpty(trigger)) trigger = curTrig;

        int atH = r.atHour, atM = r.atMinute, interval = r.intervalMinutes;
        int[] days = r.days;
        if (trigger == "daily")
        {
            ParseHHMM(await Ask("Time (24h HH:MM):", $"{atH:00}:{atM:00}"), ref atH, ref atM);
            days = ParseDays(await Ask("Days (0=Sun…6=Sat, comma-separated; blank = every day):",
                                       (days != null && days.Length > 0) ? string.Join(",", days) : ""));
        }
        else if (trigger == "interval")
        {
            string m = await Ask("Every how many minutes?", interval > 0 ? interval.ToString() : "60");
            if (int.TryParse((m ?? "").Trim(), out int mi) && mi > 0) interval = mi;
        }

        r.name = name.Trim(); r.prompt = prompt.Trim(); r.brain = brain; r.workspace = ws;
        r.trigger = trigger; r.atHour = atH; r.atMinute = atM; r.days = days; r.intervalMinutes = interval;
        r.enabled = true; r.lastRun = System.DateTime.Now; // don't immediately fire a past-time daily
        return true;
    }

    private Task<string> Ask(string title, string def) => Task.Run(() => _desktop.PromptText(title, def));
    private Task<string> Choose(string title, string[] opts, string cur) => Task.Run(() => _desktop.ChooseFromList(title, opts, cur));

    private static void ParseHHMM(string s, ref int h, ref int m)
    {
        if (string.IsNullOrWhiteSpace(s)) return;
        var parts = s.Trim().Split(':');
        if (parts.Length >= 1 && int.TryParse(parts[0], out int hh)) h = System.Math.Max(0, System.Math.Min(23, hh));
        if (parts.Length >= 2 && int.TryParse(parts[1], out int mm)) m = System.Math.Max(0, System.Math.Min(59, mm));
    }

    private static int[] ParseDays(string s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null; // every day
        var list = new List<int>();
        foreach (var part in s.Split(',')) if (int.TryParse(part.Trim(), out int d) && d >= 0 && d <= 6) list.Add(d);
        return list.Count > 0 ? list.ToArray() : null;
    }

    private async void SaveLastPromptAsRecipe()
    {
        if (string.IsNullOrWhiteSpace(_lastPrompt))
        { _thought.Notify("<color=#fb6>Send a prompt first, then save it as a recipe.</color>"); return; }
        string suggested = _lastPrompt.Length > 32 ? _lastPrompt.Substring(0, 32) : _lastPrompt;
        string name = await Task.Run(() => _desktop.PromptText("Recipe name:", suggested));
        if (string.IsNullOrWhiteSpace(name)) return;
        var r = new Recipe
        {
            name = name.Trim(),
            prompt = _lastPrompt,
            brain = _config.useClaudeCode ? "claudecode" : "gemini",
            workspace = _config.useClaudeCode ? _config.claudeWorkspace : "",
            trigger = "manual",
            enabled = true,
        };
        _recipes.Add(r);
        RecipeStore.Save(RecipesPath, _recipes);
        _thought.Notify($"<color=#9ad>Saved recipe “{r.name}”. Open Recipes… → {r.name} → Edit to schedule it.</color>");
    }

    private void RemoveAttachment(string path)
    {
        _attachments.Remove(path);
        if (_thumbs.TryGetValue(path, out var t)) { if (t) Destroy(t); _thumbs.Remove(path); }
        RefreshAttachmentBar();
    }

    private void ClearAttachments()
    {
        _attachments.Clear();
        foreach (var kv in _thumbs) if (kv.Value) Destroy(kv.Value);
        _thumbs.Clear();
        RefreshAttachmentBar();
    }

    // Thumbnail texture for the icon row (images only; cached). Non-images return null.
    private Texture2D LoadThumbnail(string path)
    {
        if (_thumbs.TryGetValue(path, out var cached)) return cached;
        Texture2D tex = null;
        try
        {
            if (IsImageExt(System.IO.Path.GetExtension(path)))
            {
                var data = System.IO.File.ReadAllBytes(path);
                var t = new Texture2D(2, 2, TextureFormat.RGBA32, false);
                if (t.LoadImage(data)) tex = t; else Destroy(t);
            }
        }
        catch (System.Exception e) { ClaudioLog.Log("attach", "thumb failed " + path + ": " + e.Message); }
        _thumbs[path] = tex; // cache even null so we don't retry every frame
        return tex;
    }

    // Load the current attachments into a brain-neutral form at submit time.
    private List<Attach> LoadAttachmentsForSend()
    {
        var list = new List<Attach>();
        foreach (var p in _attachments)
        {
            try
            {
                var a = new Attach { path = p, name = System.IO.Path.GetFileName(p) };
                string ext = System.IO.Path.GetExtension(p);
                if (IsImageExt(ext))
                {
                    var raw = System.IO.File.ReadAllBytes(p);
                    var (bytes, mime) = PrepImage(raw, MimeFor(ext));
                    a.isImage = true; a.bytes = bytes; a.mime = mime;
                }
                else if (IsTextExt(ext) && new System.IO.FileInfo(p).Length < 256 * 1024)
                {
                    a.text = System.IO.File.ReadAllText(p);
                }
                list.Add(a);
            }
            catch (System.Exception e) { ClaudioLog.Log("attach", "load failed " + p + ": " + e.Message); }
        }
        return list;
    }

    private List<ChatPart> BuildGeminiAttachmentParts(List<Attach> atts)
    {
        var parts = new List<ChatPart>();
        foreach (var a in atts)
        {
            if (a.isImage && a.bytes != null) parts.Add(ChatPart.MakeImage(a.bytes, a.mime));
            else if (a.text != null) parts.Add(ChatPart.MakeText($"Attached file \"{a.name}\":\n```\n{Trunc(a.text, 12000)}\n```"));
            else parts.Add(ChatPart.MakeText($"Attached file: {a.name} (path: {a.path})"));
        }
        return parts;
    }

    private JArray BuildClaudeContent(string prompt, List<Attach> atts)
    {
        var arr = new JArray();
        arr.Add(new JObject().Set("type", "text").Set("text", prompt ?? ""));
        foreach (var a in atts)
        {
            if (a.isImage && a.bytes != null)
            {
                var src = new JObject().Set("type", "base64").Set("media_type", a.mime)
                    .Set("data", System.Convert.ToBase64String(a.bytes));
                arr.Add(new JObject().Set("type", "image").Set("source", src));
            }
            else if (a.text != null)
            {
                arr.Add(new JObject().Set("type", "text").Set("text", $"Attached file \"{a.name}\":\n```\n{Trunc(a.text, 12000)}\n```"));
            }
            else
            {
                arr.Add(new JObject().Set("type", "text").Set("text", $"Attached file at path: {a.path}"));
            }
        }
        return arr;
    }

    // Downscale large images and normalize to PNG; leave small/unsupported files as-is.
    private (byte[] bytes, string mime) PrepImage(byte[] data, string fallbackMime)
    {
        var tex = new Texture2D(2, 2, TextureFormat.RGBA32, false);
        if (!tex.LoadImage(data)) { Destroy(tex); return (data, fallbackMime); }
        int w = tex.width, h = tex.height; Destroy(tex);
        var (png, _, _) = UnityDownscale(data, w, h, _config.screenshotMaxEdge);
        return ReferenceEquals(png, data) ? (data, fallbackMime) : (png, "image/png");
    }

    private static bool IsImageExt(string ext)
    {
        switch ((ext ?? "").ToLowerInvariant())
        { case ".png": case ".jpg": case ".jpeg": case ".gif": case ".bmp": case ".webp": case ".tiff": case ".tif": return true; default: return false; }
    }

    private static string MimeFor(string ext)
    {
        switch ((ext ?? "").ToLowerInvariant())
        { case ".jpg": case ".jpeg": return "image/jpeg"; case ".gif": return "image/gif"; case ".webp": return "image/webp"; case ".bmp": return "image/bmp"; case ".tiff": case ".tif": return "image/tiff"; default: return "image/png"; }
    }

    private static bool IsTextExt(string ext)
    {
        switch ((ext ?? "").ToLowerInvariant())
        {
            case ".txt": case ".md": case ".json": case ".csv": case ".tsv": case ".log": case ".xml": case ".yml": case ".yaml":
            case ".cs": case ".js": case ".ts": case ".tsx": case ".jsx": case ".py": case ".java": case ".go": case ".rs":
            case ".c": case ".cpp": case ".h": case ".hpp": case ".sh": case ".html": case ".css": case ".sql": case ".toml": case ".ini":
                return true;
            default: return false;
        }
    }

    private void ToggleClaudeBrain()
    {
        _config.useClaudeCode = !_config.useClaudeCode;
        _config.Save();
        if (_config.useClaudeCode && string.IsNullOrEmpty(_config.claudeWorkspace)) { SetClaudeWorkspace(); return; }
        _thought.Notify(_config.useClaudeCode
            ? $"<color=#9ad>Claude Code mode ON ({ShortPath(_config.claudeWorkspace)}).</color>"
            : "<color=#9ad>Gemini agent mode ON.</color>");
    }

    private async void SetClaudeWorkspace()
    {
        // Run the native dialog off the main thread so the app stays responsive; the await
        // resumes on Unity's main thread (captured SynchronizationContext).
        string path = await Task.Run(() => _desktop.PickFolder("Select a folder for Claude Code to work in"));
        if (string.IsNullOrEmpty(path)) return; // cancelled
        _config.claudeWorkspace = path;
        _config.useClaudeCode = true; // picking a workspace implies you want Claude
        _config.Save();
        RestartClaude(path, null); // changing the folder restarts the session
    }

    private void ShowClaudeSessions()
    {
        var sessions = ClaudeSessions.ListAll(60);
        var items = new System.Collections.Generic.List<(string, System.Action)>();
        if (sessions.Count == 0)
        {
            items.Add(("(no Claude sessions found)", () => { }));
        }
        else
        {
            // Group by workspace; show a non-clickable workspace header then its sessions.
            string lastWs = null;
            foreach (var s in sessions)
            {
                if (s.Workspace != lastWs)
                {
                    lastWs = s.Workspace;
                    items.Add(($"— {ShortPath(s.Workspace)} —", () => { }));
                }
                var snap = s; // capture
                items.Add(("   " + snap.Label, () => ResumeClaudeSession(snap)));
            }
        }
        items.Add(("‹ Back", () => { _menu.Rebuild(MainMenuItems()); ReopenMenuAtMouse(); }));
        _menu.Rebuild(items);
        ReopenMenuAtMouse();
    }

    private void ResumeClaudeSession(CcSessionInfo s)
    {
        if (s == null || string.IsNullOrEmpty(s.Workspace)) return;
        _config.claudeWorkspace = s.Workspace;
        _config.useClaudeCode = true;
        _config.Save();
        RestartClaude(s.Workspace, s.SessionId);
    }

    private void ReopenMenuAtMouse()
    {
        var mouse = Mouse.current;
        Vector2 pos = mouse != null ? mouse.position.ReadValue() : new Vector2(Screen.width * 0.5f, Screen.height * 0.5f);
        _menu.Open(pos);
    }

    private void AbortAgent()
    {
        if (_loop != null && _loop.IsRunning)
        {
            _cts?.Cancel();
            _thought.ShowError("Stopped.");
        }
    }

    private void ToggleVisibility() => SetHidden(!_hidden);

    private void SetHidden(bool hidden)
    {
        _hidden = hidden;
        if (_renderers != null)
            foreach (var r in _renderers) if (r) r.enabled = !_hidden;
        if (_hidden) { _input.Hide(); _menu.Close(); _settings.Close(); _thought.Clear(); _dots.SetActive(false); }
        if (_uiCanvas != null) _uiCanvas.enabled = !_hidden;
    }

    private void Update()
    {
        // Menu-bar item / global hotkey requested a show/hide toggle.
        if (_desktop != null && _desktop.ConsumeToggleRequest()) ToggleVisibility();

        // Esc aborts a running task.
        var kb = Keyboard.current;
        if (kb != null && kb.escapeKey.wasPressedThisFrame) AbortAgent();

        // Render any streamed Claude Code events.
        DrainClaudeEvents();

        // Fire any due scheduled/triggered recipes, one-shot timers, and watchers.
        TickRecipes();
        TickTimers();
        TickWatchers();
        TickSlackDms();
        TickReactive();
        TickGravity();

        // Pick up files dropped from Finder onto the pet.
        if (_desktop != null)
        {
            var dropped = _desktop.ConsumeDroppedFiles();
            if (dropped != null && dropped.Length > 0)
            {
                foreach (var p in dropped) if (!string.IsNullOrEmpty(p) && !_attachments.Contains(p)) _attachments.Add(p);
                RefreshAttachmentBar();
            }
        }

        // Suppress window dragging only while a click-driven panel is open (settings, context
        // menu). The input field captures keystrokes regardless of clicks, so dragging stays on
        // while it's toggled — letting you reposition the pet with the prompt open.
        bool uiOpen = (_settings != null && _settings.IsOpen) || (_menu != null && _menu.IsOpen);
        _desktop?.SetWindowDragEnabled(!uiOpen);

        // Drive pet state animations: dragging > working > idle.
        if (_petAnim != null && _petAnim.Ready && !_hidden)
        {
            // Use the NATIVE drag state — the window follows the cursor while dragging, so the
            // Unity mouse-delta (PetInteractionController.IsDragging) reads ~0 and is unreliable.
            bool dragging = (_desktop != null && _desktop.IsWindowDragging())
                            || (_interaction != null && _interaction.IsDragging); // editor fallback
            _petAnim.SetBody(dragging ? "Fly" : (_busy ? "Lay" : "Idle_A"));
            _petAnim.SetFace(_busy ? "Eyes_Excited" : "Eyes_Blink");
        }
    }

    private void LateUpdate()
    {
        if (_hidden || _cam == null || _renderers == null) return;
        Vector3 head = HeadWorldPosition();
        Vector3 sp = _cam.WorldToScreenPoint(head);
        if (sp.z <= 0f) return;
        // Edge-aware placement: shift bubbles horizontally so they stay on-screen, and flip the
        // speech bubbles below the pet when there's no room above. Needs the window's desktop rect.
        bool win = TryWindowRect(out Vector2 winPos, out Vector2 winSize);
        float ppp = (win && winSize.x > 1f) ? Screen.width / winSize.x : 1f;
        float mainH = MainDisplayHeight();
        // Pick the pet's display in Quartz coords (window center: Cocoa X is already global; flip Y).
        Vector2 winCenterQuartz = new Vector2(winPos.x + winSize.x * 0.5f, mainH - (winPos.y + winSize.y * 0.5f));
        Rect disp = win ? CurrentDisplayRect(winCenterQuartz) : new Rect(0, 0, Screen.width, Screen.height);

        float dx = 0f;
        if (win)
        {
            float w = (_thought?.Root != null && _thought.Root.rect.width > 1f) ? _thought.Root.rect.width : 380f;
            float petX = winPos.x + sp.x / ppp;                 // pet's desktop X (points)
            float roomRightPx = (float)((disp.xMax - petX) * ppp);
            float roomLeftPx = (float)((petX - disp.x) * ppp);
            float half = w * 0.5f + 10f;
            if (roomRightPx < half) dx -= (half - roomRightPx);  // near right edge → shift left
            if (roomLeftPx < half) dx += (half - roomLeftPx);    // near left edge → shift right
        }

        // Pet's desktop Y in Quartz (top-down) coords. windowPosition is Cocoa (bottom-left origin),
        // GetDisplays is Quartz (top-left), so convert via the main display height.
        float petYtd = 0f; bool yOk = false;
        if (win)
        {
            float petCocoaY = winPos.y + sp.y / ppp;   // bottom-up desktop points
            petYtd = mainH - petCocoaY;                 // top-down desktop points (global flip)
            yOk = true;
        }

        PlaceBubble(_thought?.Root, sp, 48f, true, dx, yOk, petYtd, ppp, disp);  // tail tip ≈ at the head
        PlaceBubble(_input?.Root, sp, 8f, true, dx, yOk, petYtd, ppp, disp);
        if (_dots?.Root != null) _dots.Root.position = sp + new Vector3(dx, 10f, 0f);
        if (_attachBar != null && _attachBar.HasItems) _attachBar.SetAnchor(new Vector2(sp.x + dx, sp.y - 40f));

        ApplyPositionLean(winPos, winSize, disp, win);
    }

    // Position one bubble (bottom-center pivot): shift X by dx (edge clamp); flip below the pet
    // when there isn't room above on the display.
    private void PlaceBubble(RectTransform root, Vector3 sp, float aboveGap, bool allowFlip,
                             float dx, bool yOk, float petYtd, float ppp, Rect disp)
    {
        if (root == null) return;
        float h = root.rect.height > 1f ? root.rect.height : 60f;
        float x = sp.x + dx;
        float y = sp.y + aboveGap; // above the head (pivot is bottom-center → grows upward)
        if (yOk && allowFlip)
        {
            float roomAbovePts = petYtd - disp.y;            // distance from pet up to the display top (points)
            float needAbovePts = (aboveGap + h + 10f) / ppp;
            if (roomAbovePts < needAbovePts) y = sp.y - aboveGap - h; // no room above → flip below the pet
        }
        root.position = new Vector3(x, y, 0f);
    }

    // Read the pet window's desktop rect (top-left origin, points) via UniWindowController.
    private bool TryWindowRect(out Vector2 pos, out Vector2 size)
    {
        pos = default; size = default;
        if (_uniWin == null || _winPosProp == null || _winSizeProp == null) return false;
        try { pos = (Vector2)_winPosProp.GetValue(_uniWin); size = (Vector2)_winSizeProp.GetValue(_uniWin); }
        catch { return false; }
        return size.x > 1f && size.y > 1f;
    }

    private void EnsureDisplays()
    {
        if (_displaysCache == null || Time.unscaledTime - _displaysCacheAt > 2f)
        { _displaysCache = _desktop.GetDisplays(); _displaysCacheAt = Time.unscaledTime; }
    }

    // Height (points) of the MAIN display — the one with Quartz origin (0,0). The Cocoa↔Quartz
    // vertical flip is global (QuartzY = mainH − CocoaY), so this must be the main display, not
    // just display[0], or anything on a secondary monitor maps wrong.
    private float MainDisplayHeight()
    {
        EnsureDisplays();
        if (_displaysCache != null)
        {
            foreach (var d in _displaysCache)
                if (Mathf.Abs((float)d.x) < 1f && Mathf.Abs((float)d.y) < 1f) return (float)d.h;
            if (_displaysCache.Count > 0) return (float)_displaysCache[0].h;
        }
        return Screen.height;
    }

    // Display rect (points) that contains the given desktop point, else the main display.
    private Rect CurrentDisplayRect(Vector2 desktopPt)
    {
        EnsureDisplays();
        if (_displaysCache == null || _displaysCache.Count == 0) return new Rect(0, 0, Screen.width, Screen.height);
        foreach (var d in _displaysCache)
        {
            var r = new Rect((float)d.x, (float)d.y, (float)d.w, (float)d.h);
            if (desktopPt.x >= r.x && desktopPt.x <= r.xMax && desktopPt.y >= r.y && desktopPt.y <= r.yMax) return r;
        }
        var f = _displaysCache[0];
        return new Rect((float)f.x, (float)f.y, (float)f.w, (float)f.h);
    }

    // Gently tilt the pet toward the centre of its display (±PetLeanMaxDeg), based on its X position.
    private void ApplyPositionLean(Vector2 winPos, Vector2 winSize, Rect disp, bool win)
    {
        float targetDeg = 0f;
        if (win && disp.width > 1f)
        {
            float petCenterX = winPos.x + winSize.x * 0.5f;
            float nx = Mathf.Clamp((petCenterX - (disp.x + disp.width * 0.5f)) / (disp.width * 0.5f), -1f, 1f);
            targetDeg = nx * PetLeanMaxDeg; // turn toward the centre of the display
        }
        var target = _petBaseRotation * Quaternion.Euler(0f, targetDeg, 0f); // Y-axis (turn), not Z (tilt)
        transform.localRotation = Quaternion.Slerp(transform.localRotation, target, 1f - Mathf.Exp(-8f * Time.deltaTime));
    }

    // --- Gravity: fall to the surface below the pet when it's dropped ---

    private void TickGravity()
    {
        if (_desktop == null) return;
        bool dragging = _desktop.IsWindowDragging();
        if (!dragging && _wasWindowDragging && _config.gravity && !_hidden) StartFall(); // just dropped
        if (dragging) _falling = false;                                                   // grabbed → cancel fall
        _wasWindowDragging = dragging;
        if (_falling) StepFall();
    }

    // Find the floor below the pet (nearest window/panel top edge it horizontally overlaps, else the
    // main screen bottom) and begin falling toward it. All math is in Cocoa points (bottom-left origin),
    // converting the Quartz (top-left) window/display rects via the main display height.
    private void StartFall()
    {
        _falling = false;
        if (!TryWindowRect(out Vector2 wp, out Vector2 ws) || ws.x <= 1f) return;
        if (!PetScreenExtent(out float petCxPx, out float petFootPx)) return;
        EnsureDisplays();
        if (_displaysCache == null || _displaysCache.Count == 0) return;

        float ppp = Screen.width / ws.x;
        float mainH = MainDisplayHeight();
        float footPts = petFootPx / ppp;             // pet feet height above the window bottom (points)
        float feetCocoaY = wp.y + footPts;           // pet feet, Cocoa (bottom-up)
        float petCxCocoa = wp.x + petCxPx / ppp;      // pet centre X (Cocoa x == Quartz x)

        // Fallback floor = the bottom of the display the pet is on (in Cocoa).
        Rect petDisp = CurrentDisplayRect(new Vector2(petCxCocoa, mainH - feetCocoaY));
        float floorCocoaY = mainH - (petDisp.y + petDisp.height);
        int ownPid = SafeOwnPid();
        foreach (var w in _desktop.ListWindows())
        {
            if (ownPid != 0 && w.pid == ownPid) continue;          // skip our own window
            if (w.w <= 1 || w.h <= 1) continue;
            if (petCxCocoa < w.x || petCxCocoa > w.x + w.w) continue; // must be horizontally above it
            float topCocoa = mainH - (float)w.y;                   // window top edge → Cocoa
            if (topCocoa < feetCocoaY - 2f && topCocoa > floorCocoaY) floorCocoaY = topCocoa; // nearest below
        }

        _fallTargetCocoaY = floorCocoaY - footPts;    // window bottom so the pet's feet rest on the floor
        if (wp.y > _fallTargetCocoaY + 1f) { _falling = true; _fallVel = 0f; ClaudioLog.Log("gravity", $"falling to {_fallTargetCocoaY:0}"); }
    }

    private void StepFall()
    {
        if (!TryWindowRect(out Vector2 wp, out _)) { _falling = false; return; }
        _fallVel = Mathf.Min(GravityMaxVel, _fallVel + GravityAccel * Time.unscaledDeltaTime);
        float ny = wp.y - _fallVel * Time.unscaledDeltaTime; // Cocoa: down = decreasing y
        if (ny <= _fallTargetCocoaY) { ny = _fallTargetCocoaY; _falling = false; _petAnim?.OneShotBody("Spin"); }
        try { _winPosProp.SetValue(_uniWin, new Vector2(wp.x, ny)); }
        catch { _falling = false; }
    }

    // Pet's screen-space centre X and bottom (feet) Y in Unity pixels (bottom-up).
    private bool PetScreenExtent(out float centerXpx, out float footYpx)
    {
        centerXpx = 0f; footYpx = 0f;
        if (_renderers == null || _cam == null) return false;
        bool has = false; Bounds b = default;
        foreach (var r in _renderers) { if (!r) continue; if (!has) { b = r.bounds; has = true; } else b.Encapsulate(r.bounds); }
        if (!has) return false;
        centerXpx = _cam.WorldToScreenPoint(b.center).x;
        footYpx = _cam.WorldToScreenPoint(new Vector3(b.center.x, b.min.y, b.center.z)).y;
        return true;
    }

    private static int SafeOwnPid()
    {
        try { return System.Diagnostics.Process.GetCurrentProcess().Id; } catch { return 0; }
    }

    private Vector3 HeadWorldPosition()
    {
        bool has = false;
        Bounds b = new Bounds(transform.position, Vector3.zero);
        foreach (var r in _renderers)
        {
            if (!r) continue;
            if (!has) { b = r.bounds; has = true; }
            else b.Encapsulate(r.bounds);
        }
        return new Vector3(b.center.x, b.max.y, b.center.z);
    }

    // Downscale a PNG so its long edge <= maxEdge (keeps token cost down; the tool
    // registry rescales coordinates by the resulting ratio so clicks stay accurate).
    private (byte[] png, int w, int h) UnityDownscale(byte[] png, int w, int h, int maxEdge)
    {
        int longEdge = Mathf.Max(w, h);
        if (maxEdge <= 0 || longEdge <= maxEdge || png == null) return (png, w, h);

        float s = (float)maxEdge / longEdge;
        int nw = Mathf.Max(1, Mathf.RoundToInt(w * s));
        int nh = Mathf.Max(1, Mathf.RoundToInt(h * s));

        var src = new Texture2D(2, 2, TextureFormat.RGBA32, false);
        if (!src.LoadImage(png)) { Destroy(src); return (png, w, h); }

        var rt = RenderTexture.GetTemporary(nw, nh, 0, RenderTextureFormat.ARGB32);
        Graphics.Blit(src, rt);
        var prev = RenderTexture.active;
        RenderTexture.active = rt;
        var dst = new Texture2D(nw, nh, TextureFormat.RGBA32, false);
        dst.ReadPixels(new Rect(0, 0, nw, nh), 0, 0);
        dst.Apply();
        RenderTexture.active = prev;
        RenderTexture.ReleaseTemporary(rt);

        byte[] outPng = dst.EncodeToPNG();
        Destroy(src);
        Destroy(dst);
        return (outPng, nw, nh);
    }

    // Crop a region (top-left origin, in displayed-image px) and upscale it for a precision
    // re-grounding pass. Unity textures are bottom-left origin, so we flip y when reading.
    private (byte[] png, int w, int h) UnityCropUpscale(byte[] png, int x, int y, int w, int h, int zoom)
    {
        if (png == null || w <= 0 || h <= 0 || zoom <= 0) return (null, 0, 0);
        var src = new Texture2D(2, 2, TextureFormat.RGBA32, false);
        if (!src.LoadImage(png)) { Destroy(src); return (null, 0, 0); }

        int tw = src.width, th = src.height;
        x = Mathf.Clamp(x, 0, Mathf.Max(0, tw - 1));
        y = Mathf.Clamp(y, 0, Mathf.Max(0, th - 1));
        w = Mathf.Clamp(w, 1, tw - x);
        h = Mathf.Clamp(h, 1, th - y);
        int srcY = Mathf.Max(0, th - y - h); // top-left y -> bottom-left y

        var crop = new Texture2D(w, h, TextureFormat.RGBA32, false);
        crop.SetPixels(src.GetPixels(x, srcY, w, h));
        crop.Apply();

        int nw = w * zoom, nh = h * zoom;
        var rt = RenderTexture.GetTemporary(nw, nh, 0, RenderTextureFormat.ARGB32);
        var prevFilter = crop.filterMode; crop.filterMode = FilterMode.Bilinear;
        Graphics.Blit(crop, rt);
        crop.filterMode = prevFilter;
        var prev = RenderTexture.active;
        RenderTexture.active = rt;
        var dst = new Texture2D(nw, nh, TextureFormat.RGBA32, false);
        dst.ReadPixels(new Rect(0, 0, nw, nh), 0, 0);
        dst.Apply();
        RenderTexture.active = prev;
        RenderTexture.ReleaseTemporary(rt);

        byte[] outPng = dst.EncodeToPNG();
        Destroy(src); Destroy(crop); Destroy(dst);
        return (outPng, nw, nh);
    }

    private void OnDestroy()
    {
        Application.logMessageReceived -= OnUnityLog;
        _cts?.Cancel();
        _mcp?.Dispose();
        _cc?.Dispose();
        foreach (var kv in _thumbs) if (kv.Value) Destroy(kv.Value);
        _desktop?.RemoveStatusItem();
    }

    // --- IAgentObserver (runs on main thread) ---
    public void OnThought(string text) { _producedOutput = true; _thought.AddThought(text); }
    public void OnSpeak(string text) { _producedOutput = true; _thought.AddSpeech(text); }
    public void OnAction(string toolName, string detail) => _thought.AddAction(toolName, detail);
    public void OnToolResult(string toolName, ToolResult result)
    {
        if (result?.Response != null && result.Response.Has("error"))
            _thought.AddThought($"<color=#e88>{toolName}: {result.Response["error"].AsString("")}</color>");
    }
    public void OnFinal(string summary)
    {
        _busy = false;
        _dots.SetActive(false);
        // Reactive glance: the pet only speaks if it explicitly chose to (via the speak tool).
        // Stay silent otherwise — never force-voice the summary for an unprompted scan.
        if (_reactiveRunning) { _reactiveRunning = false; return; }
        // A watcher's condition was met (and the action performed): stop that watcher.
        if (_runningWatcher != null)
        {
            var w = _runningWatcher; _runningWatcher = null;
            w.active = false; _watchers.Remove(w);
            _desktop.Notify("Claudio watcher — done", Trunc(summary, 120));
            ClaudioLog.Log("watcher", "met: " + Trunc(summary, 80));
        }
        // Never end silently: if the run said/showed nothing, voice the summary.
        if (!_producedOutput && !string.IsNullOrWhiteSpace(summary))
        {
            _thought.AddSpeech(summary);
            _desktop.Speak(summary);
        }
        _thought.ShowFinal(summary);
        FinishRecipeIfRunning(true, summary);
    }

    // Watcher tick reported the condition isn't met yet → keep watching (next check is pre-scheduled).
    public void OnWatchContinue(string reason)
    {
        _busy = false;
        _dots.SetActive(false);
        _thought.SetWorking(false);
        if (_runningWatcher != null)
        {
            var w = _runningWatcher; _runningWatcher = null;
            if (w.active && _watchers.Contains(w))
                _thought.Notify($"<color=#8ab>👀 {Trunc(string.IsNullOrEmpty(reason) ? "not yet" : reason, 80)} — re-checking in {w.intervalSec:0}s</color>");
        }
        else _thought.ShowFinal("Done."); // keep_watching called outside watcher mode — just end
    }

    public void OnError(string error)
    {
        _busy = false; _dots.SetActive(false);
        // A reactive glance failing is background noise — log it, don't show an error to the user.
        if (_reactiveRunning) { _reactiveRunning = false; ClaudioLog.Log("reactive", "glance error: " + Trunc(error, 80)); return; }
        _petAnim?.OneShotFace("Eyes_Trauma");
        _thought.ShowError(error);
        // A transient error during a watcher check shouldn't kill the watcher — it retries next interval.
        if (_runningWatcher != null) { ClaudioLog.Log("watcher", "check error (will retry): " + Trunc(error, 80)); _runningWatcher = null; }
        FinishRecipeIfRunning(false, error);
    }

    public void OnAborted()
    {
        _busy = false;
        _dots.SetActive(false);
        _runningRecipe = null;
        _reactiveRunning = false;
        // Aborting a watcher check stops that watcher.
        if (_runningWatcher != null) { var w = _runningWatcher; _runningWatcher = null; w.active = false; _watchers.Remove(w); }
        if (_suppressAbortMessage) { _suppressAbortMessage = false; _thought.Clear(); }
        else _thought.ShowError("Stopped.");
    }
}

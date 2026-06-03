using System.Threading;
using Claudio.Agent;
using Claudio.Diagnostics;
using Claudio.Gemini;
using Claudio.Mcp;
using Claudio.Memory;
using Claudio.Native;
using Claudio.UI;
using UnityEngine;
using UnityEngine.InputSystem;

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
    private AgentLoop _loop;
    private McpManager _mcp;

    private Canvas _uiCanvas;
    private ThoughtBubble _thought;
    private ThinkingDots _dots;
    private InputBubble _input;
    private Claudio.UI.ContextMenu _menu;
    private SettingsPanel _settings;
    private PetInteractionController _interaction;

    private CancellationTokenSource _cts;
    private Camera _cam;
    private Renderer[] _renderers;
    private Vector3 _petBaseScale = Vector3.one;
    private bool _hidden;
    private bool _permWarned;
    private bool _producedOutput;
    private bool _busy; // an agent run is in progress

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
        _tools = new ToolRegistry(_desktop) { MaxEdge = _config.screenshotMaxEdge };
        _tools.Downscale = UnityDownscale;
        _tools.ScreenshotDir = ScreenshotsDir;
        _client = new GeminiClient(_config);
        BuildLoop();

        // Diagnostics: which process needs the Accessibility grant, and current status.
        ClaudioLog.Log("perm", $"screen={_desktop.HasScreenPermission} accessibility={_desktop.HasAccessibilityPermission}");
        try { ClaudioLog.Log("perm", "process: " + System.Diagnostics.Process.GetCurrentProcess().MainModule?.FileName); }
        catch (System.Exception e) { ClaudioLog.Log("perm", "process path unavailable: " + e.Message); }

        // --- Drop model rotation/translation; native handles window dragging now, so disable
        //     Kirurobo's EventSystem drag handle to avoid double-moving the window. ---
        foreach (var mb in GetComponentsInChildren<MonoBehaviour>(true))
            if (mb != null && mb.GetType().Name == "ModelController") mb.enabled = false;
        foreach (var mb in FindObjectsByType<MonoBehaviour>(FindObjectsSortMode.None))
            if (mb != null && mb.GetType().Name == "UniWindowMoveHandle") mb.enabled = false;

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
            (_menu != null && (_menu.IsOpen || Time.unscaledTime - _menu.LastInteractionTime < 0.4f));

        _renderers = GetComponentsInChildren<Renderer>(true);
        _petBaseScale = transform.localScale;
        ApplyTextScale(_config.textScale);
        ApplyPetScale(_config.petScale);

        // Drag the pet without needing to click-to-focus first.
        _desktop.EnableDragWhenUnfocused();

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
        _input = canvasGo.AddComponent<InputBubble>();
        _input.Build(canvasGo.transform, font);
        _input.OnSubmit = SubmitPrompt;
        _input.OnCancel = () => { };

        _settings = canvasGo.AddComponent<SettingsPanel>();
        _settings.Build(canvasGo.transform, font);
        _settings.OnSave = OnSettingsSave;
        _settings.OnPreview = (ts, ps) => { ApplyTextScale(ts); ApplyPetScale(ps); };

        _menu = canvasGo.AddComponent<Claudio.UI.ContextMenu>();
        _menu.Build(canvasGo.transform, font, new System.Collections.Generic.List<(string, System.Action)>
        {
            ("Hide", () => SetHidden(true)),
            ("Settings", OpenSettings),
            ("Open Screenshots", OpenScreenshotsFolder),
            ("Get Log", CopyLog),
            ("Quit", QuitSelf),
        });
    }

    private void BuildLoop()
    {
        string prompt = AgentPrompt.Compose(_config.systemPrompt);
        _loop = new AgentLoop(_client, _tools, _memory, _config, prompt);
    }

    private void OpenSettings()
    {
        if (_settings.Root != null)
            _settings.Root.position = new Vector3(Screen.width * 0.5f, Screen.height * 0.5f, 0f);
        _input.Hide();
        _settings.Open(_config.apiKey, _config.systemPrompt, _config.textScale, _config.petScale);
    }

    private void OnSettingsSave(string apiKey, string systemPrompt, float textScale, float petScale)
    {
        _config.apiKey = apiKey;
        _config.systemPrompt = systemPrompt;
        _config.textScale = textScale;
        _config.petScale = petScale;
        _config.Save();
        BuildLoop(); // apply the new system instructions immediately
        ApplyTextScale(textScale);
        ApplyPetScale(petScale);
        ClaudioLog.Log("ui", "settings saved");
        _thought.Notify("<color=#9ad>Settings saved.</color>");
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
        if (_busy) return; // ignore taps while an action is in progress (use double-click / Esc to abort)
        // Click to show the prompt; click again to hide it.
        _input.Toggle();
    }

    private void OnPetDoubleClick() => AbortAgent();

    private void OnPetRightClick()
    {
        if (_hidden || _settings.IsOpen) return;
        var mouse = Mouse.current;
        Vector2 pos = mouse != null ? mouse.position.ReadValue() : new Vector2(Screen.width * 0.5f, Screen.height * 0.5f);
        _menu.Open(pos);
    }

    private void SubmitPrompt(string text)
    {
        if (_loop.IsRunning) return;
        if (!_config.HasApiKey) { _thought.ShowError($"No Gemini API key. See {GeminiConfig.ConfigPath}"); return; }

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

        // Capture the initial screen; this also sets the coordinate ratio for tools.
        var (_, image) = _tools.CaptureForModel(captureDisplayIndex);

        _cts = new CancellationTokenSource();
        _ = _loop.RunAsync(text, image, this, _cts.Token);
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

        // Suppress window dragging only while a click-driven panel is open (settings, context
        // menu). The input field captures keystrokes regardless of clicks, so dragging stays on
        // while it's toggled — letting you reposition the pet with the prompt open.
        bool uiOpen = (_settings != null && _settings.IsOpen) || (_menu != null && _menu.IsOpen);
        _desktop?.SetWindowDragEnabled(!uiOpen);
    }

    private void LateUpdate()
    {
        if (_hidden || _cam == null || _renderers == null) return;
        Vector3 head = HeadWorldPosition();
        Vector3 sp = _cam.WorldToScreenPoint(head);
        if (sp.z <= 0f) return;
        if (_thought?.Root != null) _thought.Root.position = sp + new Vector3(0, 70, 0);
        if (_dots?.Root != null) _dots.Root.position = sp + new Vector3(0, 32, 0);
        if (_input?.Root != null) _input.Root.position = sp + new Vector3(0, 16, 0);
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

    private void OnDestroy()
    {
        Application.logMessageReceived -= OnUnityLog;
        _cts?.Cancel();
        _mcp?.Dispose();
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
        // Never end silently: if the run said/showed nothing, voice the summary.
        if (!_producedOutput && !string.IsNullOrWhiteSpace(summary))
        {
            _thought.AddSpeech(summary);
            _desktop.Speak(summary);
        }
        _thought.ShowFinal(summary);
    }
    public void OnError(string error) { _busy = false; _dots.SetActive(false); _thought.ShowError(error); }
    public void OnAborted() { _busy = false; _dots.SetActive(false); _thought.ShowError("Stopped."); }
}

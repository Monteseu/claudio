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
using Claudio.Native;
using Claudio.Slack;
using Claudio.UI;
using UnityEngine;
using UnityEngine.InputSystem;

/// <summary>
/// Coordinates Claudio's model, view, UI, desktop services, and agent loop. Implements
/// <see cref="IAgentObserver"/> so loop callbacks update the thought bubble directly
/// (they resume on the Unity main thread thanks to Unity's SynchronizationContext).
/// </summary>
public sealed class AgentController : IAgentObserver, System.IDisposable
{
    private readonly AgentModel _model;
    private readonly AgentView _view;
    private readonly UIManager _ui;
    private readonly int captureDisplayIndex;

    private GeminiConfig _config;
    private IDesktopController _desktop;
    private AgentBrainController _brain;
    private McpManager _mcp;

    private ThoughtBubble _thought;
    private ThinkingDots _dots;
    private InputBubble _input;
    private Claudio.UI.ContextMenu _menu;
    private ISettingsPanel _settings;

    private bool _hidden { get => _model.Hidden; set => _model.Hidden = value; }
    private bool _producedOutput { get => _model.ProducedOutput; set => _model.ProducedOutput = value; }
    private bool _busy { get => _model.Busy; set => _model.Busy = value; }
    private bool _suppressAbortMessage { get => _model.SuppressAbortMessage; set => _model.SuppressAbortMessage = value; }
    private string _lastPrompt { get => _model.LastPrompt; set => _model.LastPrompt = value; }
    private List<string> _attachmentPaths => _model.Attachments;
    private List<(float due, string prompt)> _timers => _model.Timers;

    private AttachmentBar _attachBar; // dropped-file icons next to the pet
    private AgentAttachmentManager _attachments;
    private AgentSettingsController _settingsController;
    private List<Recipe> _recipes;    // saved/triggered tasks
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
    private float _nextRecipeCheck;   // scheduler tick gate
    private static string RecipesPath => System.IO.Path.Combine(
        System.IO.Path.GetDirectoryName(GeminiConfig.ConfigPath), "recipes.json");
    private static string ScreenshotsDir =>
        System.IO.Path.Combine(System.IO.Path.GetTempPath(), "claudio_screenshots");

    public AgentController(AgentModel model, AgentView view, UIManager ui, int captureDisplayIndex)
    {
        _model = model ?? new AgentModel();
        _view = view;
        _ui = ui;
        this.captureDisplayIndex = captureDisplayIndex;
    }

    public void Initialize()
    {
        Application.logMessageReceived += OnUnityLog; // capture all Unity logs into the internal log
        Application.runInBackground = true; // keep updating/handling input (and agent work) when unfocused
        ClaudioLog.Log("app", "Claudio starting");
        // --- Core wiring ---
        _config = GeminiConfig.Load();
        _desktop = DesktopControllerFactory.Create();
        _attachments = new AgentAttachmentManager(_attachmentPaths, _config.screenshotMaxEdge);
        _brain = new AgentBrainController(
            _config,
            _desktop,
            _attachments,
            _model,
            _ui,
            _view,
            ScreenshotsDir,
            FinishRecipeIfRunning,
            ShortPath);
        _recipes = RecipeStore.Load(RecipesPath);
        ClaudioLog.Log("recipe", $"loaded {_recipes.Count} recipe(s)");
        ScheduleNextReactive(); // first reactive glance (if reactive mode is enabled)

        // Diagnostics: which process needs the Accessibility grant, and current status.
        ClaudioLog.Log("perm", $"screen={_desktop.HasScreenPermission} accessibility={_desktop.HasAccessibilityPermission}");
        try { ClaudioLog.Log("perm", "process: " + System.Diagnostics.Process.GetCurrentProcess().MainModule?.FileName); }
        catch (System.Exception e) { ClaudioLog.Log("perm", "process path unavailable: " + e.Message); }

        // --- View + UI ---
        _view.Initialize(_desktop, Camera.main);
        _view.OnTap = OnPetTap;
        _view.OnDoubleClick = OnPetDoubleClick;
        _view.OnRightClick = OnPetRightClick;
        _view.BlockTaps = () => (_settings != null && _settings.IsOpen) ||
            (_menu != null && (_menu.IsOpen || Time.unscaledTime - _menu.LastInteractionTime < 0.4f)) ||
            (_attachBar != null && _attachBar.PointerOverItem());

        InitializeUi();
        ApplyTextScale(_config.textScale);
        ApplyPetScale(_config.petScale);
        _desktop.SetVoiceSettings(_config.ttsVoice, _config.ttsRate, _config.ttsEnabled, _config.ttsVolume);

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
        _ = _mcp.ConnectAllAsync(_config.mcpServers, _brain.Tools);
    }

    private void InitializeUi()
    {
        _ui.Initialize();
        _thought = _ui.Thought;
        _dots = _ui.Dots;
        _attachBar = _ui.AttachBar;
        _input = _ui.Input;
        _settings = _ui.Settings;
        _menu = _ui.Menu;
        _settingsController = new AgentSettingsController(
            _config,
            _desktop,
            _settings,
            _thought,
            _brain.RebuildGeminiLoop,
            ApplyTextScale,
            ApplyPetScale,
            edge => _attachments.MaxImageEdge = edge);

        _attachments.AttachBar(_attachBar);
        _attachBar.OnRemove = _attachments.Remove;
        _input.OnSubmit = SubmitPrompt;
        _input.OnCancel = () => { };
        _settings.OnSave = _settingsController.Save;
        _settings.OnPreview = (ts, ps) => { ApplyTextScale(ts); ApplyPetScale(ps); };
        _settings.OnPickFile = _settingsController.PickGcalCredsAsync;
        _settings.OnAuthorizeGcal = _settingsController.AuthorizeGcal;
        _settings.OnRefreshOllamaModels = _settingsController.RefreshOllamaModels;
        _menu.Rebuild(MainMenuItems());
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
            ($"AI: {(_config.ProviderIsOllama ? "Ollama (local)" : "Gemini")}", ToggleProvider),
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

    private void OpenSettings()
    {
        _input.Hide();
        _settingsController.Open();
    }

    private void ApplyTextScale(float s) => _ui?.ApplyTextScale(s);
    private void ApplyPetScale(float s) => _view?.ApplyPetScale(s);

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
        if (!_brain.ProviderConfigured)
            _thought.ShowError(_brain.ProviderNotConfiguredError);
    }

    // --- Gestures ---
    private void OnPetTap()
    {
        if (_hidden || _settings.IsOpen) return;
        _view?.OneShotBody("Spin"); // a little spin on click
        if (_busy) return; // ignore taps while an action is in progress (use double-click / Esc to abort)
        // Click to show the prompt; click again to hide it.
        _input.Toggle();
    }

    private void OnPetDoubleClick()
    {
        // Double-click stops any running agent and clears the on-screen chat bubbles.
        // This only wipes the visible textboxes — conversation memory is untouched.
        if (_brain != null && _brain.GeminiIsRunning) { _suppressAbortMessage = true; _brain.CancelGemini(); }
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
        if (_config.useClaudeCode) { _brain.SubmitToClaude(text); return; }
        _brain.RunGemini(text, useAttachments: true, this);
    }

    // Run a prompt through the Gemini desktop-control agent. Returns false if it couldn't start.
    private bool RunGemini(string text, bool useAttachments)
    {
        return _brain.RunGemini(text, useAttachments, this);
    }

    // --- Claude Code brain ---

    // Restart the Claude session for a (possibly new) workspace, optionally resuming a session id.
    private void RestartClaude(string workspace, string resumeId)
    {
        _brain.RestartClaude(workspace, resumeId);
    }

    private static string Trunc(string s, int n)
        => string.IsNullOrEmpty(s) ? "" : (s.Length <= n ? s : s.Substring(0, n) + "…");

    // --- Attachments (drag files onto the pet) ---

    // Reliable alternative to drag-and-drop: pick files via a native dialog (off the main thread).
    private async void AttachFilesViaPicker()
    {
        var paths = await Task.Run(() => _desktop.PickFiles("Attach files for Claudio"));
        if (paths == null || paths.Length == 0) return;
        _attachments.AddPaths(paths);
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
        if (_busy || (_brain != null && _brain.ClaudeIsBusy)) return; // wait until free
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
        _brain.RunPromptViaActiveBrain(prompt, this);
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
        if (_busy || (_brain != null && _brain.ClaudeIsBusy)) return;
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
            var res = await _brain.Tools.Dispatch("slack_conversations_unreads", args);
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

    private void TickReactive()
    {
        if (!_config.reactiveMode || _reactiveRunning) return;
        if (_busy || (_brain != null && _brain.ClaudeIsBusy)) return;          // don't interrupt real work
        if (_hidden || _settings.IsOpen || _menu.IsOpen) return;  // stay out of the way
        if (Time.unscaledTime < _reactiveNextAt) return;
        ScheduleNextReactive();

        // Skip the (costly) LLM call when the screen hasn't meaningfully changed since last glance.
        if (!ScreenChangedForReactive()) { ClaudioLog.Log("reactive", "screen unchanged, skipping"); return; }
        if (!_brain.ProviderConfigured) return;

        _view?.OneShotBody("Spin"); // visual cue: the pet glances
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
                var t = AgentImageProcessor.ScreenThumbnail(cap.png);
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
        if (_busy || (_brain != null && _brain.ClaudeIsBusy)) return; // one task at a time; retry next tick
        var now = System.DateTime.Now;
        foreach (var r in _recipes)
            if (r.IsDue(now)) { RunRecipe(r); break; }
    }

    private void RunRecipe(Recipe r)
    {
        if (r == null || _busy || (_brain != null && _brain.ClaudeIsBusy)) return;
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
            if (!_brain.RunClaudePrompt(r.prompt, ws)) _runningRecipe = null;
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

    // Switch the screen-control brain between Gemini (cloud) and Ollama (local). Rebuilds the
    // active provider client + loop so the change takes effect on the next prompt.
    private void ToggleProvider()
    {
        _config.provider = _config.ProviderIsOllama ? "gemini" : "ollama";
        _config.Save();
        _brain.RebuildGeminiLoop();
        _thought.Notify(_config.ProviderIsOllama
            ? $"<color=#9ad>AI provider: Ollama (local) — model “{_config.ollamaModel}” @ {_config.ollamaEndpoint}.</color>"
            : "<color=#9ad>AI provider: Gemini (cloud).</color>");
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
        if (_brain != null && _brain.GeminiIsRunning)
        {
            _brain.CancelGemini();
            _thought.ShowError("Stopped.");
        }
    }

    private void ToggleVisibility() => SetHidden(!_hidden);

    private void SetHidden(bool hidden)
    {
        _hidden = hidden;
        _view?.SetHidden(_hidden);
        if (_hidden) { _input.Hide(); _menu.Close(); _settings.Close(); _thought.Clear(); _dots.SetActive(false); }
        _ui?.SetVisible(!_hidden);
    }

    public void Tick()
    {
        // Menu-bar item / global hotkey requested a show/hide toggle.
        if (_desktop != null && _desktop.ConsumeToggleRequest()) ToggleVisibility();

        // Esc aborts a running task.
        var kb = Keyboard.current;
        if (kb != null && kb.escapeKey.wasPressedThisFrame) AbortAgent();

        // Render any streamed Claude Code events.
        _brain?.DrainClaudeEvents();

        // Fire any due scheduled/triggered recipes, one-shot timers, and watchers.
        TickRecipes();
        TickTimers();
        TickWatchers();
        TickSlackDms();
        TickReactive();
        _view?.TickGravity(_config.gravity, _hidden);

        // Pick up files dropped from Finder onto the pet.
        if (_desktop != null)
        {
            var dropped = _desktop.ConsumeDroppedFiles();
            if (dropped != null && dropped.Length > 0)
            {
                _attachments.AddPaths(dropped);
            }
        }

        // Suppress window dragging only while a click-driven panel is open (settings, context
        // menu). The input field captures keystrokes regardless of clicks, so dragging stays on
        // while it's toggled — letting you reposition the pet with the prompt open.
        bool uiOpen = (_settings != null && _settings.IsOpen) || (_menu != null && _menu.IsOpen);
        _desktop?.SetWindowDragEnabled(!uiOpen);

        _view?.UpdateAnimation(_busy, _hidden);
    }

    public void LateTick()
    {
        _view?.LateTick(_ui);
    }

    public void Dispose()
    {
        Application.logMessageReceived -= OnUnityLog;
        _mcp?.Dispose();
        _brain?.Dispose();
        _attachments?.Dispose();
        _desktop?.RemoveStatusItem();
        _view?.Dispose();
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
        _view?.OneShotFace("Eyes_Trauma");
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

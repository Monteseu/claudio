using System.Threading;
using Claudio.Agent;
using Claudio.Gemini;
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

    private Canvas _uiCanvas;
    private ThoughtBubble _thought;
    private InputBubble _input;
    private PetInteractionController _interaction;

    private CancellationTokenSource _cts;
    private Camera _cam;
    private Renderer[] _renderers;
    private bool _hidden;

    private void Start()
    {
        _cam = Camera.main;

        // --- Core wiring ---
        _config = GeminiConfig.Load();
        _desktop = DesktopControllerFactory.Create();
        _memory = new MemoryStore();
        _tools = new ToolRegistry(_desktop) { MaxEdge = _config.screenshotMaxEdge };
        _tools.Downscale = UnityDownscale;
        _client = new GeminiClient(_config);
        _loop = new AgentLoop(_client, _tools, _memory, _config, AgentPrompt.Default);

        // --- Drop model rotation/translation if the asset's controller is present ---
        foreach (var mb in GetComponentsInChildren<MonoBehaviour>(true))
            if (mb != null && mb.GetType().Name == "ModelController") mb.enabled = false;

        // --- UI ---
        BuildUi();

        // --- Gestures ---
        _interaction = gameObject.AddComponent<PetInteractionController>();
        _interaction.cam = _cam;
        _interaction.OnTap = OnPetTap;
        _interaction.OnDoubleClick = OnPetDoubleClick;
        _interaction.OnRightClick = OnPetRightClick;

        _renderers = GetComponentsInChildren<Renderer>(true);

        // --- Menu-bar item + global hotkey (Cmd+Shift+P) for show/hide ---
        _desktop.InstallStatusItem();
        _desktop.InstallHotkey();

        CheckPermissionsAndKey();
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
        _input = canvasGo.AddComponent<InputBubble>();
        _input.Build(canvasGo.transform, font);
        _input.OnSubmit = SubmitPrompt;
        _input.OnCancel = () => { };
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
        if (_hidden) return;
        if (_loop.IsRunning) { _thought.AddThought("(working… double-click or Esc to stop)"); return; }
        _input.Show();
    }

    private void OnPetDoubleClick() => AbortAgent();
    private void OnPetRightClick() => ToggleVisibility();

    private void SubmitPrompt(string text)
    {
        if (_loop.IsRunning) return;
        if (!_config.HasApiKey) { _thought.ShowError($"No Gemini API key. See {GeminiConfig.ConfigPath}"); return; }

        _thought.Clear();
        _thought.AddThought($"<color=#ccc>you: {text}</color>");
        _thought.SetWorking(true);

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

    private void ToggleVisibility()
    {
        _hidden = !_hidden;
        if (_renderers != null)
            foreach (var r in _renderers) if (r) r.enabled = !_hidden;
        if (_hidden) { _input.Hide(); _thought.Clear(); }
        if (_uiCanvas != null) _uiCanvas.enabled = !_hidden;
    }

    private void Update()
    {
        // Menu-bar item / global hotkey requested a show/hide toggle.
        if (_desktop != null && _desktop.ConsumeToggleRequest()) ToggleVisibility();

        // Esc aborts a running task.
        var kb = Keyboard.current;
        if (kb != null && kb.escapeKey.wasPressedThisFrame) AbortAgent();
    }

    private void LateUpdate()
    {
        if (_hidden || _cam == null || _renderers == null) return;
        Vector3 head = HeadWorldPosition();
        Vector3 sp = _cam.WorldToScreenPoint(head);
        if (sp.z <= 0f) return;
        if (_thought?.Root != null) _thought.Root.position = sp + new Vector3(0, 70, 0);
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
        _cts?.Cancel();
        _desktop?.RemoveStatusItem();
    }

    // --- IAgentObserver (runs on main thread) ---
    public void OnThought(string text) => _thought.AddThought(text);
    public void OnAction(string toolName, string detail) => _thought.AddAction(toolName, detail);
    public void OnToolResult(string toolName, ToolResult result)
    {
        if (result?.Response != null && result.Response.Has("error"))
            _thought.AddThought($"<color=#e88>{toolName}: {result.Response["error"].AsString("")}</color>");
    }
    public void OnFinal(string summary) => _thought.ShowFinal(summary);
    public void OnError(string error) => _thought.ShowError(error);
    public void OnAborted() => _thought.ShowError("Stopped.");
}

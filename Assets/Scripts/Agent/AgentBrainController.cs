using System.Collections.Generic;
using System.Threading;
using Claudio.Agent;
using Claudio.ClaudeCode;
using Claudio.Diagnostics;
using Claudio.Gemini;
using Claudio.Memory;
using Claudio.Native;
using Claudio.UI;
using UnityEngine;

public sealed class AgentBrainController : System.IDisposable
{
    private readonly GeminiConfig _config;
    private readonly IDesktopController _desktop;
    private readonly AgentAttachmentManager _attachments;
    private readonly AgentModel _model;
    private readonly UIManager _ui;
    private readonly AgentView _view;
    private readonly System.Action<bool, string> _onProviderRunFinished;
    private readonly System.Func<string, string> _shortPath;

    private readonly MemoryStore _memory;
    private readonly LongTermMemory _longTerm;
    private IChatProvider _client;
    private AgentLoop _loop;
    private ClaudeCodeClient _cc;
    private CancellationTokenSource _cts;
    private bool _permWarned;

    public AgentBrainController(
        GeminiConfig config,
        IDesktopController desktop,
        AgentAttachmentManager attachments,
        AgentModel model,
        UIManager ui,
        AgentView view,
        string screenshotsDir,
        System.Action<bool, string> onProviderRunFinished,
        System.Func<string, string> shortPath)
    {
        _config = config;
        _desktop = desktop;
        _attachments = attachments;
        _model = model;
        _ui = ui;
        _view = view;
        _onProviderRunFinished = onProviderRunFinished;
        _shortPath = shortPath;

        _memory = new MemoryStore();
        _longTerm = new LongTermMemory();
        _longTerm.Load();

        Tools = new ToolRegistry(_desktop) { MaxEdge = _config.screenshotMaxEdge };
        Tools.Downscale = AgentImageProcessor.Downscale;
        Tools.ScreenshotDir = screenshotsDir;
        Tools.Thumbnail = AgentImageProcessor.ScreenThumbnail;
        Tools.LongTerm = _longTerm;

        Tools.CropUpscale = AgentImageProcessor.CropUpscale;

        RebuildGeminiLoop(); // builds the active provider client, grounding hook, and loop
        _cc = new ClaudeCodeClient(ResolveClaudePath());
    }

    public ToolRegistry Tools { get; }
    public bool GeminiIsRunning => _loop != null && _loop.IsRunning;
    public bool ClaudeIsBusy => _cc != null && _cc.Busy;
    public bool ClaudeIsRunning => _cc != null && _cc.IsRunning;
    public string ClaudeWorkspace => _cc?.Workspace;

    // Rebuild the active agent brain. Picks the provider from config (Gemini cloud or local Ollama),
    // re-points the visual-grounding hook at it, and recreates the loop with the current persona.
    // Called at startup and whenever settings change (so a provider switch takes effect immediately).
    public void RebuildGeminiLoop()
    {
        _client = _config.ProviderIsOllama
            ? (IChatProvider)new Claudio.Ollama.OllamaClient(_config)
            : new GeminiClient(_config);
        Tools.GroundPoint = (png, mime, w, h, desc) => _client.GroundAsync(png, mime, w, h, desc);

        string prompt = AgentPrompt.Compose(_config.systemPrompt);
        _loop = new AgentLoop(_client, Tools, _memory, _config, prompt, _longTerm);
    }

    public bool ProviderConfigured => _client != null && _client.IsConfigured;
    public string ProviderNotConfiguredError => _client?.NotConfiguredError ?? "No AI provider configured.";

    public void CancelGemini() => _cts?.Cancel();

    public bool RunGemini(string text, bool useAttachments, IAgentObserver observer)
    {
        if (_loop.IsRunning) return false;
        if (!_client.IsConfigured)
        {
            _ui.Thought.ShowError(_client.NotConfiguredError);
            return false;
        }

        ClaudioLog.Log("ui", "submit prompt: " + text);
        StartWorking();
        WarnForMissingPermissionsOnce();

        List<ChatPart> attachParts = null;
        if (useAttachments)
        {
            var atts = _attachments.LoadForSend();
            attachParts = _attachments.BuildGeminiParts(atts);
            _attachments.Clear();
        }

        var (_, displayImgs) = Tools.CaptureAllForModel();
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
        _ = _loop.RunAsync(text, null, observer, _cts.Token, attachParts);
        return true;
    }

    public void SubmitToClaude(string text)
    {
        if (_cc != null && _cc.Busy) return;
        if (string.IsNullOrEmpty(_config.claudeWorkspace))
        {
            _ui.Thought.ShowError("No Claude workspace set. Right-click → Set Claude Workspace.");
            return;
        }

        ClaudioLog.Log("ui", "submit (claude): " + text);
        StartWorking();

        if (!_cc.IsRunning)
        {
            if (!_cc.Start(_config.claudeWorkspace))
            {
                StopWorking();
                return;
            }
        }

        var atts = _attachments.LoadForSend();
        _attachments.Clear();
        if (atts.Count > 0) _cc.SendPrompt(_attachments.BuildClaudeContent(text, atts));
        else _cc.SendPrompt(text);
    }

    public void RunPromptViaActiveBrain(string prompt, IAgentObserver observer)
    {
        if (_config.useClaudeCode)
        {
            if (string.IsNullOrEmpty(_config.claudeWorkspace))
            {
                _ui.Thought.ShowError("Timer: set a Claude workspace first (right-click → Set Claude Workspace).");
                return;
            }

            if (!_cc.IsRunning && !_cc.Start(_config.claudeWorkspace)) return;
            StartWorking(clearThought: true);
            _cc.SendPrompt(prompt);
        }
        else
        {
            RunGemini(prompt, useAttachments: false, observer);
        }
    }

    public bool RunClaudePrompt(string prompt, string workspace)
    {
        if (string.IsNullOrEmpty(workspace))
        {
            _ui.Thought.ShowError("Claude workspace is required.");
            return false;
        }

        if (!_cc.IsRunning || _cc.Workspace != workspace)
        {
            RestartClaude(workspace, null);
            if (!_cc.IsRunning) return false;
        }
        StartWorking(clearThought: false);
        _cc.SendPrompt(prompt);
        return true;
    }

    public void RestartClaude(string workspace, string resumeId)
    {
        _cc?.Dispose();
        _cc = new ClaudeCodeClient(ResolveClaudePath());
        StopWorking();
        if (string.IsNullOrEmpty(workspace)) return;
        if (_cc.Start(workspace, resumeId))
            _ui.Thought.Notify($"<color=#9ad>Claude ready in {_shortPath(workspace)}{(resumeId != null ? " (resumed)" : "")}.</color>");
    }

    public void DrainClaudeEvents()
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
                    if (ks != "none")
                        _ui.Thought.Notify($"<color=#fb6>Heads-up: Claude Code is using an API key (apiKeySource={ks}), not your subscription. Unset ANTHROPIC_API_KEY to use the subscription.</color>");
                    break;
                }
                case CcEventType.AssistantText:
                    _model.ProducedOutput = true;
                    _ui.Thought.AddSpeech(e.Text);
                    break;
                case CcEventType.Thinking:
                    _ui.Thought.AddThought($"<color=#8ab>{Trunc(e.Text, 280)}</color>");
                    break;
                case CcEventType.ToolUse:
                    _ui.Thought.AddAction(e.ToolName, Trunc(e.Text, 120));
                    break;
                case CcEventType.ToolResult:
                    if (!string.IsNullOrWhiteSpace(e.Text))
                        _ui.Thought.AddThought($"<color=#7a8>{Trunc(e.Text, 200)}</color>");
                    break;
                case CcEventType.Result:
                    StopWorking();
                    if (e.IsError)
                    {
                        _view?.OneShotFace("Eyes_Trauma");
                        _ui.Thought.ShowError(Trunc(e.Text, 400));
                    }
                    else
                    {
                        if (!_model.ProducedOutput && !string.IsNullOrWhiteSpace(e.Text))
                        {
                            _ui.Thought.AddSpeech(e.Text);
                            _desktop.Speak(e.Text);
                        }
                        _ui.Thought.ShowFinal(string.IsNullOrWhiteSpace(e.Text) ? "Done." : e.Text);
                    }
                    _onProviderRunFinished?.Invoke(!e.IsError, e.Text);
                    break;
                case CcEventType.Error:
                    StopWorking();
                    _view?.OneShotFace("Eyes_Trauma");
                    _ui.Thought.ShowError(e.Text ?? "Claude error.");
                    _onProviderRunFinished?.Invoke(false, e.Text);
                    break;
                case CcEventType.Exited:
                    if (_model.Busy)
                    {
                        StopWorking();
                        _ui.Thought.ShowError("Claude session ended.");
                        _onProviderRunFinished?.Invoke(false, "Claude session ended.");
                    }
                    break;
            }
        }
    }

    public void Dispose()
    {
        _cts?.Cancel();
        _cc?.Dispose();
    }

    private void StartWorking(bool clearThought = true)
    {
        _model.ProducedOutput = false;
        _model.Busy = true;
        if (clearThought) _ui.Thought.Clear();
        _ui.Thought.SetWorking(true);
        _ui.Dots.SetActive(true);
    }

    private void StopWorking()
    {
        _model.Busy = false;
        _ui.Dots.SetActive(false);
        _ui.Thought.SetWorking(false);
    }

    private void WarnForMissingPermissionsOnce()
    {
        bool screen = _desktop.HasScreenPermission;
        bool ax = _desktop.HasAccessibilityPermission;
        if (screen && ax)
        {
            _permWarned = false;
            return;
        }

        if (_permWarned) return;

        _permWarned = true;
        if (!screen) _desktop.RequestScreenPermission();
        if (!ax) _desktop.RequestAccessibilityPermission();
        string need = (!screen && !ax) ? "Screen Recording and Accessibility"
                    : (!screen ? "Screen Recording" : "Accessibility");
        ClaudioLog.Log("perm", $"missing: screen={!screen} accessibility={!ax}");
        _ui.Thought.AddSpeech($"I need {need} permission. Without Screen Recording I can't see your other apps (screenshots come back blank); without Accessibility I can't click or type. Enable Claudio in System Settings → Privacy & Security, then fully quit and relaunch me.");
        _desktop.Speak($"I need {need} permission. Please enable Claudio in System Settings, Privacy and Security, then quit and relaunch me.");
    }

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
        return candidates[0];
    }

    private static string Trunc(string s, int n)
        => string.IsNullOrEmpty(s) ? "" : (s.Length <= n ? s : s.Substring(0, n) + "…");
}

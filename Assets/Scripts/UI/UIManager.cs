using Claudio.UI;
using UnityEngine;

/// <summary>
/// Owns the runtime overlay canvas and all UI widgets used by the agent.
/// </summary>
public sealed class UIManager : MonoBehaviour
{
    private const bool UseUITKSettings = true;
    private bool _initialized;

    public Canvas Canvas { get; private set; }
    public ThoughtBubble Thought { get; private set; }
    public ThinkingDots Dots { get; private set; }
    public InputBubble Input { get; private set; }
    public AttachmentBar AttachBar { get; private set; }
    public ISettingsPanel Settings { get; private set; }
    public Claudio.UI.ContextMenu Menu { get; private set; }

    public void Initialize()
    {
        if (_initialized) return;
        _initialized = true;

        Canvas = GetComponent<Canvas>();
        if (Canvas == null) Canvas = gameObject.AddComponent<Canvas>();
        if (GetComponent<UnityEngine.UI.CanvasScaler>() == null) gameObject.AddComponent<UnityEngine.UI.CanvasScaler>();
        if (GetComponent<UnityEngine.UI.GraphicRaycaster>() == null) gameObject.AddComponent<UnityEngine.UI.GraphicRaycaster>();

        Canvas.renderMode = RenderMode.ScreenSpaceOverlay;
        Canvas.sortingOrder = 10000;

        var font = UiFactory.BuiltinFont();
        Thought = gameObject.AddComponent<ThoughtBubble>();
        Thought.Build(transform, font);

        Dots = gameObject.AddComponent<ThinkingDots>();
        Dots.Build(transform, font);

        AttachBar = gameObject.AddComponent<AttachmentBar>();
        AttachBar.Build(transform, font);

        Input = gameObject.AddComponent<InputBubble>();
        Input.Build(transform, font);

        Settings = UseUITKSettings
            ? (ISettingsPanel)gameObject.AddComponent<SettingsPanelUITK>()
            : gameObject.AddComponent<SettingsPanel>();
        Settings.Build(transform, font);

        Menu = gameObject.AddComponent<Claudio.UI.ContextMenu>();
        Menu.Build(transform, font, new System.Collections.Generic.List<(string, System.Action)>());
    }

    public void ApplyTextScale(float scale)
    {
        Input?.SetFontScale(scale);
        Thought?.SetFontScale(scale);
    }

    public void SetVisible(bool visible)
    {
        if (Canvas != null) Canvas.enabled = visible;
    }
}

using UnityEngine;

/// <summary>
/// Bootstrap component for Claudio. Put this on the dedicated AgentManager
/// GameObject and assign the character AgentView plus the UI canvas UIManager.
/// </summary>
public sealed class AgentManager : MonoBehaviour
{
    [Tooltip("Which display to screenshot / act on (0 = main).")]
    public int captureDisplayIndex = 0;

    [SerializeField] private AgentView agentView;
    [SerializeField] private UIManager uiManager;

    private AgentController _controller;

    private void Start()
    {
        if (agentView == null) agentView = FindFirstObjectByType<AgentView>();
        if (uiManager == null) uiManager = FindFirstObjectByType<UIManager>();

        if (agentView == null)
        {
            Debug.LogError("AgentManager requires an AgentView on the character model GameObject.");
            enabled = false;
            return;
        }

        if (uiManager == null)
        {
            var canvasGo = new GameObject("UICanvas");
            uiManager = canvasGo.AddComponent<UIManager>();
        }

        _controller = new AgentController(new AgentModel(), agentView, uiManager, captureDisplayIndex);
        _controller.Initialize();
    }

    private void Update() => _controller?.Tick();

    private void LateUpdate() => _controller?.LateTick();

    private void OnDestroy() => _controller?.Dispose();
}

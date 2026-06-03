using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;

namespace Claudio.UI
{
    /// <summary>
    /// A speech bubble above the pet's head that streams the agent's thoughts and
    /// actions. Built entirely at runtime. Keeps a rolling window of recent lines and
    /// auto-hides after a while when idle.
    /// </summary>
    public class ThoughtBubble : MonoBehaviour
    {
        public RectTransform Root { get; private set; }
        private Text _label;
        private readonly List<string> _lines = new List<string>();
        private int _maxLines = 7;
        private float _hideAt = -1f;
        private bool _working;

        public void Build(Transform canvas, Font font)
        {
            var panel = UiFactory.Panel("ThoughtBubble", canvas, new Color(0.08f, 0.09f, 0.12f, 0.9f), new Vector2(320, 150));
            Root = (RectTransform)panel.transform;
            _label = UiFactory.Label("Text", panel.transform, font, 15, Color.white, TextAnchor.LowerLeft);
            panel.SetActive(false);
        }

        public void SetWorking(bool working)
        {
            _working = working;
            if (working) { Push("<color=#9ad>thinking…</color>"); }
        }

        public void AddThought(string text) => Push(text);
        public void AddAction(string toolName, string detail)
            => Push($"<color=#8fd28f>▸ {toolName}</color>{(string.IsNullOrEmpty(detail) ? "" : "  " + detail)}");
        public void ShowFinal(string text) { _working = false; Push($"<color=#9ad>✓ {text}</color>"); ScheduleHide(10f); }
        public void ShowError(string text) { _working = false; Push($"<color=#e88>! {text}</color>"); ScheduleHide(12f); }

        private void Push(string line)
        {
            if (string.IsNullOrWhiteSpace(line)) return;
            _lines.Add(line.Trim());
            while (_lines.Count > _maxLines) _lines.RemoveAt(0);
            if (Root != null) Root.gameObject.SetActive(true);
            if (_label != null) _label.text = string.Join("\n", _lines);
            _hideAt = -1f; // stay visible while active
        }

        private void ScheduleHide(float seconds) => _hideAt = Time.unscaledTime + seconds;

        public void Clear()
        {
            _lines.Clear();
            if (_label != null) _label.text = "";
            if (Root != null) Root.gameObject.SetActive(false);
        }

        private void Update()
        {
            if (_hideAt > 0f && Time.unscaledTime >= _hideAt && !_working)
            {
                _hideAt = -1f;
                Clear();
            }
        }
    }
}

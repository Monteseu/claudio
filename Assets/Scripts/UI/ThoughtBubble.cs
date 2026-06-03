using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;

namespace Claudio.UI
{
    /// <summary>
    /// A speech bubble above the pet's head that streams the agent's thoughts, actions, and
    /// spoken replies. Scrollable (ScrollRect + mask) so long content isn't lost — it grows to
    /// a max height, then you can wheel through it. Auto-scrolls to the newest line.
    /// </summary>
    public class ThoughtBubble : MonoBehaviour
    {
        public RectTransform Root { get; private set; }
        private ScrollRect _scroll;
        private RectTransform _content;
        private Text _label;
        private readonly List<string> _lines = new List<string>();
        private int _maxLines = 40;
        private float _hideAt = -1f;
        private bool _working;

        private const float Width = 380f;
        private const float Pad = 10f;
        private const float MinHeight = 40f;
        private const float MaxHeight = 340f;

        public void Build(Transform canvas, Font font)
        {
            var panel = UiFactory.Panel("ThoughtBubble", canvas, new Color(0.08f, 0.09f, 0.12f, 0.94f), new Vector2(Width, MinHeight));
            Root = (RectTransform)panel.transform;
            _scroll = panel.AddComponent<ScrollRect>();

            // Viewport (masks content, also the raycast target so the wheel scrolls it).
            var vpGo = new GameObject("Viewport", typeof(RectTransform), typeof(CanvasRenderer), typeof(Image), typeof(RectMask2D));
            vpGo.transform.SetParent(panel.transform, false);
            var vp = (RectTransform)vpGo.transform;
            vp.anchorMin = Vector2.zero; vp.anchorMax = Vector2.one;
            vp.offsetMin = new Vector2(Pad, Pad); vp.offsetMax = new Vector2(-Pad, -Pad);
            vpGo.GetComponent<Image>().color = new Color(0, 0, 0, 0); // transparent but raycastable

            // Content holds the text, top-anchored, height grows with text.
            var contentGo = new GameObject("Content", typeof(RectTransform), typeof(CanvasRenderer), typeof(Text));
            contentGo.transform.SetParent(vpGo.transform, false);
            _content = (RectTransform)contentGo.transform;
            _content.anchorMin = new Vector2(0, 1); _content.anchorMax = new Vector2(1, 1);
            _content.pivot = new Vector2(0.5f, 1f);
            _content.sizeDelta = new Vector2(0, MinHeight);
            _label = contentGo.GetComponent<Text>();
            _label.font = font; _label.fontSize = 19; _label.color = Color.white;
            _label.alignment = TextAnchor.UpperLeft;
            _label.horizontalOverflow = HorizontalWrapMode.Wrap;
            _label.verticalOverflow = VerticalWrapMode.Overflow;
            _label.supportRichText = true; _label.raycastTarget = false;

            _scroll.viewport = vp;
            _scroll.content = _content;
            _scroll.horizontal = false; _scroll.vertical = true;
            _scroll.movementType = ScrollRect.MovementType.Clamped;
            _scroll.scrollSensitivity = 24f;

            panel.SetActive(false);
        }

        private const int BaseFontSize = 19;
        public void SetFontScale(float scale)
        {
            if (_label == null) return;
            _label.fontSize = Mathf.Max(8, Mathf.RoundToInt(BaseFontSize * scale));
            if (!string.IsNullOrEmpty(_label.text)) Relayout();
        }

        public void SetWorking(bool working) { _working = working; if (!working) ScheduleHide(14f); }
        public void AddThought(string text) => Push(text);
        public void AddSpeech(string text) { if (!string.IsNullOrWhiteSpace(text)) Push($"<color=#ffe08a>“{text.Trim()}”</color>"); }
        public void AddAction(string toolName, string detail)
            => Push($"<color=#8fd28f>▸ {toolName}</color>{(string.IsNullOrEmpty(detail) ? "" : "  " + detail)}");
        public void Notify(string text) { Push(text); ScheduleHide(6f); }
        public void ShowFinal(string text) { _working = false; ScheduleHide(14f); }
        public void ShowError(string text) { _working = false; Push($"<color=#e88>! {text}</color>"); ScheduleHide(16f); }

        private void Push(string line)
        {
            if (string.IsNullOrWhiteSpace(line)) return;
            _lines.Add(line.Trim());
            while (_lines.Count > _maxLines) _lines.RemoveAt(0);
            if (Root != null) Root.gameObject.SetActive(true);
            if (_label != null) { _label.text = string.Join("\n", _lines); Relayout(); }
            _hideAt = -1f;
        }

        private void Relayout()
        {
            float innerW = Width - Pad * 2f;
            var settings = _label.GetGenerationSettings(new Vector2(innerW, 0f));
            float textH = _label.cachedTextGeneratorForLayout.GetPreferredHeight(_label.text, settings) / _label.pixelsPerUnit;
            _content.sizeDelta = new Vector2(0, textH);
            Root.sizeDelta = new Vector2(Width, Mathf.Clamp(textH + Pad * 2f, MinHeight, MaxHeight));
            Canvas.ForceUpdateCanvases();
            if (_scroll != null) _scroll.verticalNormalizedPosition = 0f; // pin to newest
        }

        public void Clear()
        {
            _lines.Clear();
            if (_label != null) _label.text = "";
            if (Root != null) { Root.sizeDelta = new Vector2(Width, MinHeight); Root.gameObject.SetActive(false); }
        }

        private void ScheduleHide(float seconds) => _hideAt = Time.unscaledTime + seconds;

        private void Update()
        {
            if (_hideAt > 0f && Time.unscaledTime >= _hideAt && !_working) { _hideAt = -1f; Clear(); }
        }
    }
}

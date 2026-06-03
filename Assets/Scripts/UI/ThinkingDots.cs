using UnityEngine;
using UnityEngine.UI;

namespace Claudio.UI
{
    /// <summary>
    /// A small "• • •" indicator shown over the pet's head while the agent is working.
    /// The three white dots pulse in a wave. Replaces the old "thinking…" text line.
    /// </summary>
    public class ThinkingDots : MonoBehaviour
    {
        public RectTransform Root { get; private set; }
        private Text[] _dots;
        private bool _on;

        public void Build(Transform canvas, Font font)
        {
            var go = new GameObject("ThinkingDots", typeof(RectTransform));
            go.transform.SetParent(canvas, false);
            Root = (RectTransform)go.transform;
            Root.pivot = new Vector2(0.5f, 0.5f);
            Root.sizeDelta = new Vector2(64, 28);

            _dots = new Text[3];
            for (int i = 0; i < 3; i++)
            {
                var t = UiFactory.Label("dot" + i, go.transform, font, 30, Color.white, TextAnchor.MiddleCenter);
                t.text = "●";
                var rt = (RectTransform)t.transform;
                rt.anchorMin = rt.anchorMax = new Vector2(0.5f, 0.5f);
                rt.pivot = new Vector2(0.5f, 0.5f);
                rt.sizeDelta = new Vector2(20, 28);
                rt.anchoredPosition = new Vector2((i - 1) * 18f, 0f);
                _dots[i] = t;
            }
            go.SetActive(false);
        }

        public void SetActive(bool on)
        {
            _on = on;
            if (Root != null) Root.gameObject.SetActive(on);
        }

        private void Update()
        {
            if (!_on || _dots == null) return;
            for (int i = 0; i < _dots.Length; i++)
            {
                if (_dots[i] == null) continue;
                float wave = Mathf.Sin(Time.unscaledTime * 5f - i * 0.9f) * 0.5f + 0.5f;
                var c = _dots[i].color;
                c.a = 0.25f + 0.75f * wave;
                _dots[i].color = c;
            }
        }
    }
}

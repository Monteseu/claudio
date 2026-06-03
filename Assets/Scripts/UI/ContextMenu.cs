using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.UI;

namespace Claudio.UI
{
    /// <summary>
    /// A small right-click context menu built at runtime. Items are hit-tested
    /// manually against the new Input System mouse (consistent with the rest of the
    /// pet's input handling), so it doesn't depend on EventSystem/Button wiring.
    /// Clicking an item runs its action and closes; clicking outside closes.
    /// </summary>
    public class ContextMenu : MonoBehaviour
    {
        public RectTransform Root { get; private set; }
        public bool IsOpen { get; private set; }

        /// <summary>Time (unscaled) the menu was last open or consumed a click. Lets callers
        /// suppress the click that interacts with the menu regardless of Update order.</summary>
        public float LastInteractionTime { get; private set; } = -999f;

        private const float RowHeight = 30f;
        private const float Width = 190f;
        private const float Pad = 4f;

        private static readonly Color BgColor = new Color(0.12f, 0.13f, 0.18f, 0.97f);
        private static readonly Color RowIdle = new Color(0, 0, 0, 0);
        private static readonly Color RowHover = new Color(0.30f, 0.45f, 0.85f, 0.9f);

        private class Row { public RectTransform rect; public Image bg; public Action action; }
        private readonly List<Row> _rows = new List<Row>();

        public void Build(Transform canvas, Font font, List<(string label, Action action)> items)
        {
            float height = items.Count * RowHeight + Pad * 2;
            var panel = UiFactory.Panel("ContextMenu", canvas, BgColor, new Vector2(Width, height));
            Root = (RectTransform)panel.transform;
            Root.pivot = new Vector2(0f, 1f); // position by top-left corner

            for (int i = 0; i < items.Count; i++)
            {
                var rowGo = new GameObject("Row" + i, typeof(RectTransform), typeof(CanvasRenderer), typeof(Image));
                rowGo.transform.SetParent(panel.transform, false);
                var rrt = (RectTransform)rowGo.transform;
                rrt.anchorMin = new Vector2(0f, 1f);
                rrt.anchorMax = new Vector2(1f, 1f);
                rrt.pivot = new Vector2(0.5f, 1f);
                rrt.sizeDelta = new Vector2(-Pad * 2, RowHeight);
                rrt.anchoredPosition = new Vector2(0f, -(Pad + i * RowHeight));
                var bg = rowGo.GetComponent<Image>();
                bg.color = RowIdle;
                bg.raycastTarget = false;

                var label = UiFactory.Label("Text", rowGo.transform, font, 15, Color.white, TextAnchor.MiddleLeft);
                label.text = "  " + items[i].label;

                _rows.Add(new Row { rect = rrt, bg = bg, action = items[i].action });
            }

            panel.SetActive(false);
        }

        public void Open(Vector2 screenPos)
        {
            if (Root == null) return;
            Root.position = new Vector3(screenPos.x, screenPos.y, 0f);
            Root.gameObject.SetActive(true);
            IsOpen = true;
            LastInteractionTime = Time.unscaledTime;
        }

        public void Close()
        {
            IsOpen = false;
            if (Root != null) Root.gameObject.SetActive(false);
            foreach (var r in _rows) if (r.bg) r.bg.color = RowIdle;
        }

        private void Update()
        {
            if (!IsOpen) return;
            LastInteractionTime = Time.unscaledTime; // keep fresh while open
            var mouse = Mouse.current;
            var kb = Keyboard.current;
            if (kb != null && kb.escapeKey.wasPressedThisFrame) { Close(); return; }
            if (mouse == null) return;

            Vector2 p = mouse.position.ReadValue();

            // Hover highlight.
            foreach (var r in _rows)
                if (r.bg) r.bg.color = Contains(r.rect, p) ? RowHover : RowIdle;

            if (mouse.leftButton.wasPressedThisFrame || mouse.rightButton.wasPressedThisFrame)
            {
                Row hit = null;
                foreach (var r in _rows) if (Contains(r.rect, p)) { hit = r; break; }
                LastInteractionTime = Time.unscaledTime; // mark the consumed click
                Close();
                hit?.action?.Invoke();
            }
        }

        // For a ScreenSpaceOverlay canvas, world corners are in screen pixels.
        private static bool Contains(RectTransform rt, Vector2 screenPoint)
        {
            var c = new Vector3[4];
            rt.GetWorldCorners(c); // 0=BL,1=TL,2=TR,3=BR
            return screenPoint.x >= c[0].x && screenPoint.x <= c[2].x
                && screenPoint.y >= c[0].y && screenPoint.y <= c[2].y;
        }
    }
}

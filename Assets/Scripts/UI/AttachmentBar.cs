using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.UI;

namespace Claudio.UI
{
    /// <summary>
    /// A small horizontal row of attachment icons shown next to the pet. Images show a thumbnail;
    /// other files show their extension. Each icon has a "×" badge and is clickable to remove it
    /// (fires <see cref="OnRemove"/>). Positioned each frame by the owner via <see cref="SetAnchor"/>.
    /// </summary>
    public class AttachmentBar : MonoBehaviour
    {
        public RectTransform Root { get; private set; }
        public Action<string> OnRemove;

        private const float Icon = 46f, Gap = 6f;
        private static readonly Color Box = new Color(0.14f, 0.15f, 0.20f, 0.96f);
        private static readonly Color ExtCol = new Color(0.72f, 0.78f, 0.88f, 1f);
        private static readonly Color BadgeBg = new Color(0.65f, 0.22f, 0.26f, 0.95f);

        private class Item { public string path; public RectTransform rect; }
        private readonly List<Item> _items = new List<Item>();
        private GameObject _panel;
        private Font _font;

        public bool HasItems => _items.Count > 0;

        public void Build(Transform canvas, Font font)
        {
            _font = font;
            _panel = new GameObject("AttachmentBar", typeof(RectTransform));
            _panel.transform.SetParent(canvas, false);
            Root = (RectTransform)_panel.transform;
            Root.pivot = new Vector2(0.5f, 0.5f);
            Root.sizeDelta = new Vector2(Icon, Icon);
            _panel.SetActive(false);
        }

        /// <summary>True if the pointer is currently over an attachment icon (used to suppress pet taps).</summary>
        public bool PointerOverItem()
        {
            if (_items.Count == 0) return false;
            var mouse = Mouse.current;
            if (mouse == null) return false;
            Vector2 p = mouse.position.ReadValue();
            foreach (var it in _items) if (Contains(it.rect, p)) return true;
            return false;
        }

        /// <summary>Rebuild the icon row from the given paths. thumbFor returns a thumbnail for images (or null).</summary>
        public void SetItems(List<string> paths, Func<string, Texture2D> thumbFor)
        {
            foreach (var it in _items) if (it.rect != null) Destroy(it.rect.gameObject);
            _items.Clear();

            if (paths == null || paths.Count == 0) { if (_panel != null) _panel.SetActive(false); return; }

            float total = paths.Count * Icon + (paths.Count - 1) * Gap;
            Root.sizeDelta = new Vector2(total, Icon);
            float x = -total / 2f + Icon / 2f;
            foreach (var p in paths)
            {
                var cell = MakeCell(p, x, thumbFor != null ? thumbFor(p) : null);
                _items.Add(new Item { path = p, rect = cell });
                x += Icon + Gap;
            }
            _panel.SetActive(true);
        }

        private RectTransform MakeCell(string path, float cx, Texture2D thumb)
        {
            var go = new GameObject("Att", typeof(RectTransform), typeof(CanvasRenderer), typeof(Image));
            go.transform.SetParent(_panel.transform, false);
            var rt = (RectTransform)go.transform;
            rt.anchorMin = rt.anchorMax = new Vector2(0.5f, 0.5f); rt.pivot = new Vector2(0.5f, 0.5f);
            rt.sizeDelta = new Vector2(Icon, Icon); rt.anchoredPosition = new Vector2(cx, 0f);
            var bg = go.GetComponent<Image>(); bg.color = Box; bg.raycastTarget = false;

            if (thumb != null)
            {
                var ig = new GameObject("Thumb", typeof(RectTransform), typeof(CanvasRenderer), typeof(RawImage));
                ig.transform.SetParent(go.transform, false);
                var irt = (RectTransform)ig.transform;
                irt.anchorMin = Vector2.zero; irt.anchorMax = Vector2.one;
                irt.offsetMin = new Vector2(3, 3); irt.offsetMax = new Vector2(-3, -3);
                var raw = ig.GetComponent<RawImage>(); raw.texture = thumb; raw.raycastTarget = false;
            }
            else
            {
                var lbl = UiFactory.Label("Ext", go.transform, _font, 12, ExtCol, TextAnchor.MiddleCenter);
                lbl.text = "<b>" + Ext(path) + "</b>";
            }

            // "×" badge in the top-right corner.
            var badge = new GameObject("Badge", typeof(RectTransform), typeof(CanvasRenderer), typeof(Image));
            badge.transform.SetParent(go.transform, false);
            var brt = (RectTransform)badge.transform;
            brt.anchorMin = brt.anchorMax = new Vector2(1f, 1f); brt.pivot = new Vector2(1f, 1f);
            brt.sizeDelta = new Vector2(16, 16); brt.anchoredPosition = new Vector2(2, 2);
            badge.GetComponent<Image>().color = BadgeBg;
            var bx = UiFactory.Label("x", badge.transform, _font, 12, Color.white, TextAnchor.MiddleCenter);
            bx.text = "×";

            return rt;
        }

        public void SetAnchor(Vector2 screenPos)
        {
            if (Root != null) Root.position = new Vector3(screenPos.x, screenPos.y, 0f);
        }

        private void Update()
        {
            if (_items.Count == 0) return;
            var mouse = Mouse.current;
            if (mouse == null || !mouse.leftButton.wasPressedThisFrame) return;
            Vector2 p = mouse.position.ReadValue();
            foreach (var it in _items)
                if (Contains(it.rect, p)) { OnRemove?.Invoke(it.path); break; }
        }

        private static string Ext(string p)
        {
            string e = System.IO.Path.GetExtension(p ?? "").TrimStart('.').ToUpperInvariant();
            if (string.IsNullOrEmpty(e)) return "FILE";
            return e.Length > 4 ? e.Substring(0, 4) : e;
        }

        // ScreenSpaceOverlay canvas → world corners are screen pixels.
        private static bool Contains(RectTransform rt, Vector2 sp)
        {
            if (rt == null) return false;
            var c = new Vector3[4]; rt.GetWorldCorners(c);
            return sp.x >= c[0].x && sp.x <= c[2].x && sp.y >= c[0].y && sp.y <= c[2].y;
        }
    }
}

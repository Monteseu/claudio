using UnityEngine;
using UnityEngine.UI;

namespace Claudio.UI
{
    /// <summary>Small helpers for building uGUI elements at runtime (no prefabs / no TMP essentials needed).</summary>
    public static class UiFactory
    {
        public static Font BuiltinFont()
        {
            // Unity 6 ships the legacy runtime font under this name.
            var f = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");
            if (f == null) f = Resources.GetBuiltinResource<Font>("Arial.ttf"); // older fallback
            return f;
        }

        public static GameObject Panel(string name, Transform parent, Color color, Vector2 size)
        {
            var go = new GameObject(name, typeof(RectTransform), typeof(CanvasRenderer), typeof(Image));
            go.transform.SetParent(parent, false);
            var rt = (RectTransform)go.transform;
            rt.sizeDelta = size;
            rt.pivot = new Vector2(0.5f, 0f);
            var img = go.GetComponent<Image>();
            img.color = color;
            img.raycastTarget = false;
            return go;
        }

        /// <summary>Add a dark outline so text stays readable on any background (no panel needed).</summary>
        public static void AddOutline(Text t)
        {
            var o = t.gameObject.AddComponent<UnityEngine.UI.Outline>();
            o.effectColor = new Color(0f, 0f, 0f, 0.9f);
            o.effectDistance = new Vector2(1.6f, -1.6f);
        }

        public static Text Label(string name, Transform parent, Font font, int fontSize, Color color,
                                 TextAnchor anchor = TextAnchor.UpperLeft)
        {
            var go = new GameObject(name, typeof(RectTransform), typeof(CanvasRenderer), typeof(Text));
            go.transform.SetParent(parent, false);
            var rt = (RectTransform)go.transform;
            rt.anchorMin = Vector2.zero; rt.anchorMax = Vector2.one;
            rt.offsetMin = new Vector2(10, 8); rt.offsetMax = new Vector2(-10, -8);
            var t = go.GetComponent<Text>();
            t.font = font;
            t.fontSize = fontSize;
            t.color = color;
            t.alignment = anchor;
            t.horizontalOverflow = HorizontalWrapMode.Wrap;
            t.verticalOverflow = VerticalWrapMode.Overflow;
            t.raycastTarget = false;
            t.supportRichText = true;
            return t;
        }
    }
}

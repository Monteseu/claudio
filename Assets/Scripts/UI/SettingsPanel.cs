using System;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.UI;

namespace Claudio.UI
{
    /// <summary>
    /// Settings card (right-click → Settings): dim backdrop + centered panel with a header,
    /// a masked Gemini API-key field, and a scrollable multiline system-instructions field,
    /// plus Save / Cancel. Editing uses the new Input System (onTextInput + key checks) and
    /// manual click hit-testing. Save raises <see cref="OnSave"/> with (apiKey, systemPrompt).
    /// </summary>
    public class SettingsPanel : MonoBehaviour
    {
        public RectTransform Root { get; private set; }
        public bool IsOpen { get; private set; }
        public Action<string, string> OnSave;

        private const float W = 560f, H = 480f;
        private static readonly Color Backdrop = new Color(0f, 0f, 0f, 0.5f);
        private static readonly Color Card = new Color(0.12f, 0.13f, 0.17f, 1f);
        private static readonly Color Header = new Color(0.16f, 0.17f, 0.23f, 1f);
        private static readonly Color LabelCol = new Color(0.68f, 0.71f, 0.78f, 1f);
        private static readonly Color FieldIdle = new Color(0.16f, 0.17f, 0.22f, 1f);
        private static readonly Color FieldFocus = new Color(0.20f, 0.23f, 0.32f, 1f);
        private static readonly Color Accent = new Color(0.40f, 0.60f, 0.98f, 1f);
        private static readonly Color SaveCol = new Color(0.20f, 0.52f, 0.36f, 1f);
        private static readonly Color SaveHover = new Color(0.26f, 0.62f, 0.44f, 1f);
        private static readonly Color CancelCol = new Color(0.28f, 0.22f, 0.26f, 1f);
        private static readonly Color CancelHover = new Color(0.40f, 0.30f, 0.34f, 1f);

        private class Field
        {
            public RectTransform hit;      // the clickable region (field bg or scroll viewport)
            public Image bg;
            public Image underline;
            public Text label;             // the text element showing the value
            public RectTransform content;  // for multiline scroll
            public ScrollRect scroll;      // for multiline scroll
            public string value = "";
            public bool secret;
            public bool multiline;
            public string placeholder;
        }

        private GameObject _backdrop;
        private Field _api, _prompt, _focus;
        private RectTransform _saveRect, _cancelRect;
        private Image _saveBg, _cancelBg;
        private bool _caretOn;
        private float _caretAt;

        public void Build(Transform canvas, Font font)
        {
            // Dim backdrop (created first → renders behind the card).
            _backdrop = new GameObject("SettingsBackdrop", typeof(RectTransform), typeof(CanvasRenderer), typeof(Image));
            _backdrop.transform.SetParent(canvas, false);
            var brt = (RectTransform)_backdrop.transform;
            brt.anchorMin = Vector2.zero; brt.anchorMax = Vector2.one; brt.offsetMin = Vector2.zero; brt.offsetMax = Vector2.zero;
            var bimg = _backdrop.GetComponent<Image>(); bimg.color = Backdrop; bimg.raycastTarget = true;
            _backdrop.SetActive(false);

            var card = UiFactory.Panel("SettingsCard", canvas, Card, new Vector2(W, H));
            Root = (RectTransform)card.transform;
            Root.pivot = new Vector2(0.5f, 0.5f);

            // Header bar + title
            var head = MakeBox(card.transform, Header, 0, 0, W, 48, new Vector2(0, 1), new Vector2(0, 1));
            var title = UiFactory.Label("Title", head.transform, font, 18, Color.white, TextAnchor.MiddleLeft);
            ((RectTransform)title.transform).offsetMin = new Vector2(20, 0);
            title.text = "<b>Claudio Settings</b>";

            Header2(card.transform, font, "Gemini API Key", 66);
            _api = MakeSingleLine(card.transform, font, 90, "Paste your Gemini API key", secret: true);

            Header2(card.transform, font, "System Instructions (persona)", 146);
            _prompt = MakeMultiline(card.transform, font, 170, H - 170 - 72, "How should Claudio behave?");

            _saveRect = MakeButton(card.transform, font, "Save", W - 24 - 120, H - 56, 120, 40, SaveCol, out _saveBg);
            _cancelRect = MakeButton(card.transform, font, "Cancel", W - 24 - 120 - 12 - 120, H - 56, 120, 40, CancelCol, out _cancelBg);

            card.SetActive(false);
        }

        public void Open(string apiKey, string systemPrompt)
        {
            _api.value = apiKey ?? "";
            _prompt.value = string.IsNullOrWhiteSpace(systemPrompt) ? Claudio.Agent.AgentPrompt.DefaultPersona : systemPrompt;
            _focus = _prompt;
            IsOpen = true;
            if (_backdrop != null) _backdrop.SetActive(true);
            if (Root != null) Root.gameObject.SetActive(true);
            var kb = Keyboard.current;
            if (kb != null) { kb.onTextInput -= OnChar; kb.onTextInput += OnChar; }
            RenderAll();
        }

        public void Close()
        {
            IsOpen = false; _focus = null;
            var kb = Keyboard.current; if (kb != null) kb.onTextInput -= OnChar;
            if (_backdrop != null) _backdrop.SetActive(false);
            if (Root != null) Root.gameObject.SetActive(false);
        }

        private void OnChar(char c)
        {
            if (!IsOpen || _focus == null) return;
            var kb = Keyboard.current;
            if (kb != null && CmdOrCtrl(kb)) return;
            if (c < ' ' || c == 127) return;
            _focus.value += c;
            Render(_focus);
        }

        private void Update()
        {
            if (!IsOpen) return;
            var kb = Keyboard.current; var mouse = Mouse.current;

            // Caret blink.
            if (Time.unscaledTime - _caretAt > 0.5f) { _caretOn = !_caretOn; _caretAt = Time.unscaledTime; if (_focus != null) Render(_focus); }

            if (kb != null && kb.escapeKey.wasPressedThisFrame) { Close(); return; }

            if (mouse != null)
            {
                Vector2 p = mouse.position.ReadValue();
                _saveBg.color = Contains(_saveRect, p) ? SaveHover : SaveCol;
                _cancelBg.color = Contains(_cancelRect, p) ? CancelHover : CancelCol;

                if (mouse.leftButton.wasPressedThisFrame)
                {
                    if (Contains(_saveRect, p)) { DoSave(); return; }
                    if (Contains(_cancelRect, p)) { Close(); return; }
                    if (Contains(_api.hit, p)) SetFocus(_api);
                    else if (Contains(_prompt.hit, p)) SetFocus(_prompt);
                }
            }

            if (kb == null || _focus == null) return;
            if (CmdOrCtrl(kb) && kb.vKey.wasPressedThisFrame)
            {
                string clip = GUIUtility.systemCopyBuffer ?? "";
                if (!_focus.multiline) clip = clip.Replace("\r", " ").Replace("\n", " ");
                _focus.value += clip.Trim(); Render(_focus); return;
            }
            if (kb.backspaceKey.wasPressedThisFrame && _focus.value.Length > 0)
            {
                _focus.value = _focus.value.Substring(0, _focus.value.Length - 1); Render(_focus);
            }
            if (kb.enterKey.wasPressedThisFrame || kb.numpadEnterKey.wasPressedThisFrame)
            {
                if (_focus.multiline) { _focus.value += "\n"; Render(_focus); }
                else SetFocus(_prompt);
            }
        }

        private void SetFocus(Field f) { _focus = f; _caretOn = true; _caretAt = Time.unscaledTime; RenderAll(); }
        private void DoSave() { OnSave?.Invoke(_api.value.Trim(), _prompt.value.Trim()); Close(); }

        private void RenderAll() { Render(_api); Render(_prompt); }

        private void Render(Field f)
        {
            bool focused = _focus == f;
            string caret = focused && _caretOn ? "<color=#6cf>|</color>" : "";
            string shown;
            if (string.IsNullOrEmpty(f.value)) shown = focused ? caret : $"<color=#666>{f.placeholder}</color>";
            else shown = (f.secret ? new string('•', f.value.Length) : f.value) + caret;
            f.label.text = shown;
            if (f.bg != null) f.bg.color = focused ? FieldFocus : FieldIdle;
            if (f.underline != null) f.underline.color = focused ? Accent : new Color(Accent.r, Accent.g, Accent.b, 0.25f);

            if (f.multiline && f.scroll != null)
            {
                float innerW = f.content != null ? f.content.rect.width : W - 80;
                var s = f.label.GetGenerationSettings(new Vector2(innerW, 0f));
                float th = f.label.cachedTextGeneratorForLayout.GetPreferredHeight(f.label.text, s) / f.label.pixelsPerUnit;
                f.content.sizeDelta = new Vector2(0, Mathf.Max(th, 10f));
                Canvas.ForceUpdateCanvases();
                f.scroll.verticalNormalizedPosition = 0f; // keep the caret/newest line in view
            }
        }

        // --- builders ---
        private static GameObject MakeBox(Transform parent, Color color, float x, float top, float w, float h, Vector2 aMin, Vector2 aMax)
        {
            var go = new GameObject("Box", typeof(RectTransform), typeof(CanvasRenderer), typeof(Image));
            go.transform.SetParent(parent, false);
            var rt = (RectTransform)go.transform;
            rt.anchorMin = aMin; rt.anchorMax = aMax; rt.pivot = new Vector2(0, 1);
            rt.sizeDelta = new Vector2(w, h); rt.anchoredPosition = new Vector2(x, -top);
            var img = go.GetComponent<Image>(); img.color = color; img.raycastTarget = false;
            return go;
        }

        private static void Header2(Transform parent, Font font, string text, float top)
        {
            var t = UiFactory.Label("Header", parent, font, 13, LabelCol, TextAnchor.MiddleLeft);
            var rt = (RectTransform)t.transform;
            rt.anchorMin = rt.anchorMax = new Vector2(0, 1); rt.pivot = new Vector2(0, 1);
            rt.sizeDelta = new Vector2(W - 48, 20); rt.anchoredPosition = new Vector2(24, -top);
            t.text = text;
        }

        private Field MakeSingleLine(Transform parent, Font font, float top, string placeholder, bool secret)
        {
            var box = MakeBox(parent, FieldIdle, 24, top, W - 48, 40, new Vector2(0, 1), new Vector2(0, 1));
            var bg = box.GetComponent<Image>(); bg.raycastTarget = true;
            var under = MakeUnderline(box.transform);
            var label = UiFactory.Label("Text", box.transform, font, 16, Color.white, TextAnchor.MiddleLeft);
            return new Field { hit = (RectTransform)box.transform, bg = bg, underline = under, label = label, secret = secret, placeholder = placeholder };
        }

        private Field MakeMultiline(Transform parent, Font font, float top, float height, string placeholder)
        {
            var box = MakeBox(parent, FieldIdle, 24, top, W - 48, height, new Vector2(0, 1), new Vector2(0, 1));
            var bg = box.GetComponent<Image>(); bg.raycastTarget = false;
            var under = MakeUnderline(box.transform);
            var scroll = box.AddComponent<ScrollRect>();

            var vpGo = new GameObject("Viewport", typeof(RectTransform), typeof(CanvasRenderer), typeof(Image), typeof(RectMask2D));
            vpGo.transform.SetParent(box.transform, false);
            var vp = (RectTransform)vpGo.transform;
            vp.anchorMin = Vector2.zero; vp.anchorMax = Vector2.one; vp.offsetMin = new Vector2(10, 8); vp.offsetMax = new Vector2(-10, -8);
            vpGo.GetComponent<Image>().color = new Color(0, 0, 0, 0);

            var contentGo = new GameObject("Content", typeof(RectTransform), typeof(CanvasRenderer), typeof(Text));
            contentGo.transform.SetParent(vpGo.transform, false);
            var content = (RectTransform)contentGo.transform;
            content.anchorMin = new Vector2(0, 1); content.anchorMax = new Vector2(1, 1); content.pivot = new Vector2(0.5f, 1f);
            content.sizeDelta = new Vector2(0, 20);
            var label = contentGo.GetComponent<Text>();
            label.font = font; label.fontSize = 15; label.color = Color.white;
            label.alignment = TextAnchor.UpperLeft; label.horizontalOverflow = HorizontalWrapMode.Wrap;
            label.verticalOverflow = VerticalWrapMode.Overflow; label.supportRichText = true; label.raycastTarget = false;

            scroll.viewport = vp; scroll.content = content; scroll.horizontal = false; scroll.vertical = true;
            scroll.movementType = ScrollRect.MovementType.Clamped; scroll.scrollSensitivity = 22f;

            return new Field { hit = vp, bg = bg, underline = under, label = label, content = content, scroll = scroll, multiline = true, placeholder = placeholder };
        }

        private static Image MakeUnderline(Transform field)
        {
            var go = new GameObject("Underline", typeof(RectTransform), typeof(CanvasRenderer), typeof(Image));
            go.transform.SetParent(field, false);
            var rt = (RectTransform)go.transform;
            rt.anchorMin = new Vector2(0, 0); rt.anchorMax = new Vector2(1, 0); rt.pivot = new Vector2(0.5f, 0);
            rt.sizeDelta = new Vector2(0, 2); rt.anchoredPosition = Vector2.zero;
            var img = go.GetComponent<Image>(); img.raycastTarget = false;
            return img;
        }

        private RectTransform MakeButton(Transform parent, Font font, string text, float x, float top, float w, float h, Color color, out Image bg)
        {
            var box = MakeBox(parent, color, x, top, w, h, new Vector2(0, 1), new Vector2(0, 1));
            bg = box.GetComponent<Image>(); bg.raycastTarget = true;
            var t = UiFactory.Label("Text", box.transform, font, 16, Color.white, TextAnchor.MiddleCenter);
            t.text = text;
            return (RectTransform)box.transform;
        }

        private static bool CmdOrCtrl(Keyboard kb)
            => kb.leftCommandKey.isPressed || kb.rightCommandKey.isPressed || kb.leftCtrlKey.isPressed || kb.rightCtrlKey.isPressed;

        private static bool Contains(RectTransform rt, Vector2 screenPoint)
        {
            if (rt == null) return false;
            var c = new Vector3[4]; rt.GetWorldCorners(c);
            return screenPoint.x >= c[0].x && screenPoint.x <= c[2].x && screenPoint.y >= c[0].y && screenPoint.y <= c[2].y;
        }

        private void OnDisable()
        {
            var kb = Keyboard.current; if (kb != null) kb.onTextInput -= OnChar;
        }
    }
}

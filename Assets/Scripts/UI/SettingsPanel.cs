using System;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.UI;

namespace Claudio.UI
{
    /// <summary>All editable settings, passed between SettingsPanel and AgentManager.</summary>
    public class SettingsData
    {
        public string apiKey, systemPrompt, ttsVoice;
        public float textScale = 1f, petScale = 1f;
        // AI provider: "gemini" (cloud) or "ollama" (local). Null = panel didn't set it (keep current).
        public string provider, ollamaEndpoint, ollamaModel;
        // Audio responses. Nullable so a panel that doesn't expose them leaves the saved value alone.
        public bool? ttsEnabled;
        public float? ttsVolume;
        // Integrations (written into mcpServers by AgentManager). Blank = keep current.
        public string slackToken, notionToken, gcalCreds;
        public string reactiveInterval; // "min-max" seconds for reactive mode (e.g. "15-30")
        public bool gravity;            // pet falls to a surface when dropped
    }

    /// <summary>
    /// Settings card (right-click → Settings): dim backdrop + centered panel with a header,
    /// a masked Gemini API-key field, and a scrollable multiline system-instructions field,
    /// plus Save / Cancel. Editing uses the new Input System (onTextInput + key checks) and
    /// manual click hit-testing. Save raises <see cref="OnSave"/> with (apiKey, systemPrompt).
    /// </summary>
    public class SettingsPanel : MonoBehaviour, ISettingsPanel
    {
        public RectTransform Root { get; private set; }
        public bool IsOpen { get; private set; }
        public Action<SettingsData> OnSave { get; set; }
        public Action<float, float> OnPreview { get; set; }   // live (textScale, petScale)
        public Action OnPickFile { get; set; }                // request an async file pick (result via SetPickedFile)
        public Action<string> OnAuthorizeGcal { get; set; }   // run Google Calendar OAuth with the given creds path
        public Action<string> OnRefreshOllamaModels { get; set; } // unused: this legacy panel has no Ollama model picker

        private const float W = 560f, H = 888f;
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
        private static readonly Color AuthCol = new Color(0.24f, 0.34f, 0.62f, 1f);
        private static readonly Color AuthHover = new Color(0.32f, 0.45f, 0.80f, 1f);

        private class Field
        {
            public RectTransform hit;      // the clickable region (field bg or scroll viewport)
            public Image bg;
            public Image underline;
            public Text label;             // the text element showing the value
            public RectTransform content;  // for multiline scroll
            public ScrollRect scroll;      // for multiline scroll
            public string value = "";
            public int caret;             // insertion index into value
            public bool secret;
            public bool multiline;
            public string placeholder;
        }

        private class Stepper
        {
            public RectTransform minus, plus;
            public Image minusBg, plusBg;
            public Text valueText;
            public float value = 1f, min, max, step;
        }

        private GameObject _backdrop;
        private Field _api, _prompt, _voice, _focus;
        private Field _slack, _notion, _gcal, _reactive;
        private Stepper _textStepper, _petStepper;
        private float _origTextScale = 1f, _origPetScale = 1f;
        private RectTransform _saveRect, _cancelRect, _gcalPickRect, _gcalAuthRect;
        private Image _saveBg, _cancelBg, _gcalPickBg, _gcalAuthBg;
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

            Header2(card.transform, font, "Gemini API Key", 60);
            _api = MakeSingleLine(card.transform, font, 82, "Paste your Gemini API key", secret: true);

            Header2(card.transform, font, "System Instructions (persona)", 130);
            _prompt = MakeMultiline(card.transform, font, 152, 170, "How should Claudio behave?"); // 152..322

            _textStepper = MakeStepper(card.transform, font, "Text size", 336, 0.6f, 2.5f, 0.1f);
            _petStepper = MakeStepper(card.transform, font, "Pet size", 376, 0.3f, 3.0f, 0.1f);

            Header2(card.transform, font, "Speaking voice (macOS ‘say’; blank = default)", 420);
            _voice = MakeSingleLine(card.transform, font, 442, "e.g. Samantha, Daniel, Mónica", secret: false);

            // --- Integrations (written into mcpServers; connect on next launch) ---
            Header2(card.transform, font, "──  Integrations  (apply on next launch)  ──", 498);

            Header2(card.transform, font, "Slack token (xoxp-…)", 516);
            _slack = MakeSingleLine(card.transform, font, 538, "xoxp-…  (blank = keep current)", secret: true);

            Header2(card.transform, font, "Notion integration token (ntn_…)", 584);
            _notion = MakeSingleLine(card.transform, font, 606, "ntn_…  (blank = keep current)", secret: true);

            Header2(card.transform, font, "Google Calendar OAuth credentials (.json)", 652);
            _gcal = MakeSingleLine(card.transform, font, 674, "/path/to/gcp-oauth.keys.json", secret: false);
            _gcalPickRect = MakeButton(card.transform, font, "Choose .json…", 24, 720, 170, 32, FieldIdle, out _gcalPickBg);
            _gcalAuthRect = MakeButton(card.transform, font, "Authorize Google", 24 + 170 + 12, 720, 210, 32, AuthCol, out _gcalAuthBg);

            Header2(card.transform, font, "Reactive mode scan interval (seconds, e.g. 15-30)", 762);
            _reactive = MakeSingleLine(card.transform, font, 784, "15-30", secret: false);

            _saveRect = MakeButton(card.transform, font, "Save", W - 24 - 120, H - 56, 120, 40, SaveCol, out _saveBg);
            _cancelRect = MakeButton(card.transform, font, "Cancel", W - 24 - 120 - 12 - 120, H - 56, 120, 40, CancelCol, out _cancelBg);

            card.SetActive(false);
        }

        public void Open(SettingsData d)
        {
            if (Root != null) Root.position = new Vector3(Screen.width * 0.5f, Screen.height * 0.5f, 0f); // self-center
            _api.value = d.apiKey ?? "";
            _prompt.value = string.IsNullOrWhiteSpace(d.systemPrompt) ? Claudio.Agent.AgentPrompt.DefaultPersona : d.systemPrompt;
            _voice.value = d.ttsVoice ?? "";
            _slack.value = d.slackToken ?? "";
            _notion.value = d.notionToken ?? "";
            _gcal.value = d.gcalCreds ?? "";
            _reactive.value = d.reactiveInterval ?? "";
            _textStepper.value = Mathf.Clamp(d.textScale, _textStepper.min, _textStepper.max);
            _petStepper.value = Mathf.Clamp(d.petScale, _petStepper.min, _petStepper.max);
            _origTextScale = _textStepper.value; _origPetScale = _petStepper.value;
            foreach (var f in new[] { _api, _prompt, _voice, _slack, _notion, _gcal, _reactive }) f.caret = f.value.Length;
            _focus = _prompt;
            IsOpen = true;
            if (_backdrop != null) _backdrop.SetActive(true);
            if (Root != null) Root.gameObject.SetActive(true);
            var kb = Keyboard.current;
            if (kb != null) { kb.onTextInput -= OnChar; kb.onTextInput += OnChar; }
            RenderAll();
        }

        // Cancel / Esc / external hide: revert any live preview to the values at open.
        public void Close()
        {
            if (IsOpen) OnPreview?.Invoke(_origTextScale, _origPetScale);
            CloseInternal();
        }

        private void CloseInternal()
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
            if (!IsPrintable(c)) return; // drop control chars + macOS arrow/function private-use codes
            InsertAtCaret(_focus, c.ToString());
        }

        // Printable text only: excludes control chars, DEL, and the 0xF700–0xF8FF private-use block
        // that macOS uses for arrow/function keys (which would otherwise appear as garbage glyphs).
        private static bool IsPrintable(char c) => c >= (char)32 && c != (char)127 && !(c >= (char)0xF700 && c <= (char)0xF8FF);

        private void InsertAtCaret(Field f, string s)
        {
            if (f == null || string.IsNullOrEmpty(s)) return;
            int c = Mathf.Clamp(f.caret, 0, f.value.Length);
            f.value = f.value.Substring(0, c) + s + f.value.Substring(c);
            f.caret = c + s.Length;
            Render(f);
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
                _gcalPickBg.color = Contains(_gcalPickRect, p) ? FieldFocus : FieldIdle;
                _gcalAuthBg.color = Contains(_gcalAuthRect, p) ? AuthHover : AuthCol;
                StepperHover(_textStepper, p);
                StepperHover(_petStepper, p);

                if (mouse.leftButton.wasPressedThisFrame)
                {
                    if (Contains(_saveRect, p)) { DoSave(); return; }
                    if (Contains(_cancelRect, p)) { Close(); return; }
                    if (Contains(_textStepper.minus, p)) { StepperAdjust(_textStepper, -1); return; }
                    if (Contains(_textStepper.plus, p)) { StepperAdjust(_textStepper, +1); return; }
                    if (Contains(_petStepper.minus, p)) { StepperAdjust(_petStepper, -1); return; }
                    if (Contains(_petStepper.plus, p)) { StepperAdjust(_petStepper, +1); return; }
                    if (Contains(_gcalPickRect, p)) { OnPickFile?.Invoke(); return; }
                    if (Contains(_gcalAuthRect, p)) { OnAuthorizeGcal?.Invoke(_gcal.value.Trim()); return; }
                    if (Contains(_api.hit, p)) FocusAndPlace(_api, p);
                    else if (Contains(_prompt.hit, p)) FocusAndPlace(_prompt, p);
                    else if (Contains(_voice.hit, p)) FocusAndPlace(_voice, p);
                    else if (Contains(_slack.hit, p)) FocusAndPlace(_slack, p);
                    else if (Contains(_notion.hit, p)) FocusAndPlace(_notion, p);
                    else if (Contains(_gcal.hit, p)) FocusAndPlace(_gcal, p);
                    else if (Contains(_reactive.hit, p)) FocusAndPlace(_reactive, p);
                }
            }

            if (kb == null || _focus == null) return;
            var f = _focus;
            bool cmd = CmdOrCtrl(kb);

            if (cmd && kb.vKey.wasPressedThisFrame)
            {
                string clip = GUIUtility.systemCopyBuffer ?? "";
                clip = f.multiline ? clip.Replace("\r", "") : clip.Replace("\r", " ").Replace("\n", " ");
                InsertAtCaret(f, clip);
                return;
            }
            if (kb.backspaceKey.wasPressedThisFrame)
            {
                if (f.caret > 0) { f.value = f.value.Remove(f.caret - 1, 1); f.caret--; Render(f); }
                return;
            }
            if (kb.deleteKey.wasPressedThisFrame)
            {
                if (f.caret < f.value.Length) { f.value = f.value.Remove(f.caret, 1); Render(f); }
                return;
            }
            if (kb.leftArrowKey.wasPressedThisFrame)  { f.caret = cmd ? LineStart(f) : Mathf.Max(0, f.caret - 1); ShowCaret(); Render(f); return; }
            if (kb.rightArrowKey.wasPressedThisFrame) { f.caret = cmd ? LineEnd(f)   : Mathf.Min(f.value.Length, f.caret + 1); ShowCaret(); Render(f); return; }
            if (kb.upArrowKey.wasPressedThisFrame)     { f.caret = CaretLineMove(f, -1); ShowCaret(); Render(f); return; }
            if (kb.downArrowKey.wasPressedThisFrame)   { f.caret = CaretLineMove(f, +1); ShowCaret(); Render(f); return; }
            if (kb.homeKey.wasPressedThisFrame) { f.caret = LineStart(f); ShowCaret(); Render(f); return; }
            if (kb.endKey.wasPressedThisFrame)  { f.caret = LineEnd(f);   ShowCaret(); Render(f); return; }
            if (kb.enterKey.wasPressedThisFrame || kb.numpadEnterKey.wasPressedThisFrame)
            {
                if (f.multiline) InsertAtCaret(f, "\n");
                else SetFocus(_prompt);
            }
        }

        private void ShowCaret() { _caretOn = true; _caretAt = Time.unscaledTime; }
        private void SetFocus(Field f) { _focus = f; f.caret = f.value.Length; _caretOn = true; _caretAt = Time.unscaledTime; RenderAll(); }

        private void FocusAndPlace(Field f, Vector2 screenPos)
        {
            SetFocus(f);
            f.caret = GetCharIndex(f, screenPos);
            Render(f);
        }

        // Start of the logical line (after the previous '\n') containing the caret.
        private static int LineStart(Field f)
        {
            if (f.caret <= 0 || f.value.Length == 0) return 0;
            int nl = f.value.LastIndexOf('\n', Mathf.Min(f.caret - 1, f.value.Length - 1));
            return nl < 0 ? 0 : nl + 1;
        }

        // End of the logical line (before the next '\n') containing the caret.
        private static int LineEnd(Field f)
        {
            if (f.value.Length == 0) return 0;
            int nl = f.value.IndexOf('\n', Mathf.Min(f.caret, f.value.Length));
            return nl < 0 ? f.value.Length : nl;
        }

        // Move the caret up/down one logical line, keeping the column where possible.
        private static int CaretLineMove(Field f, int dir)
        {
            if (string.IsNullOrEmpty(f.value)) return 0;
            int ls = LineStart(f);
            int col = f.caret - ls;
            if (dir < 0)
            {
                if (ls <= 0) return f.caret; // already on the first line
                int prevEnd = ls - 1; // the '\n' ending the previous line
                int prevStart = prevEnd <= 0 ? 0 : f.value.LastIndexOf('\n', prevEnd - 1) + 1;
                return prevStart + Mathf.Min(col, prevEnd - prevStart);
            }
            int le = LineEnd(f);
            if (le >= f.value.Length) return f.caret; // already on the last line
            int nextStart = le + 1;
            int nextEnd = f.value.IndexOf('\n', nextStart);
            if (nextEnd < 0) nextEnd = f.value.Length;
            return nextStart + Mathf.Min(col, nextEnd - nextStart);
        }

        // Map a click to a character index using the text's layout generator (best-effort).
        private int GetCharIndex(Field f, Vector2 screenPos)
        {
            try
            {
                var t = f.label; var rt = t.rectTransform;
                if (!RectTransformUtility.ScreenPointToLocalPointInRectangle(rt, screenPos, null, out Vector2 local))
                    return f.value.Length;
                string val = f.secret ? new string('•', f.value.Length) : f.value;
                var settings = t.GetGenerationSettings(new Vector2(rt.rect.width, 0f));
                var gen = t.cachedTextGeneratorForLayout;
                gen.Populate(val, settings);
                if (gen.lineCount == 0) return 0;
                float ppu = t.pixelsPerUnit;
                Vector2 gp = local * ppu;
                int line = gen.lineCount - 1;
                for (int i = 0; i < gen.lineCount; i++)
                {
                    var li = gen.lines[i];
                    if (gp.y >= li.topY - li.height) { line = i; break; }
                }
                int start = gen.lines[line].startCharIdx;
                int end = (line + 1 < gen.lineCount) ? gen.lines[line + 1].startCharIdx : f.value.Length;
                int idx = end;
                for (int i = start; i < end && i < gen.characters.Count; i++)
                {
                    var ci = gen.characters[i];
                    if (gp.x < ci.cursorPos.x + ci.charWidth * 0.5f) { idx = i; break; }
                }
                return Mathf.Clamp(idx, 0, f.value.Length);
            }
            catch { return f.value.Length; }
        }

        /// <summary>Set the Google Calendar credentials path (called back after an async file pick).</summary>
        public void SetPickedFile(string path)
        {
            if (string.IsNullOrEmpty(path) || _gcal == null) return;
            _gcal.value = path;
            _gcal.caret = _gcal.value.Length;
            if (IsOpen) Render(_gcal);
        }

        // The legacy uGUI panel doesn't render an Ollama model dropdown; provider/model are edited
        // via the UITK panel, the right-click menu toggle, or agentconfig.json. No-op here.
        public void SetOllamaModels(string[] models, string error) { }

        private void DoSave()
        {
            OnSave?.Invoke(new SettingsData
            {
                apiKey = _api.value.Trim(),
                systemPrompt = _prompt.value.Trim(),
                ttsVoice = _voice.value.Trim(),
                textScale = _textStepper.value,
                petScale = _petStepper.value,
                slackToken = _slack.value.Trim(),
                notionToken = _notion.value.Trim(),
                gcalCreds = _gcal.value.Trim(),
                reactiveInterval = _reactive.value.Trim(),
            });
            CloseInternal(); // values applied; do NOT revert
        }

        private void StepperHover(Stepper s, Vector2 p)
        {
            s.minusBg.color = Contains(s.minus, p) ? FieldFocus : FieldIdle;
            s.plusBg.color = Contains(s.plus, p) ? FieldFocus : FieldIdle;
        }

        private void StepperAdjust(Stepper s, int dir)
        {
            float v = (float)(System.Math.Round((s.value + dir * s.step) * 10.0) / 10.0);
            s.value = Mathf.Clamp(v, s.min, s.max);
            RenderStepper(s);
            OnPreview?.Invoke(_textStepper.value, _petStepper.value); // live preview
        }

        private static void RenderStepper(Stepper s)
        {
            if (s?.valueText != null) s.valueText.text = s.value.ToString("0.0") + "×";
        }

        private void RenderAll() { Render(_api); Render(_prompt); Render(_voice); Render(_slack); Render(_notion); Render(_gcal); Render(_reactive); RenderStepper(_textStepper); RenderStepper(_petStepper); }

        private void Render(Field f)
        {
            bool focused = _focus == f;
            // Caret glyph kept at constant width (transparent when blinking off) so text doesn't jitter.
            string caret = focused ? (_caretOn ? "<color=#66ccffff>|</color>" : "<color=#66ccff00>|</color>") : "";
            string shown;
            if (string.IsNullOrEmpty(f.value))
            {
                shown = focused ? caret : $"<color=#666>{f.placeholder}</color>";
            }
            else
            {
                string body = f.secret ? new string('•', f.value.Length) : f.value;
                int c = Mathf.Clamp(f.caret, 0, body.Length);
                shown = body.Substring(0, c) + caret + body.Substring(c);
            }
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
                // Only auto-scroll to the bottom when editing at the end; otherwise stay put so
                // editing the middle of the text doesn't jump the view away from the caret.
                if (f.caret >= f.value.Length) f.scroll.verticalNormalizedPosition = 0f;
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

        private Stepper MakeStepper(Transform parent, Font font, string label, float top, float min, float max, float step)
        {
            Header2(parent, font, label, top);
            var s = new Stepper { min = min, max = max, step = step, value = 1f };
            s.minus = MakeButton(parent, font, "−", W - 24 - 36 - 90 - 36, top - 4, 36, 30, FieldIdle, out s.minusBg);
            var v = UiFactory.Label("val", parent, font, 15, Color.white, TextAnchor.MiddleCenter);
            var vrt = (RectTransform)v.transform;
            vrt.anchorMin = vrt.anchorMax = new Vector2(0, 1); vrt.pivot = new Vector2(0, 1);
            vrt.sizeDelta = new Vector2(90, 30); vrt.anchoredPosition = new Vector2(W - 24 - 36 - 90, -(top - 4));
            s.valueText = v;
            s.plus = MakeButton(parent, font, "+", W - 24 - 36, top - 4, 36, 30, FieldIdle, out s.plusBg);
            return s;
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

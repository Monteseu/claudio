using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UIElements;

namespace Claudio.UI
{
    /// <summary>
    /// Settings panel built with UI Toolkit (runtime). Uses real TextFields (proper caret,
    /// selection, click-to-place, arrow keys), a ScrollView (so it can grow), and Sliders.
    /// Requires a PanelSettings asset at Resources/ClaudioPanelSettings (created in the Editor:
    /// Create → UI Toolkit → Panel Settings Asset, with the default runtime theme).
    /// </summary>
    public class SettingsPanelUITK : MonoBehaviour, ISettingsPanel
    {
        public bool IsOpen { get; private set; }
        public Action<SettingsData> OnSave { get; set; }
        public Action<float, float> OnPreview { get; set; }
        public Action OnPickFile { get; set; }
        public Action<string> OnAuthorizeGcal { get; set; }
        public Action<string> OnRefreshOllamaModels { get; set; }

        private static readonly Color CardBg = new Color(0.12f, 0.13f, 0.17f, 1f);
        private static readonly Color HeaderBg = new Color(0.16f, 0.17f, 0.23f, 1f);
        private static readonly Color LabelCol = new Color(0.68f, 0.71f, 0.78f, 1f);
        private static readonly Color SaveCol = new Color(0.20f, 0.52f, 0.36f, 1f);
        private static readonly Color CancelCol = new Color(0.28f, 0.22f, 0.26f, 1f);
        private static readonly Color AuthCol = new Color(0.24f, 0.34f, 0.62f, 1f);
        private static readonly Color BtnCol = new Color(0.20f, 0.22f, 0.28f, 1f);
        private static readonly Color FieldBg = new Color(0.16f, 0.17f, 0.22f, 1f);
        private static readonly Color FieldBorder = new Color(0.30f, 0.33f, 0.42f, 1f);
        private static readonly Color ScrollThumb = new Color(0.36f, 0.40f, 0.52f, 1f);

        private UIDocument _doc;
        private VisualElement _rootDisplay; // toggled to show/hide everything
        private TextField _api, _prompt, _voice, _slack, _notion, _gcal, _reactive;
        private TextField _ollamaEndpoint;
        private DropdownField _ollamaModel;
        private Label _ollamaNote;
        private Toggle _useOllama;
        private Slider _textScale, _petScale, _ttsVolume;
        private Label _textVal, _petVal, _ttsVolumeVal;
        private Toggle _gravity, _ttsEnabled;
        private VisualElement _ttsVolumeRow;
        private SettingsData _orig = new SettingsData();

        public void Build(Transform canvas, Font font)
        {
            var ps = Resources.Load<PanelSettings>("ClaudioPanelSettings");
            if (ps == null)
            {
                Debug.LogError("[Claudio] UI Toolkit settings need Resources/ClaudioPanelSettings.asset " +
                    "(Create → UI Toolkit → Panel Settings Asset, move it into a Resources folder).");
                return;
            }
            // Build on a dedicated child GameObject, assigning panelSettings while inactive so
            // rootVisualElement is reliably created before we populate it.
            var host = new GameObject("ClaudioSettingsUITK");
            host.transform.SetParent(transform, false);
            host.SetActive(false);
            _doc = host.AddComponent<UIDocument>();
            _doc.panelSettings = ps;
            _doc.sortingOrder = 100f; // render above the uGUI canvas
            host.SetActive(true);
            if (_doc.rootVisualElement == null)
            {
                Debug.LogError("[Claudio] UI Toolkit settings: rootVisualElement is null (PanelSettings/theme issue).");
                return;
            }
            BuildTree();
        }

        private void BuildTree()
        {
            var root = _doc.rootVisualElement;
            root.style.flexGrow = 1;

            // Transparent full-screen layer that just centers the card (no dim overlay → the rest of
            // the screen stays click-through). Picking is disabled so clicks outside the card pass through.
            _rootDisplay = new VisualElement();
            _rootDisplay.style.position = Position.Absolute;
            _rootDisplay.style.left = 0; _rootDisplay.style.right = 0; _rootDisplay.style.top = 0; _rootDisplay.style.bottom = 0;
            _rootDisplay.style.alignItems = Align.Center;
            _rootDisplay.style.justifyContent = Justify.Center;
            _rootDisplay.pickingMode = PickingMode.Ignore;
            _rootDisplay.style.display = DisplayStyle.None;
            root.Add(_rootDisplay);

            var card = new VisualElement();
            card.style.width = 580;
            card.style.maxHeight = Length.Percent(88);
            card.style.backgroundColor = CardBg;
            Round(card, 12);
            card.style.paddingBottom = 14;
            card.style.flexShrink = 0;
            _rootDisplay.Add(card);

            // Header
            var header = new VisualElement();
            header.style.backgroundColor = HeaderBg;
            header.style.paddingTop = 12; header.style.paddingBottom = 12;
            header.style.paddingLeft = 18; header.style.paddingRight = 18;
            header.style.borderTopLeftRadius = 12; header.style.borderTopRightRadius = 12;
            var title = new Label("⋮⋮  Claudio Settings");
            title.style.color = Color.white; title.style.fontSize = 18;
            title.style.unityFontStyleAndWeight = FontStyle.Bold;
            header.Add(title);
            card.Add(header);

            // Drag the card by its header.
            float tx = 0f, ty = 0f;
            Vector2 startPointer = default; float startTx = 0f, startTy = 0f; bool dragging = false;
            header.RegisterCallback<PointerDownEvent>(e =>
            {
                dragging = true; startPointer = (Vector2)e.position; startTx = tx; startTy = ty;
                header.CapturePointer(e.pointerId); e.StopPropagation();
            });
            header.RegisterCallback<PointerMoveEvent>(e =>
            {
                if (!dragging) return;
                tx = startTx + (e.position.x - startPointer.x);
                ty = startTy + (e.position.y - startPointer.y);
                card.style.translate = new Translate(tx, ty);
            });
            header.RegisterCallback<PointerUpEvent>(e =>
            {
                if (!dragging) return;
                dragging = false; header.ReleasePointer(e.pointerId);
            });

            // Scrollable body
            var scroll = new ScrollView(ScrollViewMode.Vertical);
            scroll.style.flexGrow = 1;
            scroll.style.paddingLeft = 18; scroll.style.paddingRight = 12; scroll.style.paddingTop = 8;
            scroll.horizontalScrollerVisibility = ScrollerVisibility.Hidden;
            scroll.verticalScrollerVisibility = ScrollerVisibility.Auto;
            card.Add(scroll);
            StyleScroller(scroll.verticalScroller);

            _api = AddField(scroll, "Gemini API Key", "Paste your Gemini API key", secret: true, multiline: false);

            scroll.Add(SectionHeader("AI Provider"));
            _useOllama = new Toggle("Use local Ollama instead of Gemini");
            _useOllama.style.color = Color.white; _useOllama.style.marginTop = 4; _useOllama.style.marginBottom = 4;
            scroll.Add(_useOllama);
            _ollamaEndpoint = AddField(scroll, "Ollama endpoint", "http://localhost:11434", false, false);

            scroll.Add(FieldLabel("Ollama model (installed models; needs tool + vision support)"));
            var modelRow = new VisualElement();
            modelRow.style.flexDirection = FlexDirection.Row; modelRow.style.alignItems = Align.Center; modelRow.style.marginBottom = 4;
            _ollamaModel = new DropdownField();
            _ollamaModel.choices = new List<string>();
            _ollamaModel.style.flexGrow = 1;
            StyleDropdown(_ollamaModel);
            var refresh = new Button(() => OnRefreshOllamaModels?.Invoke((_ollamaEndpoint.value ?? "").Trim())) { text = "↻" };
            refresh.tooltip = "Reload installed models from the Ollama endpoint";
            refresh.style.backgroundColor = BtnCol; refresh.style.color = Color.white; refresh.style.marginLeft = 6;
            refresh.style.paddingTop = 6; refresh.style.paddingBottom = 6; refresh.style.paddingLeft = 12; refresh.style.paddingRight = 12;
            Round(refresh, 6);
            refresh.style.borderTopWidth = 0; refresh.style.borderBottomWidth = 0; refresh.style.borderLeftWidth = 0; refresh.style.borderRightWidth = 0;
            modelRow.Add(_ollamaModel); modelRow.Add(refresh);
            scroll.Add(modelRow);
            _ollamaNote = new Label("");
            _ollamaNote.style.color = new Color(0.85f, 0.6f, 0.4f, 1f); _ollamaNote.style.fontSize = 11;
            _ollamaNote.style.marginBottom = 10; _ollamaNote.style.whiteSpace = WhiteSpace.Normal;
            _ollamaNote.style.display = DisplayStyle.None;
            scroll.Add(_ollamaNote);

            // Pull the model list as soon as the user opts into Ollama.
            _useOllama.RegisterValueChangedCallback(e => { if (e.newValue) OnRefreshOllamaModels?.Invoke((_ollamaEndpoint.value ?? "").Trim()); });

            _prompt = AddField(scroll, "System Instructions (persona)", "How should Claudio behave?", secret: false, multiline: true);
            _textScale = AddSlider(scroll, "Text size", 0.6f, 2.5f, out _textVal, isText: true);
            _petScale = AddSlider(scroll, "Pet size", 0.3f, 3.0f, out _petVal, isText: false);
            _voice = AddField(scroll, "Speaking voice (macOS ‘say’; blank = default)", "e.g. Samantha, Daniel, Mónica", false, false);

            _ttsEnabled = new Toggle("Speak responses aloud");
            _ttsEnabled.style.color = Color.white; _ttsEnabled.style.marginTop = 4; _ttsEnabled.style.marginBottom = 4;
            scroll.Add(_ttsEnabled);
            scroll.Add(FieldLabel("Voice volume"));
            _ttsVolumeRow = new VisualElement();
            _ttsVolumeRow.style.flexDirection = FlexDirection.Row; _ttsVolumeRow.style.alignItems = Align.Center; _ttsVolumeRow.style.marginBottom = 10;
            _ttsVolume = new Slider(0f, 1f) { value = 1f };
            _ttsVolume.style.flexGrow = 1;
            _ttsVolumeVal = new Label("100%"); _ttsVolumeVal.style.color = Color.white; _ttsVolumeVal.style.width = 48; _ttsVolumeVal.style.unityTextAlign = TextAnchor.MiddleRight;
            _ttsVolume.RegisterValueChangedCallback(e => _ttsVolumeVal.text = Mathf.RoundToInt(e.newValue * 100f) + "%");
            _ttsVolumeRow.Add(_ttsVolume); _ttsVolumeRow.Add(_ttsVolumeVal);
            scroll.Add(_ttsVolumeRow);
            // Volume only matters while speaking is on — disable (grey out) the slider otherwise.
            _ttsEnabled.RegisterValueChangedCallback(e => _ttsVolumeRow.SetEnabled(e.newValue));

            scroll.Add(SectionHeader("Integrations  (apply on next launch)"));
            _slack = AddField(scroll, "Slack token (xoxp-…)", "blank = keep current", secret: true, multiline: false);
            _notion = AddField(scroll, "Notion integration token (ntn_…)", "blank = keep current", secret: true, multiline: false);
            _gcal = AddField(scroll, "Google Calendar OAuth credentials (.json)", "/path/to/gcp-oauth.keys.json", false, false);
            var gRow = new VisualElement(); gRow.style.flexDirection = FlexDirection.Row; gRow.style.marginBottom = 8;
            gRow.Add(MakeButton("Choose .json…", BtnCol, () => OnPickFile?.Invoke()));
            gRow.Add(MakeButton("Authorize Google", AuthCol, () => OnAuthorizeGcal?.Invoke((_gcal.value ?? "").Trim())));
            scroll.Add(gRow);

            scroll.Add(SectionHeader("Behaviour"));
            _reactive = AddField(scroll, "Reactive mode scan interval (seconds, e.g. 15-30)", "15-30", false, false);
            _gravity = new Toggle("Gravity — pet falls to the surface below it when dropped");
            _gravity.style.color = Color.white; _gravity.style.marginTop = 4; _gravity.style.marginBottom = 6;
            scroll.Add(_gravity);

            // Footer: Cancel / Save
            var footer = new VisualElement();
            footer.style.flexDirection = FlexDirection.Row;
            footer.style.justifyContent = Justify.FlexEnd;
            footer.style.paddingLeft = 18; footer.style.paddingRight = 18; footer.style.paddingTop = 10;
            footer.Add(MakeButton("Cancel", CancelCol, Close));
            footer.Add(MakeButton("Save", SaveCol, DoSave));
            card.Add(footer);

            // Esc closes.
            _rootDisplay.RegisterCallback<KeyDownEvent>(e => { if (e.keyCode == KeyCode.Escape) Close(); });
        }

        // --- builders ---
        private TextField AddField(VisualElement parent, string label, string placeholder, bool secret, bool multiline)
        {
            parent.Add(FieldLabel(label));
            var tf = new TextField { isPasswordField = secret, multiline = multiline };
            tf.tooltip = placeholder; // (avoids version-specific placeholder API)
            tf.style.marginBottom = 10;
            if (multiline) tf.style.minHeight = 120;
            StyleInput(tf);
            parent.Add(tf);
            return tf;
        }

        private Slider AddSlider(VisualElement parent, string label, float lo, float hi, out Label valueLabel, bool isText)
        {
            var rowLabel = FieldLabel(label);
            parent.Add(rowLabel);
            var row = new VisualElement(); row.style.flexDirection = FlexDirection.Row; row.style.alignItems = Align.Center; row.style.marginBottom = 10;
            var s = new Slider(lo, hi) { value = 1f };
            s.style.flexGrow = 1;
            var val = new Label("1.0×"); val.style.color = Color.white; val.style.width = 48; val.style.unityTextAlign = TextAnchor.MiddleRight;
            valueLabel = val;
            var capturedVal = val;
            s.RegisterValueChangedCallback(evt =>
            {
                capturedVal.text = evt.newValue.ToString("0.0") + "×";
                OnPreview?.Invoke(_textScale.value, _petScale.value);
            });
            row.Add(s); row.Add(val);
            parent.Add(row);
            return s;
        }

        private static Label FieldLabel(string text)
        {
            var l = new Label(text);
            l.style.color = LabelCol; l.style.fontSize = 12; l.style.marginBottom = 3; l.style.marginTop = 4;
            l.style.whiteSpace = WhiteSpace.Normal;
            return l;
        }

        private static Label SectionHeader(string text)
        {
            var l = new Label("──  " + text + "  ──");
            l.style.color = new Color(0.5f, 0.55f, 0.65f, 1f);
            l.style.fontSize = 12; l.style.marginTop = 12; l.style.marginBottom = 4;
            l.style.unityTextAlign = TextAnchor.MiddleCenter;
            return l;
        }

        private Button MakeButton(string text, Color bg, Action onClick)
        {
            var b = new Button(onClick) { text = text };
            b.style.backgroundColor = bg;
            b.style.color = Color.white;
            b.style.paddingTop = 8; b.style.paddingBottom = 8; b.style.paddingLeft = 16; b.style.paddingRight = 16;
            b.style.marginLeft = 8;
            Round(b, 6);
            b.style.borderTopWidth = 0; b.style.borderBottomWidth = 0; b.style.borderLeftWidth = 0; b.style.borderRightWidth = 0;
            return b;
        }

        private static void Round(VisualElement e, float r)
        {
            e.style.borderTopLeftRadius = r; e.style.borderTopRightRadius = r;
            e.style.borderBottomLeftRadius = r; e.style.borderBottomRightRadius = r;
        }

        // The default theme gives TextFields a light background; restyle the inner input element to
        // match the dark card (dark bg + white text) so the text is actually readable.
        private static void StyleInput(TextField tf)
        {
            tf.style.color = Color.white;
            var input = tf.Q(className: "unity-base-text-field__input") ?? tf.Q("unity-text-input");
            if (input == null) return;
            input.style.backgroundColor = FieldBg;
            input.style.color = Color.white;
            Round(input, 6);
            SetBorder(input, FieldBorder, 1);
            input.style.paddingLeft = 8; input.style.paddingRight = 8;
            input.style.paddingTop = 6; input.style.paddingBottom = 6;
            input.style.whiteSpace = WhiteSpace.Normal; // wrap multiline
        }

        // Match the DropdownField's input area to the dark card (default theme renders it light).
        private static void StyleDropdown(DropdownField dd)
        {
            dd.style.color = Color.white;
            var input = dd.Q(className: "unity-base-popup-field__input") ?? dd.Q(className: "unity-base-field__input");
            if (input == null) return;
            input.style.backgroundColor = FieldBg;
            input.style.color = Color.white;
            Round(input, 6);
            SetBorder(input, FieldBorder, 1);
            input.style.paddingLeft = 8; input.style.paddingRight = 8;
            input.style.paddingTop = 6; input.style.paddingBottom = 6;
            var text = dd.Q<TextElement>(className: "unity-base-popup-field__text");
            if (text != null) text.style.color = Color.white;
        }

        private static void SetBorder(VisualElement e, Color c, float w)
        {
            e.style.borderTopColor = c; e.style.borderBottomColor = c; e.style.borderLeftColor = c; e.style.borderRightColor = c;
            e.style.borderTopWidth = w; e.style.borderBottomWidth = w; e.style.borderLeftWidth = w; e.style.borderRightWidth = w;
        }

        // A slimmer, rounded, button-less scrollbar.
        private static void StyleScroller(Scroller vs)
        {
            if (vs == null) return;
            vs.style.width = 12;
            if (vs.lowButton != null) vs.lowButton.style.display = DisplayStyle.None;
            if (vs.highButton != null) vs.highButton.style.display = DisplayStyle.None;
            if (vs.slider != null) vs.slider.style.backgroundColor = Color.clear;

            var tracker = vs.Q(className: "unity-base-slider__tracker");
            if (tracker != null) { tracker.style.backgroundColor = Color.clear; SetBorder(tracker, Color.clear, 0); }

            var dragger = vs.Q(className: "unity-base-slider__dragger");
            if (dragger != null)
            {
                dragger.style.backgroundColor = ScrollThumb;
                dragger.style.width = 8;
                dragger.style.marginLeft = 2; dragger.style.marginRight = 2;
                Round(dragger, 4);
                SetBorder(dragger, Color.clear, 0);
            }
        }

        // --- ISettingsPanel ---
        public void Open(SettingsData d)
        {
            _orig = d ?? new SettingsData();
            _api.value = d.apiKey ?? "";
            _useOllama.value = string.Equals(d.provider, "ollama", StringComparison.OrdinalIgnoreCase);
            _ollamaEndpoint.value = d.ollamaEndpoint ?? "";
            // Seed the dropdown with the saved model so it's selectable even before the live list arrives.
            string savedModel = d.ollamaModel ?? "";
            _ollamaModel.choices = string.IsNullOrEmpty(savedModel) ? new List<string>() : new List<string> { savedModel };
            _ollamaModel.value = savedModel;
            if (_ollamaNote != null) _ollamaNote.style.display = DisplayStyle.None;
            OnRefreshOllamaModels?.Invoke((_ollamaEndpoint.value ?? "").Trim()); // populate from the server
            _prompt.value = string.IsNullOrWhiteSpace(d.systemPrompt) ? Claudio.Agent.AgentPrompt.DefaultPersona : d.systemPrompt;
            _voice.value = d.ttsVoice ?? "";
            _ttsEnabled.value = d.ttsEnabled ?? true;
            _ttsVolume.value = Mathf.Clamp01(d.ttsVolume ?? 1f);
            _ttsVolumeVal.text = Mathf.RoundToInt(_ttsVolume.value * 100f) + "%";
            _ttsVolumeRow.SetEnabled(_ttsEnabled.value);
            _slack.value = d.slackToken ?? "";
            _notion.value = d.notionToken ?? "";
            _gcal.value = d.gcalCreds ?? "";
            _reactive.value = d.reactiveInterval ?? "";
            _gravity.value = d.gravity;
            _textScale.value = Mathf.Clamp(d.textScale, 0.6f, 2.5f);
            _petScale.value = Mathf.Clamp(d.petScale, 0.3f, 3.0f);
            _textVal.text = _textScale.value.ToString("0.0") + "×";
            _petVal.text = _petScale.value.ToString("0.0") + "×";

            IsOpen = true;
            if (_rootDisplay != null) _rootDisplay.style.display = DisplayStyle.Flex;
            _prompt?.Focus();
        }

        public void Close()
        {
            if (IsOpen) OnPreview?.Invoke(_orig.textScale, _orig.petScale); // revert live preview
            CloseInternal();
        }

        private void CloseInternal()
        {
            IsOpen = false;
            if (_rootDisplay != null) _rootDisplay.style.display = DisplayStyle.None;
        }

        public void SetPickedFile(string path)
        {
            if (!string.IsNullOrEmpty(path) && _gcal != null) _gcal.value = path;
        }

        // Async result of OnRefreshOllamaModels: repopulate the dropdown, preserving the current
        // selection (and keeping a saved-but-not-installed model selectable so Save never loses it).
        public void SetOllamaModels(string[] models, string error)
        {
            if (_ollamaModel == null) return;
            string keep = _ollamaModel.value;
            var list = new List<string>(models ?? Array.Empty<string>());
            if (!string.IsNullOrEmpty(keep) && !list.Contains(keep)) list.Insert(0, keep);
            _ollamaModel.choices = list;
            if (!string.IsNullOrEmpty(keep)) _ollamaModel.value = keep;
            else if (list.Count > 0) _ollamaModel.value = list[0];

            if (_ollamaNote == null) return;
            if (!string.IsNullOrEmpty(error))
            { _ollamaNote.text = error; _ollamaNote.style.display = DisplayStyle.Flex; }
            else if (list.Count == 0)
            { _ollamaNote.text = "No models installed. Run e.g. `ollama pull qwen2.5vl`."; _ollamaNote.style.display = DisplayStyle.Flex; }
            else _ollamaNote.style.display = DisplayStyle.None;
        }

        private void DoSave()
        {
            OnSave?.Invoke(new SettingsData
            {
                apiKey = (_api.value ?? "").Trim(),
                provider = _useOllama.value ? "ollama" : "gemini",
                ollamaEndpoint = (_ollamaEndpoint.value ?? "").Trim(),
                ollamaModel = (_ollamaModel.value ?? "").Trim(),
                ttsEnabled = _ttsEnabled.value,
                ttsVolume = _ttsVolume.value,
                systemPrompt = (_prompt.value ?? "").Trim(),
                ttsVoice = (_voice.value ?? "").Trim(),
                textScale = _textScale.value,
                petScale = _petScale.value,
                slackToken = (_slack.value ?? "").Trim(),
                notionToken = (_notion.value ?? "").Trim(),
                gcalCreds = (_gcal.value ?? "").Trim(),
                reactiveInterval = (_reactive.value ?? "").Trim(),
                gravity = _gravity.value,
            });
            CloseInternal(); // applied; don't revert
        }
    }
}

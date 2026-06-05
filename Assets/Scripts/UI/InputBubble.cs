using System;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.UI;

namespace Claudio.UI
{
    /// <summary>
    /// A prompt-entry bubble above the pet's head. Uses the new Input System's
    /// onTextInput event for typing (uGUI InputField's legacy text path is unreliable
    /// when only the new Input System is active), so it works as a lightweight custom
    /// text field. Enter submits, Esc cancels.
    /// </summary>
    public class InputBubble : MonoBehaviour
    {
        public RectTransform Root { get; private set; }
        public Action<string> OnSubmit;
        public Action OnCancel;

        private Text _label;
        private string _text = "";
        private bool _active;
        private bool _secret;
        private string _placeholder = DefaultPlaceholder;
        private const string DefaultPlaceholder = "Ask me to do something…";

        public bool IsActive => _active;
        private const int BaseFontSize = 20;

        public void SetFontScale(float scale)
        {
            if (_label != null) { _label.fontSize = Mathf.Max(8, Mathf.RoundToInt(BaseFontSize * scale)); Render(); }
        }

        public void Build(Transform canvas, Font font)
        {
            var panel = UiFactory.Panel("InputBubble", canvas, new Color(0, 0, 0, 0), new Vector2(420, 56));
            Root = (RectTransform)panel.transform;
            _label = UiFactory.Label("Text", panel.transform, font, 20, Color.white, TextAnchor.MiddleCenter);
            UiFactory.AddOutline(_label);
            panel.SetActive(false);
        }

        public void Show(string placeholder = null, bool secret = false)
        {
            _active = true;
            _text = "";
            _secret = secret;
            _placeholder = string.IsNullOrEmpty(placeholder) ? DefaultPlaceholder : placeholder;
            if (Root != null) Root.gameObject.SetActive(true);
            var kb = Keyboard.current;
            if (kb != null) { kb.onTextInput -= OnChar; kb.onTextInput += OnChar; }
            Render();
        }

        public void Toggle()
        {
            if (_active) { Hide(); OnCancel?.Invoke(); }
            else Show();
        }

        public void Hide()
        {
            _active = false;
            var kb = Keyboard.current;
            if (kb != null) kb.onTextInput -= OnChar;
            if (Root != null) Root.gameObject.SetActive(false);
        }

        private void OnChar(char c)
        {
            if (!_active) return;
            var kb = Keyboard.current;
            if (kb != null && CmdOrCtrlHeld(kb)) return; // ignore shortcut chars (e.g. the 'v' from Cmd+V)
            if (c < ' ') return;          // ignore control chars (handled via key checks)
            if (c == 127) return;          // delete
            _text += c;
            Render();
        }

        private static bool CmdOrCtrlHeld(Keyboard kb)
            => kb.leftCommandKey.isPressed || kb.rightCommandKey.isPressed
            || kb.leftCtrlKey.isPressed || kb.rightCtrlKey.isPressed;

        private void Render()
        {
            if (_label == null) return;
            if (string.IsNullOrEmpty(_text))
                _label.text = $"<color=#888>{_placeholder}</color>";
            else
            {
                string shown = _secret ? new string('•', _text.Length) : _text;
                _label.text = shown + "<color=#9ad>|</color>";
            }
        }

        private void Update()
        {
            if (!_active) return;
            var kb = Keyboard.current;
            if (kb == null) return;

            // Paste (Cmd+V / Ctrl+V): the OS doesn't deliver clipboard text to our custom
            // field, so read it from the system clipboard ourselves.
            if (CmdOrCtrlHeld(kb) && kb.vKey.wasPressedThisFrame)
            {
                string clip = GUIUtility.systemCopyBuffer ?? "";
                _text += clip.Replace("\r", " ").Replace("\n", " ").Trim();
                Render();
                return;
            }

            if (kb.backspaceKey.wasPressedThisFrame && _text.Length > 0)
            {
                _text = _text.Substring(0, _text.Length - 1);
                Render();
            }
            if (kb.escapeKey.wasPressedThisFrame)
            {
                Hide();
                OnCancel?.Invoke();
                return;
            }
            if (kb.enterKey.wasPressedThisFrame || kb.numpadEnterKey.wasPressedThisFrame)
            {
                string t = _text.Trim();
                Hide();
                if (t.Length > 0) OnSubmit?.Invoke(t);
            }
        }

        private void OnDisable()
        {
            var kb = Keyboard.current;
            if (kb != null) kb.onTextInput -= OnChar;
        }
    }
}

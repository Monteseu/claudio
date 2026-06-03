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
        private const string Placeholder = "Ask me to do something…";

        public bool IsActive => _active;

        public void Build(Transform canvas, Font font)
        {
            var panel = UiFactory.Panel("InputBubble", canvas, new Color(0.12f, 0.13f, 0.18f, 0.95f), new Vector2(320, 56));
            Root = (RectTransform)panel.transform;
            _label = UiFactory.Label("Text", panel.transform, font, 16, Color.white, TextAnchor.MiddleLeft);
            panel.SetActive(false);
        }

        public void Show()
        {
            _active = true;
            _text = "";
            if (Root != null) Root.gameObject.SetActive(true);
            var kb = Keyboard.current;
            if (kb != null) { kb.onTextInput -= OnChar; kb.onTextInput += OnChar; }
            Render();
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
            if (c < ' ') return;          // ignore control chars (handled via key checks)
            if (c == 127) return;          // delete
            _text += c;
            Render();
        }

        private void Render()
        {
            if (_label == null) return;
            if (string.IsNullOrEmpty(_text))
                _label.text = $"<color=#888>{Placeholder}</color>";
            else
                _label.text = _text + "<color=#9ad>|</color>";
        }

        private void Update()
        {
            if (!_active) return;
            var kb = Keyboard.current;
            if (kb == null) return;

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

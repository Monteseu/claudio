using System;
using UnityEngine;
using UnityEngine.InputSystem;

namespace Claudio.UI
{
    /// <summary>
    /// Distinguishes the pet's pointer gestures (new Input System):
    ///   • left tap  (down+up, little movement)      -> OnTap   (open prompt)
    ///   • left double-tap                            -> OnDoubleClick (abort)
    ///   • right click                                -> OnRightClick (show/hide)
    /// Left-drag is intentionally ignored here — moving the window is handled by
    /// UniWindowController's drag-move handle. Model rotation is dropped.
    ///
    /// In a transparent build the window is click-through except on the pet, so any
    /// pointer event we receive is already on the pet. In the Editor we raycast to be
    /// precise (falls back to "treat as pet" when no collider is present).
    /// </summary>
    public class PetInteractionController : MonoBehaviour
    {
        public Camera cam;
        public float dragThresholdPx = 8f;
        public float tapMaxDuration = 0.4f;
        public float doubleClickWindow = 0.3f;

        public Action OnTap;
        public Action OnDoubleClick;
        public Action OnRightClick;

        private bool _down;
        private Vector2 _downPos;
        private float _downTime;
        private bool _moved;

        private int _pendingTaps;
        private float _lastTapTime;

        private void Awake() { if (cam == null) cam = Camera.main; }

        private void Update()
        {
            var mouse = Mouse.current;
            if (mouse == null) return;
            Vector2 pos = mouse.position.ReadValue();

            if (mouse.leftButton.wasPressedThisFrame)
            {
                _down = true; _downPos = pos; _downTime = Time.unscaledTime; _moved = false;
            }
            if (_down && (pos - _downPos).magnitude > dragThresholdPx) _moved = true;

            if (mouse.leftButton.wasReleasedThisFrame && _down)
            {
                _down = false;
                float dur = Time.unscaledTime - _downTime;
                if (!_moved && dur <= tapMaxDuration && IsOverPet(pos))
                {
                    if (Time.unscaledTime - _lastTapTime <= doubleClickWindow)
                    {
                        _pendingTaps = 0;
                        OnDoubleClick?.Invoke();
                    }
                    else
                    {
                        _pendingTaps = 1;
                        _lastTapTime = Time.unscaledTime;
                    }
                }
            }

            // Resolve a single tap once the double-click window passes.
            if (_pendingTaps == 1 && Time.unscaledTime - _lastTapTime > doubleClickWindow)
            {
                _pendingTaps = 0;
                OnTap?.Invoke();
            }

            if (mouse.rightButton.wasPressedThisFrame && IsOverPet(pos))
                OnRightClick?.Invoke();
        }

        private bool IsOverPet(Vector2 screenPos)
        {
            if (cam == null) cam = Camera.main;
            if (cam == null) return true;
            if (Physics.Raycast(cam.ScreenPointToRay(screenPos), out var hit, 1000f))
                return hit.transform == transform || hit.transform.IsChildOf(transform);
            return true; // no collider hit — assume pet (click-through filtered it in builds)
        }
    }
}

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

        /// <summary>True while the left button is held and the pointer has moved (i.e. dragging the pet).</summary>
        public bool IsDragging => _down && _moved;

        /// <summary>When this returns true at press time, the click is not treated as a pet tap
        /// (e.g. while a context menu is open and consuming the click itself).</summary>
        public Func<bool> BlockTaps;

        private bool _down;
        private bool _blockedGesture;
        private Vector2 _downPos;
        private float _downTime;
        private bool _moved;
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
                _blockedGesture = BlockTaps != null && BlockTaps();
            }
            if (_down && (pos - _downPos).magnitude > dragThresholdPx) _moved = true;

            if (mouse.leftButton.wasReleasedThisFrame && _down)
            {
                _down = false;
                float dur = Time.unscaledTime - _downTime;
                if (!_blockedGesture && !_moved && dur <= tapMaxDuration && IsOverPet(pos))
                {
                    float now = Time.unscaledTime;
                    if (now - _lastTapTime <= doubleClickWindow)
                    {
                        _lastTapTime = 0f;
                        OnDoubleClick?.Invoke();   // double-click → abort
                    }
                    else
                    {
                        _lastTapTime = now;
                        OnTap?.Invoke();           // fire immediately — no waiting on the double-click window
                    }
                }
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

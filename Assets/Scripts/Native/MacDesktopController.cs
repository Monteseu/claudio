using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using UnityEngine;

namespace Claudio.Native
{
    /// <summary>
    /// macOS implementation of <see cref="IDesktopController"/> backed by
    /// ClaudioNative.bundle. Handles the screenshot-pixel -> global-point mapping
    /// (dividing by the per-display Retina scale and adding the display origin).
    /// </summary>
    public class MacDesktopController : IDesktopController
    {
        private List<DisplayInfo> _displays = new List<DisplayInfo>();

        public bool IsSupported =>
            Application.platform == RuntimePlatform.OSXPlayer ||
            Application.platform == RuntimePlatform.OSXEditor;

        public MacDesktopController()
        {
            if (IsSupported) RefreshDisplays();
        }

        // --- Permissions ---
        public bool HasScreenPermission => Safe(() => NativeBindings.Claudio_HasScreenPermission(), false);
        public bool HasAccessibilityPermission => Safe(() => NativeBindings.Claudio_HasAccessibilityPermission(), false);
        public void RequestScreenPermission() => SafeVoid(() => NativeBindings.Claudio_RequestScreenPermission());
        public void RequestAccessibilityPermission() => SafeVoid(() => NativeBindings.Claudio_RequestAccessibilityPermission());

        // --- Displays ---
        public List<DisplayInfo> GetDisplays()
        {
            RefreshDisplays();
            return _displays;
        }

        private void RefreshDisplays()
        {
            _displays = new List<DisplayInfo>();
            try
            {
                int count = NativeBindings.Claudio_GetDisplayCount();
                for (int i = 0; i < count; i++)
                {
                    NativeBindings.Claudio_GetDisplayBounds(i, out double x, out double y, out double w, out double h);
                    _displays.Add(new DisplayInfo { index = i, x = x, y = y, w = w, h = h, scale = 1f });
                }
            }
            catch (Exception e) { Debug.LogWarning($"[Claudio] RefreshDisplays failed: {e.Message}"); }
        }

        private DisplayInfo DisplayOrDefault(int index)
        {
            if (index >= 0 && index < _displays.Count) return _displays[index];
            return new DisplayInfo { index = 0, x = 0, y = 0, w = 0, h = 0, scale = 1f };
        }

        // --- Capture ---
        public ScreenCapture CaptureScreen(int displayIndex = 0)
        {
            var cap = new ScreenCapture { displayIndex = displayIndex };
            try
            {
                IntPtr ptr = NativeBindings.Claudio_CaptureDisplay(displayIndex, out int len, out int wpx, out int hpx, out float scale);
                if (ptr == IntPtr.Zero || len <= 0) return cap;
                cap.png = new byte[len];
                Marshal.Copy(ptr, cap.png, 0, len);
                NativeBindings.Claudio_FreeBuffer(ptr);
                cap.widthPx = wpx;
                cap.heightPx = hpx;
                cap.scale = scale > 0 ? scale : 1f;

                // Cache the scale on the matching display and record its origin.
                var d = DisplayOrDefault(displayIndex);
                cap.originX = d.x;
                cap.originY = d.y;
                if (displayIndex >= 0 && displayIndex < _displays.Count)
                {
                    var upd = _displays[displayIndex];
                    upd.scale = cap.scale;
                    _displays[displayIndex] = upd;
                }
            }
            catch (Exception e) { Debug.LogError($"[Claudio] CaptureScreen failed: {e.Message}"); }
            return cap;
        }

        public ScreenCapture CaptureWindow(long windowId)
        {
            var cap = new ScreenCapture { displayIndex = -1 };
            try
            {
                IntPtr ptr = NativeBindings.Claudio_CaptureWindow(windowId, out int len, out int wpx, out int hpx,
                    out float scale, out double ox, out double oy);
                if (ptr == IntPtr.Zero || len <= 0) return cap;
                cap.png = new byte[len];
                Marshal.Copy(ptr, cap.png, 0, len);
                NativeBindings.Claudio_FreeBuffer(ptr);
                cap.widthPx = wpx;
                cap.heightPx = hpx;
                cap.scale = scale > 0 ? scale : 1f;
                cap.originX = ox;
                cap.originY = oy;
            }
            catch (Exception e) { Debug.LogError($"[Claudio] CaptureWindow failed: {e.Message}"); }
            return cap;
        }

        // --- Windows ---
        public List<WindowInfo> ListWindows()
        {
            var result = new List<WindowInfo>();
            try
            {
                IntPtr ptr = NativeBindings.Claudio_ListWindows();
                if (ptr == IntPtr.Zero) return result;
                string json = Marshal.PtrToStringUTF8(ptr);
                NativeBindings.Claudio_FreeString(ptr);
                if (string.IsNullOrEmpty(json)) return result;

                var wrapped = "{\"items\":" + json + "}";
                var list = JsonUtility.FromJson<WindowListDTO>(wrapped);
                if (list?.items != null) result.AddRange(list.items);
            }
            catch (Exception e) { Debug.LogWarning($"[Claudio] ListWindows failed: {e.Message}"); }
            return result;
        }

        public bool SetWindowBounds(long pid, int windowIndex, double x, double y, double w, double h)
            => Safe(() => NativeBindings.Claudio_SetWindowBounds(pid, windowIndex, x, y, w, h), false);

        public bool FocusApp(long pid) => Safe(() => NativeBindings.Claudio_FocusApp(pid), false);
        public bool QuitApp(long pid) => Safe(() => NativeBindings.Claudio_QuitApp(pid), false);

        public string GetUIElements(long pid) => Safe(() =>
        {
            IntPtr ptr = NativeBindings.Claudio_GetUIElements(pid);
            if (ptr == IntPtr.Zero) return "[]";
            string s = Marshal.PtrToStringUTF8(ptr);
            NativeBindings.Claudio_FreeString(ptr);
            return string.IsNullOrEmpty(s) ? "[]" : s;
        }, "[]");
        public bool PressElement(int elementId) => Safe(() => NativeBindings.Claudio_PressElement(elementId), false);
        public bool SetElementText(int elementId, string text) => Safe(() => NativeBindings.Claudio_SetElementValue(elementId, text ?? ""), false);

        // Launch/activate an app via `open -a`. Reliable and needs no Accessibility permission.
        public void OpenApp(string appName) => SafeVoid(() =>
        {
            if (string.IsNullOrWhiteSpace(appName)) return;
            var psi = new System.Diagnostics.ProcessStartInfo("/usr/bin/open")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("-a");
            psi.ArgumentList.Add(appName);
            System.Diagnostics.Process.Start(psi);
        });

        // --- Input (coordinates are global points; conversion happens in the tool layer) ---
        public void MouseMove(double x, double y) => SafeVoid(() => NativeBindings.Claudio_MouseMove(x, y));
        public void Click(double x, double y, int button = 0, int clickCount = 1)
            => SafeVoid(() => NativeBindings.Claudio_MouseClick(x, y, button, clickCount));
        public void Drag(double x1, double y1, double x2, double y2, int button = 0)
            => SafeVoid(() => NativeBindings.Claudio_MouseDrag(x1, y1, x2, y2, button));
        public void Scroll(double x, double y, int dx, int dy)
            => SafeVoid(() => NativeBindings.Claudio_Scroll(x, y, dx, dy));

        public void TypeText(string text) => SafeVoid(() => NativeBindings.Claudio_TypeText(text ?? ""));
        public void PressKeys(string combo) => SafeVoid(() => NativeBindings.Claudio_PressKeys(combo ?? ""));

        // Speak via the macOS `say` command. Runs detached so it doesn't block the pet.
        public void Speak(string text) => SafeVoid(() =>
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            var psi = new System.Diagnostics.ProcessStartInfo("/usr/bin/say")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add(text);
            System.Diagnostics.Process.Start(psi);
        });

        // --- Menu bar + hotkey ---
        public void EnableDragWhenUnfocused() => SafeVoid(() => NativeBindings.Claudio_EnableDragWhenUnfocused());
        public void SetWindowDragEnabled(bool enabled) => SafeVoid(() => NativeBindings.Claudio_SetWindowDragEnabled(enabled));
        public void InstallStatusItem() => SafeVoid(() => NativeBindings.Claudio_InstallStatusItem());
        public void RemoveStatusItem() => SafeVoid(() => NativeBindings.Claudio_RemoveStatusItem());
        public void InstallHotkey() => SafeVoid(() => NativeBindings.Claudio_InstallHotkey());
        public bool ConsumeToggleRequest() => Safe(() => NativeBindings.Claudio_ConsumeToggleRequest(), false);

        // --- Helpers: never let a native failure crash the pet ---
        private static T Safe<T>(Func<T> fn, T fallback)
        {
            try { return fn(); }
            catch (Exception e) { Debug.LogWarning($"[Claudio] native call failed: {e.Message}"); return fallback; }
        }

        private static void SafeVoid(Action fn)
        {
            try { fn(); }
            catch (Exception e) { Debug.LogWarning($"[Claudio] native call failed: {e.Message}"); }
        }

        [Serializable] private class WindowListDTO { public WindowInfo[] items; }
    }
}

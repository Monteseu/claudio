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

        public string ReadClipboard() => Safe(() => UnityEngine.GUIUtility.systemCopyBuffer ?? "", "");
        public void WriteClipboard(string text) => SafeVoid(() => UnityEngine.GUIUtility.systemCopyBuffer = text ?? "");
        public void OpenPath(string path) => SafeVoid(() =>
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            var psi = new System.Diagnostics.ProcessStartInfo("/usr/bin/open") { UseShellExecute = false, CreateNoWindow = true };
            psi.ArgumentList.Add(path);
            System.Diagnostics.Process.Start(psi);
        });

        // Native folder chooser via osascript (no extra permission, no native bundle change).
        // Returns the selected POSIX path, or "" if the user cancelled.
        public string PickFolder(string prompt) => Safe(() =>
        {
            string p = (prompt ?? "Select a folder").Replace("\"", "'");
            var psi = new System.Diagnostics.ProcessStartInfo("/usr/bin/osascript")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("-e");
            psi.ArgumentList.Add($"POSIX path of (choose folder with prompt \"{p}\")");
            var proc = System.Diagnostics.Process.Start(psi);
            string outp = proc.StandardOutput.ReadToEnd();
            proc.WaitForExit(120000);
            return (outp ?? "").Trim(); // empty when the user cancels (osascript errors to stderr)
        }, "");

        // Native multi-file chooser via osascript. Returns POSIX paths; empty if cancelled.
        public string[] PickFiles(string prompt) => Safe(() =>
        {
            string p = (prompt ?? "Select files").Replace("\"", "'");
            string script =
                "set theFiles to choose file with prompt \"" + p + "\" with multiple selections allowed\n" +
                "set out to \"\"\n" +
                "repeat with f in theFiles\n" +
                "set out to out & (POSIX path of f) & linefeed\n" +
                "end repeat\n" +
                "return out";
            var psi = new System.Diagnostics.ProcessStartInfo("/usr/bin/osascript")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("-e");
            psi.ArgumentList.Add(script);
            var proc = System.Diagnostics.Process.Start(psi);
            string outp = proc.StandardOutput.ReadToEnd();
            proc.WaitForExit(120000);
            if (string.IsNullOrWhiteSpace(outp)) return Array.Empty<string>();
            var list = new List<string>();
            foreach (var line in outp.Split('\n')) { var t = line.Trim(); if (t.Length > 0) list.Add(t); }
            return list.ToArray();
        }, Array.Empty<string>());

        // Native text-input dialog. Returns the entered text, or "" if cancelled.
        public string PromptText(string title, string defaultAnswer) => Safe(() =>
        {
            string t = (title ?? "Enter text").Replace("\"", "'");
            string d = (defaultAnswer ?? "").Replace("\"", "'");
            string script = $"text returned of (display dialog \"{t}\" default answer \"{d}\")";
            var psi = new System.Diagnostics.ProcessStartInfo("/usr/bin/osascript")
            {
                UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true,
            };
            psi.ArgumentList.Add("-e"); psi.ArgumentList.Add(script);
            var proc = System.Diagnostics.Process.Start(psi);
            string outp = proc.StandardOutput.ReadToEnd();
            proc.WaitForExit(120000);
            return (outp ?? "").Trim();
        }, "");

        // Native list picker. Returns the chosen item, or "" if cancelled.
        public string ChooseFromList(string prompt, string[] items, string defaultItem) => Safe(() =>
        {
            string p = (prompt ?? "Choose").Replace("\"", "'");
            string list = "";
            for (int i = 0; i < (items?.Length ?? 0); i++)
                list += (i > 0 ? ", " : "") + "\"" + (items[i] ?? "").Replace("\"", "'") + "\"";
            string def = (defaultItem ?? "").Replace("\"", "'");
            string script =
                "set c to choose from list {" + list + "} with prompt \"" + p + "\" default items {\"" + def + "\"}\n" +
                "if c is false then return \"\"\n" +
                "return item 1 of c";
            return RunOsa(script);
        }, "");

        // Native confirm dialog. Returns true only if the OK button was pressed.
        public bool Confirm(string message, string okLabel) => Safe(() =>
        {
            string m = (message ?? "").Replace("\"", "'");
            string ok = (okLabel ?? "OK").Replace("\"", "'");
            string script = "button returned of (display dialog \"" + m + "\" buttons {\"Cancel\", \"" + ok + "\"} default button \"" + ok + "\")";
            return RunOsa(script) == (okLabel ?? "OK");
        }, false);

        // Run an AppleScript via osascript and return trimmed stdout ("" on error/cancel).
        private static string RunOsa(string script)
        {
            var psi = new System.Diagnostics.ProcessStartInfo("/usr/bin/osascript")
            { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
            psi.ArgumentList.Add("-e"); psi.ArgumentList.Add(script);
            var proc = System.Diagnostics.Process.Start(psi);
            string outp = proc.StandardOutput.ReadToEnd();
            proc.WaitForExit(120000);
            return (outp ?? "").Trim();
        }

        // Post a macOS notification (no extra permission for `display notification` via osascript).
        public void Notify(string title, string message) => SafeVoid(() =>
        {
            string t = (title ?? "Claudio").Replace("\"", "'");
            string m = (message ?? "").Replace("\"", "'");
            var psi = new System.Diagnostics.ProcessStartInfo("/usr/bin/osascript")
            {
                UseShellExecute = false, CreateNoWindow = true,
            };
            psi.ArgumentList.Add("-e");
            psi.ArgumentList.Add($"display notification \"{m}\" with title \"{t}\"");
            System.Diagnostics.Process.Start(psi);
        });

        public void TypeText(string text) => SafeVoid(() => NativeBindings.Claudio_TypeText(text ?? ""));
        public void PressKeys(string combo) => SafeVoid(() => NativeBindings.Claudio_PressKeys(combo ?? ""));

        private string _ttsVoice = "";
        private int _ttsRate = 0;
        private bool _ttsEnabled = true;
        private float _ttsVolume = 1f;
        public void SetVoiceSettings(string voice, int rate, bool enabled, float volume)
        {
            _ttsVoice = voice ?? ""; _ttsRate = rate;
            _ttsEnabled = enabled;
            _ttsVolume = volume < 0f ? 0f : (volume > 1f ? 1f : volume);
        }

        // Speak via the macOS `say` command (optional -v voice / -r rate). Runs detached.
        // Volume is set with `say`'s inline [[volm X]] command (0..1). Silent when disabled.
        public void Speak(string text) => SafeVoid(() =>
        {
            if (!_ttsEnabled || string.IsNullOrWhiteSpace(text)) return;
            var psi = new System.Diagnostics.ProcessStartInfo("/usr/bin/say")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            if (!string.IsNullOrWhiteSpace(_ttsVoice)) { psi.ArgumentList.Add("-v"); psi.ArgumentList.Add(_ttsVoice); }
            if (_ttsRate > 0) { psi.ArgumentList.Add("-r"); psi.ArgumentList.Add(_ttsRate.ToString()); }
            // [[volm 0.0..1.0]] scales output volume; bracket commands are stripped from the spoken text.
            string vol = _ttsVolume.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture);
            psi.ArgumentList.Add($"[[volm {vol}]]" + text);
            System.Diagnostics.Process.Start(psi);
        });

        // --- File drag & drop ---
        public void EnableFileDrop() => SafeVoid(() => NativeBindings.Claudio_EnableFileDrop());
        public string[] ConsumeDroppedFiles() => Safe(() =>
        {
            IntPtr ptr = NativeBindings.Claudio_ConsumeDroppedFiles();
            if (ptr == IntPtr.Zero) return Array.Empty<string>();
            string json = Marshal.PtrToStringUTF8(ptr);
            NativeBindings.Claudio_FreeString(ptr);
            if (string.IsNullOrEmpty(json)) return Array.Empty<string>();
            // json is a JSON array of strings, e.g. ["/a/b.png","/c/d.txt"].
            var list = new List<string>();
            if (Json.JNode.TryParse(json, out var arr))
                for (int i = 0; i < arr.Count; i++) { var s = arr[i].AsString(""); if (!string.IsNullOrEmpty(s)) list.Add(s); }
            return list.ToArray();
        }, Array.Empty<string>());

        // --- Menu bar + hotkey ---
        public void EnableDragWhenUnfocused() => SafeVoid(() => NativeBindings.Claudio_EnableDragWhenUnfocused());
        public void SetWindowDragEnabled(bool enabled) => SafeVoid(() => NativeBindings.Claudio_SetWindowDragEnabled(enabled));
        public bool IsWindowDragging() => Safe(() => NativeBindings.Claudio_IsWindowDragging(), false);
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

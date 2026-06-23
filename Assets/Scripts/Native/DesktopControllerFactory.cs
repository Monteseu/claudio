using System.Collections.Generic;
using UnityEngine;

namespace Claudio.Native
{
    /// <summary>Creates the right desktop controller for the current platform.</summary>
    public static class DesktopControllerFactory
    {
        public static IDesktopController Create()
        {
            switch (Application.platform)
            {
                case RuntimePlatform.OSXPlayer:
                case RuntimePlatform.OSXEditor:
                    return new MacDesktopController();
                default:
                    Debug.LogWarning("[Claudio] No desktop controller for this platform; using no-op stub.");
                    return new NullDesktopController();
            }
        }
    }

    /// <summary>No-op controller so the app stays alive on unsupported platforms.</summary>
    public class NullDesktopController : IDesktopController
    {
        public bool IsSupported => false;
        public bool HasScreenPermission => false;
        public bool HasAccessibilityPermission => false;
        public void RequestScreenPermission() { }
        public void RequestAccessibilityPermission() { }
        public List<DisplayInfo> GetDisplays() => new List<DisplayInfo>();
        public ScreenCapture CaptureScreen(int displayIndex = 0) => new ScreenCapture();
        public ScreenCapture CaptureWindow(long windowId) => new ScreenCapture();
        public List<WindowInfo> ListWindows() => new List<WindowInfo>();
        public bool SetWindowBounds(long pid, int windowIndex, double x, double y, double w, double h) => false;
        public bool FocusApp(long pid) => false;
        public bool QuitApp(long pid) => false;
        public string GetUIElements(long pid) => "[]";
        public bool PressElement(int elementId) => false;
        public bool SetElementText(int elementId, string text) => false;
        public void OpenApp(string appName) { }
        public void MouseMove(double x, double y) { }
        public void Click(double x, double y, int button = 0, int clickCount = 1) { }
        public void Drag(double x1, double y1, double x2, double y2, int button = 0) { }
        public void Scroll(double x, double y, int dx, int dy) { }
        public void TypeText(string text) { }
        public void PressKeys(string combo) { }
        public void Speak(string text) { }
        public void SetVoiceSettings(string voice, int rate, bool enabled, float volume) { }
        public string ReadClipboard() => "";
        public void WriteClipboard(string text) { }
        public void OpenPath(string path) { }
        public string PickFolder(string prompt) => "";
        public string[] PickFiles(string prompt) => System.Array.Empty<string>();
        public string PromptText(string title, string defaultAnswer) => "";
        public string ChooseFromList(string prompt, string[] items, string defaultItem) => "";
        public bool Confirm(string message, string okLabel) => false;
        public void Notify(string title, string message) { }
        public void EnableFileDrop() { }
        public string[] ConsumeDroppedFiles() => System.Array.Empty<string>();
        public void EnableDragWhenUnfocused() { }
        public void SetWindowDragEnabled(bool enabled) { }
        public bool IsWindowDragging() => false;
        public void InstallStatusItem() { }
        public void RemoveStatusItem() { }
        public void InstallHotkey() { }
        public bool ConsumeToggleRequest() => false;
    }
}

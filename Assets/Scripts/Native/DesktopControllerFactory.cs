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
        public List<WindowInfo> ListWindows() => new List<WindowInfo>();
        public bool SetWindowBounds(long pid, int windowIndex, double x, double y, double w, double h) => false;
        public bool FocusApp(long pid) => false;
        public void MouseMove(double px, double py, int displayIndex = 0) { }
        public void Click(double px, double py, int button = 0, int clickCount = 1, int displayIndex = 0) { }
        public void Drag(double px1, double py1, double px2, double py2, int button = 0, int displayIndex = 0) { }
        public void Scroll(double px, double py, int dx, int dy, int displayIndex = 0) { }
        public void TypeText(string text) { }
        public void PressKeys(string combo) { }
        public void InstallStatusItem() { }
        public void RemoveStatusItem() { }
        public void InstallHotkey() { }
        public bool ConsumeToggleRequest() => false;
    }
}

using System.Collections.Generic;

namespace Claudio.Native
{
    /// <summary>
    /// Platform-agnostic surface for OS-level desktop control. The agent's tool
    /// layer talks only to this interface, so a Windows backend can be added later
    /// without touching the agent core. Coordinates passed in are SCREENSHOT PIXELS
    /// for the given display; the implementation maps them to OS coordinates.
    /// </summary>
    public interface IDesktopController
    {
        bool IsSupported { get; }

        // Permissions
        bool HasScreenPermission { get; }
        bool HasAccessibilityPermission { get; }
        void RequestScreenPermission();
        void RequestAccessibilityPermission();

        // Displays / capture
        List<DisplayInfo> GetDisplays();
        ScreenCapture CaptureScreen(int displayIndex = 0);

        // Windows
        List<WindowInfo> ListWindows();
        bool SetWindowBounds(long pid, int windowIndex, double x, double y, double w, double h);
        bool FocusApp(long pid);

        // Input — (px, py) are pixel coords within the captured screenshot of displayIndex.
        void MouseMove(double px, double py, int displayIndex = 0);
        void Click(double px, double py, int button = 0, int clickCount = 1, int displayIndex = 0);
        void Drag(double px1, double py1, double px2, double py2, int button = 0, int displayIndex = 0);
        void Scroll(double px, double py, int dx, int dy, int displayIndex = 0);
        void TypeText(string text);
        void PressKeys(string combo);

        // Menu-bar item + global hotkey (show/hide)
        void InstallStatusItem();
        void RemoveStatusItem();
        void InstallHotkey();
        bool ConsumeToggleRequest();
    }
}

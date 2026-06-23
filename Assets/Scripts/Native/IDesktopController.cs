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
        ScreenCapture CaptureWindow(long windowId);

        // Windows
        List<WindowInfo> ListWindows();
        bool SetWindowBounds(long pid, int windowIndex, double x, double y, double w, double h);
        bool FocusApp(long pid);
        bool QuitApp(long pid);

        // Accessibility tree — deterministic element interaction (needs Accessibility permission).
        string GetUIElements(long pid);          // JSON array of {id,role,name,value,x,y,w,h}
        bool PressElement(int elementId);        // activate an element from the last GetUIElements
        bool SetElementText(int elementId, string text);
        void OpenApp(string appName); // launch/activate an app by name (no permission needed)

        // Input — coordinates are GLOBAL POINTS (top-left origin). The tool layer converts
        // screenshot pixels -> global points before calling these.
        void MouseMove(double x, double y);
        void Click(double x, double y, int button = 0, int clickCount = 1);
        void Drag(double x1, double y1, double x2, double y2, int button = 0);
        void Scroll(double x, double y, int dx, int dy);
        void TypeText(string text);
        void PressKeys(string combo);
        void Speak(string text);   // text-to-speech (the pet's voice)
        void SetVoiceSettings(string voice, int rate, bool enabled, float volume); // `say` voice + words/min (0=default) + on/off + volume 0..1

        // Clipboard + files
        string ReadClipboard();
        void WriteClipboard(string text);
        void OpenPath(string path); // open a file/folder/URL in its default app / Finder
        string PickFolder(string prompt); // native "choose folder" dialog; "" if cancelled
        string[] PickFiles(string prompt); // native "choose file" dialog (multi-select); empty if cancelled
        string PromptText(string title, string defaultAnswer); // native text-input dialog; "" if cancelled
        string ChooseFromList(string prompt, string[] items, string defaultItem); // native picker; "" if cancelled
        bool Confirm(string message, string okLabel); // native yes/no; true if the OK button was pressed
        void Notify(string title, string message); // post a macOS notification

        // Let the pet window be dragged without first clicking to focus it.
        void EnableDragWhenUnfocused();
        void SetWindowDragEnabled(bool enabled); // disable while a UI panel is open
        bool IsWindowDragging();                 // true while the pet window is being dragged

        // File drag & drop: let the user drop files onto the pet window.
        void EnableFileDrop();
        string[] ConsumeDroppedFiles(); // newly dropped file paths since the last call (may be empty)

        // Menu-bar item + global hotkey (show/hide)
        void InstallStatusItem();
        void RemoveStatusItem();
        void InstallHotkey();
        bool ConsumeToggleRequest();
    }
}

using System;
using System.Runtime.InteropServices;

namespace Claudio.Native
{
    /// <summary>
    /// Raw P/Invoke bindings to ClaudioNative.bundle (macOS). One-to-one with the
    /// C ABI in NativePlugin/ClaudioNative.m. Higher layers should use
    /// <see cref="MacDesktopController"/> rather than calling these directly.
    /// </summary>
    internal static class NativeBindings
    {
        // On macOS the bundle name (without extension) is the entry point.
        private const string LIB = "ClaudioNative";

        // --- Permissions ---
        [DllImport(LIB)] [return: MarshalAs(UnmanagedType.I1)] public static extern bool Claudio_HasScreenPermission();
        [DllImport(LIB)] public static extern void Claudio_RequestScreenPermission();
        [DllImport(LIB)] [return: MarshalAs(UnmanagedType.I1)] public static extern bool Claudio_HasAccessibilityPermission();
        [DllImport(LIB)] public static extern void Claudio_RequestAccessibilityPermission();

        // --- Memory ---
        [DllImport(LIB)] public static extern void Claudio_FreeBuffer(IntPtr buf);
        [DllImport(LIB)] public static extern void Claudio_FreeString(IntPtr s);

        // --- Displays / capture ---
        [DllImport(LIB)] public static extern int Claudio_GetDisplayCount();
        [DllImport(LIB)] public static extern void Claudio_GetDisplayBounds(int index, out double x, out double y, out double w, out double h);
        [DllImport(LIB)] public static extern IntPtr Claudio_CaptureDisplay(int displayIndex, out int outLen, out int outWidthPx, out int outHeightPx, out float outScale);
        [DllImport(LIB)] public static extern IntPtr Claudio_CaptureWindow(long windowId, out int outLen, out int outWidthPx, out int outHeightPx, out float outScale, out double outOriginX, out double outOriginY);

        // --- Mouse (global points, top-left origin) ---
        [DllImport(LIB)] public static extern void Claudio_MouseMove(double x, double y);
        [DllImport(LIB)] public static extern void Claudio_MouseClick(double x, double y, int button, int clickCount);
        [DllImport(LIB)] public static extern void Claudio_MouseDrag(double x1, double y1, double x2, double y2, int button);
        [DllImport(LIB)] public static extern void Claudio_Scroll(double x, double y, int dx, int dy);

        // --- Keyboard ---
        [DllImport(LIB)] public static extern void Claudio_TypeText([MarshalAs(UnmanagedType.LPUTF8Str)] string utf8);
        [DllImport(LIB)] public static extern void Claudio_PressKeys([MarshalAs(UnmanagedType.LPUTF8Str)] string combo);

        // --- Windows ---
        [DllImport(LIB)] public static extern IntPtr Claudio_ListWindows();
        [DllImport(LIB)] [return: MarshalAs(UnmanagedType.I1)] public static extern bool Claudio_SetWindowBounds(long pid, int windowIndex, double x, double y, double w, double h);
        [DllImport(LIB)] [return: MarshalAs(UnmanagedType.I1)] public static extern bool Claudio_FocusApp(long pid);
        [DllImport(LIB)] [return: MarshalAs(UnmanagedType.I1)] public static extern bool Claudio_QuitApp(long pid);

        // Accessibility tree
        [DllImport(LIB)] public static extern IntPtr Claudio_GetUIElements(long pid);
        [DllImport(LIB)] [return: MarshalAs(UnmanagedType.I1)] public static extern bool Claudio_PressElement(int elementId);
        [DllImport(LIB)] [return: MarshalAs(UnmanagedType.I1)] public static extern bool Claudio_SetElementValue(int elementId, [MarshalAs(UnmanagedType.LPUTF8Str)] string text);

        // --- Menu bar + hotkey ---
        [DllImport(LIB)] public static extern void Claudio_EnableDragWhenUnfocused();
        [DllImport(LIB)] public static extern void Claudio_SetWindowDragEnabled([MarshalAs(UnmanagedType.I1)] bool enabled);
        [DllImport(LIB)] [return: MarshalAs(UnmanagedType.I1)] public static extern bool Claudio_IsWindowDragging();
        [DllImport(LIB)] public static extern void Claudio_InstallStatusItem();
        [DllImport(LIB)] public static extern void Claudio_RemoveStatusItem();
        [DllImport(LIB)] public static extern void Claudio_InstallHotkey();
        [DllImport(LIB)] [return: MarshalAs(UnmanagedType.I1)] public static extern bool Claudio_ConsumeToggleRequest();

        // --- File drag & drop (Finder -> pet) ---
        [DllImport(LIB)] public static extern void Claudio_EnableFileDrop();
        [DllImport(LIB)] public static extern IntPtr Claudio_ConsumeDroppedFiles();
    }
}

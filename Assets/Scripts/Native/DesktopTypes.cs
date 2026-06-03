using System;

namespace Claudio.Native
{
    /// <summary>An on-screen window reported by the OS.</summary>
    [Serializable]
    public struct WindowInfo
    {
        public long pid;
        public long id;
        public string app;
        public string title;
        public double x, y, w, h; // bounds in global points (top-left origin)
    }

    /// <summary>A connected display, in global points.</summary>
    [Serializable]
    public struct DisplayInfo
    {
        public int index;
        public double x, y;       // origin in global points
        public double w, h;       // size in points
        public float scale;       // pixels per point (Retina factor)
    }

    /// <summary>Result of a screen capture.</summary>
    public struct ScreenCapture
    {
        public byte[] png;        // PNG-encoded bytes
        public int widthPx, heightPx;
        public float scale;       // pixels per point
        public int displayIndex;
        public double originX, originY; // display origin in global points

        public bool IsValid => png != null && png.Length > 0;
    }
}

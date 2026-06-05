using UnityEngine;

namespace Claudio.UI
{
    /// <summary>
    /// Generates simple UI sprites in code (no art assets needed): a rounded-rectangle sprite set up
    /// for 9-slicing, and a downward-pointing triangle for a speech-bubble tail. Sprites are WHITE
    /// (alpha = coverage) so callers tint them via Image.color. Cached so we generate each once.
    /// </summary>
    public static class SpriteFactory
    {
        private static Sprite _rounded;
        private static Sprite _downTail;

        /// <summary>A white rounded-rect sprite (size px, given corner radius) with a 9-slice border.</summary>
        public static Sprite RoundedRect(int size = 40, int radius = 14)
        {
            if (_rounded != null) return _rounded;
            var tex = new Texture2D(size, size, TextureFormat.RGBA32, false) { wrapMode = TextureWrapMode.Clamp, filterMode = FilterMode.Bilinear };
            float r = radius;
            for (int y = 0; y < size; y++)
                for (int x = 0; x < size; x++)
                {
                    // Distance from the pixel to the inner rect (inset by r); inside that rect → 1.
                    float cx = Mathf.Clamp(x, r, size - 1 - r);
                    float cy = Mathf.Clamp(y, r, size - 1 - r);
                    float dx = x - cx, dy = y - cy;
                    float dist = Mathf.Sqrt(dx * dx + dy * dy);
                    float a = Mathf.Clamp01(r - dist + 0.5f); // soft 1px edge
                    tex.SetPixel(x, y, new Color(1f, 1f, 1f, a));
                }
            tex.Apply();
            _rounded = Sprite.Create(tex, new Rect(0, 0, size, size), new Vector2(0.5f, 0.5f),
                                     100f, 0, SpriteMeshType.FullRect, new Vector4(radius, radius, radius, radius));
            return _rounded;
        }

        /// <summary>A white triangle pointing DOWN (apex at the bottom), for a bubble tail.</summary>
        public static Sprite DownTriangle(int w = 24, int h = 14)
        {
            if (_downTail != null) return _downTail;
            var tex = new Texture2D(w, h, TextureFormat.RGBA32, false) { wrapMode = TextureWrapMode.Clamp, filterMode = FilterMode.Bilinear };
            float half = w / 2f;
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    float t = h > 1 ? (float)y / (h - 1) : 1f; // 0 at bottom (apex), 1 at top (base)
                    float halfAtRow = t * half;
                    float edge = halfAtRow - Mathf.Abs(x + 0.5f - half);
                    float a = Mathf.Clamp01(edge + 0.5f); // soft edge
                    tex.SetPixel(x, y, new Color(1f, 1f, 1f, a));
                }
            tex.Apply();
            _downTail = Sprite.Create(tex, new Rect(0, 0, w, h), new Vector2(0.5f, 1f), 100f);
            return _downTail;
        }
    }
}

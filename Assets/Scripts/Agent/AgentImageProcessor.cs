using UnityEngine;

public static class AgentImageProcessor
{
    public static byte[] ScreenThumbnail(byte[] png)
    {
        if (png == null || png.Length == 0) return null;
        var src = new Texture2D(2, 2, TextureFormat.RGBA32, false);
        if (!src.LoadImage(png))
        {
            Object.Destroy(src);
            return null;
        }

        const int n = 32;
        var rt = RenderTexture.GetTemporary(n, n, 0, RenderTextureFormat.ARGB32);
        Graphics.Blit(src, rt);
        var prev = RenderTexture.active;
        RenderTexture.active = rt;
        var dst = new Texture2D(n, n, TextureFormat.RGBA32, false);
        dst.ReadPixels(new Rect(0, 0, n, n), 0, 0);
        dst.Apply();
        RenderTexture.active = prev;
        RenderTexture.ReleaseTemporary(rt);

        var px = dst.GetPixels32();
        var outb = new byte[px.Length];
        for (int i = 0; i < px.Length; i++)
            outb[i] = (byte)((px[i].r + px[i].g + px[i].b) / 3);

        Object.Destroy(src);
        Object.Destroy(dst);
        return outb;
    }

    public static (byte[] png, int w, int h) Downscale(byte[] png, int w, int h, int maxEdge)
    {
        int longEdge = Mathf.Max(w, h);
        if (maxEdge <= 0 || longEdge <= maxEdge || png == null) return (png, w, h);

        float s = (float)maxEdge / longEdge;
        int nw = Mathf.Max(1, Mathf.RoundToInt(w * s));
        int nh = Mathf.Max(1, Mathf.RoundToInt(h * s));

        var src = new Texture2D(2, 2, TextureFormat.RGBA32, false);
        if (!src.LoadImage(png))
        {
            Object.Destroy(src);
            return (png, w, h);
        }

        var rt = RenderTexture.GetTemporary(nw, nh, 0, RenderTextureFormat.ARGB32);
        Graphics.Blit(src, rt);
        var prev = RenderTexture.active;
        RenderTexture.active = rt;
        var dst = new Texture2D(nw, nh, TextureFormat.RGBA32, false);
        dst.ReadPixels(new Rect(0, 0, nw, nh), 0, 0);
        dst.Apply();
        RenderTexture.active = prev;
        RenderTexture.ReleaseTemporary(rt);

        byte[] outPng = dst.EncodeToPNG();
        Object.Destroy(src);
        Object.Destroy(dst);
        return (outPng, nw, nh);
    }

    public static (byte[] png, int w, int h) CropUpscale(byte[] png, int x, int y, int w, int h, int zoom)
    {
        if (png == null || w <= 0 || h <= 0 || zoom <= 0) return (null, 0, 0);
        var src = new Texture2D(2, 2, TextureFormat.RGBA32, false);
        if (!src.LoadImage(png))
        {
            Object.Destroy(src);
            return (null, 0, 0);
        }

        int tw = src.width, th = src.height;
        x = Mathf.Clamp(x, 0, Mathf.Max(0, tw - 1));
        y = Mathf.Clamp(y, 0, Mathf.Max(0, th - 1));
        w = Mathf.Clamp(w, 1, tw - x);
        h = Mathf.Clamp(h, 1, th - y);
        int srcY = Mathf.Max(0, th - y - h);

        var crop = new Texture2D(w, h, TextureFormat.RGBA32, false);
        crop.SetPixels(src.GetPixels(x, srcY, w, h));
        crop.Apply();

        int nw = w * zoom, nh = h * zoom;
        var rt = RenderTexture.GetTemporary(nw, nh, 0, RenderTextureFormat.ARGB32);
        var prevFilter = crop.filterMode;
        crop.filterMode = FilterMode.Bilinear;
        Graphics.Blit(crop, rt);
        crop.filterMode = prevFilter;
        var prev = RenderTexture.active;
        RenderTexture.active = rt;
        var dst = new Texture2D(nw, nh, TextureFormat.RGBA32, false);
        dst.ReadPixels(new Rect(0, 0, nw, nh), 0, 0);
        dst.Apply();
        RenderTexture.active = prev;
        RenderTexture.ReleaseTemporary(rt);

        byte[] outPng = dst.EncodeToPNG();
        Object.Destroy(src);
        Object.Destroy(crop);
        Object.Destroy(dst);
        return (outPng, nw, nh);
    }
}

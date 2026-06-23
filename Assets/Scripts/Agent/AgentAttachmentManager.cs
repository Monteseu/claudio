using System.Collections.Generic;
using Claudio.Diagnostics;
using Claudio.Gemini;
using Claudio.Json;
using Claudio.UI;
using UnityEngine;

public sealed class AgentAttachmentManager : System.IDisposable
{
    public struct Attachment
    {
        public string path;
        public string name;
        public bool isImage;
        public byte[] bytes;
        public string mime;
        public string text;
    }

    private readonly List<string> _paths;
    private readonly Dictionary<string, Texture2D> _thumbs = new Dictionary<string, Texture2D>();
    private AttachmentBar _bar;

    public int MaxImageEdge { get; set; }

    public AgentAttachmentManager(List<string> paths, int maxImageEdge)
    {
        _paths = paths ?? new List<string>();
        MaxImageEdge = maxImageEdge;
    }

    public void AttachBar(AttachmentBar bar)
    {
        _bar = bar;
        RefreshBar();
    }

    public void AddPaths(IEnumerable<string> paths)
    {
        if (paths == null) return;
        foreach (var p in paths)
            if (!string.IsNullOrEmpty(p) && !_paths.Contains(p))
                _paths.Add(p);
        RefreshBar();
    }

    public void Remove(string path)
    {
        _paths.Remove(path);
        if (_thumbs.TryGetValue(path, out var t))
        {
            if (t) Object.Destroy(t);
            _thumbs.Remove(path);
        }
        RefreshBar();
    }

    public void Clear()
    {
        _paths.Clear();
        foreach (var kv in _thumbs)
            if (kv.Value) Object.Destroy(kv.Value);
        _thumbs.Clear();
        RefreshBar();
    }

    public List<Attachment> LoadForSend()
    {
        var list = new List<Attachment>();
        foreach (var p in _paths)
        {
            try
            {
                var a = new Attachment { path = p, name = System.IO.Path.GetFileName(p) };
                string ext = System.IO.Path.GetExtension(p);
                if (IsImageExt(ext))
                {
                    var raw = System.IO.File.ReadAllBytes(p);
                    var (bytes, mime) = PrepImage(raw, MimeFor(ext));
                    a.isImage = true;
                    a.bytes = bytes;
                    a.mime = mime;
                }
                else if (IsTextExt(ext) && new System.IO.FileInfo(p).Length < 256 * 1024)
                {
                    a.text = System.IO.File.ReadAllText(p);
                }
                list.Add(a);
            }
            catch (System.Exception e)
            {
                ClaudioLog.Log("attach", "load failed " + p + ": " + e.Message);
            }
        }
        return list;
    }

    public List<ChatPart> BuildGeminiParts(List<Attachment> attachments)
    {
        var parts = new List<ChatPart>();
        foreach (var a in attachments)
        {
            if (a.isImage && a.bytes != null) parts.Add(ChatPart.MakeImage(a.bytes, a.mime));
            else if (a.text != null) parts.Add(ChatPart.MakeText($"Attached file \"{a.name}\":\n```\n{Trunc(a.text, 12000)}\n```"));
            else parts.Add(ChatPart.MakeText($"Attached file: {a.name} (path: {a.path})"));
        }
        return parts;
    }

    public JArray BuildClaudeContent(string prompt, List<Attachment> attachments)
    {
        var arr = new JArray();
        arr.Add(new JObject().Set("type", "text").Set("text", prompt ?? ""));
        foreach (var a in attachments)
        {
            if (a.isImage && a.bytes != null)
            {
                var src = new JObject().Set("type", "base64").Set("media_type", a.mime)
                    .Set("data", System.Convert.ToBase64String(a.bytes));
                arr.Add(new JObject().Set("type", "image").Set("source", src));
            }
            else if (a.text != null)
            {
                arr.Add(new JObject().Set("type", "text").Set("text", $"Attached file \"{a.name}\":\n```\n{Trunc(a.text, 12000)}\n```"));
            }
            else
            {
                arr.Add(new JObject().Set("type", "text").Set("text", $"Attached file at path: {a.path}"));
            }
        }
        return arr;
    }

    public void Dispose() => Clear();

    private void RefreshBar() => _bar?.SetItems(new List<string>(_paths), LoadThumbnail);

    private Texture2D LoadThumbnail(string path)
    {
        if (_thumbs.TryGetValue(path, out var cached)) return cached;
        Texture2D tex = null;
        try
        {
            if (IsImageExt(System.IO.Path.GetExtension(path)))
            {
                var data = System.IO.File.ReadAllBytes(path);
                var t = new Texture2D(2, 2, TextureFormat.RGBA32, false);
                if (t.LoadImage(data)) tex = t;
                else Object.Destroy(t);
            }
        }
        catch (System.Exception e)
        {
            ClaudioLog.Log("attach", "thumb failed " + path + ": " + e.Message);
        }
        _thumbs[path] = tex;
        return tex;
    }

    private (byte[] bytes, string mime) PrepImage(byte[] data, string fallbackMime)
    {
        var tex = new Texture2D(2, 2, TextureFormat.RGBA32, false);
        if (!tex.LoadImage(data))
        {
            Object.Destroy(tex);
            return (data, fallbackMime);
        }
        int w = tex.width;
        int h = tex.height;
        Object.Destroy(tex);

        var (png, _, _) = AgentImageProcessor.Downscale(data, w, h, MaxImageEdge);
        return ReferenceEquals(png, data) ? (data, fallbackMime) : (png, "image/png");
    }

    private static bool IsImageExt(string ext)
    {
        switch ((ext ?? "").ToLowerInvariant())
        {
            case ".png": case ".jpg": case ".jpeg": case ".gif": case ".bmp": case ".webp": case ".tiff": case ".tif": return true;
            default: return false;
        }
    }

    private static string MimeFor(string ext)
    {
        switch ((ext ?? "").ToLowerInvariant())
        {
            case ".jpg": case ".jpeg": return "image/jpeg";
            case ".gif": return "image/gif";
            case ".webp": return "image/webp";
            case ".bmp": return "image/bmp";
            case ".tiff": case ".tif": return "image/tiff";
            default: return "image/png";
        }
    }

    private static bool IsTextExt(string ext)
    {
        switch ((ext ?? "").ToLowerInvariant())
        {
            case ".txt": case ".md": case ".json": case ".csv": case ".tsv": case ".log": case ".xml": case ".yml": case ".yaml":
            case ".cs": case ".js": case ".ts": case ".tsx": case ".jsx": case ".py": case ".java": case ".go": case ".rs":
            case ".c": case ".cpp": case ".h": case ".hpp": case ".sh": case ".html": case ".css": case ".sql": case ".toml": case ".ini":
                return true;
            default:
                return false;
        }
    }

    private static string Trunc(string s, int n)
        => string.IsNullOrEmpty(s) ? "" : (s.Length <= n ? s : s.Substring(0, n) + "...");
}

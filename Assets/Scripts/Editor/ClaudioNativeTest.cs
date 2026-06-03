#if UNITY_EDITOR_OSX
using System.IO;
using Claudio.Native;
using UnityEditor;
using UnityEngine;

namespace Claudio.EditorTools
{
    /// <summary>
    /// Editor menu to smoke-test the native layer without entering Play mode.
    /// Tools > Claudio > ...
    /// NOTE: in the Editor, Screen Recording / Accessibility permissions attach to
    /// Unity itself. For reliable automation testing use a signed standalone build.
    /// </summary>
    public static class ClaudioNativeTest
    {
        private static IDesktopController Ctl() => DesktopControllerFactory.Create();

        [MenuItem("Tools/Claudio/Check Permissions")]
        public static void CheckPermissions()
        {
            var c = Ctl();
            Debug.Log($"[Claudio] ScreenRecording={c.HasScreenPermission}  Accessibility={c.HasAccessibilityPermission}");
            if (!c.HasScreenPermission) c.RequestScreenPermission();
            if (!c.HasAccessibilityPermission) c.RequestAccessibilityPermission();
        }

        [MenuItem("Tools/Claudio/Capture Main Display To Desktop")]
        public static void Capture()
        {
            var cap = Ctl().CaptureScreen(0);
            if (!cap.IsValid) { Debug.LogError("[Claudio] capture failed (grant Screen Recording to Unity)."); return; }
            string path = Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.Desktop), "claudio_capture.png");
            File.WriteAllBytes(path, cap.png);
            Debug.Log($"[Claudio] captured {cap.widthPx}x{cap.heightPx} scale={cap.scale} -> {path}");
        }

        [MenuItem("Tools/Claudio/List Windows")]
        public static void ListWindows()
        {
            foreach (var w in Ctl().ListWindows())
                Debug.Log($"[Claudio] {w.app} \"{w.title}\" pid={w.pid} id={w.id} ({w.x},{w.y} {w.w}x{w.h})");
        }

        [MenuItem("Tools/Claudio/Type 'hello' in 3s")]
        public static void TypeHello()
        {
            Debug.Log("[Claudio] focus a text field; typing in ~3s...");
            double fireAt = EditorApplication.timeSinceStartup + 3.0;
            void Tick()
            {
                if (EditorApplication.timeSinceStartup < fireAt) return;
                EditorApplication.update -= Tick;
                Ctl().TypeText("hello from claudio");
            }
            EditorApplication.update += Tick;
        }
    }
}
#endif

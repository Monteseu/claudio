#if UNITY_EDITOR_OSX
using System.Diagnostics;
using System.IO;
using UnityEditor;
using UnityEditor.Callbacks;
using Debug = UnityEngine.Debug;

namespace Claudio.EditorTools
{
    /// <summary>
    /// After a macOS build, code-signs the .app with a STABLE self-signed identity so its
    /// TCC permissions (Screen Recording, Accessibility) persist across rebuilds. Unsigned /
    /// ad-hoc builds change identity every time, forcing you to re-grant permissions.
    ///
    /// One-time setup (see CLAUDIO_README): create a self-signed "Code Signing" certificate
    /// named "Claudio Self-Signed" in Keychain Access. Override the name with the
    /// CLAUDIO_SIGN_IDENTITY environment variable if you prefer a different cert / Developer ID.
    /// </summary>
    public static class ClaudioPostBuild
    {
        private const string DefaultIdentity = "Claudio Self-Signed";

        [PostProcessBuild(1000)]
        public static void OnPostProcessBuild(BuildTarget target, string pathToBuiltProject)
        {
            if (target != BuildTarget.StandaloneOSX) return;
            if (string.IsNullOrEmpty(pathToBuiltProject) || !pathToBuiltProject.EndsWith(".app")) return;

            string identity = System.Environment.GetEnvironmentVariable("CLAUDIO_SIGN_IDENTITY");
            if (string.IsNullOrEmpty(identity)) identity = DefaultIdentity;

            // Just attempt the signing. Don't pre-check with `find-identity -v` — that only
            // lists distribution-valid identities, so self-signed certs are filtered out even
            // though codesign can use them by name.
            // --force: overwrite existing sigs; --deep: sign nested bundles/plugins
            // (ClaudioNative.bundle, LibUniWinC.bundle); --timestamp=none: fine for local use.
            var r = Run("/usr/bin/codesign", new[] { "--force", "--deep", "--timestamp=none", "--sign", identity, pathToBuiltProject });
            if (r.code == 0)
            {
                Debug.Log($"[Claudio] Signed {Path.GetFileName(pathToBuiltProject)} with \"{identity}\". " +
                          "Grant permissions once; they now persist across rebuilds.");
            }
            else
            {
                Debug.LogWarning(
                    $"[Claudio] codesign with \"{identity}\" failed, build left UNSIGNED — permissions won't persist.\n" +
                    $"codesign said: {r.stderr.Trim()}\n" +
                    $"If the certificate doesn't exist, create a self-signed Code Signing cert named \"{identity}\" " +
                    "(see CLAUDIO_README), or set CLAUDIO_SIGN_IDENTITY. If a keychain dialog appeared, click \"Always Allow\".");
            }
        }

        private static (int code, string stdout, string stderr) Run(string exe, string[] args)
        {
            var psi = new ProcessStartInfo(exe)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            foreach (var a in args) psi.ArgumentList.Add(a);
            using (var p = Process.Start(psi))
            {
                string o = p.StandardOutput.ReadToEnd();
                string e = p.StandardError.ReadToEnd();
                p.WaitForExit();
                return (p.ExitCode, o, e);
            }
        }
    }
}
#endif

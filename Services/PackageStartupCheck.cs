using System.Reflection;
using System.Runtime.InteropServices;

// The updater checks this embedded marker before passing a switch an older executable might ignore.
[assembly: AssemblyMetadata("StealthWorkspace.PackageStartup.IsolatedLockPage.v1", "1")]
[assembly: AssemblyMetadata("StealthWorkspace.PackageStartup.About.v1", "1")]

namespace StealthWorkspace.Services;

public static partial class SmokeTest
{
    internal const string PackageStartupArgument = "--check-startup";
    internal const string PackageAboutArgument = "--check-startup-about";
    internal static bool CheckPackageAbout { get; set; }
    private static DirectoryInfo? _packageStartupRoot;
    internal static bool CheckingPackageStartup => _packageStartupRoot != null;
    private static double? _lockPageLoadedMs;

    internal static void RecordPackageLockPageLoaded()
    {
        if (!CheckingPackageStartup || _lockPageLoadedMs.HasValue) return;
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        _lockPageLoadedMs = (DateTime.UtcNow - process.StartTime.ToUniversalTime()).TotalMilliseconds;
    }

    internal static bool BeginPackageStartup()
    {
        try
        {
            // A low-integrity desktop process can read ordinary TEMP but cannot create a directory there.
            var root = CreatePackageStartupRoot(BrowserDownloadFolders.GetLocalAppDataLow());
            if (root == null)
            {
                string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                if (Path.IsPathFullyQualified(local)) root = CreatePackageStartupRoot(Path.Combine(local, "Temp"));
            }
            if (root != null)
            {
                AppPaths.SetDataRootOverride(root.FullName);
                _packageStartupRoot = root;
                Enabled = true;
                return true;
            }
        }
        catch { }
        try
        {
            Console.WriteLine("temporary-workspace-ready=False");
            Console.WriteLine("PACKAGE STARTUP: FAILED");
        }
        catch (IOException) { }
        return false;
    }

    private static DirectoryInfo? CreatePackageStartupRoot(string? parent)
    {
        if (string.IsNullOrEmpty(parent) || !Path.IsPathFullyQualified(parent) || !SafeFileSystem.IsPlainWorkspacePath(parent)) return null;
        var root = new DirectoryInfo(Path.Combine(parent, $"StealthWorkspace.Startup-{Guid.NewGuid():N}"));
        // Inherit the current user's known-folder permissions and require a fresh directory.
        // CreateDirectoryW fails if anything already exists under the chosen name.
        if (!AppPaths.IsDiagnosticRoot(root.FullName) || !CreateDirectoryW(WorkspaceFileName.ForWin32(root.FullName), IntPtr.Zero))
            return null;
        if (AppPaths.IsDiagnosticRoot(root.FullName) && SafeFileSystem.IsPlainWorkspacePath(root.FullName)) return root;
        root.Delete(recursive: false);
        return null;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateDirectoryW(string path, IntPtr securityAttributes);

    internal static bool FinishPackageStartup()
    {
        bool visible, about, closed, locked, browserClean, error;
        lock (Gate)
        {
            visible = Lines.Any(line => line.EndsWith("startup-check: lock page visible", StringComparison.Ordinal));
            about = Lines.Any(line => line.EndsWith("startup-check: about=" + AppInfo.DisplayVersion, StringComparison.Ordinal));
            closed = Lines.Any(line => line.EndsWith("Window Closed 事件已触发", StringComparison.Ordinal));
            locked = Lines.Any(line => line.EndsWith("closing: vault locked=True", StringComparison.Ordinal));
            browserClean = Lines.Any(line => line.EndsWith("closing: browser session cleanup completed=True", StringComparison.Ordinal));
            error = Lines.Any(line => line.Contains("launch-failed:", StringComparison.Ordinal) ||
                line.Contains("unhandled-ui-exception:", StringComparison.Ordinal));
        }

        bool removed = false;
        try
        {
            var root = _packageStartupRoot!;
            if (AppPaths.IsDiagnosticRoot(root.FullName) && SafeFileSystem.IsPlainWorkspacePath(root.FullName))
            {
                root.Delete(recursive: true);
                removed = !Directory.Exists(root.FullName);
            }
        }
        catch { }

        bool ok = visible && (!CheckPackageAbout || about) && closed && locked && browserClean && removed && !error;
        try
        {
            // Emit measurements and status only, never paths or workspace contents.
            if (_lockPageLoadedMs is double elapsed)
                Console.WriteLine(FormattableString.Invariant($"lock-page-loaded-ms={elapsed:F1}"));
            Console.WriteLine($"lock-page-visible={visible}");
            if (about) Console.WriteLine("about-version=" + AppInfo.DisplayVersion);
            Console.WriteLine($"window-closed={closed}");
            Console.WriteLine($"vault-locked={locked}");
            Console.WriteLine($"browser-clean={browserClean}");
            Console.WriteLine($"temporary-data-removed={removed}");
            Console.WriteLine(ok ? "PACKAGE STARTUP: OK" : "PACKAGE STARTUP: FAILED");
        }
        catch (IOException) { return false; }
        return ok;
    }
}

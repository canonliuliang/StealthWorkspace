using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using StealthWorkspace.Services;

namespace StealthWorkspace;

public static class Program
{
    /// <summary>Strong reference to the Application object; required so it is not collected.</summary>
    public static App? CurrentApp { get; private set; }

    internal static Task WorkspaceReady { get; private set; } = Task.CompletedTask;

    [STAThread]
    private static void Main(string[] args)
    {
        if (AppSelfUpdater.TryHandleCommandLine(args, out int updaterExitCode))
        {
            Environment.ExitCode = updaterExitCode;
            return;
        }
        SmokeTest.CheckPackageAbout = args.Contains(SmokeTest.PackageAboutArgument, StringComparer.OrdinalIgnoreCase);
        if ((SmokeTest.CheckPackageAbout || args.Contains(SmokeTest.PackageStartupArgument, StringComparer.OrdinalIgnoreCase)) &&
            (args.Length != 1 || !SmokeTest.BeginPackageStartup()))
        {
            Environment.ExitCode = 2;
            return;
        }
        #if DEBUG
        // Developer diagnostic: decrypt the DPAPI protected app log into a plain file.
        if (args.Any(a => string.Equals(a, "--dump-log", StringComparison.OrdinalIgnoreCase)))
        {
            string? root = SelfTest.GetDataRootArgument(args);
            if (string.IsNullOrWhiteSpace(root) || !AppPaths.IsDiagnosticRoot(root)) { Environment.ExitCode = 2; return; }
            AppPaths.SetDataRootOverride(root);
            string? target = SelfTest.GetArgumentValue(args, "--dump-log");
            if (string.IsNullOrWhiteSpace(target))
            {
                target = Path.Combine(Environment.CurrentDirectory, "app-log-dump.txt");
            }
            try
            {
                if (!AppPaths.IsDiagnosticRoot(target)) { Environment.ExitCode = 2; return; }
                using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                using var writer = new StreamWriter(output);
                writer.Write(AppLog.ReadAll());
            }
            catch
            {
                Environment.ExitCode = 2;
            }
            return;
        }

        // Headless diagnostics entry point: verifies crypto, vault and vault streaming
        // without starting XAML. Used by developers to validate a build.
        if (SelfTest.IsSelfTestRequested(args))
        {
            Environment.ExitCode = SelfTest.Run(args);
            return;
        }

        if (SelfTest.IsSmokeTestRequested(args) || SelfTest.IsUiSmokeRequested(args))
        {
            bool uiSmoke = SelfTest.IsUiSmokeRequested(args);
            string? dataRoot = SelfTest.GetDataRootArgument(args);
            // Every diagnostic process uses its own data root, including a bare
            // --smoke-test. Its separate instance mutex must never expose live data.
            if (string.IsNullOrWhiteSpace(dataRoot))
                dataRoot = Path.Combine(Path.GetTempPath(), "StealthWorkspace.Diagnostics", Guid.NewGuid().ToString("N"));
            string? testLegacy = uiSmoke ? SelfTest.GetArgumentValue(args, "--test-legacy-root") : null;
            string report = (uiSmoke ? SelfTest.GetUiSmokeOutputPath(args) : SelfTest.GetSmokeTestOutputPath(args))
                ?? Path.Combine(Environment.CurrentDirectory, uiSmoke ? "ui-smoke-result.txt" : "smoke-test-result.txt");
            if (!AppPaths.IsDiagnosticRoot(report) || !AppPaths.IsDiagnosticRoot(dataRoot) || (testLegacy != null && (!AppPaths.IsDiagnosticRoot(testLegacy) || !AppPaths.IsDiagnosticRoot(dataRoot + "-fallback"))))
            { Environment.ExitCode = 2; return; }
            AppPaths.SetDataRootOverride(testLegacy == null ? dataRoot :
                AppPaths.ResolveDataRoot(testLegacy, dataRoot, dataRoot + "-fallback"));

            SmokeTest.Enable(args);
        }

        #else
        // An isolated diagnostic invocation must never activate the user's normal workspace.
        if (SelfTest.IsSelfTestRequested(args) || SelfTest.IsSmokeTestRequested(args) || SelfTest.IsUiSmokeRequested(args) ||
            args.Contains("--dump-log", StringComparer.OrdinalIgnoreCase) || args.Contains("--data-root", StringComparer.OrdinalIgnoreCase))
        { Environment.ExitCode = 2; return; }
        #endif
        bool ownsInstance = false;
        try
        {
            WinRT.ComWrappersSupport.InitializeComWrappers();
            if (!(ownsInstance = SingleInstance.TryAcquire()))
            {
                if (!SmokeTest.CheckingPackageStartup) SingleInstance.SignalExistingInstance();
                return;
            }
            // Read storage in parallel with XAML startup while this process owns the workspace.
            WorkspaceReady = Task.Run(static () =>
            {
                AppLog.Initialize();
                _ = VaultService.Instance;
                _ = SettingsService.Instance;
            });

            Application.Start((p) =>
            {
                var context = new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread());
                SynchronizationContext.SetSynchronizationContext(context);
                _ = p;
                CurrentApp = new App();
            });
        }
        catch (Exception ex)
        {
            // Resolving a log path can initialize or migrate storage. Only its owner may do that.
            if (ownsInstance) AppLog.Error("应用启动失败", ex);
            else System.Diagnostics.Debug.WriteLine("Workspace startup failed before ownership: " + ex.GetType().Name);
            Environment.ExitCode = 2;
            ShowFatalStartupError(hasWorkspace: ownsInstance);
        }
        finally
        {
            // A failed window constructor can exit before OnRootLoaded observes the read.
            // Keep instance ownership until any storage migration or recovery has finished.
            try { WorkspaceReady.GetAwaiter().GetResult(); }
            catch (Exception ex) { AppLog.Error("读取工作区失败", ex); }
            if (ownsInstance) AppLog.FlushAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();
            SingleInstance.Shutdown();
            if (SmokeTest.CheckingPackageStartup)
            {
                Environment.ExitCode = SmokeTest.FinishPackageStartup() ? 0 : 2;
            }
            else if (ownsInstance && SmokeTest.Enabled)
            {
                SmokeTest.Write();
            }
            else if (ownsInstance && VaultSpaces.RestartRequested && !AppPaths.HasDataRootOverride
                && Environment.ExitCode == 0 && Environment.ProcessPath is { } executable)
            {
                // Only after the old process has locked the vault and released its single-instance mutex.
                try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(executable)
                    { UseShellExecute = false, WorkingDirectory = AppContext.BaseDirectory })?.Dispose(); }
                catch { NativeMethods.MessageBoxW(IntPtr.Zero, "保险箱已切换。请重新打开 Stealth。", "Stealth", 0); }
            }
        }
    }

    internal static void ShowFatalStartupError(bool hasWorkspace = true)
    {
        // Automated launch checks have a separate data root and a file report.
        // A modal message here would keep a broken candidate alive during an update.
        if (SmokeTest.Enabled) return;
        try
        {
            NativeMethods.MessageBoxW(
                IntPtr.Zero,
                hasWorkspace ? "工作台启动失败。诊断信息已加密记录到本地日志。\n\n如问题持续，请尝试重新启动系统后再打开。"
                    : "工作台启动失败。请稍后重试。如问题持续，请重新启动系统后再打开。",
                "StealthWorkspace",
                0x00000010 /* MB_ICONERROR */);
        }
        catch
        {
            // ignored
        }
    }
}

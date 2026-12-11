using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;

namespace StealthWorkspace.Services;

/// <summary>
/// Native C# self-updater helper executed directly by the staged StealthWorkspace.exe
/// (no PowerShell or batch scripts). Performs atomic file replacement with SHA-256
/// verification, portable WorkspaceData preservation, startup sanity verification,
/// and automatic rollback on failure.
/// </summary>
internal static class AppSelfUpdater
{
    internal const string ApplyUpdateArg = "--apply-update";
    internal const string PostUpdateCleanupArg = "--post-update-cleanup";

    internal static bool RunningElevated()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }

    private static readonly string[] ProtectedDirectoryNames =
    [
        "WorkspaceData",
        "MediaVault",
        "BrowserSessions",
        "BrowserAccounts",
        "DownloadStaging",
        "StealthVault_Store"
    ];

    private static readonly string[] ProtectedFilePrefixes =
    [
        "system_catalog.dat",
        "settings.dat",
        "remove.dat",
        "rotate.dat",
        "unlock-state.dat",
        "app.log",
        "crash.log",
        "cloud-sync-profile.dat",
        "cloud_sync.dat"
    ];

    private static readonly string[] ProtectedExtensions =
    [
        ".svault",
        ".swbackup",
        ".swtransfer",
        ".svbackup",
        ".dmp",
        ".key",
        ".pfx"
    ];

    internal static bool IsProtectedUserDataRelativePath(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath)) return false;
        string[] segments = relativePath.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        foreach (string seg in segments)
        {
            if (ProtectedDirectoryNames.Any(p => seg.Equals(p, StringComparison.OrdinalIgnoreCase))) return true;
            if (seg.StartsWith("IsolatedDownloads", StringComparison.OrdinalIgnoreCase)) return true;
            if (seg.StartsWith("Stealth_WebProfile_", StringComparison.OrdinalIgnoreCase)) return true;
        }
        string fileName = segments.Length > 0 ? segments[^1] : relativePath;
        if (ProtectedFilePrefixes.Any(p => fileName.Equals(p, StringComparison.OrdinalIgnoreCase) ||
                                           fileName.StartsWith(p + ".", StringComparison.OrdinalIgnoreCase)))
            return true;
        string ext = Path.GetExtension(fileName);
        return ProtectedExtensions.Any(e => ext.Equals(e, StringComparison.OrdinalIgnoreCase));
    }

    internal static bool TryHandleCommandLine(string[] args, out int exitCode)
    {
        exitCode = 0;
        if (args == null || args.Length == 0) return false;

        if (args.Any(a => string.Equals(a, ApplyUpdateArg, StringComparison.OrdinalIgnoreCase)))
        {
            exitCode = RunningElevated() ? 2 : RunApplyFromArgs(args);
            return true;
        }

        // Post-update cleanup runs in the background while normal app startup continues.
        string? cleanupPath = GetRawArg(args, PostUpdateCleanupArg);
        if (!string.IsNullOrWhiteSpace(cleanupPath) && !RunningElevated())
        {
            SchedulePostUpdateCleanup(cleanupPath);
        }

        return false;
    }

    private static string? GetRawArg(string[] args, string flag)
    {
        int idx = Array.FindIndex(args, a => string.Equals(a, flag, StringComparison.OrdinalIgnoreCase));
        if (idx >= 0 && idx + 1 < args.Length && !args[idx + 1].StartsWith("--", StringComparison.Ordinal))
            return args[idx + 1];
        return null;
    }

    private static void SchedulePostUpdateCleanup(string rawPath)
    {
        try
        {
            string updatesRoot = Path.GetFullPath(AppUpdateService.GetDefaultUpdatesRoot())
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            string full = Path.GetFullPath(rawPath);
            if (!IsOwnedStage(updatesRoot, full)) return;

            _ = Task.Run(async () =>
            {
                for (int attempt = 0; attempt < 10; attempt++)
                {
                    await Task.Delay(attempt == 0 ? 1500 : 1000);
                    AppUpdateService.TryDeleteDirectory(full);
                    if (!Directory.Exists(full)) break;
                }
                AppUpdateService.CleanupStaleStages(AppUpdateService.GetDefaultUpdatesRoot(), keepStageRoot: null);
            });
        }
        catch { }
    }

    private static int RunApplyFromArgs(string[] args)
    {
        try
        {
            string? pidStr = GetRawArg(args, "--pid");
            string? sourceDir = GetRawArg(args, "--source");
            string? targetDir = GetRawArg(args, "--target");
            string? stageRoot = GetRawArg(args, "--stage-root");

            if (!int.TryParse(pidStr, out int oldPid) || oldPid <= 0 ||
                string.IsNullOrWhiteSpace(sourceDir) ||
                string.IsNullOrWhiteSpace(targetDir))
            {
                return 2;
            }

            string fullSource = Path.GetFullPath(sourceDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string fullTarget = Path.GetFullPath(targetDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string updatesRoot = Path.GetFullPath(AppUpdateService.GetDefaultUpdatesRoot())
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;

            // Security boundary: updater only accepts staged packages from the per-user Updates root.
            if (stageRoot == null || !IsOwnedStage(updatesRoot, Path.GetFullPath(stageRoot)) ||
                !fullSource.Equals(Path.Combine(Path.GetFullPath(stageRoot), "app"), StringComparison.OrdinalIgnoreCase) ||
                !fullSource.Equals(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory), StringComparison.OrdinalIgnoreCase)) return 2;
            if (fullSource.Equals(fullTarget, StringComparison.OrdinalIgnoreCase)) return 2;
            if (!Directory.Exists(fullSource) || !File.Exists(Path.Combine(fullSource, "StealthWorkspace.exe"))) return 2;
            if (!Directory.Exists(fullTarget) || !File.Exists(Path.Combine(fullTarget, "StealthWorkspace.exe"))) return 2;
            if (!SafeFileSystem.IsPlainPath(fullSource) || !SafeFileSystem.IsPlainPath(fullTarget)) return 2;

            WaitForParentExit(oldPid, TimeSpan.FromSeconds(30));

            using var lease = AcquireUpdateMutex(TimeSpan.FromSeconds(15));
            if (lease == null)
            {
                ShowUpdateError("检测到 Stealth 仍在运行，自动更新已取消。\n\n请完全关闭所有 Stealth 窗口后再试。");
                return 2;
            }

            string backupDir = Path.Combine(
                AppUpdateService.GetDefaultUpdatesRoot(),
                ".prev-" + Guid.NewGuid().ToString("N")[..12]);

            bool ok = ApplyDirectorySwap(
                fullSource,
                fullTarget,
                backupDir,
                verifyCallback: () => VerifyTargetStartup(fullTarget),
                out string? errorMessage);

            // Release the single-instance mutex before launching the updated app!
            lease.Dispose();

            if (!ok)
            {
                ShowUpdateError($"自动更新未能完成。\n\n{errorMessage ?? "未知错误"}");
                return 2;
            }

            // Relaunch the updated app and ask it to delete the staging folder once we exit.
            var psi = new ProcessStartInfo
            {
                FileName = Path.Combine(fullTarget, "StealthWorkspace.exe"),
                WorkingDirectory = fullTarget,
                UseShellExecute = false
            };
            if (!string.IsNullOrWhiteSpace(stageRoot))
            {
                string fullStage = Path.GetFullPath(stageRoot);
                if (fullStage.StartsWith(updatesRoot, StringComparison.OrdinalIgnoreCase))
                {
                    psi.ArgumentList.Add(PostUpdateCleanupArg);
                    psi.ArgumentList.Add(fullStage);
                }
            }
            Process.Start(psi);
            return 0;
        }
        catch (Exception ex)
        {
            ShowUpdateError("自动更新过程中出现意外错误：" + ex.Message);
            return 2;
        }
    }

    internal static bool ApplyDirectorySwap(
        string sourceDir,
        string targetDir,
        string backupDir,
        Func<bool>? verifyCallback,
        out string? errorMessage)
    {
        errorMessage = null;
        string fullSource = Path.GetFullPath(sourceDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string fullTarget = Path.GetFullPath(targetDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        if (!SafeFileSystem.IsPlainPath(fullSource) || !SafeFileSystem.IsPlainPath(fullTarget) ||
            Directory.Exists(backupDir) || File.Exists(backupDir))
        {
            errorMessage = "更新路径不允许包含符号链接或目录联接。";
            return false;
        }

        var sourceFiles = new List<string>();
        var directories = new Stack<string>();
        directories.Push(fullSource);
        while (directories.TryPop(out string? directory))
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
            {
                var attributes = File.GetAttributes(entry);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                {
                    errorMessage = "更新包包含重定向目录或文件。";
                    return false;
                }
                if ((attributes & FileAttributes.Directory) != 0) directories.Push(entry);
                else sourceFiles.Add(entry);
            }
        }

        var plan = new List<(string Relative, string Source, string Target, string Sha256, bool Existed, string? PrevSha)>();
        foreach (string src in sourceFiles)
        {
            if (!SafeFileSystem.IsPlainPath(src))
            {
                errorMessage = "更新包包含符号链接文件。";
                return false;
            }
            string relative = Path.GetRelativePath(fullSource, src);
            if (IsProtectedUserDataRelativePath(relative))
            {
                errorMessage = $"更新包包含受保护的用户数据路径：{relative}";
                return false;
            }
            string dst = Path.GetFullPath(Path.Combine(fullTarget, relative));
            if (!dst.StartsWith(fullTarget + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                errorMessage = "更新目标路径越界。";
                return false;
            }

            string srcSha = ComputeFileSha256(src);
            bool existed = File.Exists(dst);
            if (existed && !SafeFileSystem.IsPlainPath(dst))
            {
                errorMessage = "安装目录包含重定向文件。";
                return false;
            }
            string? prevSha = existed ? ComputeFileSha256(dst) : null;
            if (existed && string.Equals(srcSha, prevSha, StringComparison.OrdinalIgnoreCase))
                continue; // Unchanged file

            plan.Add((relative, src, dst, srcSha, existed, prevSha));
        }

        SafeFileSystem.EnsureWorkspaceDirectory(backupDir);
        var applied = new List<(string Relative, string Target, bool Existed, string BackupPath)>();

        try
        {
            // 1. Back up every file that will be overwritten
            foreach (var entry in plan)
            {
                string backupPath = Path.Combine(backupDir, entry.Relative);
                if (entry.Existed)
                {
                    string? bpDir = Path.GetDirectoryName(backupPath);
                    if (!string.IsNullOrEmpty(bpDir)) SafeFileSystem.EnsureWorkspaceDirectory(bpDir);
                    File.Copy(entry.Target, backupPath, overwrite: false);
                    if (!string.Equals(ComputeFileSha256(backupPath), entry.PrevSha, StringComparison.OrdinalIgnoreCase))
                        throw new IOException($"备份校验失败：{entry.Relative}");
                }
            }

            // 2. Copy new/updated files with brief lock retries and SHA-256 verification
            foreach (var entry in plan)
            {
                string backupPath = Path.Combine(backupDir, entry.Relative);
                string? dstDir = Path.GetDirectoryName(entry.Target);
                if (!string.IsNullOrEmpty(dstDir)) SafeFileSystem.EnsureWorkspaceDirectory(dstDir);
                applied.Add((entry.Relative, entry.Target, entry.Existed, backupPath));

                CopyFileWithRetry(entry.Source, entry.Target, attempts: 12);
                if (!string.Equals(ComputeFileSha256(entry.Target), entry.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new IOException($"写入校验失败：{entry.Relative}");
            }

            // 3. Run startup sanity check on the newly updated binary
            if (verifyCallback != null && !verifyCallback())
                throw new InvalidOperationException("新版本启动自检未通过。");

            // Success — clean up backup directory
            AppUpdateService.TryDeleteDirectory(backupDir);
            return true;
        }
        catch (Exception ex)
        {
            errorMessage = ex.Message;
            bool restored = true;
            // Automatic rollback in reverse order
            for (int i = applied.Count - 1; i >= 0; i--)
            {
                var item = applied[i];
                try
                {
                    if (item.Existed)
                        CopyFileWithRetry(item.BackupPath, item.Target, attempts: 6);
                    else if (!item.Existed && File.Exists(item.Target))
                        File.Delete(item.Target);
                }
                catch { restored = false; }
            }
            if (restored) AppUpdateService.TryDeleteDirectory(backupDir);
            else errorMessage += $"。部分文件恢复失败，恢复副本保存在 {backupDir}";
            return false;
        }
    }

    private static bool VerifyTargetStartup(string targetDir)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = Path.Combine(targetDir, "StealthWorkspace.exe"),
                WorkingDirectory = targetDir,
                UseShellExecute = false
            };
            psi.ArgumentList.Add(SmokeTest.PackageStartupArgument);
            using var proc = Process.Start(psi);
            if (proc == null) return false;
            if (!proc.WaitForExit(25000))
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                return false;
            }
            return proc.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    private static void CopyFileWithRetry(string source, string destination, int attempts)
    {
        for (int i = 0; i < attempts; i++)
        {
            try
            {
                using var parent = new SafeFileSystem.PinnedParent(destination, workspace: false);
                string temp = Path.Combine(Path.GetDirectoryName(destination)!, ".swap-" + Guid.NewGuid().ToString("N"));
                using var input = File.OpenRead(source);
                var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                try
                {
                    using (output) input.CopyTo(output);
                    File.Move(temp, destination, overwrite: true);
                }
                catch
                {
                    File.Delete(temp);
                    throw;
                }
                return;
            }
            catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && i < attempts - 1)
            {
                Thread.Sleep(250);
            }
        }
    }

    private static void WaitForParentExit(int pid, TimeSpan timeout)
    {
        try
        {
            using var proc = Process.GetProcessById(pid);
            proc.WaitForExit((int)timeout.TotalMilliseconds);
        }
        catch (ArgumentException)
        {
            // Process already exited.
        }
        catch { }
    }

    private static IDisposable? AcquireUpdateMutex(TimeSpan timeout)
    {
        var scope = new NamedWaitHandleOptions { CurrentUserOnly = true, CurrentSessionOnly = true };
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                var mutex = new Mutex(initiallyOwned: true, @"Local\StealthWorkspace.Instance.v1", scope, out bool createdNew);
                if (createdNew) return new MutexLease(mutex);
                mutex.Dispose();
            }
            catch { }
            Thread.Sleep(200);
        }
        return null;
    }

    private sealed class MutexLease(Mutex mutex) : IDisposable
    {
        private Mutex? _mutex = mutex;
        public void Dispose()
        {
            var m = Interlocked.Exchange(ref _mutex, null);
            if (m == null) return;
            try { m.ReleaseMutex(); } catch { }
            try { m.Dispose(); } catch { }
        }
    }

    private static bool IsOwnedStage(string updatesRoot, string full) =>
        string.Equals(Path.GetDirectoryName(full), Path.TrimEndingDirectorySeparator(updatesRoot), StringComparison.OrdinalIgnoreCase) &&
        AppUpdateService.IsStageName(Path.GetFileName(full)) && SafeFileSystem.IsPlainPath(full);

    private static string ComputeFileSha256(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    private static void ShowUpdateError(string message)
    {
        try
        {
            NativeMethods.MessageBoxW(IntPtr.Zero, message, "Stealth 自动更新", 0x00000010 /* MB_ICONERROR */);
        }
        catch { }
    }
}

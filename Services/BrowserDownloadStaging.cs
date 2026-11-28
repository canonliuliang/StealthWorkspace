using System.Diagnostics;

namespace StealthWorkspace.Services;

// WebView2's DownloadStarting supplies a file path even for POST, generated blobs,
// and authenticated attachments. Keep that file out of the visible download folder.
internal sealed class BrowserDownloadStaging
{
    internal const string RootName = "DownloadStaging";
    private static readonly object CleanupGate = new();
    private static readonly HashSet<Task<bool>> ActiveCleanup = [];
    private readonly string _directory;
    private Task<bool>? _cleanup;
    internal string FilePath { get; }

    internal BrowserDownloadStaging(SettingsService.BookmarkSession? workspace, string fileName)
    {
        string name = $"session-{Environment.ProcessId}-{Guid.NewGuid():N}";
        _directory = BrowserDownloadFolders.Prepare(workspace, name);
        // Preserve the browser's ordinary file-type handling while keeping the
        // site's suggested filename out of the filesystem.
        FilePath = Path.Combine(_directory, "payload" + Path.GetExtension(BrowserDownloadPath.SanitizeName(fileName)));
    }

    internal FileStream OpenCompleted(SafeShred.FileIdentity identity)
    {
        if (!SafeFileSystem.IsPlainWorkspacePath(FilePath) || SafeShred.IsHardLink(FilePath))
            throw new IOException("临时下载文件位置已改变。");
        var input = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.SequentialScan);
        try
        {
            if (SafeShred.CaptureIdentity(input.SafeFileHandle) != identity)
                throw new IOException("临时下载文件已改变。");
            return input;
        }
        catch { input.Dispose(); throw; }
    }

    internal Task<bool> ReleaseAsync()
    {
        lock (CleanupGate)
        {
            if (_cleanup != null && !(_cleanup.IsCompletedSuccessfully && !_cleanup.Result)) return _cleanup;
            _cleanup = Task.Run(CleanWithRetriesAsync);
            ActiveCleanup.Add(_cleanup);
            _ = _cleanup.ContinueWith(done => { lock (CleanupGate) ActiveCleanup.Remove(done); },
                CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            return _cleanup;
        }
    }

    internal static Task FinishCleanupAsync()
    {
        lock (CleanupGate) return Task.WhenAll(ActiveCleanup);
    }

    private async Task<bool> CleanWithRetriesAsync()
    {
        for (int attempt = 0; attempt < 4; attempt++)
        {
            if (CleanDirectory(_directory)) return true;
            await Task.Delay(200 * (attempt + 1)).ConfigureAwait(false);
        }
        AppLog.Warn("下载暂存仍被占用，将在下次启动时重试清理");
        return false;
    }

    internal static void SweepStale()
    {
        foreach (string home in BrowserDownloadFolders.Homes())
        {
            string root = Path.Combine(home, RootName);
            if (!Directory.Exists(root) || !SafeFileSystem.IsPlainWorkspacePath(root)) continue;
            try
            {
                foreach (string dir in Directory.EnumerateDirectories(root, "session-*"))
                {
                    string[] parts = Path.GetFileName(dir).Split('-');
                    if (parts.Length != 3 || !int.TryParse(parts[1], out int pid) || pid <= 0 ||
                        !Guid.TryParseExact(parts[2], "N", out _)) continue;
                    try
                    {
                        using var process = Process.GetProcessById(pid);
                        // A recycled PID may now belong to a different process.
                        if (!process.HasExited && process.StartTime.ToUniversalTime() <= Directory.GetCreationTimeUtc(dir)) continue;
                    }
                    catch (ArgumentException) { }
                    catch (System.ComponentModel.Win32Exception) { continue; }
                    CleanDirectory(dir);
                }
            }
            catch (Exception ex) { AppLog.Warn("检查下载暂存：" + ex.GetType().Name); }
        }
    }

    private static bool CleanDirectory(string directory)
    {
        try
        {
            if (!Directory.Exists(directory)) return true;
            if (!SafeFileSystem.IsPlainWorkspacePath(directory)) return false;
            foreach (string file in SafeFileSystem.EnumerateFiles(directory, false, out _, workspace: true))
            {
                string name = Path.GetFileName(file);
                if (name == "payload" || name.StartsWith("payload.", StringComparison.Ordinal) ||
                    name.EndsWith(".crdownload", StringComparison.OrdinalIgnoreCase))
                    SafeShred.OverwriteAndDelete(file, 1, workspace: true);
            }
            Directory.Delete(directory, recursive: false);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { return false; }
    }
}

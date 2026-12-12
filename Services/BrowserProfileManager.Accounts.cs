using System.Runtime.InteropServices;
using System.Collections.Concurrent;
using Microsoft.UI.Dispatching;
using Microsoft.Web.WebView2.Core;

namespace StealthWorkspace.Services;

public static partial class BrowserProfileManager
{
    internal const CoreWebView2BrowsingDataKinds SessionHistoryKinds =
        CoreWebView2BrowsingDataKinds.BrowsingHistory | CoreWebView2BrowsingDataKinds.DownloadHistory | CoreWebView2BrowsingDataKinds.DiskCache;
    private const CoreWebView2BrowsingDataKinds VisitAndDownloadHistory =
        CoreWebView2BrowsingDataKinds.BrowsingHistory | CoreWebView2BrowsingDataKinds.DownloadHistory;
    private const int ServerExecutionFailed = unchecked((int)0x80080005);
    private const int InvalidWindowHandle = unchecked((int)0x80070578);
    private static SettingsService.BookmarkSession? _environmentWorkspace;
    private static DispatcherQueue? _ownerDispatcher;
    private static BrowserEntryHistoryGate _entryHistory = new();
    internal sealed class HistoryResults
    {
        internal bool LastPersonal { get; set; } = true;
        internal bool LastShutdown { get; private set; } = true;
        internal void RecordShutdown(bool personal, bool success)
        {
            if (personal) LastPersonal = success;
            LastShutdown = success;
        }
    }
    private static readonly HistoryResults _historyResults = new();
    private static readonly ConcurrentDictionary<string, Task<bool>> PendingAccountCleanup = new(StringComparer.OrdinalIgnoreCase);
    internal static bool LastPersonalHistoryCleanupSucceeded => _historyResults.LastPersonal;

    private static void RequireCurrentWorkspace(SettingsService.BookmarkSession? session)
    {
        if (session == null || !ReferenceEquals(session, SettingsService.Instance.ActiveBookmarkSession) ||
            !VaultService.Instance.IsUnlocked || VaultService.Instance.IsDecoyMode != session.Temporary)
            throw new OperationCanceledException("浏览空间已锁定或切换。");
    }

    internal static async Task PrepareForNavigationAsync(CoreWebView2 core, CoreWebView2Environment environment, SettingsService.BookmarkSession? session,
        Action? waitingForCleanup = null, CancellationToken cancellationToken = default, Action<Task>? ownsRecovery = null)
    {
        RequireCurrentWorkspace(session);
        if (!ReferenceEquals(environment, _sharedEnvironment) || !ReferenceEquals(_environmentWorkspace, session) || _sessionEnding != null)
            throw new OperationCanceledException("浏览空间正在关闭。");
        core.Profile.PreferredTrackingPreventionLevel = CoreWebView2TrackingPreventionLevel.Balanced;
        if (!session!.Temporary)
        {
            // An environment can outlive its crashed browser process. Each new
            // native writer must finish recovery before any tab navigates.
            uint process = core.BrowserProcessId;
            var gate = _entryHistory;
            Task Clear()
            {
                RequireCurrentWorkspace(session);
                if (_sessionEnding != null || !ReferenceEquals(environment,_sharedEnvironment) || core.BrowserProcessId != process)
                    throw new OperationCanceledException("浏览空间正在关闭。");
                var profile = core.Profile;
                return SmokeTest.UiSmoke && EntryHistoryAudit is { } audit
                    ? audit(() => profile.ClearBrowsingDataAsync(SessionHistoryKinds).AsTask())
                    : profile.ClearBrowsingDataAsync(SessionHistoryKinds).AsTask();
            }
            try { await gate.WaitAsync(process, Clear, TimeSpan.FromSeconds(12), cancellationToken, ownsRecovery); }
            catch (BrowserHistoryUnavailableException ex) when (ex.InnerException is TimeoutException)
            {
                RequireCurrentWorkspace(session);
                if (_sessionEnding != null || !ReferenceEquals(environment, _sharedEnvironment) || core.BrowserProcessId != process)
                    throw new OperationCanceledException("浏览空间正在关闭。");
                waitingForCleanup?.Invoke();
                // Keep the navigation pending while the shared native cleanup finishes on a cold start.
                await gate.WaitAsync(process, Clear, TimeSpan.FromSeconds(30), cancellationToken, ownsRecovery);
            }
            RequireCurrentWorkspace(session);
            if (_sessionEnding != null || core.BrowserProcessId != process || !ReferenceEquals(_sharedEnvironment, environment) || !ReferenceEquals(session, _environmentWorkspace))
                throw new OperationCanceledException("浏览空间正在关闭。");
            _historyResults.LastPersonal = true;
        }
    }

    private sealed class HistoryFinalizer
    {
        internal readonly CancellationTokenSource Lifetime = new();
        internal readonly TaskCompletionSource<bool> ControllerReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource<bool> UserTabsClosed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource<bool> HistoryCleared = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly Task<bool> Completion;

        internal HistoryFinalizer(CoreWebView2Environment environment, string directory) =>
            Completion = ClearClosedProfileHistoryAsync(environment, directory, this);
    }

    internal static Func<Func<Task>, Task>? EntryHistoryAudit { private get; set; }
    internal static bool SimulateExpiredHistoryController { private get; set; }
    private static HistoryFinalizer? _preparedFinalizer;

    // Closing the last WebView lets the native browser process begin exiting.
    // Establish the invisible controller while that browser is still alive.
    // It never navigates and does not clear data until every user tab closed.
    internal static async Task PrepareLastControllerForShutdownAsync(CoreWebView2 core)
    {
        if (_environmentWorkspace is not { Temporary: false } workspace || _sharedEnvironment is not { } environment ||
            Volatile.Read(ref _environmentUsers) != 1 ||
            (_sessionEnding == null && ReferenceEquals(SettingsService.Instance.ActiveBookmarkSession, workspace) && VaultService.Instance.IsUnlocked))
            return;
        try { core.Stop(); core.IsMuted = true; } catch { }
        if (SmokeTest.Enabled) SmokeTest.Report("history cleanup: handing off last live browser tab");
        var finalizer = _preparedFinalizer ??= new HistoryFinalizer(environment, _sharedUserDataDirectory!);
        try { await finalizer.ControllerReady.Task.WaitAsync(TimeSpan.FromSeconds(2)); }
        catch (TimeoutException) { AppLog.Warn("浏览内核正在交接清理操作，已继续释放网页。"); }
    }

    private static async Task<bool> FinishHistoryWithinDeadlineAsync(CoreWebView2Environment environment, string directory)
    {
        var owner = _profileOwnerLease ?? throw new InvalidOperationException("网站账户目录的所有权已失效。");
        var finalizer = _preparedFinalizer ?? new HistoryFinalizer(environment, directory);
        _preparedFinalizer = null;
        // A native operation can outlast the caller's timeout. Keep the directory
        // exclusively owned until that operation ends, even if the vault changes.
        var work = DrainEntryAndFinishAsync(_entryHistory, finalizer, owner);
        _profileOwnerLease = null;
        PendingAccountCleanup[directory] = work;
        try
        {
            // Creating the cleanup controller can take most of a slow cold start.
            // Observe readiness, history and cache separately while keeping the
            // previous 24 second total bound and exclusive ownership of this profile.
            var elapsed = System.Diagnostics.Stopwatch.StartNew();
            TimeSpan NextPhase() => TimeSpan.FromMilliseconds(
                Math.Clamp(24000 - elapsed.ElapsedMilliseconds, 0L, 12000L));
            await Task.WhenAny(work, finalizer.ControllerReady.Task).WaitAsync(NextPhase()).ConfigureAwait(false);
            var first = await Task.WhenAny(work, finalizer.HistoryCleared.Task)
                .WaitAsync(NextPhase()).ConfigureAwait(false);
            return first == work ? await work.ConfigureAwait(false) :
                await work.WaitAsync(NextPhase()).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            finalizer.Lifetime.Cancel();
            finalizer.UserTabsClosed.TrySetResult(false);
            AppLog.Warn("浏览历史清理超时。其他空间可以继续；此空间须等待内核结束该操作。");
            return false;
        }
        finally
        {
            // A late completion cannot remove the guard of a subsequent session.
            _ = work.ContinueWith(_ =>
            {
                PendingAccountCleanup.TryRemove(new KeyValuePair<string, Task<bool>>(directory,work));
                finalizer.Lifetime.Dispose();
            },
                CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }

    private static async Task<bool> DrainEntryAndFinishAsync(BrowserEntryHistoryGate entry, HistoryFinalizer finalizer, FileStream owner)
    {
        using (owner)
        {
            await entry.WaitForDrainAsync().ConfigureAwait(false);
            finalizer.UserTabsClosed.TrySetResult(true);
            return await finalizer.Completion.ConfigureAwait(false);
        }
    }

    private static async Task WaitForPreviousHistoryOperationAsync(string directory)
    {
        if (!PendingAccountCleanup.TryGetValue(directory, out var prior)) return;
        // A hang in WebView2 must not make a second profile attach, hold the
        // other workspace's lock indefinitely or silently bypass history removal.
        try { await prior.WaitAsync(TimeSpan.FromSeconds(2)); }
        catch (TimeoutException ex) { throw new BrowserHistoryUnavailableException("上次的浏览记录仍在清理，请稍后点击重试。", ex); }
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("WinUI.Interop", "WUI4001",
        Justification = "This native composition controller is created asynchronously without a XAML WebView2 control.")]
    private static Task<bool> ClearClosedProfileHistoryAsync(CoreWebView2Environment environment, string directory, HistoryFinalizer finalizer)
    {
        var token = finalizer.Lifetime.Token;
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var dispatcher = _ownerDispatcher;
        if (dispatcher == null || !dispatcher.TryEnqueue(async () =>
        {
            if (token.IsCancellationRequested) { finalizer.ControllerReady.TrySetResult(false); completion.TrySetResult(false); return; }
            nint window = 0;
            CoreWebView2Controller? maintenance = null;
            Windows.Foundation.IAsyncInfo? nativeWork = null;
            bool cleared = false;
            string phase = "创建维护控制器";
            using var registration = token.Register(() =>
            {
                try { dispatcher.TryEnqueue(() =>
                {
                    try { nativeWork?.Cancel(); } catch { }
                    try { maintenance?.Close(); } catch { }
                }); } catch { }
            });
            try
            {
                token.ThrowIfCancellationRequested();
                window = CreateWindowExW(0, "STATIC", "", 0x80000000u, 0, 0, 1, 1, 0, 0, 0, 0);
                if (window == 0) throw new IOException("无法创建网站历史清理窗口。");
                var reference = CoreWebView2ControllerWindowReference.CreateFromWindowHandle((ulong)window);
                async Task<CoreWebView2Controller> CreateController(CoreWebView2Environment source)
                {
                    // Use the same composition hosting as the regular WinUI WebView.
                    // No root visual is attached, so the maintenance page is never displayed.
                    var creation = source.CreateCoreWebView2CompositionControllerAsync(reference);
                    nativeWork = creation;
                    return await creation;
                }
                try
                {
                    if (SmokeTest.UiSmoke && AppPaths.HasDataRootOverride && SimulateExpiredHistoryController)
                    {
                        SimulateExpiredHistoryController = false;
                        throw new COMException("Synthetic retired browser process.", ServerExecutionFailed);
                    }
                    maintenance = await CreateController(environment);
                }
                catch (Exception ex) when (ex.HResult is ServerExecutionFailed or InvalidWindowHandle)
                {
                    // The last real tab can close while its workspace is still unlocked.
                    // The retained environment may then refer to a retired browser server.
                    // Retry only controller creation, before any browsing data is cleared.
                    finalizer.ControllerReady.TrySetResult(false);
                    await finalizer.UserTabsClosed.Task;
                    token.ThrowIfCancellationRequested();
                    phase = "恢复原网站账户环境";
                    var createEnvironment = CoreWebView2Environment.CreateWithOptionsAsync(
                        string.Empty, directory, CreateEnvironmentOptions());
                    nativeWork = createEnvironment;
                    var replacement = await createEnvironment;
                    token.ThrowIfCancellationRequested();
                    if (!IsSameDirectory(replacement.UserDataFolder, directory))
                        throw new IOException("恢复的浏览内核不属于原网站账户目录。");
                    phase = "恢复维护控制器";
                    maintenance = await CreateController(replacement);
                    if (SmokeTest.Enabled) SmokeTest.Report("history cleanup: recreated maintenance controller for the same account directory");
                }
                token.ThrowIfCancellationRequested();
                finalizer.ControllerReady.TrySetResult(true);
                if (SmokeTest.Enabled) SmokeTest.Report("history cleanup: maintenance controller ready");
                await finalizer.UserTabsClosed.Task;
                token.ThrowIfCancellationRequested();
                phase = "清理访问和下载记录";
                var profile = maintenance.CoreWebView2.Profile;
                var clear = profile.ClearBrowsingDataAsync(VisitAndDownloadHistory);
                nativeWork = clear;
                await clear;
                finalizer.HistoryCleared.TrySetResult(true);
                if (SmokeTest.Enabled) SmokeTest.Report("history cleanup: native visit and download records cleared");
                token.ThrowIfCancellationRequested();
                phase = "清理磁盘缓存";
                clear = profile.ClearBrowsingDataAsync(CoreWebView2BrowsingDataKinds.DiskCache);
                nativeWork = clear;
                await clear;
                cleared = true;
                if (SmokeTest.Enabled) SmokeTest.Report("history cleanup: native history, downloads and disk cache cleared");
            }
            catch (Exception ex) { AppLog.Warn($"网站历史清理未确认（{phase}），将在下次导航前重试：" + DescribeErrorCode(ex)); }
            finally
            {
                try { maintenance?.Close(); } catch { }
                if (window != 0) DestroyWindow(window);
                finalizer.ControllerReady.TrySetResult(false);
                completion.TrySetResult(cleared);
            }
        }))
        {
            finalizer.ControllerReady.TrySetResult(false);
            completion.TrySetResult(false);
        }
        return completion.Task;
    }

    [DllImport("user32.dll", CharSet=CharSet.Unicode, ExactSpelling=true)]
    private static extern nint CreateWindowExW(uint exStyle, string className, string name, uint style, int x, int y, int w, int h, nint parent, nint menu, nint instance, nint param);
    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(nint window);

    internal static async Task ReleaseProfileForReplacementAsync(string directory)
    {
        bool OwnsActive() => IsSameDirectory(directory, _sharedUserDataDirectory);
        await WaitForPreviousHistoryOperationAsync(directory);
        if (!OwnsActive()) return;
        if (Volatile.Read(ref _sessionEnding) is { } ending) await ending.Task;
        if (OwnsActive() && !await ShutdownAsync() && OwnsActive())
            throw new IOException("浏览器仍在使用这个保险箱的网站账户，请关闭网页后重试。");
        await WaitForPreviousHistoryOperationAsync(directory);
    }
}

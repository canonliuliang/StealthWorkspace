using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using StealthWorkspace.Controls;
using StealthWorkspace.Pages;
using StealthWorkspace.Services;

namespace StealthWorkspace;

// Secondary windows share the unlocked session. The primary shell owns the vault,
// browser environment, global hotkey and final shutdown.
internal sealed class BrowserWindow : Window
{
    private static readonly Dictionary<Microsoft.UI.WindowId, BrowserWindow> WindowsById = new();
    private readonly TaskCompletionSource<BrowserTabControl?> _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Frame _frame = new();
    private readonly SettingsService.BookmarkSession _workspace;
    private readonly nint _handle;
    private readonly Microsoft.UI.WindowId _id;
    private bool _retiring;
    private bool _closing;
    private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private XamlRoot? _root;
    internal BrowserPage Primary { get; }
    internal string? InitialUrl { get; }
    internal BrowserPage Page => (BrowserPage)_frame.Content;
    private bool HasCurrentWorkspace => MainWindow.Current?.CanAccessWorkspace == true && BrowserDownloadPath.IsCurrentWorkspace(_workspace);
    internal bool AcceptsNavigation => !_closing && !_retiring && HasCurrentWorkspace;
    internal static IEnumerable<BrowserWindow> All => WindowsById.Values.Where(window => !window._retiring && !window._closing).ToArray();

    private BrowserWindow(BrowserPage opener, string? url, SettingsService.BookmarkSession workspace)
    {
        _workspace = workspace;
        Primary = opener.DetachedHost?.Primary ?? opener;
        InitialUrl = url;
        Title = "Stealth · 浏览器";
        _handle = WinRT.Interop.WindowNative.GetWindowHandle(this);
        _id = AppWindow.Id;
        _frame.RequestedTheme = opener.ActualTheme;
        if (MainWindow.Current?.Content is Panel shell) _frame.Background = shell.Background;
        _frame.Navigate(typeof(BrowserPage));
        Page.DetachedHost = this;
        _frame.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("ms-appx:///Controls/PanelResources.xaml") });
        Content = _frame;
        WindowsById.Add(_id, this);
        Closed += OnClosed;
        if (AppWindowTitleBar.IsCustomizationSupported())
        {
            ExtendsContentIntoTitleBar = true;
            AppWindow.TitleBar.ButtonBackgroundColor = Microsoft.UI.Colors.Transparent;
            AppWindow.TitleBar.ButtonInactiveBackgroundColor = Microsoft.UI.Colors.Transparent;
            MainWindow.ApplyCaptionColors(AppWindow.TitleBar, opener.ActualTheme);
            SetTitleBar(Page.TabDragRegion);
        }
        if (!ApplyProtection()) { Close(); throw new InvalidOperationException("无法为此窗口应用当前显示保护。"); }
        try { AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico")); }
        catch (Exception ex) { AppLog.Warn("设置浏览器窗口图标失败", ex); }
        AppWindow.Changed += OnWindowChanged;
        AppWindow.Closing += OnClosing;
    }

    internal static BrowserWindow? ForHandle(nint handle) => WindowsById.Values.FirstOrDefault(window => window._handle == handle);

    internal static BrowserWindow? ForRoot(XamlRoot? root) => root?.ContentIslandEnvironment is { } island &&
        WindowsById.TryGetValue(island.AppWindowId, out var window) ? window : null;

    internal static async Task<BrowserTabControl?> OpenAsync(BrowserPage opener, string? url)
    {
        var session = SettingsService.Instance.ActiveBookmarkSession;
        long generation = opener.WindowSessionGeneration;
        bool CanOpen() => opener.CanOpenBrowserWindow && opener.WindowSessionGeneration == generation &&
            BrowserDownloadPath.IsCurrentWorkspace(session);
        if (session == null || !CanOpen()) return null;
        BrowserWindow? window = null;
        try
        {
            window = new BrowserWindow(opener, url, session);
            window.Activate();
            var tab = await window._ready.Task.WaitAsync(TimeSpan.FromSeconds(10));
            if (CanOpen() && tab != null && window.AcceptsNavigation) return tab;
        }
        catch (Exception ex) { AppLog.Warn("打开浏览器窗口失败", ex); }
        if (window != null) await window.ReleaseAndCloseAsync();
        return null;
    }

    internal void TabReady(BrowserTabControl? tab)
    {
        _root = _frame.XamlRoot;
        if (_root != null) _root.Changed += OnRootChanged;
        UpdateCaption();
        _ready.TrySetResult(tab);
    }
    internal bool BrowserVisible => AcceptsNavigation && _frame.Visibility == Visibility.Visible && AppWindow.IsVisible && AppWindow.Presenter is not OverlappedPresenter { State: OverlappedPresenterState.Minimized };

    private void OnWindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (sender.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized })
        {
            if (AcceptsNavigation) MainWindow.Current?.QueueLockFromSecondaryMinimize();
            return;
        }
        if (args.DidPresenterChange || args.DidPositionChange || args.DidSizeChange) UpdateCaption();
        if (args.DidVisibilityChange || args.DidPresenterChange || args.DidSizeChange)
        {
            if (!AcceptsNavigation)
            {
                ConcealContent();
                if (sender.IsVisible) DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.High, () =>
                {
                    if (ReferenceEquals(WindowsById.GetValueOrDefault(_id), this) && !AcceptsNavigation && AppWindow.IsVisible) AppWindow.Hide();
                });
                return;
            }
            Page.UpdateDetachedVisibility(BrowserVisible);
        }
    }

    private void ConcealContent()
    {
        _frame.Visibility = Visibility.Collapsed;
        _frame.IsEnabled = false;
        Page.UpdateDetachedVisibility(false);
        WorkspaceDialogs.CloseTransientPopups(_root);
    }

    private void OnRootChanged(XamlRoot root, XamlRootChangedEventArgs args) => UpdateCaption();

    private void UpdateCaption()
    {
        if (!ExtendsContentIntoTitleBar || _root == null) return;
        Page.SetCaptionSpace(AppWindow.Presenter.Kind != AppWindowPresenterKind.FullScreen,
            AppWindow.TitleBar.RightInset / _root.RasterizationScale);
    }

    // A WebView2 download cannot outlive its owning native window. Retire the
    // browser surfaces in the same XAML island while its downloads finish.
    private void OnClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        args.Cancel = true;
        RequestClose();
    }

    internal void RequestClose()
    {
        if (!_closing && !RetireForDownloads()) _ = ReleaseAndCloseAsync();
    }

    private bool RetireForDownloads()
    {
        if (_retiring) return true;
        if (!VaultService.Instance.IsUnlocked || !Page.HasDetachedDownloads) return false;
        _retiring = true;
        ConcealContent();
        AppWindow.Hide();
        try { AppWindow.IsShownInSwitchers = false; }
        catch (NotImplementedException) { }
        WorkspaceNativeDialogs.DismissOwned(_handle);
        WorkspaceDialogs.DismissRoot(_root);
        Page.RetireDetachedTabs();
        return true;
    }

    internal void FinishRetirement()
    {
        if (_retiring && !_closing && !Page.HasDetachedDownloads) _ = ReleaseAndCloseAsync();
    }

    private bool SetCaptureProtection(bool enabled) => NativeMethods.SetWindowDisplayAffinity(_handle,
        enabled ? NativeMethods.WDA_EXCLUDEFROMCAPTURE : NativeMethods.WDA_NONE);

    private bool SetPeekProtection(bool enabled)
    {
        int value = enabled ? 1 : 0;
        int peek = NativeMethods.DwmSetWindowAttribute(_handle, NativeMethods.DWMWA_EXCLUDED_FROM_PEEK, ref value, sizeof(int));
        NativeMethods.DwmSetWindowAttribute(_handle, NativeMethods.DWMWA_DISALLOW_PEEK, ref value, sizeof(int));
        return peek == 0;
    }

    private bool ApplyProtection()
    {
        var service = BossKeyService.Instance;
        return (!service.IsDisplayAffinityProtected || SetCaptureProtection(true)) &&
            (!service.IsPeekExcluded || SetPeekProtection(true));
    }

    internal static bool UpdateCaptureProtection(bool enabled, bool previous) =>
        UpdateProtection(enabled, previous, static (window, value) => window.SetCaptureProtection(value));

    internal static bool UpdatePeekProtection(bool enabled, bool previous) =>
        UpdateProtection(enabled, previous, static (window, value) => window.SetPeekProtection(value));

    private static bool UpdateProtection(bool enabled, bool previous, Func<BrowserWindow, bool, bool> apply)
    {
        foreach (var window in WindowsById.Values)
        {
            if (apply(window, enabled)) continue;
            foreach (var restore in WindowsById.Values) apply(restore, previous);
            return false;
        }
        return true;
    }

    internal static void SetTheme(ElementTheme theme)
    {
        foreach (var window in All)
        {
            window._frame.RequestedTheme = theme;
            if (MainWindow.Current?.Content is Panel shell) window._frame.Background = shell.Background;
            if (window.ExtendsContentIntoTitleBar) MainWindow.ApplyCaptionColors(window.AppWindow.TitleBar, theme);
        }
    }

    internal static Task CloseAllAsync() =>
        Task.WhenAll(WindowsById.Values.ToArray().Select(window => window.ReleaseAndCloseAsync()));

    private async Task ReleaseAndCloseAsync()
    {
        if (_closing) { await _released.Task; return; }
        _closing = true;
        _ready.TrySetResult(null);
        ConcealContent();
        AppWindow.Hide();
        try { AppWindow.IsShownInSwitchers = false; }
        catch (NotImplementedException) { }
        WorkspaceNativeDialogs.DismissOwned(_handle);
        WorkspaceDialogs.DismissRoot(_root);
        // Let a global lock revoke keys and let the native Closing event return.
        // Keep the HWND and XAML island alive until controller creation and
        // history handoff finish, including when closed during first navigation.
        await Task.Yield();
        try { await Page.ReleaseDetachedAsync(); }
        catch (Exception ex) { AppLog.Warn("释放独立窗口失败", ex); }
        finally
        {
            AppWindow.Closing -= OnClosing;
            if (ReferenceEquals(WindowsById.GetValueOrDefault(_id), this)) Close();
            _released.TrySetResult();
        }
    }

    private async void OnClosed(object sender, WindowEventArgs args)
    {
        WindowsById.Remove(_id);
        AppWindow.Changed -= OnWindowChanged;
        AppWindow.Closing -= OnClosing;
        Closed -= OnClosed;
        _ready.TrySetResult(null);
        WorkspaceNativeDialogs.DismissOwned(_handle);
        WorkspaceDialogs.DismissRoot(_root);
        if (_root != null) _root.Changed -= OnRootChanged;
        _root = null;
        if (!_closing)
        {
            _closing = true;
            try { await Page.ReleaseDetachedAsync(); }
            catch (Exception ex) { AppLog.Warn("释放独立窗口失败", ex); }
            finally { _released.TrySetResult(); }
        }
    }
}

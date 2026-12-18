using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Navigation;
using Microsoft.UI.Xaml.Media.Animation;
using StealthWorkspace.Models;
using StealthWorkspace.Pages;
using StealthWorkspace.Services;
using Windows.Graphics;
using Windows.System;

namespace StealthWorkspace;

public sealed partial class MainWindow : Window
{
    public static new MainWindow? Current { get; private set; }
    public static IntPtr CurrentHandle { get; private set; } = IntPtr.Zero;

    private readonly DispatcherTimer _idleTimer = new();
    private NavigationView? _navigation;
    private bool _rootLoaded;
    private bool _isLocked;
    private bool _locking;
    private long _lockGeneration;
    private bool _windowLockPending;
    private bool _suppressNavSelection;
    private bool _pageNavigationBlocked;
    private bool _camouflageVisible;
    internal object? CurrentPage => NavFrame.Content;
    internal bool IsPrivacyCoverVisible => _camouflageVisible;
    private SettingsService.BookmarkSession? _workspaceSession;
    internal bool CanAccessWorkspace => !_locking && !_windowLockPending && !_isLocked && !_shutdownStarted && !_windowClosed &&
        !_camouflageVisible && !_bossKeyMinimized && BrowserDownloadPath.IsCurrentWorkspace(_workspaceSession);
    internal bool CanPresentDialog(bool allowOnLockPage) => CanAccessWorkspace ||
        (allowOnLockPage && _isLocked && !_locking && !_shutdownStarted && !_windowClosed && !_camouflageVisible &&
        !_bossKeyMinimized && NavFrame.Content is LockPage && !VaultService.Instance.IsUnlocked);
    private bool _bossKeyMuted;
    private bool _bossKeyMinimized;
    private bool _restoreAppAudioAfterCover;
    private bool _paneVisibleBeforeFullScreen = true;
    private bool _contentFullScreen;
    private UIElement? _dragRegion;
    private XamlRoot? _layoutRoot;
    private AppWindow? _layoutWindow;
    private MotionCue _navigationCue;
    private bool _shutdownStarted;
    private bool _shutdownComplete;
    private int _pendingResidueCount;
    private NavigationViewItem? _cleanerItem;

    public MainWindow()
    {
        Current = this;
        InitializeComponent();
        VaultWork.Changed += RefreshWorkspaceStatus;

        try
        {
            ExtendsContentIntoTitleBar = true;
            SetTitleBar(AppTitleBar);
            _dragRegion = AppTitleBar;
            AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
            AppWindow.TitleBar.ButtonBackgroundColor = Windows.UI.Color.FromArgb(0, 0, 0, 0);
            AppWindow.TitleBar.ButtonInactiveBackgroundColor = Windows.UI.Color.FromArgb(0, 0, 0, 0);
            RootGrid.ActualThemeChanged += RootGrid_ActualThemeChanged;
            UpdateCaptionColors();
        }
        catch (Exception ex)
        {
            AppLog.Warn("标题栏初始化降级: " + ex.GetType().Name);
        }

        try
        {
            CurrentHandle = WinRT.Interop.WindowNative.GetWindowHandle(this);
            NativeMethods.SetWindowDisplayAffinity(CurrentHandle, NativeMethods.WDA_EXCLUDEFROMCAPTURE);
        }
        catch (Exception ex)
        {
            AppLog.Error("窗口防护初始化失败", ex);
        }

        AppWindow.Closing += OnAppWindowClosing;
        Closed += OnClosed;

        SetupWindowPlacement();

        if (Content is FrameworkElement root)
        {
            if (SmokeTest.UiSmoke && Environment.GetEnvironmentVariable("STEALTH_TEST_FIRST_FRAME") == "1")
                ObserveFirstLockFrame();
            root.Loading += OnRootLoading;
            root.Loaded += OnRootLoaded;
        }
        else
        {
            LockWorkspace();
        }
    }

    #region Startup

    private void RootGrid_ActualThemeChanged(FrameworkElement sender, object args)
    {
        UpdateCaptionColors();
        BrowserWindow.SetTheme(sender.ActualTheme);
    }

    private void UpdateCaptionColors()
    {
        if (_shutdownStarted || _windowClosed) return;
        ApplyCaptionColors(AppWindow.TitleBar, RootGrid.ActualTheme);
    }

    internal static void ApplyCaptionColors(AppWindowTitleBar bar, ElementTheme theme)
    {
        bool dark = theme == ElementTheme.Dark;
        byte foreground = dark ? (byte)255 : (byte)0;
        bar.ButtonForegroundColor = Windows.UI.Color.FromArgb(255, foreground, foreground, foreground);
        bar.ButtonHoverForegroundColor = bar.ButtonForegroundColor;
        bar.ButtonPressedForegroundColor = bar.ButtonForegroundColor;
        byte inactive = dark ? (byte)170 : (byte)100;
        bar.ButtonInactiveForegroundColor = Windows.UI.Color.FromArgb(255, inactive, inactive, inactive);
        bar.ButtonHoverBackgroundColor = Windows.UI.Color.FromArgb(28, foreground, foreground, foreground);
        bar.ButtonPressedBackgroundColor = Windows.UI.Color.FromArgb(45, foreground, foreground, foreground);
    }

    private void SetupWindowPlacement()
    {
        try
        {
            var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary);
            if (area == null) return;

            RectInt32 work = area.WorkArea;
            double dpi = NativeMethods.GetDpiForWindow(CurrentHandle) / 96.0;
            int width = Math.Min(work.Width - 48, (int)((SmokeTest.UiSmoke ? SmokeTest.UiWidth : 1100) * dpi));
            int height = Math.Min(work.Height - 48, (int)((SmokeTest.UiSmoke ? SmokeTest.UiHeight : 740) * dpi));
            int x = work.X + Math.Max(0, (work.Width - width) / 2);
            int y = work.Y + Math.Max(0, (work.Height - height) / 2);
            AppWindow.MoveAndResize(new RectInt32(x, y, width, height));
        }
        catch (Exception ex)
        {
            AppLog.Warn("窗口尺寸设置失败: " + ex.GetType().Name);
        }
    }

    private void OnRootLoading(FrameworkElement sender, object args)
    {
        sender.Loading -= OnRootLoading;
        if (NavFrame.Content == null && !_shutdownStarted && !_windowClosed)
            NavFrame.Navigate(typeof(LockPage), null, new SuppressNavigationTransitionInfo());
    }

    private async void OnRootLoaded(object sender, RoutedEventArgs e)
    {
        if (_rootLoaded) return;
        _rootLoaded = true;
        _layoutRoot = RootGrid.XamlRoot;
        _layoutRoot.Changed += ShellRoot_Changed;
        _layoutWindow = AppWindow;
        _layoutWindow.Changed += ShellWindow_Changed;
        UpdateTitleLayout();
        try
        {
            await Program.WorkspaceReady;
            if (_shutdownStarted || _windowClosed) return;
            VaultService.Instance.BindToUiContext(SynchronizationContext.Current
                ?? new Microsoft.UI.Dispatching.DispatcherQueueSynchronizationContext(DispatcherQueue));
            VaultService.Instance.Locked += OnVaultLocked;
            UpdateTitle(GetCamouflageTitle(SettingsService.Instance.Data.CamouflageIndex));
            var bossKey = BossKeyService.Instance;
            bossKey.Initialize(CurrentHandle);
            bossKey.BossKeyPressed += OnBossKeyPressed;
            bossKey.WindowMinimized += OnWindowMinimized;
            bossKey.SystemSessionBoundary += OnSystemSessionBoundary;
            bossKey.WindowVisibilityChanged += OnWindowVisibilityChanged;
            SetupIdleDetection();
            NavFrame.IsEnabled = true;
        }
        catch (Exception ex)
        {
            AppLog.Error("打开工作区失败", ex);
            Program.ShowFatalStartupError();
            Close();
            return;
        }

        ApplySettingsOnStartup();
        if (SmokeTest.UiSmoke && SmokeTest.UiTheme is { } theme)
            RootGrid.RequestedTheme = theme == "Light" ? ElementTheme.Light : ElementTheme.Dark;
        LockWorkspace();
        // The executable already supplies the native icon while the shell initializes.
        try { AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico")); }
        catch (Exception ex) { AppLog.Warn("窗口图标初始化失败: " + ex.GetType().Name); }
        _ = StartupMaintenanceAsync();

        bool paneVisible = _navigation?.IsPaneVisible == true;
        SmokeTest.Report($"UI ready: page={NavFrame.CurrentSourcePageType?.Name ?? "null"}, title={Title}, " +
                         $"paneVisible={paneVisible}, lockPageVisible={NavFrame.Content is LockPage}, navigationCreated={_navigation != null}");

        if (SmokeTest.Enabled)
        {
            SmokeTest.Report($"motion: custom animations={UiMotion.AnimationsEnabled}, scale={RootGrid.XamlRoot.RasterizationScale:0.##}");
            if (SmokeTest.UiSmoke)
            {
                if (LoginRetentionAcceptance.Requested) _ = RunLoginRetentionAcceptanceAsync();
                else if (SmokeTest.InteractiveFixture) _ = OpenInteractiveFixtureAsync();
                else if (!SmokeTest.Interactive) _ = RunUiSmokeWalkAsync();
            }
            else
            {
                DispatcherQueue.TryEnqueue(async () =>
                {
                    await Task.Delay(1500);
                    if (SmokeTest.CheckingPackageStartup && _isLocked && _navigation?.IsPaneVisible != true && AppWindow.IsVisible &&
                        NavFrame.Content is LockPage { IsLoaded: true, ActualWidth: > 0, ActualHeight: > 0, Visibility: Visibility.Visible } lockPage)
                    {
                        SmokeTest.Report("startup-check: lock page visible");
                        if (SmokeTest.CheckPackageAbout)
                        {
                            try { await CheckPackageAboutAsync(lockPage); }
                            catch (Exception ex) { SmokeTest.Report("startup-check: about failed " + ex.GetType().Name); }
                        }
                    }
                    SmokeTest.Report("smoke: 关闭窗口");
                    try { Close(); } catch { }
                });
            }
        }
    }

    private BrowserHttpFixture? _resourceUiFixture;

    private async Task OpenInteractiveFixtureAsync()
    {
        // Only --ui-smoke with its isolated data-root override reaches this path.
        // It never accepts or prompts for the real user's vault password.
        try
        {
            if (Environment.GetCommandLineArgs().Contains("--account-welcome") && AppPaths.HasDataRootOverride &&
                !VaultService.Instance.HasVault && SmokeTest.InteractiveFixture)
            {
                BossKeyService.Instance.SetDisplayAffinityProtection(false);
                SmokeTest.Report("interactive fixture ready, pid=" + Environment.ProcessId);
                return;
            }
            if (VaultService.Instance.HasVault)
                VaultService.Instance.ApplyUnlock(await VaultService.Instance.VerifyPasswordAsync("Fixture-SmokeTest#123"));
            else await VaultService.Instance.InitializeVaultAsync("Fixture-SmokeTest#123");
            OnUnlocked();
            // This explicitly requested fixture contains only synthetic test data.
            // Do not save this diagnostic capture setting to either vault.
            BossKeyService.Instance.SetDisplayAffinityProtection(false);
            if (Environment.GetCommandLineArgs().Contains("--resource-fixture"))
            {
                _resourceUiFixture = new BrowserHttpFixture();
                NavigateToPage(typeof(BrowserPage), null, "browser", force: true);
                await Task.Delay(300);
                var tab = ((BrowserPage)NavFrame.Content).SmokeSelectedTab ?? throw new InvalidOperationException();
                await tab.NavigateAuditAsync(_resourceUiFixture.Address + "/resource-audit/gallery");
            }
            if (Environment.GetCommandLineArgs().Contains("--window-lifetime-audit")) await CheckWindowLifetimeAsync();
            if (SmokeTest.ImageCloseFixture) await OpenImageShutdownFixtureAsync();
            SmokeTest.Report("interactive fixture ready, pid=" + Environment.ProcessId);
        }
        catch (Exception ex) { SmokeTest.Report("interactive fixture failed: " + ex.GetType().Name); }
    }

    /// <summary>
    /// Developer-only page walk used by `--ui-smoke`: unlocks a throw-away vault in an
    /// isolated data root, navigates through every page, locks/unlocks again and closes.
    /// Any runtime XAML/resource/binding failure stops the walk and fails the result.
    /// </summary>
    private async Task RunUiSmokeWalkAsync()
    {
        try
        {
            await Task.Delay(300);
            var arguments = Environment.GetCommandLineArgs();
            if (arguments.Contains("--workspace-visual-audit"))
            {
                await CheckWorkspaceVisualsAsync();
                SmokeTest.Report("experience complete");
                return;
            }
            if (arguments.Contains("--about-audit"))
            {
                await CheckAboutAuditAsync();
                SmokeTest.Report("experience complete");
                return;
            }
            if (arguments.Contains("--setup-controls"))
            {
                await ((LockPage)NavFrame.Content).CheckSetupControlsAsync(arguments.Contains("--setup-decoy"),
                    () => NavFrame.Content as LockPage);
                SmokeTest.Report("experience complete");
                return;
            }

            if (!VaultService.Instance.IsUnlocked)
            {
                if (VaultService.Instance.HasVault)
                {
                    using var existing = await VaultService.Instance.VerifyPasswordAsync("Fixture-SmokeTest#123");
                    VaultService.Instance.ApplyUnlock(existing);
                }
                else
                {
                    // Exercise the real window lock entry while setup is still in flight.
                    Task setup = VaultService.Instance.InitializeVaultAsync("Fixture-SmokeTest#123");
                    LockWorkspace();
                    await setup;
                    bool setupStayedLocked = VaultService.Instance.HasVault && !VaultService.Instance.IsUnlocked && _isLocked;
                    SmokeTest.Report("ui-smoke: window lock during initial setup prevents automatic unlock=" + setupStayedLocked);
                    if (!setupStayedLocked) throw new InvalidOperationException("Initial setup bypassed a window lock");
                    using var created = await VaultService.Instance.VerifyPasswordAsync("Fixture-SmokeTest#123");
                    if (!VaultService.Instance.ApplyUnlock(created)) throw new InvalidOperationException("New fixture could not be unlocked");
                }
            }
            SmokeTest.Report($"ui-smoke: unlocked={VaultService.Instance.IsUnlocked}, vault={VaultService.Instance.HasVault}");
            OnUnlocked();
            await Task.Delay(500);

            if (SmokeTest.ShieldVisualAudit)
            {
                await CapturePrivacyShieldsAsync();
                return;
            }

            if (SmokeTest.ShutdownAudit)
            {
                NavigateToPage(typeof(BrowserPage), null, "browser", force: true);
                await Task.Delay(200);
                var tab = ((BrowserPage)NavFrame.Content).SmokeSelectedTab
                    ?? throw new InvalidOperationException("Missing shutdown fixture tab");
                Task<bool> navigation = tab.RunSmokeNavigationAsync();
                if (SmokeTest.ShutdownDuringInitialization)
                {
                    _ = navigation.ContinueWith(task => { _ = task.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
                    SmokeTest.Report("shutdown audit: initializing WebView before direct Window.Close");
                    return;
                }
                if (!await navigation) throw new InvalidOperationException("Shutdown fixture navigation failed");
                SmokeTest.Report("shutdown audit: live WebView before direct Window.Close");
                return;
            }

            if (SmokeTest.ExperienceTest)
            {
                if (arguments.Contains("--enhancements-audit"))
                {
                    NavigateToPage(typeof(BrowserPage), null, "browser", force: true);
                    await Task.Delay(350);
                    var tab = ((BrowserPage)NavFrame.Content).SmokeSelectedTab
                        ?? throw new InvalidOperationException("Browser tab unavailable for enhancements audit");
                    await tab.RunEnhancementsAuditAsync();
                    SmokeTest.Report("experience complete");
                    return;
                }
                if (arguments.Contains("--media-folder-audit"))
                {
                    NavigateToVault();
                    var page = (VaultPage)NavFrame.Content;
                    await page.CheckMediaExplorerAsync();
                    for (int i = 0; i < 120 && NavFrame.Content is not PlayerPage { IsImageReady: true }; i++) await Task.Delay(50);
                    if (NavFrame.Content is not PlayerPage { IsImageReady: true }) throw new InvalidOperationException("Folder image preview did not decode.");
                    ReturnToVault(page.ExplorerAuditReturnState);
                    for (int i = 0; i < 80 && NavFrame.Content is not VaultPage { IsLoaded: true }; i++) await Task.Delay(40);
                    if (NavFrame.Content is not VaultPage restored || restored.CaptureViewState() is not { FolderView: true, MediaFolderId.Length: > 0 } ||
                        restored.DisplayedItems.Count() != 2) throw new InvalidOperationException("Image preview lost folder navigation.");
                    SmokeTest.Report("folder audit: folder queue and selection restored after image preview");
                    SmokeTest.Report("experience complete");
                    return;
                }
                NavigateToPage(typeof(BrowserPage), null, "browser", force: true);
                await Task.Delay(400);
                if (NavFrame.Content is not BrowserPage experienceBrowser || experienceBrowser.SmokeSelectedTab is not { } experienceTab)
                    throw new InvalidOperationException("Experience browser missing");
                await experienceTab.CheckPrivacyExperienceAsync();
                NavigateToVault();
                await Task.Delay(400);
                await ImageExperienceAcceptance.RunAsync((VaultPage)NavFrame.Content, NavigateToPlayer,
                    () => NavFrame.Content as PlayerPage, () => NavFrame.Content as VaultPage,
                    () => NavigateToPage(typeof(PlayerPage), null, "player", force: true));
                SmokeTest.Report("experience complete");
                return;
            }

            if (SmokeTest.RenderAudit)
            {
                NavigateToPage(typeof(BrowserPage), null, "browser", force: true);
                await Task.Delay(250);
                if (NavFrame.Content is not BrowserPage renderPage || renderPage.SmokeSelectedTab is not { } renderTab)
                    throw new InvalidOperationException("Render audit page missing");
                await renderTab.RunRenderAuditAsync();
                return;
            }

            if (SmokeTest.BrowserAudit)
            {
                NavigateToPage(typeof(BrowserPage), null, "browser", force: true);
                await Task.Delay(250);
                if (NavFrame.Content is not BrowserPage auditPage) throw new InvalidOperationException("Audit page missing");
                await auditPage.RunBrowserAuditAsync();
                return;
            }

            if (SmokeTest.BrowserProbeUrl is { } probeUrl)
            {
                NavigateToPage(typeof(BrowserPage), null, "browser", force: true);
                await Task.Delay(250);
                if (NavFrame.Content is BrowserPage probePage && probePage.SmokeSelectedTab is { } probeTab)
                    foreach (string address in probeUrl.Split('|', StringSplitOptions.RemoveEmptyEntries)) await probeTab.RunNetworkProbeAsync(address);
                return;
            }

            if (SmokeTest.BrowserSoakMinutes > 0)
            {
                NavigateToPage(typeof(BrowserPage), null, "browser", force: true);
                await Task.Delay(250);
                if (NavFrame.Content is not BrowserPage soakPage) throw new InvalidOperationException("Soak browser missing");
                await soakPage.RunEnduranceAsync(TimeSpan.FromMinutes(SmokeTest.BrowserSoakMinutes));
                return;
            }

            NavigateToPage(typeof(VaultPage), null, "vault", force: true);
            await Task.Delay(500);

            // Use a real image and the same import entry point as picker and drag/drop.
            string fixture = Path.Combine(Path.GetDirectoryName(SmokeTest.OutputPath!)!, "vault-check-" + Guid.NewGuid().ToString("N") + ".bmp");
            // A recognizable raster with distinct pixels; use no private files.
            using (var bitmap = new BinaryWriter(File.Create(fixture)))
            {
                bitmap.Write((ushort)0x4D42);
                bitmap.Write(54 + 96 * 72 * 3);
                bitmap.Write(0);
                bitmap.Write(54);
                bitmap.Write(40);
                bitmap.Write(96);
                bitmap.Write(72);
                bitmap.Write((ushort)1);
                bitmap.Write((ushort)24);
                for (int i = 0; i < 6; i++) bitmap.Write(0);
                for (int y = 0; y < 72; y++)
                for (int x = 0; x < 96; x++)
                {
                    bitmap.Write((byte)(x < 48 ? 220 : 48));
                    bitmap.Write((byte)(y < 36 ? 200 : 70));
                    bitmap.Write((byte)(x < 48 ? 48 : 230));
                }
            }
            try
            {
                if (NavFrame.Content is not VaultPage vaultPage) throw new InvalidOperationException("媒体库未加载。");
                var import = vaultPage.ImportFilesAsync(new[] { fixture });
                NavigateToPage(typeof(SettingsPage), null, null, force: true);
                if (NavFrame.Content is not SettingsPage || !VaultWork.IsBusy || _cleanerItem?.InfoBadge == null)
                    throw new InvalidOperationException("切换页面后导入任务或窗口进度不可见。");
                using (var conflict = VaultWork.TryBegin("测试冲突任务"))
                    if (conflict != null) throw new InvalidOperationException("导入期间启动了冲突任务。");
                var result = await import;
                if (_cleanerItem?.IsEnabled != true || VaultWork.IsBusy || _pageNavigationBlocked)
                    throw new InvalidOperationException("导入结束后工作区仍显示忙碌。");
                SmokeTest.Report("vault: import survived navigation, showed window progress and blocked conflicting work");
                if (result.Imported != 1 || result.Failed != 0 || !File.Exists(fixture))
                    throw new InvalidOperationException("媒体导入回归检查未通过。");
                SmokeTest.Report("vault: image imported and original preserved");
                NavigateToVault();
                vaultPage = (VaultPage)NavFrame.Content;
                if (!await vaultPage.WaitForSmokeThumbnailAsync())
                    throw new InvalidOperationException("媒体库图片缩略图未显示。");
                SmokeTest.Report("vault: encrypted image thumbnail displayed");
                NavigateToPlayer(VaultService.Instance.VisibleItems.Last());
                for (int i = 0; i < 40 && NavFrame.Content is PlayerPage { IsImageReady: false }; i++)
                    await Task.Delay(100);
                if (NavFrame.Content is not PlayerPage { IsImageReady: true })
                    throw new InvalidOperationException("图片预览未显示。");
                SmokeTest.Report("vault: image opened in viewer");
            }
            finally
            {
                File.Delete(fixture);
            }

            if (SmokeTest.MediaFixtureRoot != null)
            {
                NavigateToVault();
                await Task.Delay(300);
                await MediaAcceptance.RunAsync((VaultPage)NavFrame.Content, NavigateToPlayer, () => NavFrame.Content as PlayerPage);
            }

            NavigateToPage(typeof(BrowserPage), null, "browser", force: true);
            await Task.Delay(500);
            bool browserOk = NavFrame.Content is BrowserPage browser && await browser.RunSmokeTestAsync();
            if (!browserOk) throw new InvalidOperationException("Browser smoke failed");
            var cachedBrowser = (BrowserPage)NavFrame.Content;
            var retainedTab = cachedBrowser.SmokeSelectedTab;
            NavigateToVault();
            await Task.Delay(300);
            NavigateToPage(typeof(BrowserPage), null, "browser", force: true);
            await Task.Delay(300);
            bool retained = ReferenceEquals(cachedBrowser, NavFrame.Content) && ReferenceEquals(retainedTab, cachedBrowser.SmokeSelectedTab) && retainedTab != null && await retainedTab.VerifySmokeResumeAsync();
            SmokeTest.Report("browser: switching media/browser preserves tab and unsaved DOM=" + retained);
            if (!retained) throw new InvalidOperationException("Browser page navigation lost state");
            int webViewTabs = Controls.BrowserTabControl.InitializedTabCount;
            string webViewRuntime = BrowserProfileManager.GetWebView2RuntimeVersion();
            if (browserOk)
            {
                SmokeTest.Report($"ui-smoke: webview-ready tabs={webViewTabs}, runtime={webViewRuntime}");
            }
            else
            {
                SmokeTest.Report($"ui-smoke: webview-unavailable runtime={webViewRuntime}, error={Controls.BrowserTabControl.LastInitializationError}, detail={BrowserProfileManager.LastInitializationError}");
            }
            await Task.Delay(4000);

            NavigateToPage(typeof(CleanerPage), null, "cleaner", force: true);
            await Task.Delay(3500);
            await ((CleanerPage)NavFrame.Content).VerifySyntheticCleanAsync();

            NavigateToPage(typeof(SettingsPage), null, null, force: true);
            await Task.Delay(600);

            var settingsPage = (SettingsPage)NavFrame.Content;
            var search = (TextBox)settingsPage.FindName("SettingsSearch");
            if (settingsPage.FindName("BookmarkTransferSection") != null) throw new InvalidOperationException("Duplicate bookmark controls in settings");
            var backupCard = (Border)settingsPage.FindName("BackupSection");
            async Task EnterSettingQueryAsync(string value)
            {
                var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                void OnChanged(object sender, TextChangedEventArgs args) => changed.TrySetResult();
                search.TextChanged += OnChanged;
                try
                {
                    search.Text = value;
                    await changed.Task.WaitAsync(TimeSpan.FromSeconds(5));
                }
                finally { search.TextChanged -= OnChanged; }
            }
            var categories = (SelectorBar)settingsPage.FindName("SettingsCategories");
            var privacy = categories.Items.Single(item => Equals(item.Tag, "privacy"));
            var frequent = categories.Items.Single(item => Equals(item.Tag, "frequent"));
            var clipboard = (ToggleSwitch)settingsPage.FindName("ClearClipboardToggle");
            var idle = (ComboBox)settingsPage.FindName("AutoLockCombo");
            if (categories.SelectedItem != frequent || !clipboard.IsLoaded || clipboard.ActualWidth <= 0 || idle.ActualWidth <= 0)
                throw new InvalidOperationException("Common settings were not directly available.");
            bool originalClipboard = clipboard.IsOn;
            clipboard.IsOn = !originalClipboard;
            categories.SelectedItem = privacy;
            settingsPage.UpdateLayout();
            if (clipboard.IsOn == originalClipboard || SettingsService.Instance.Data.ClearClipboardOnLock != clipboard.IsOn ||
                clipboard.ActualWidth <= 0)
                throw new InvalidOperationException("Clipboard setting was lost between categories.");
            clipboard.IsOn = originalClipboard;
            SmokeTest.Report("settings: common controls available immediately, clipboard preference shared with privacy");
            foreach (var (word, control) in new[] { ("自动存入", "EncryptDownloadsToggle"), ("来源网站", "DownloadSiteToggle") })
            {
                await EnterSettingQueryAsync(word);
                settingsPage.UpdateLayout();
                var toggle = (ToggleSwitch)settingsPage.FindName(control);
                if (toggle.ActualWidth <= 0 || toggle.ActualHeight <= 0 ||
                    ((TextBlock)settingsPage.FindName("SettingsMatches")).Text != "找到 1 项设置")
                    throw new InvalidOperationException($"Settings search failed for {word}");
            }
            await EnterSettingQueryAsync("备份");
            if (backupCard.Visibility != Visibility.Visible) throw new InvalidOperationException("Settings search lost the backup card");
            await EnterSettingQueryAsync("nonexistent synthetic preference");
            if (backupCard.Visibility != Visibility.Collapsed) throw new InvalidOperationException("Settings search retained a non-match");
            await EnterSettingQueryAsync("");
            if (backupCard.Visibility != Visibility.Collapsed || categories.SelectedItem != privacy)
                throw new InvalidOperationException("Clearing search did not restore privacy settings");
            categories.SelectedItem = categories.Items.Single(item => Equals(item.Tag, "data"));
            if (backupCard.Visibility != Visibility.Visible) throw new InvalidOperationException("Backup is missing in data settings.");
            SmokeTest.Report("settings: backup search, empty results and clearing the filter passed");
            categories.SelectedItem = privacy;
            settingsPage.UpdateLayout();
            if (((Border)settingsPage.FindName("VaultSecuritySection")).Visibility != Visibility.Visible)
                throw new InvalidOperationException("Password controls are missing in privacy settings.");
            MediaAcceptance.Invoke((Button)settingsPage.FindName("ResetVaultBtn"));
            ContentDialog? reset = null;
            await WaitAboutAsync(() => (reset = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetOpenPopupsForXamlRoot(RootGrid.XamlRoot)
                .Select(p => FindAboutPart<ContentDialog>(p.Child)).FirstOrDefault(d => Equals(d?.Title, "重置保险箱"))) != null,
                "primary password confirmation for reset");
            var confirmPassword = FindAboutPart<PasswordBox>(reset);
            if (reset!.DefaultButton != ContentDialogButton.Close || confirmPassword?.PasswordRevealMode != PasswordRevealMode.Hidden)
                throw new InvalidOperationException("Reset must default to cancellation and mask the current password.");
            confirmPassword.Password = "Synthetic incorrect reset phrase";
            MediaAcceptance.Invoke(FindAboutPart<Button>(reset, "PrimaryButton")!);
            await WaitAboutAsync(() => confirmPassword.Password.Length == 0 && !VaultWork.IsBusy, "rejected reset");
            if (!VaultService.Instance.IsUnlocked || !VaultService.Instance.HasVault || VaultService.Instance.IsCorrupted)
                throw new InvalidOperationException("Rejected reset modified the active vault.");
            SmokeTest.Report("settings: wrong primary password in the reset dialog preserved the active vault and cleared the input");
            categories.SelectedItem = categories.Items.Single(item => Equals(item.Tag, "appearance"));
            var titles = (ComboBox)settingsPage.FindName("CamouflageCombo");
            int originalTitleIndex = titles.SelectedIndex;
            titles.SelectedIndex = 2;
            if (!string.IsNullOrEmpty(AppTitleBar.Subtitle) || AppTitleBar.Title != Title ||
                !Title.StartsWith(GetCamouflageTitle(2), StringComparison.Ordinal))
                throw new InvalidOperationException("伪装标题与窗口显示不一致。");
            titles.SelectedIndex = originalTitleIndex;
            SmokeTest.Report("privacy: office title applied to the window and title bar with an empty subtitle");

            NavigateToPage(typeof(PlayerPage), null, "player", force: true);
            await Task.Delay(600);

            var flyout = new Flyout { Content = new TextBlock { Text = "测试" } };
            var flyoutOpened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            flyout.Opened += (_, _) => flyoutOpened.TrySetResult();
            flyout.ShowAt(QuickLockButton);
            await flyoutOpened.Task.WaitAsync(TimeSpan.FromSeconds(5));
            ShowCamouflage();
            await Task.Delay(300);
            if (flyout.IsOpen || WorkspaceContent.Visibility != Visibility.Collapsed ||
                !ReferenceEquals(FocusManager.GetFocusedElement(RootGrid.XamlRoot), CamouflageOverlay))
                throw new InvalidOperationException("Privacy cover retained an open flyout or underlying focus");
            HideCamouflage();
            if (VaultService.Instance.IsUnlocked || NavFrame.Content is not LockPage)
                throw new InvalidOperationException("Dismissing the emergency cover restored a private session.");
            SmokeTest.Report("motion: emergency cover dismissed the flyout, revoked keys and restored only the lock page");
            using (var fresh = await VaultService.Instance.VerifyPasswordAsync("Fixture-SmokeTest#123"))
            {
                if (!VaultService.Instance.ApplyUnlock(fresh)) throw new InvalidOperationException("Fresh authentication after cover failed.");
                OnUnlocked();
            }

            // The popup layer sits above page transitions. Lock while a real modal
            // is open and ensure its awaiting action receives cancellation.
            await WorkspaceNativeDialogsAudit.CheckRevocationAsync();
            var previousTheme = RootGrid.RequestedTheme;
            try
            {
                foreach (var theme in new[] { ElementTheme.Dark, ElementTheme.Light })
                {
                    RootGrid.RequestedTheme = theme;
                    var themed = new ContentDialog { XamlRoot = RootGrid.XamlRoot, Content = "主题验证", CloseButtonText = "关闭" };
                    var showing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    themed.Opened += (_, _) => showing.TrySetResult();
                    var first = WorkspaceDialogs.ShowAsync(themed);
                    await showing.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    try
                    {
                        if (themed.ActualTheme != theme) throw new InvalidOperationException("Dialog theme differs from the workspace");
                        var second = new ContentDialog { XamlRoot = RootGrid.XamlRoot, CloseButtonText = "关闭" };
                        if (await WorkspaceDialogs.ShowAsync(second).WaitAsync(TimeSpan.FromSeconds(3)) != ContentDialogResult.None)
                            throw new InvalidOperationException("A second modal entered the active workspace dialog");
                    }
                    finally { themed.Hide(); }
                    await first.WaitAsync(TimeSpan.FromSeconds(5));
                }
            }
            finally { RootGrid.RequestedTheme = previousTheme; }
            SmokeTest.Report("settings: real dark and light dialogs follow the workspace; a concurrent request is dismissed");
            var dialog = new ContentDialog { XamlRoot = RootGrid.XamlRoot, Content = "测试", CloseButtonText = "关闭" };
            var opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            dialog.Opened += (_, _) => opened.TrySetResult();
            var dismissed = WorkspaceDialogs.ShowAsync(dialog);
            await opened.Task.WaitAsync(TimeSpan.FromSeconds(5));
            LockWorkspace();
            if (NavFrame.Content is not LockPage || await dismissed.WaitAsync(TimeSpan.FromSeconds(5)) != ContentDialogResult.None)
                throw new InvalidOperationException("Lock did not dismiss the modal and replace the private page");
            SmokeTest.Report("motion: locking with an open dialog returned cancellation and displayed the lock page");
            await Task.Delay(600);
            SmokeTest.Report($"ui-smoke: locked={!VaultService.Instance.IsUnlocked}");

            using (var pending = await VaultService.Instance.VerifyPasswordAsync("Fixture-SmokeTest#123"))
            {
                if (pending.Status != VaultUnlockStatus.Success) throw new InvalidOperationException("Repeated-lock fixture failed");
                LockWorkspace();
                bool revoked = !VaultService.Instance.ApplyUnlock(pending) && !VaultService.Instance.IsUnlocked && _isLocked;
                SmokeTest.Report("ui-smoke: repeated window lock revokes pending credentials=" + revoked);
                if (!revoked) throw new InvalidOperationException("Repeated window lock did not revoke pending credentials");
            }
            using (var pending = await VaultService.Instance.VerifyPasswordAsync("Fixture-SmokeTest#123"))
            {
                if (pending.Status != VaultUnlockStatus.Success) throw new InvalidOperationException("Minimize-lock fixture failed");
                OnWindowMinimized();
                bool revoked = !VaultService.Instance.ApplyUnlock(pending) && !VaultService.Instance.IsUnlocked && _isLocked;
                SmokeTest.Report("ui-smoke: minimizing a locked window revokes pending credentials=" + revoked);
                if (!revoked) throw new InvalidOperationException("Minimize did not revoke pending credentials");
            }

            // Deliver notifications to this isolated window without locking the desktop.
            foreach (var (message, reason) in new[]
            {
                (NativeMethods.WM_WTSSESSION_CHANGE, NativeMethods.WTS_SESSION_LOCK),
                (NativeMethods.WM_WTSSESSION_CHANGE, NativeMethods.WTS_CONSOLE_DISCONNECT),
                (NativeMethods.WM_WTSSESSION_CHANGE, NativeMethods.WTS_REMOTE_DISCONNECT),
                (NativeMethods.WM_POWERBROADCAST, NativeMethods.PBT_APMSUSPEND)
            })
            {
                using var current = await VaultService.Instance.VerifyPasswordAsync("Fixture-SmokeTest#123");
                if (!VaultService.Instance.ApplyUnlock(current)) throw new InvalidOperationException("Session-boundary fixture could not open.");
                OnUnlocked();
                NativeMethods.SendMessage(CurrentHandle, message, reason, 0);
                if (VaultService.Instance.IsUnlocked || CanAccessWorkspace || NavFrame.Content is not LockPage)
                    throw new InvalidOperationException($"Windows event {message}/{reason} retained a private session.");
            }
            foreach (var (message, reason) in new[]
            {
                (NativeMethods.WM_WTSSESSION_CHANGE, NativeMethods.WTS_SESSION_UNLOCK),
                (NativeMethods.WM_WTSSESSION_CHANGE, NativeMethods.WTS_CONSOLE_CONNECT),
                (NativeMethods.WM_WTSSESSION_CHANGE, NativeMethods.WTS_REMOTE_CONNECT),
                (NativeMethods.WM_POWERBROADCAST, NativeMethods.PBT_APMRESUMEAUTOMATIC)
            })
            {
                using var pending = await VaultService.Instance.VerifyPasswordAsync("Fixture-SmokeTest#123");
                NativeMethods.SendMessage(CurrentHandle, message, reason, 0);
                if (VaultService.Instance.ApplyUnlock(pending) || NavFrame.Content is not LockPage)
                    throw new InvalidOperationException($"Windows return event {message}/{reason} retained a pending credential.");
            }
            SmokeTest.Report("privacy: Windows lock, console/remote disconnect and suspend revoke the session; reconnect, unlock and resume revoke pending credentials; WTS registered=" + BossKeyService.Instance.SessionNotificationsRegistered);

            using var unlock = await VaultService.Instance.VerifyPasswordAsync("Fixture-SmokeTest#123");
            SmokeTest.Report("ui-smoke: password re-verified");
            bool applied = VaultService.Instance.ApplyUnlock(unlock);
            SmokeTest.Report("ui-smoke: unlock applied=" + applied);
            OnUnlocked();
            await Task.Delay(600);
            SmokeTest.Report("ui-smoke: navigated after re-unlock");
            bool clearedTabs = cachedBrowser.SmokeSessionIsEmpty;
            SmokeTest.Report("browser: locking from another page clears cached tabs + reopen history=" + clearedTabs);
            if (!clearedTabs) throw new InvalidOperationException("Cached browser retained locked state");

            // Leave a live native WebView for the direct Window.Close regression.
            NavigateToPage(typeof(BrowserPage), null, "browser", force: true);
            var closingBrowser = (BrowserPage)NavFrame.Content;
            // Unlock may finish while the old browser profile is still closing.
            // The page selects a fresh tab once that cleanup has completed.
            for (int i = 0; i < 150 && closingBrowser.SmokeSelectedTab == null; i++) await Task.Delay(100);
            var closingTab = closingBrowser.SmokeSelectedTab;
            if (closingTab == null || !await closingTab.RunSmokeNavigationAsync())
                throw new InvalidOperationException("Closing fixture could not initialize WebView");
            SmokeTest.Report("closing fixture: live WebView before direct Window.Close");

            SmokeTest.Report("ui-smoke complete; closing window");
        }
        catch (Exception ex)
        {
            AppLog.Error("UI 冒烟页面走查失败", ex);
            SmokeTest.Report("ui-smoke failed: " + ex.GetType().Name + " | " + ex.Message + Environment.NewLine + ex.StackTrace);
        }
        finally
        {
            // Exercise the production direct-close fallback, without test-only pre-cleanup.
            try { Close(); } catch { }
        }
    }

    private void ApplySettingsOnStartup()
    {
        try
        {
            var cfg = SettingsService.Instance.Data;

            RootGrid.RequestedTheme = cfg.AppTheme switch
            {
                "Dark" => ElementTheme.Dark,
                "Light" => ElementTheme.Light,
                _ => ElementTheme.Default
            };

            if (_navigation != null)
                _navigation.PaneDisplayMode = cfg.IsCompactNav ? NavigationViewPaneDisplayMode.LeftCompact : NavigationViewPaneDisplayMode.Auto;

            RefreshWorkspaceStatus();
        }
        catch (Exception ex)
        {
            AppLog.Error("应用启动设置失败", ex);
        }
    }

    private async Task StartupMaintenanceAsync()
    {
        // Stale browser caches can contain thousands of files. Never delete them
        // synchronously before the first window paints, or touch real profiles
        // from an isolated diagnostic process.
        if (!SmokeTest.Enabled)
            await Task.Run(() => { BrowserProfileManager.SweepStaleProfiles(); AppPaths.SweepDecoyDownloads(); });
        await Task.Run(BrowserDownloadStaging.SweepStale);
        try
        {
            await Task.Run(() => VaultService.Instance.SweepOrphanedMedia());
        }
        catch (Exception ex)
        {
            AppLog.Error("启动清理保险箱残留失败", ex);
        }

        try
        {
            if (!SettingsService.Instance.Data.AutoCheckThumbcacheOnStartup) return;

            int residue = await Task.Run(CountThumbcacheFiles);
            if (residue <= 0) return;

            _pendingResidueCount = residue;
            RefreshWorkspaceStatus();
        }
        catch (Exception ex)
        {
            AppLog.Error("启动缩略图扫描失败", ex);
        }
    }

    private static int CountThumbcacheFiles()
    {
        try
        {
            string explorerDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                @"Microsoft\Windows\Explorer");
            if (!Directory.Exists(explorerDir)) return 0;
            return Directory.GetFiles(explorerDir, "thumbcache_*.db").Length;
        }
        catch
        {
            return 0;
        }
    }

    internal void RefreshWorkspaceStatus()
    {
        if (_shutdownStarted || _windowClosed || _isLocked || _cleanerItem == null) return;
        var work = VaultWork.Current;
        string? status = null;
        if (work != null)
        {
            string taskName = SettingsService.Instance.Data.CamouflageIndex > 0 ? "处理中" : work.Label;
            status = work.Token.IsCancellationRequested ? "任务正在结束"
                : work.Percent is int percent ? $"{taskName} {percent}%" : taskName;
        }
        else if (SettingsService.Instance.ReadDeferred)
            status = "设置文件暂不可访问。解除占用后重启，即可读取并保存最新设置。";
        else if (_pendingResidueCount > 0)
            status = $"Windows 资源管理器有 {_pendingResidueCount} 个缩略图缓存文件。";
        else if (SettingsService.Instance.LoadFailed)
            status = "设置未能读取，本次启动使用默认配置。";
        if (status == null) _cleanerItem.InfoBadge = null;
        else (_cleanerItem.InfoBadge ??= new InfoBadge()).Value = work?.Percent ?? -1;
        AutomationProperties.SetHelpText(_cleanerItem, status ?? "");
        ToolTipService.SetToolTip(_cleanerItem, status ?? "痕迹清理");
        RefreshSettingsUpdateBadge();
    }

    private void OnAppUpdateStateChanged()
    {
        if (_shutdownStarted || _windowClosed) return;
        if (DispatcherQueue.HasThreadAccess) RefreshSettingsUpdateBadge();
        else DispatcherQueue.TryEnqueue(RefreshSettingsUpdateBadge);
    }

    private void RefreshSettingsUpdateBadge()
    {
        if (_navigation?.SettingsItem is not NavigationViewItem settingsItem) return;
        if (_shutdownStarted || _windowClosed || _isLocked || SmokeTest.Enabled || VaultService.Instance.IsDecoyMode)
        {
            settingsItem.InfoBadge = null;
            ToolTipService.SetToolTip(settingsItem, null);
            return;
        }
        var svc = AppUpdateService.Instance;
        bool hasUpdate = svc.State is AppUpdateState.UpdateAvailable or AppUpdateState.ReadyToRestart &&
                         svc.AvailableUpdate is { } info &&
                         AppUpdateVersion.IsNewer(info.Version, AppInfo.ProductVersion);
        if (hasUpdate)
        {
            (settingsItem.InfoBadge ??= new InfoBadge()).Value = -1;
            ToolTipService.SetToolTip(settingsItem, $"发现新版本 {svc.AvailableUpdate!.Version}，点击前往设置一键更新");
        }
        else
        {
            settingsItem.InfoBadge = null;
            ToolTipService.SetToolTip(settingsItem, null);
        }
    }

    #endregion

    #region Idle / minimise lock

    private void SetupIdleDetection()
    {
        _idleTimer.Tick += OnIdleTick;
    }

    internal void RefreshIdleDeadline() => ScheduleIdleCheck(false);

    private void OnIdleTick(object? sender, object e) => ScheduleIdleCheck(true);

    private void ScheduleIdleCheck(bool lockIfDue)
    {
        _idleTimer.Stop();
        int minutes = SettingsService.Instance.Data.AutoLockMinutes;
        // The fixture has its own inputs. Production uses the session's actual
        // Windows input timestamp, so activity in other applications counts.
        if (SmokeTest.UiSmoke || _isLocked || _shutdownStarted || minutes <= 0 || !VaultService.Instance.IsUnlocked) return;
        long delayMs = 5_000;
        try
        {
            var info = new NativeMethods.LASTINPUTINFO
            {
                cbSize = (uint)System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.LASTINPUTINFO>()
            };

            if (NativeMethods.GetLastInputInfo(ref info))
            {
                delayMs = MillisecondsUntilIdleLock(minutes, unchecked((uint)Environment.TickCount), info.dwTime);
                if (lockIfDue && delayMs == 0)
                {
                    LockWorkspace(preserveCamouflage: true);
                    return;
                }
            }
        }
        catch (Exception ex)
        {
            AppLog.Error("闲置锁定检测失败", ex);
        }
        _idleTimer.Interval = TimeSpan.FromMilliseconds(Math.Max(1, delayMs));
        _idleTimer.Start();
    }

    internal static long MillisecondsUntilIdleLock(int minutes, uint now, uint lastInput) =>
        Math.Max(0L, minutes * 60_000L - unchecked(now - lastInput));

    private void OnWindowMinimized()
    {
        // LockWorkspace marshals to the UI thread and also revokes in-flight setup
        // or verification while the lock page is already visible.
        LockWorkspace(preserveCamouflage: true);
    }

    internal void QueueLockFromSecondaryMinimize()
    {
        if (_locking || _windowLockPending || _isLocked || _shutdownStarted || _windowClosed) return;
        // AppWindow.Changed prohibits re-entering native window operations. Deny new work in this callback,
        // then revoke the keys and tear down all windows as soon as the presenter notification returns.
        _windowLockPending = true;
        long generation = Volatile.Read(ref _lockGeneration);
        if (!DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.High, () =>
        {
            if (_windowLockPending && generation == Volatile.Read(ref _lockGeneration)) LockWorkspace(preserveCamouflage: true);
        })) VaultService.Instance.Lock();
    }

    private void OnVaultLocked()
    {
        // Restore, reset and update paths may revoke the keys without going through the window.
        if (!_locking && !_windowLockPending && !_isLocked && !VaultService.Instance.IsUnlocked) LockWorkspace(preserveCamouflage: true);
    }

    private void OnSystemSessionBoundary() => LockWorkspace(preserveCamouflage: true);

    private void OnWindowVisibilityChanged(bool visible) => DispatcherQueue.TryEnqueue(() =>
    {
        Controls.BrowserTabControl.SetHostWindowVisible(visible);
        if (visible) RestoreBossKeyMuteIfSettled();
    });

    #endregion

    #region Boss key

    private void OnBossKeyPressed()
    {
        if (DispatcherQueue.HasThreadAccess) HandleBossKey();
        else DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.High, HandleBossKey);
    }

    private void HandleBossKey()
    {
        try
        {
            bool minimized = BossKeyService.Instance.IsWindowMinimized
                             || (CurrentHandle != IntPtr.Zero && !NativeMethods.IsWindowVisible(CurrentHandle));

            if (_camouflageVisible)
            {
                LockWorkspace(preserveCamouflage: true);
                if (minimized)
                {
                    BossKeyService.Instance.RestoreWindow();
                }
                HideCamouflage();
                return;
            }

            if (minimized)
            {
                LockWorkspace(preserveCamouflage: true);
                RestoreFromBossKey();
                return;
            }

            var cfg = SettingsService.Instance.Data;
            bool mute = cfg.MuteOnBossKey;
            bool camouflage = cfg.BossKeyAction == 2;
            if (camouflage) ShowCamouflage();
            else
            {
                _bossKeyMinimized = true;
                LockWorkspace(preserveCamouflage: true);
                WorkspaceContent.Visibility = Visibility.Collapsed;
            }
            if (mute)
            {
                PrivacyMediaGuard.MuteForBossKey();
                _bossKeyMuted = true;
            }
            if (!camouflage) BossKeyService.Instance.MinimizeWindow();
        }
        catch (Exception ex)
        {
            AppLog.Error("老板键动作执行失败", ex);
        }
    }

    private void RestoreFromBossKey()
    {
        BossKeyService.Instance.RestoreWindow();
        RestoreBossKeyMuteIfSettled();
    }

    /// <summary>
    /// If the window was restored through the taskbar (not via the boss key), the
    /// boss-key mute would otherwise stay active indefinitely. Check after the
    /// native show/restore message. Camouflage keeps the mute until dismissed.
    /// </summary>
    private void RestoreBossKeyMuteIfSettled()
    {
        if (_camouflageVisible) return;
        if (BossKeyService.Instance.IsWindowMinimized) return;
        if (CurrentHandle != IntPtr.Zero && !NativeMethods.IsWindowVisible(CurrentHandle)) return;

        bool wasHidden = _bossKeyMinimized;
        _bossKeyMinimized = false;
        if (wasHidden && _isLocked && NavFrame.Content is LockPage lockPage)
        {
            WorkspaceContent.Visibility = Visibility.Visible;
            lockPage.ClearSensitiveInputs();
        }
        if (!_bossKeyMuted) return;
        _bossKeyMuted = false;
        PrivacyMediaGuard.RestoreAfterBossKey();
    }

    public void BringToForeground()
    {
        if (_camouflageVisible || _bossKeyMinimized) return;
        try
        {
            if (BossKeyService.Instance.IsWindowMinimized
                || (CurrentHandle != IntPtr.Zero && !NativeMethods.IsWindowVisible(CurrentHandle)))
            {
                BossKeyService.Instance.RestoreWindow();
            }
            Activate();
            if (CurrentHandle != IntPtr.Zero)
            {
                NativeMethods.SetForegroundWindow(CurrentHandle);
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn("激活窗口失败: " + ex.GetType().Name);
        }
    }

    #endregion

    #region Camouflage

    public void ShowCamouflage()
    {
        LockWorkspace(preserveCamouflage: true);
        WorkspaceContent.Visibility = Visibility.Collapsed;
        if (_camouflageVisible) return;
        _camouflageVisible = true;
        CamouflageOverlay.Visibility = Visibility.Visible;
        CamouflageProgress.IsActive = true;
        _restoreAppAudioAfterCover = !PrivacyMediaGuard.IsAppAudioMuted;
        if (_restoreAppAudioAfterCover) PrivacyMediaGuard.SetAppAudioMuted(true);
        Controls.BrowserTabControl.SetPrivacyCoverActive(true);
        ApplyFullScreenPresenter();
        CamouflageOverlay.Focus(FocusState.Programmatic);
    }

    private void PrepareWorkspaceForPrivacy()
    {
        (NavFrame.Content as CleanerPage)?.CancelOperation();
        (NavFrame.Content as PlayerPage)?.ExitAnyFullWindow();
        // Menus and dialogs live in the window's popup layer above the frame.
        // Close them in this turn as well as replacing the page beneath them.
        try
        {
            WorkspaceDialogs.DismissForPrivacy();
            WorkspaceDialogs.CloseTransientPopups(RootGrid.XamlRoot);
        }
        catch (Exception ex) { AppLog.Warn("关闭临时面板失败: " + ex.GetType().Name); }
    }

    public void HideCamouflage()
    {
        bool wasVisible = _camouflageVisible;
        CamouflageOverlay.Visibility = Visibility.Collapsed;
        CamouflageProgress.IsActive = false;
        _camouflageVisible = false;
        if (wasVisible && (!_isLocked || VaultService.Instance.IsUnlocked || NavFrame.Content is not LockPage))
            LockWorkspace(preserveCamouflage: true);
        bool canShow = !_bossKeyMinimized && (!wasVisible || (_isLocked && NavFrame.Content is LockPage));
        WorkspaceContent.Visibility = canShow ? Visibility.Visible : Visibility.Collapsed;
        if (wasVisible)
        {
            ApplyFullScreenPresenter();
            Controls.BrowserTabControl.SetPrivacyCoverActive(false);
            if (!_bossKeyMinimized && NavFrame.Content is LockPage lockPage) lockPage.ClearSensitiveInputs();
        }
        if (wasVisible && _restoreAppAudioAfterCover)
        {
            _restoreAppAudioAfterCover = false;
            PrivacyMediaGuard.SetAppAudioMuted(false);
        }

        if (wasVisible && _bossKeyMuted && !BossKeyService.Instance.IsWindowMinimized)
        {
            _bossKeyMuted = false;
            PrivacyMediaGuard.RestoreAfterBossKey();
        }
    }

    private void CamouflageOverlay_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Escape)
        {
            HideCamouflage();
            e.Handled = true;
        }
    }

    internal static string GetCamouflageTitle(int index) => index switch
    {
        1 => "Windows 性能与系统诊断工具",
        2 => "Markdown 知识库与本地笔记",
        3 => "Terminal Developer Console",
        _ => "Stealth"
    };

    #endregion

    #region Lock / unlock

    public void LockWorkspace() => LockWorkspace(preserveCamouflage: false);

    public void LockWorkspace(bool preserveCamouflage)
    {
        if (!DispatcherQueue.HasThreadAccess)
        {
            DispatcherQueue.TryEnqueue(() => LockWorkspace(preserveCamouflage));
            return;
        }

        if (_locking || _shutdownStarted || _windowClosed) return;
        Interlocked.Increment(ref _lockGeneration);
        _locking = true;
        _windowLockPending = false;
        try
        {
            bool firstLock = !_isLocked;
            _isLocked = true;
            _workspaceSession = null;
            var session = SettingsService.Instance.ActiveBookmarkSession;
            bool clearClipboard = (session != null || VaultService.Instance.IsUnlocked) && SettingsService.Instance.Data.ClearClipboardOnLock;
            // Key revocation comes before any XAML operation. An exception in a UI subscriber must not prevent window teardown.
            try { VaultService.Instance.Lock(); }
            catch (Exception ex) { AppLog.Error("锁定通知失败", ex); }
            Task closingWindows = BrowserWindow.CloseAllAsync();
            if (_navigation != null)
            {
                _navigation.Visibility = Visibility.Collapsed;
                _navigation.IsEnabled = false;
            }
            SettingsService.Instance.SetBookmarkWorkspace(null);
            _idleTimer.Stop();

            // Every explicit lock must revoke pending verification/setup, including
            // another lock request while the lock page is already visible.
            PrepareWorkspaceForPrivacy();
            if (session?.Temporary == true)
            {
                var settings = SettingsService.Instance.Data;
                ApplySettingsOnStartup();
                UpdateTitle(GetCamouflageTitle(settings.CamouflageIndex));
                BossKeyService.Instance.SetDisplayAffinityProtection(settings.DisplayAffinityProtected);
                BossKeyService.Instance.SetTaskbarPeekProtection(settings.TaskbarPeekExcluded);
                BossKeyService.Instance.EnableBossKey(settings.BossKeyEnabled);
            }

            if (firstLock)
            {
                // Isolated diagnostics must not clear the user's global clipboard.
                if (clearClipboard && !SmokeTest.Enabled)
                {
                    try { Windows.ApplicationModel.DataTransfer.Clipboard.Clear(); } catch { }
                }

                // Guarantees WebView2s are destroyed even if the browser page is not the
                // currently navigated page.
                _ = AppPaths.FinishBrowserSessionAsync(Task.WhenAll(closingWindows, Controls.BrowserTabControl.ShutdownAllAsync()), session?.DownloadDirectoryName);
            }

            if (!preserveCamouflage)
            {
                HideCamouflage();
            }
            ExitFullScreenIfNeeded();

            if (_navigation != null)
            {
                _suppressNavSelection = true;
                try { _navigation.SelectedItem = null; }
                finally { _suppressNavSelection = false; }
                _navigation.IsPaneOpen = false;
                _navigation.IsPaneVisible = false;
            }
            AppTitleBar.IsPaneToggleButtonVisible = false;
            QuickLockButton.Opacity = 0;
            QuickLockButton.IsHitTestVisible = false;
            QuickLockButton.IsTabStop = false;
            AutomationProperties.SetItemStatus(QuickLockButton, "locked");
            if (_cleanerItem != null)
            {
                _cleanerItem.InfoBadge = null;
                AutomationProperties.SetHelpText(_cleanerItem, "");
                ToolTipService.SetToolTip(_cleanerItem, null);
            }
            RefreshSettingsUpdateBadge();

            if (NavFrame.CurrentSourcePageType != typeof(LockPage))
            {
                if (NavFrame.Content is Page leavingPage) SetPageNavigationBlocked(leavingPage, false);
                NavFrame.Navigate(typeof(LockPage), null, new SuppressNavigationTransitionInfo());
            }
            else if (NavFrame.Content is LockPage existingLockPage)
            {
                existingLockPage.ClearSensitiveInputs();
            }
            if (_navigation is { } navigation && ReferenceEquals(navigation.Content, NavFrame))
            {
                // Navigate away from private content and clear its journal before
                // returning the same frame to the lightweight lock host.
                _navigation.Content = null;
                _navigation.Visibility = Visibility.Collapsed;
                _navigation.IsEnabled = false;
                WorkspaceContent.Children.Add(NavFrame);
            }
        }
        catch (Exception ex)
        {
            AppLog.Error("锁定工作台失败", ex);
        }
        finally
        {
            _locking = false;
        }
    }

    public void OnUnlocked(bool showAccount = false)
    {
        if (_shutdownStarted || _windowClosed) return;
        if (!DispatcherQueue.HasThreadAccess)
        {
            long generation = Volatile.Read(ref _lockGeneration);
            DispatcherQueue.TryEnqueue(() => { if (generation == Volatile.Read(ref _lockGeneration)) OnUnlocked(showAccount); });
            return;
        }

        if (_locking || _windowLockPending || !VaultService.Instance.IsUnlocked) return;
        BossKeyService.Instance.RegisterSessionNotifications();
        if (!BossKeyService.Instance.SessionNotificationsRegistered)
        {
            LockWorkspace(preserveCamouflage: true);
            (NavFrame.Content as LockPage)?.ReportSystemLockUnavailable();
            return;
        }
        if (_camouflageVisible || _bossKeyMinimized || BossKeyService.Instance.IsWindowMinimized ||
            (CurrentHandle != IntPtr.Zero && NativeMethods.IsIconic(CurrentHandle)))
        {
            LockWorkspace(preserveCamouflage: true);
            return;
        }
        SettingsService.Instance.SetBookmarkWorkspace(VaultService.Instance.IsDecoyMode);
        _workspaceSession = SettingsService.Instance.ActiveBookmarkSession;
        if (!BrowserDownloadPath.IsCurrentWorkspace(_workspaceSession)) return;
        PrepareWorkspaceChrome();
        var navigation = _navigation!;
        foreach (var item in navigation.FooterMenuItems.OfType<NavigationViewItem>())
            if (item.Tag is "account") item.Visibility = VaultService.Instance.IsDecoyMode ? Visibility.Collapsed : Visibility.Visible;
        if (!ReferenceEquals(navigation.Content, NavFrame))
        {
            WorkspaceContent.Children.Remove(NavFrame);
            navigation.Content = NavFrame;
        }
        navigation.PaneDisplayMode = SettingsService.Instance.Data.IsCompactNav ? NavigationViewPaneDisplayMode.LeftCompact : NavigationViewPaneDisplayMode.Auto;
        navigation.IsEnabled = true;
        navigation.IsPaneVisible = true;
        navigation.Visibility = Visibility.Visible;
        _isLocked = false;
        RefreshIdleDeadline();
        AppTitleBar.IsPaneToggleButtonVisible = true;
        QuickLockButton.Opacity = 1;
        QuickLockButton.IsHitTestVisible = true;
        QuickLockButton.IsTabStop = true;
        AutomationProperties.SetItemStatus(QuickLockButton, "unlocked");
        RefreshWorkspaceStatus();

        string startPage = showAccount && !VaultService.Instance.IsDecoyMode ? "account" : SettingsService.Instance.Data.DefaultStartPage;
        switch (startPage)
        {
            case "account" when !VaultService.Instance.IsDecoyMode:
                NavigateToAccount();
                break;
            case "browser":
                NavigateToPage(typeof(BrowserPage), null, "browser", force: true);
                break;
            case "cleaner":
                NavigateToPage(typeof(CleanerPage), null, "cleaner", force: true);
                break;
            case "player":
                NavigateToPage(typeof(PlayerPage), null, "player", force: true);
                break;
            default:
                NavigateToVault();
                break;
        }

        if (!SmokeTest.Enabled && !VaultService.Instance.IsDecoyMode)
        {
            Services.CloudSync.CloudSyncService.Instance.ScheduleAutoSync(delayMs: 800);
            AppUpdateService.Instance.TriggerStartupCheckOnce();
        }
    }

    #endregion

    #region Navigation

    internal void PrepareWorkspaceChrome()
    {
        if (_shutdownStarted || _windowClosed || _navigation != null) return;
        // Preparing static controls during password derivation cannot reveal or
        // detach the live lock page. Only successful authentication moves its frame.
        SystemBackdrop ??= new Microsoft.UI.Xaml.Media.MicaBackdrop
        {
            Kind = Microsoft.UI.Composition.SystemBackdrops.MicaKind.BaseAlt
        };
        var navigation = new NavigationView
        {
            Name = "NavView",
            IsEnabled = false,
            Visibility = Visibility.Collapsed,
            IsPaneOpen = false,
            IsPaneVisible = false,
            IsPaneToggleButtonVisible = false,
            IsBackButtonVisible = NavigationViewBackButtonVisible.Collapsed,
            ExpandedModeThresholdWidth = 1050,
            CompactModeThresholdWidth = 500,
            OpenPaneLength = 196
        };
        static NavigationViewItem Item(string label, string tag, string glyph)
        {
            var item = new NavigationViewItem { Content = label, Tag = tag, Icon = new FontIcon { Glyph = glyph } };
            AutomationProperties.SetAutomationId(item, "Nav." + tag);
            return item;
        }
        navigation.MenuItems.Add(Item("浏览器", "browser", "\uE774"));
        navigation.MenuItems.Add(Item("收藏夹", "bookmarks", "\uE728"));
        navigation.MenuItems.Add(Item("媒体库", "vault", "\uE8B7"));
        navigation.MenuItems.Add(Item("播放器", "player", "\uE768"));
        _cleanerItem = Item("痕迹清理", "cleaner", "\uE74D");
        navigation.MenuItems.Add(_cleanerItem);
        navigation.FooterMenuItems.Add(Item("账号", "account", "\uE77B"));
        navigation.SelectionChanged += NavView_SelectionChanged;
        Grid.SetRow(navigation, 1);
        WorkspaceContent.Children.Add(navigation);
        _navigation = navigation;
        navigation.ApplyTemplate();
        AppUpdateService.Instance.StateChanged -= OnAppUpdateStateChanged;
        AppUpdateService.Instance.StateChanged += OnAppUpdateStateChanged;
    }

    internal void SetPageNavigationBlocked(Page owner, bool blocked)
    {
        if (!ReferenceEquals(owner, NavFrame.Content) || _pageNavigationBlocked == blocked) return;
        _pageNavigationBlocked = blocked;
        if (_navigation != null)
        {
            foreach (var item in _navigation.MenuItems.Concat(_navigation.FooterMenuItems).OfType<NavigationViewItem>()) item.IsEnabled = !blocked;
            if (_navigation.SettingsItem is NavigationViewItem settings) settings.IsEnabled = !blocked;
        }
    }

    private void SelectMenuItem(string tag)
    {
        if (_navigation == null) return;
        if (string.Equals(tag, "settings", StringComparison.Ordinal) && _navigation.SettingsItem is NavigationViewItem settingsItem)
        {
            if (!ReferenceEquals(_navigation.SelectedItem, settingsItem))
            {
                _suppressNavSelection = true;
                try { _navigation.SelectedItem = settingsItem; }
                finally { _suppressNavSelection = false; }
            }
            return;
        }
        foreach (var menuItem in _navigation.MenuItems.Concat(_navigation.FooterMenuItems).OfType<NavigationViewItem>())
        {
            if (string.Equals(menuItem.Tag?.ToString(), tag, StringComparison.Ordinal))
            {
                if (!ReferenceEquals(_navigation.SelectedItem, menuItem))
                {
                    _suppressNavSelection = true;
                    try { _navigation.SelectedItem = menuItem; }
                    finally { _suppressNavSelection = false; }
                }
                return;
            }
        }
    }

    internal void NavigateToAccount() => NavigateToPage(typeof(AccountPage), null, "account");
    internal void NavigateToBackup() => NavigateToPage(typeof(SettingsPage), "backup", "settings");
    internal void NavigateToPassword() => NavigateToPage(typeof(SettingsPage), "password", "settings");

    private void NavigateToPage(Type pageType, object? parameter, string? tag, bool force = false)
    {
        if (pageType == typeof(AccountPage) && VaultService.Instance.IsDecoyMode) return;
        if (!CanAccessWorkspace || _pageNavigationBlocked) return;

        try
        {
            if (tag != null) SelectMenuItem(tag);

            bool samePage = NavFrame.CurrentSourcePageType == pageType;
            if (!force && samePage && parameter == null) return;

            var from = NavFrame.CurrentSourcePageType;
            _navigationCue = parameter is MediaOpenRequest ? MotionCue.ContentForward
                : pageType == typeof(VaultPage) && from == typeof(PlayerPage) ? MotionCue.ContentBack
                : NavigationPosition(pageType) < NavigationPosition(from) ? MotionCue.PageBack : MotionCue.Page;
            NavFrame.Navigate(pageType, parameter, new SuppressNavigationTransitionInfo());

            if (pageType == typeof(CleanerPage))
            {
                _pendingResidueCount = 0;
                RefreshWorkspaceStatus();
            }
        }
        catch (Exception ex)
        {
            AppLog.Error($"导航到 {pageType.Name} 失败", ex);
        }
    }

    public void NavigateToPlayer(VaultItem item) => NavigateToPlayer(item, startSlideshow: false);

    public void NavigateToPlayer(VaultItem item, bool startSlideshow)
    {
        if (!CanAccessWorkspace || item == null || !VaultService.Instance.VisibleItems.Contains(item)) return;
        var gallery = NavFrame.Content as VaultPage;
        gallery?.FlushPendingSearch();
        var items = (gallery?.DisplayedItems ?? VaultService.Instance.VisibleItems)
            .Where(media => media.MediaType == item.MediaType).DistinctBy(media => media.Id).ToList();
        if (items.All(media => media.Id != item.Id)) items.Add(item);
        NavigateToPage(typeof(PlayerPage), new MediaOpenRequest(item, items, gallery?.CaptureViewState(), startSlideshow), "player", force: true);
    }

    public void NavigateToVault()
    {
        NavigateToPage(typeof(VaultPage), null, "vault", force: true);
    }

    internal void NavigateToBookmarks(string? initialFolderId = null)
    {
        if (!CanAccessWorkspace) return;
        NavigateToPage(typeof(BookmarksPage), initialFolderId, "bookmarks", force: true);
    }

    internal void OpenBookmarksInBrowser(IReadOnlyList<string> urls)
    {
        if (!CanAccessWorkspace || urls == null || urls.Count == 0) return;
        NavigateToPage(typeof(BrowserPage), new BrowserLaunchRequest(urls, null), "browser", force: true);
    }

    internal void OpenTabGroupInBrowser(string groupId)
    {
        if (!CanAccessWorkspace || string.IsNullOrWhiteSpace(groupId)) return;
        NavigateToPage(typeof(BrowserPage), new BrowserLaunchRequest(null, groupId), "browser", force: true);
    }

    internal void ReturnToVault(VaultViewState? state)
    {
        if (!CanAccessWorkspace) return;
        NavigateToPage(typeof(VaultPage), state, "vault", force: true);
        if (!BrowserZoomInput.IsOwnerForeground(CurrentHandle)) BringToForeground();
    }

    private void NavView_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (_suppressNavSelection || !CanAccessWorkspace) return;

        if (args.IsSettingsSelected)
        {
            NavigateToPage(typeof(SettingsPage), null, null, force: true);
            return;
        }

        if (args.SelectedItem is NavigationViewItem item)
        {
            switch (item.Tag)
            {
                case "account":
                    NavigateToAccount();
                    break;
                case "vault":
                    NavigateToPage(typeof(VaultPage), null, null);
                    break;
                case "player":
                    NavigateToPage(typeof(PlayerPage), null, null, force: true);
                    break;
                case "browser":
                    NavigateToPage(typeof(BrowserPage), null, null);
                    break;
                case "bookmarks":
                    NavigateToPage(typeof(BookmarksPage), null, null);
                    break;
                case "cleaner":
                    NavigateToPage(typeof(CleanerPage), null, null);
                    _pendingResidueCount = 0;
                    break;
            }
        }
    }

    // Match the order in the navigation pane, including Settings in its footer.
    private static int NavigationPosition(Type? type) =>
        type == typeof(BrowserPage) ? 0 : type == typeof(BookmarksPage) ? 1 :
        type == typeof(VaultPage) ? 2 : type == typeof(PlayerPage) ? 3 :
        type == typeof(CleanerPage) ? 4 : type == typeof(AccountPage) ? 5 : type == typeof(SettingsPage) ? 6 : -1;

    private void NavFrame_Navigating(object sender, NavigatingCancelEventArgs e)
    {
        if (e.SourcePageType != typeof(LockPage) && !CanAccessWorkspace) e.Cancel = true;
        if (e.SourcePageType == typeof(AccountPage) && VaultService.Instance.IsDecoyMode) e.Cancel = true;
    }

    private void NavFrame_Navigated(object sender, NavigationEventArgs e)
    {
        // Navigation is explicit (sidebar and viewer return state), never Frame.GoBack.
        // Do not retain old media queues and plaintext names in the frame journal.
        NavFrame.BackStack.Clear();
        NavFrame.ForwardStack.Clear();
        // Keep the pane at the user's chosen width across all destinations. Settle
        // the caption first and animate only the incoming content, never a copy
        // of the previous page, the navigation surface or live WebView/video.
        UpdateTitleLayout();
        if (!_camouflageVisible && !_isLocked && e.Content is Page page && page is not LockPage)
        {
            var target = page switch
            {
                BrowserPage browser => browser.NavigationChrome,
                PlayerPage player when e.Parameter is MediaOpenRequest => player.NavigationChrome,
                _ => page.Content
            };
            if (target != null)
                UiMotion.Reveal(target, page is BrowserPage ? MotionCue.Fade : _navigationCue);
        }
        if (AppTitleBar != null)
        {
            AppTitleBar.IsBackButtonVisible = false;
        }

        if (SmokeTest.Enabled)
        {
            SmokeTest.Report("page-visited: " + (e.SourcePageType?.Name ?? "unknown"));
        }
    }

    private void TitleBar_PaneToggleRequested(TitleBar sender, object args)
    {
        if (CanAccessWorkspace && _navigation != null) _navigation.IsPaneOpen = !_navigation.IsPaneOpen;
    }

    private void TitleBar_BackRequested(TitleBar sender, object args)
    {
        // Deliberately no-op: navigating back could reveal a locked page.
    }

    private void QuickLockBtn_Click(object sender, RoutedEventArgs e)
    {
        LockWorkspace();
    }

    #endregion

    #region Window chrome

    public void UpdateTitle(string newTitle)
    {
        if (string.IsNullOrWhiteSpace(newTitle)) return;
        bool showMark = newTitle == "Stealth";
        if (SmokeTest.Enabled) newTitle += " · 测试窗口";
        Title = newTitle;
        if (AppTitleBar != null)
        {
            // The caption only has room for the mark. Keep the OS title and privacy titles intact.
            TitleMark.Visibility = showMark ? Visibility.Visible : Visibility.Collapsed;
            AppTitleBar.Title = showMark ? (SmokeTest.Enabled ? "测试窗口" : "") : newTitle;
            if (VaultWork.IsBusy) RefreshWorkspaceStatus();
        }
    }

    private void ShellRoot_Changed(XamlRoot sender, XamlRootChangedEventArgs args) => UpdateTitleLayout();
    private void ShellWindow_Changed(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (args.DidSizeChange || args.DidPresenterChange || args.DidPositionChange) UpdateTitleLayout();
    }

    private void UpdateTitleLayout()
    {
        if (_layoutRoot == null || _shutdownStarted || _windowClosed) return;
        var browser = NavFrame.Content as BrowserPage;
        bool fullScreen = AppWindow.Presenter.Kind == AppWindowPresenterKind.FullScreen;
        // Below this width caption controls would clip the active tab's close button.
        bool integrated = !fullScreen && browser != null && ExtendsContentIntoTitleBar && RootGrid.ActualWidth >= 640;
        var caption = AppWindow.TitleBar;
        var preferred = integrated ? TitleBarHeightOption.Standard : TitleBarHeightOption.Tall;
        if (ExtendsContentIntoTitleBar && !fullScreen && caption.PreferredHeightOption != preferred)
            caption.PreferredHeightOption = preferred;
        double inset = ExtendsContentIntoTitleBar ? caption.RightInset / _layoutRoot.RasterizationScale : 0;
        bool compactLock = integrated || RootGrid.ActualWidth < 650;
        QuickLockLabel.Visibility = compactLock ? Visibility.Collapsed : Visibility.Visible;
        QuickLockButton.Width = compactLock ? 32 : 80;
        QuickLockButton.Margin = new Thickness(0, 0, inset, 0);
        QuickLockButton.VerticalAlignment = VerticalAlignment.Center;
        browser?.SetCaptionSpace(integrated, QuickLockButton.Width + inset);
        TitleBarRow.Height = new GridLength(fullScreen || integrated ? 0 : 44);
        Grid.SetRow(TitleBarHost, integrated ? 1 : 0);
        TitleBarHost.Height = integrated ? 32 : 44;
        TitleBarHost.Visibility = fullScreen ? Visibility.Collapsed : Visibility.Visible;
        AppTitleBar.Visibility = integrated ? Visibility.Collapsed : Visibility.Visible;
        if (_navigation != null) _navigation.IsPaneToggleButtonVisible = integrated;
        var region = integrated ? browser!.TabDragRegion : AppTitleBar;
        if (ExtendsContentIntoTitleBar && !ReferenceEquals(_dragRegion, region))
        {
            SetTitleBar(region);
            _dragRegion = region;
        }
    }

    public void SetFullScreenMode(bool enable)
    {
        if (enable && !CanAccessWorkspace) return;
        _contentFullScreen = enable;
        ApplyFullScreenPresenter();
    }

    private void ApplyFullScreenPresenter()
    {
        bool enable = _contentFullScreen || _camouflageVisible;
        try
        {
            if (enable)
            {
                if (AppWindow.Presenter.Kind == AppWindowPresenterKind.FullScreen) return;
                _paneVisibleBeforeFullScreen = _navigation?.IsPaneVisible == true;
                AppWindow.SetPresenter(AppWindowPresenterKind.FullScreen);
                UpdateTitleLayout();
                if (_navigation != null) _navigation.IsPaneVisible = false;
            }
            else
            {
                if (AppWindow.Presenter.Kind != AppWindowPresenterKind.FullScreen) return;
                AppWindow.SetPresenter(AppWindowPresenterKind.Default);
                UpdateTitleLayout();
                if (_navigation != null) _navigation.IsPaneVisible = !_isLocked && _paneVisibleBeforeFullScreen;
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn("切换全屏失败: " + ex.GetType().Name);
        }
    }

    private void ExitFullScreenIfNeeded()
    {
        try
        {
            if (AppWindow.Presenter.Kind == AppWindowPresenterKind.FullScreen)
            {
                SetFullScreenMode(false);
            }
        }
        catch
        {
            // ignored
        }
    }

    #endregion

    #region Shutdown

    private Task? _shutdownTask;
    private bool _windowClosed;

    private async void OnAppWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_shutdownComplete) return;
        args.Cancel = true;
        if (_shutdownStarted) return;
        _shutdownStarted = true;
        await ShutdownWorkspaceAsync();
        // Let the native Closing event and already queued UI work finish before
        // destroying their window, even when cleanup completed synchronously.
        if (!_windowClosed && !DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, CloseAfterCleanup))
            CloseAfterCleanup();
    }

    internal void RequestCloseForUpdate()
    {
        if (!DispatcherQueue.HasThreadAccess)
        {
            DispatcherQueue.TryEnqueue(RequestCloseForUpdate);
            return;
        }
        if (_windowClosed) return;
        if (_shutdownComplete)
        {
            CloseAfterCleanup();
            return;
        }
        if (_shutdownStarted) return;
        _shutdownStarted = true;
        _ = CompleteShutdownAndCloseForUpdateAsync();
    }

    private async Task CompleteShutdownAndCloseForUpdateAsync()
    {
        await ShutdownWorkspaceAsync();
        if (!_windowClosed && !DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, CloseAfterCleanup))
            CloseAfterCleanup();
    }

    private void CloseAfterCleanup()
    {
        if (!_windowClosed) Close();
    }

    private Task ShutdownWorkspaceAsync() => _shutdownTask ??= RunShutdownAsync();

    private async Task RunShutdownAsync()
    {
        _shutdownStarted = true;
        Task closingWindows = BrowserWindow.CloseAllAsync();
        SmokeTest.Report("closing: 清理流程开始");
        try
        {
            try { _idleTimer.Stop(); } catch { }
            VaultService.Instance.Locked -= OnVaultLocked;
            RootGrid.ActualThemeChanged -= RootGrid_ActualThemeChanged;
            if (_layoutRoot != null) _layoutRoot.Changed -= ShellRoot_Changed;
            if (_layoutWindow != null) _layoutWindow.Changed -= ShellWindow_Changed;
            _layoutRoot = null;
            _layoutWindow = null;
            PrepareWorkspaceForPrivacy();
            var viewer = NavFrame.Content as PlayerPage;
            try { BossKeyService.Instance.Uninitialize(); } catch { }
            var session = SettingsService.Instance.ActiveBookmarkSession;
            bool clearClipboard = (session != null || VaultService.Instance.IsUnlocked) && SettingsService.Instance.Data.ClearClipboardOnLock;
            try { SettingsService.Instance.SetBookmarkWorkspace(null); } catch { }
            // Revoke keys immediately, before the first asynchronous browser operation.
            try { VaultService.Instance.Lock(); } catch { }
            Task? closingViewer = viewer?.FinishPlaybackForShutdownAsync();
            if (clearClipboard && !SmokeTest.Enabled)
            {
                try { Windows.ApplicationModel.DataTransfer.Clipboard.Clear(); } catch { }
            }
            SmokeTest.Report("closing: vault locked=" + !VaultService.Instance.IsUnlocked);
            Task? finishingVaultWork = VaultWork.Current?.Completion;
            await CleanerService.Instance.WaitForCleaningToFinishAsync();
            try
            {
                await AppPaths.FinishBrowserSessionAsync(Task.WhenAll(closingWindows, Controls.BrowserTabControl.ShutdownAllAsync()), session?.DownloadDirectoryName).WaitAsync(TimeSpan.FromSeconds(6));
                SmokeTest.Report("closing: browser controls released");
            }
            catch (Exception ex) { AppLog.Warn("关闭浏览器标签超时/失败: " + ex.GetType().Name); }
            // A browser import may itself be waiting for the WebView that was just closed.
            if (finishingVaultWork != null) await finishingVaultWork;
            if (closingViewer != null)
            {
                try
                {
                    await closingViewer;
                    SmokeTest.Report("closing: viewer streams and image surfaces released");
                }
                catch (Exception ex)
                {
                    AppLog.Warn("关闭查看器失败：" + ex.GetType().Name);
                    SmokeTest.Report("closing: viewer cleanup failed, " + ex.GetType().Name);
                }
            }
            if (_resourceUiFixture != null) await _resourceUiFixture.DisposeAsync();
            try
            {
                bool cleaned = await BrowserProfileManager.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(28));
                SmokeTest.Report("closing: browser session cleanup completed=" + cleaned);
            }
            catch (Exception ex)
            {
                AppLog.Warn("关闭浏览器沙箱超时/失败: " + ex.GetType().Name);
                SmokeTest.Report("closing: browser session cleanup completed=False, " + ex.GetType().Name);
            }
            try
            {
                if (!SmokeTest.Enabled && SettingsService.Instance.Data.AutoFlushDnsOnExit)
                    NativeMethods.DnsFlushResolverCache();
            }
            catch { }
            try { PrivacyMediaGuard.RestoreAfterBossKey(); } catch { }
            try { await SettingsService.Instance.FlushPreferences(); } catch { }
        }
        catch (Exception ex) { AppLog.Error("关闭清理流程失败", ex); }
        finally { _shutdownComplete = true; }
    }

    private async void OnClosed(object sender, WindowEventArgs args)
    {
        // Direct Window.Close bypasses AppWindow.Closing. Keep the UI dispatcher alive
        // so pending WebView initialization/disposal can finish instead of blocking it.
        var dispatcher = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
        _windowClosed = true;
        VaultWork.Changed -= RefreshWorkspaceStatus;
        AppUpdateService.Instance.StateChanged -= OnAppUpdateStateChanged;
        SmokeTest.Report("Window Closed 事件已触发");
        try { await ShutdownWorkspaceAsync(); }
        finally
        {
            // An OS-initiated close has already completed ShutdownWorkspaceAsync.
            // Exiting the dispatcher inline here would re-enter XAML while it is
            // still tearing down the last Window. Previously queued low-priority
            // image releases also need their own turn on this UI dispatcher.
            if (!dispatcher.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, ExitAfterWindowClosed))
                ExitAfterWindowClosed();
        }
    }

    private static void ExitAfterWindowClosed()
    {
        Current = null;
        App.MainWindowInstance = null;
        Application.Current.Exit();
    }

    #endregion
}

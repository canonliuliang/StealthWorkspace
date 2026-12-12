using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Navigation;
using StealthWorkspace.Controls;
using StealthWorkspace.Services;

namespace StealthWorkspace.Pages;

internal sealed record BrowserLaunchRequest(IReadOnlyList<string>? Urls, string? TabGroupId);

public sealed partial class BrowserPage : Page
{
    private readonly HashSet<TabViewItem> _closingTabs = new();
    private readonly Dictionary<TabViewItem, TabViewItem> _tabOpeners = new();

    private bool _isPageLoaded;
    private bool _isBurningAll;
    private bool _confirmingEnd;
    private bool _confirmingCloseOthers;
    private bool _isUnloading;
    private bool _browserFullScreen;
    private BrowserTabControl? _selectedTab;
    internal UIElement TabDragRegion => TabDragArea;

    internal void SetCaptionSpace(bool integrated, double rightInset)
    {
        BrowserCaption.Visibility = integrated ? Visibility.Visible : Visibility.Collapsed;
        CaptionReserve.Width = rightInset;
    }

    internal UIElement NavigationChrome => _selectedTab?.NavigationChrome ?? TabSearchButton;

    private BookmarkManager? _bookmarkRail;
    private (BrowserLaunchRequest Request, SettingsService.BookmarkSession Session)? _pendingLaunch;
    internal BrowserWindow? DetachedHost { get; set; }

    public BrowserPage()
    {
        InitializeComponent();
        PreviewKeyDown += BrowserPage_PreviewKeyDown;
        NavigationCacheMode = NavigationCacheMode.Required;
        Loaded += BrowserPage_Loaded;
        Unloaded += BrowserPage_Unloaded;
        VaultService.Instance.Locked += BrowserVaultLocked;
    }

    #region Page lifetime

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        _pendingLaunch = null;
        if (e.Parameter is BrowserLaunchRequest launch && SettingsService.Instance.ActiveBookmarkSession is { } session)
        {
            _pendingLaunch = (launch, session);
            if (_isPageLoaded) ApplyPendingLaunch();
        }
    }

    private void ApplyPendingLaunch()
    {
        if (_pendingLaunch is not { } pending || !CanOpenBrowserWindow) return;
        _pendingLaunch = null;
        if (!BrowserDownloadPath.IsCurrentWorkspace(pending.Session)) return;
        var launch = pending.Request;
        if (!string.IsNullOrWhiteSpace(launch.TabGroupId))
        {
            _ = DispatchGroupActionAsync(launch.TabGroupId, edit: false);
            return;
        }
        if (launch.Urls is { Count: > 0 } urls)
        {
            var current = BrowserTabView.SelectedItem as TabViewItem;
            var blank = current?.Content is BrowserTabControl { CanReuseBlankTab: true } fresh ? fresh : null;
            for (int i = 0; i < urls.Count; i++)
            {
                string url = urls[i];
                if (!SettingsService.IsGroupAddress(url)) continue;
                if (i == 0 && blank != null)
                {
                    blank.NavigateToText(url);
                    blank = null;
                }
                else
                {
                    CreateNewTab(url, select: i == 0);
                }
            }
        }
    }

    private void BrowserPage_Loaded(object sender, RoutedEventArgs e)
    {
        _isPageLoaded = true;
        BrowserTabHeader.TuneTabListTransitions(BrowserTabView);
        _selectedTab?.SetTabSelected(true);

        // A fresh page instance starts with an empty TabView; only create the initial
        // tab here so navigating away/back never races with the previous instance's
        // asynchronous teardown.
        if (BrowserTabView.TabItems.Count == 0)
        {
            var tab = CreateNewTab(DetachedHost?.InitialUrl);
            DetachedHost?.TabReady(tab?.Content as BrowserTabControl);
        }
        ApplyPendingLaunch();
    }

    private void BrowserPage_Unloaded(object sender, RoutedEventArgs e)
    {
        CloseTabSearch();
        _isPageLoaded = false;
        _selectedTab?.SetTabSelected(false);
        RefreshPageFullScreen();
        if (DetachedHost == null && !VaultService.Instance.IsUnlocked) _ = ClearLockedSessionAsync();
    }

    private void BrowserVaultLocked()
    {
        _pendingLaunch = null;
        if (DetachedHost == null) _ = ClearLockedSessionAsync();
    }

    private async Task ClearLockedSessionAsync()
    {
        // Re-entrancy guard: Unloaded can be raised more than once while the page is
        // being torn down. Only the first run releases the tabs.
        if (_isUnloading) return;
        _isUnloading = true;
        _windowSessionGeneration++;
        SessionNotice.IsOpen = false;

        try
        {
            Task closing = ClosePageTabsAsync();
            if (!_isBurningAll)
            {
                if (!await BrowserProfileManager.EndSessionAsync(() => closing))
                {
                    AppLog.Warn("BrowserPage_Unloaded: 会话目录未清除，将在退出时重试");
                }
            }
            else await closing;

            if (_browserFullScreen)
            {
                _browserFullScreen = false;
                BrowserTabView.Margin = new Thickness(0);
                try
                {
                    MainWindow.Current?.SetFullScreenMode(false);
                }
                catch (Exception ex)
                {
                    AppLog.Warn($"BrowserPage_Unloaded: 退出全屏失败（{ex.GetType().Name}）");
                }
            }

        }
        catch (Exception ex)
        {
            AppLog.Error("BrowserPage_Unloaded failed", ex);
        }
        finally
        {
            _isUnloading = false;

            // If the page was re-loaded while the old tabs were still being released,
            // Loaded could not create a replacement tab (the unload guard was active).
            // Make sure the TabView is never left empty after disposal finishes.
            if (CanOpenBrowserWindow)
            {
                EnsureTabExists();
                ApplyPendingLaunch();
            }
        }
    }

    private async Task ClosePageTabsAsync()
    {
        CloseTabSearch();
        BrowserDownloads.EndSession();
        BrowserSessionHistory.Clear();
        _tabOpeners.Clear();
        List<TabViewItem> tabs = BrowserTabView.TabItems.OfType<TabViewItem>().ToList();
        BrowserTabView.TabItems.Clear();
        var closing = new List<Task>(tabs.Count);
        _bookmarkRail?.ReleaseWorkspace();
        _bookmarkRail = null;
        foreach (var tab in _downloadOwners.Keys.ToArray()) closing.Add(tab.DisposeTabAsync());
        DetachDownloadOwners();
        foreach (TabViewItem item in tabs)
        {
            if (item.Content is BrowserTabControl tab) closing.Add(tab.DisposeTabAsync());
            ReleaseClosedTabItem(item);
        }
        await Task.WhenAll(closing);
        await BrowserDownloadStaging.FinishCleanupAsync();
    }

    #endregion

    #region Tab creation

    private TabViewItem? CreateNewTab(string? initialUrl = null, [System.Runtime.CompilerServices.CallerMemberName] string origin = "", bool select = true,
        int? position = null, BookmarkItem? savedTab = null)
    {
        if (!CanOpenBrowserWindow) return null;
        if (SmokeTest.Enabled) SmokeTest.Report($"tab-create: origin={origin}; existing={BrowserTabView.TabItems.Count}; live={BrowserTabControl.LiveTabCount}");

        var tabItem = new TabViewItem
        {
            Header = savedTab?.ToString() ?? "新标签页",
            HeaderTemplate = BrowserTabView.Resources["TabHeaderTemplate"] as DataTemplate,
            IconSource = new FontIconSource { Glyph = "\uE774" },
            IsClosable = true,
        };

        if (BrowserTabView.SelectedItem is TabViewItem opener) _tabOpeners[tabItem] = opener;
        if (savedTab != null && !select)
        {
            tabItem.Tag = savedTab;
            ToolTipService.SetToolTip(tabItem, savedTab.ToString());
        }
        else AttachBrowser(tabItem, savedTab?.Url ?? initialUrl, animateBlank: select && BrowserTabView.TabItems.Count > 0);
        // A foreground insertion is the user's point of attention. Creating a group of
        // background tabs should not replay an entrance for every virtualized header.
        bool animateHeader = select && BrowserTabView.IsLoaded && BrowserTabView.TabItems.Count > 0;
        BrowserTabHeader.Configure(tabItem, animateEntrance: animateHeader);
        AttachTabMenu(tabItem);
        if (position is int index) BrowserTabView.TabItems.Insert(Math.Clamp(index, 0, BrowserTabView.TabItems.Count), tabItem);
        else BrowserTabView.TabItems.Add(tabItem);
        if (select) BrowserTabView.SelectedItem = tabItem;
        UpdateTabCount();
        return tabItem;
    }

    private static string TabAddress(TabViewItem item) => item.Tag is BookmarkItem saved ? saved.Url :
        (item.Content as BrowserTabControl)?.CurrentUrl ?? "";

    private void AttachBrowser(TabViewItem tabItem, string? initialUrl, bool animateBlank = false)
    {
        var tabControl = new BrowserTabControl { InSecondaryWindow = DetachedHost != null, SharedBookmarkRail = () => _bookmarkRail ??= new BookmarkManager(),
            ReservedInitialUrl = initialUrl };
        tabControl.GroupActionRequested = (id, edit) => DispatchGroupActionAsync(id, edit);
        tabControl.CreateGroupFromBookmarksRequested = links => EditWebsiteGroupAsync(null, includeOpen: false, initialMembers: links);
        tabControl.FindOpenTabRequested += FindOpenTab;
        tabControl.ResolveWebShortcut = ResolveShortcut;
        if (initialUrl == null) tabControl.FocusAddressWhenLoaded(animateBlank);

        tabControl.TitleChanged += title =>
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (!BrowserTabView.TabItems.Contains(tabItem)) return;
                tabItem.Header = title;
                ToolTipService.SetToolTip(tabItem, title);
                ScheduleOpenTabRefresh();
            });
        };

        tabControl.DocumentAddressChanged += ScheduleOpenTabRefresh;
        tabControl.AudioPlayingChanged += isPlaying =>
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (!BrowserTabView.TabItems.Contains(tabItem)) return;
                tabItem.IconSource = tabControl.TabIcon;
                ScheduleOpenTabRefresh();
            });
        };

        tabControl.NewTabRequested += (url, background) =>
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                // The originating tab may have closed while this request was queued.
                if (BrowserTabView.TabItems.Contains(tabItem) && !_isUnloading && !_isBurningAll &&
                    CreateNewTab(url, "NewTabRequested", select: !background) is { } opened)
                    _tabOpeners[opened] = tabItem;
            });
        };

        tabControl.WindowRequested = url => BrowserTabView.TabItems.Contains(tabItem)
            ? BrowserWindow.OpenAsync(this, url) : Task.FromResult<BrowserTabControl?>(null);
        tabControl.PopupRequested = async target =>
        {
            if (!BrowserTabView.TabItems.Contains(tabItem)) return null;
            if (target == BrowserTarget.Window)
            {
                var detached = await BrowserWindow.OpenAsync(this, null);
                if (detached != null && await detached.PreparePopupAsync() && CanOpenBrowserWindow && BrowserTabView.TabItems.Contains(tabItem)) return detached;
                detached?.RequestTabClose();
                return null;
            }
            var childItem = CreateNewTab(origin: "WebPopup", select: target == BrowserTarget.ForegroundTab);
            if (childItem?.Content is not BrowserTabControl child) return null;
            _tabOpeners[childItem] = tabItem;
            try
            {
                if (await child.PreparePopupAsync() && CanOpenBrowserWindow && BrowserTabView.TabItems.Contains(tabItem) &&
                    BrowserTabView.TabItems.Contains(childItem)) return child;
            }
            catch (Exception ex) { AppLog.Warn("Popup initialization failed: " + ex.GetType().Name); }
            await CloseTabAsync(childItem);
            return null;
        };
        tabControl.CloseRequested += () => DispatcherQueue.TryEnqueue(() => { _ = CloseTabAsync(tabItem); });

        // Read the current selection when the queued event is delivered. An old
        // background tab or a tab already closed must never hide the window chrome.
        tabControl.FullScreenModeChanged += _ => DispatcherQueue.TryEnqueue(RefreshPageFullScreen);

        tabControl.NavigationVisualChanged += () =>
        {
            if (!BrowserTabView.TabItems.Contains(tabItem)) return;
            tabItem.IconSource = tabControl.TabIcon;
            ScheduleOpenTabRefresh();
        };
        tabItem.Content = tabControl;
        if (initialUrl != null) DispatcherQueue.TryEnqueue(() =>
        {
            tabControl.ReservedInitialUrl = null;
            if (BrowserTabView.TabItems.Contains(tabItem) && CanOpenBrowserWindow)
                tabControl.NavigateToText(initialUrl);
        });
    }

    private void AttachTabMenu(TabViewItem tabItem)
    {
        var menu = new MenuFlyout();
        var duplicate = new MenuFlyoutItem { Text = "复制标签页" };
        duplicate.Click += (_, _) => CreateNewTab(TabAddress(tabItem));
        var mute = new MenuFlyoutItem { Text = "静音 / 取消静音" };
        mute.Click += (_, _) => (tabItem.Content as BrowserTabControl)?.ToggleAudioMute();
        menu.Opening += (_, _) => mute.IsEnabled = tabItem.Content is BrowserTabControl;
        var closeOthers = new MenuFlyoutItem { Text = "关闭其他标签页" };
        closeOthers.Click += async (_, _) => await CloseOtherTabsAsync(tabItem);
        var close = new MenuFlyoutItem { Text = "关闭标签页    Ctrl+W" };
        close.Click += async (_, _) => await CloseTabAsync(tabItem);
        menu.Items.Add(duplicate); menu.Items.Add(mute); menu.Items.Add(closeOthers); menu.Items.Add(new MenuFlyoutSeparator()); menu.Items.Add(close);
        tabItem.ContextFlyout = menu;
    }

    private void EnsureTabExists()
    {
        try
        {
            if (!_isPageLoaded || _isUnloading || _isBurningAll) return;
            if (BrowserTabView.TabItems.Count > 0) return;
            if (DetachedHost != null) { DetachedHost.RequestClose(); return; }

            CreateNewTab();
        }
        catch (Exception ex)
        {
            AppLog.Error("EnsureTabExists failed", ex);
        }
    }

    internal async Task<bool> RunSmokeTestAsync()
    {
        long constructorTicks = 0, constructorBytes = 0;
        for (int i = 0; i < 12; i++)
        {
            long allocated = GC.GetAllocatedBytesForCurrentThread();
            long started = System.Diagnostics.Stopwatch.GetTimestamp();
            var probe = new BrowserTabControl();
            constructorTicks += System.Diagnostics.Stopwatch.GetTimestamp() - started;
            constructorBytes += GC.GetAllocatedBytesForCurrentThread() - allocated;
            if (probe.HasAuxiliaryUi || probe.HasBrowserControl) throw new InvalidOperationException("Blank tab eagerly loaded hidden UI");
            await probe.DisposeTabAsync();
        }
        SmokeTest.Report($"browser: blank control construction avg ms={constructorTicks * 1000.0 / System.Diagnostics.Stopwatch.Frequency / 12:F2}; managed KiB={constructorBytes / 1024.0 / 12:F1}");
        var firstItem = BrowserTabView.SelectedItem as TabViewItem;
        if (firstItem?.Content is not BrowserTabControl first || first.HasBrowserControl) return false;
        if (!await first.RunSmokeNavigationAsync(checkSleep: true)) return false;

        CreateNewTab();
        BrowserTabControl? second = (BrowserTabView.SelectedItem as TabViewItem)?.Content as BrowserTabControl;
        var secondItem = BrowserTabView.SelectedItem as TabViewItem;
        bool lazy = second != null && !ReferenceEquals(first, second) && !second.HasBrowserControl;
        SmokeTest.Report("browser: new tabs defer WebView2 control creation=" + lazy);
        if (!lazy || second == null) return false;
        bool mutedDuringInitialization;
        try
        {
            PrivacyMediaGuard.SetAppAudioMuted(true);
            if (!await second.RunSmokeNavigationAsync()) return false;
            second.ToggleAudioMute();
            mutedDuringInitialization = first.IsAudioMuted && second.IsAudioMuted;
        }
        finally { PrivacyMediaGuard.SetAppAudioMuted(false); }
        bool privacyMute = mutedDuringInitialization && !first.IsAudioMuted && !second.IsAudioMuted;
        SmokeTest.Report("browser: privacy mute covers background and newly initialized tabs=" + privacyMute);
        if (!privacyMute) return false;
        int countBeforeConfirm = BrowserTabView.TabItems.Count;
        BurnAllTabs_Click(EndSessionBtn, new RoutedEventArgs());
        bool prompted = _confirmingEnd && !_isBurningAll;
        await Task.Delay(150);
        WorkspaceDialogs.DismissForPrivacy();
        for (int i = 0; i < 50 && _confirmingEnd; i++) await Task.Delay(50);
        bool preservedTabs = prompted && !_confirmingEnd && BrowserTabView.TabItems.Count == countBeforeConfirm &&
            ReferenceEquals(BrowserTabView.SelectedItem, secondItem) && second.HasBrowserControl;
        SmokeTest.Report("browser: clicking end session prompts and dismissal preserves loaded tabs=" + preservedTabs);
        if (!preservedTabs) return false;
        Task closeOthers = CloseOtherTabsAsync(secondItem!);
        await Task.Delay(120);
        bool confirmingOthers = _confirmingCloseOthers;
        WorkspaceDialogs.DismissForPrivacy();
        await closeOthers;
        if (!confirmingOthers || BrowserTabView.TabItems.Count != countBeforeConfirm || !first.HasBrowserControl) return false;
        SmokeTest.Report("browser: cancelling close-other-tabs preserves both loaded pages=True");
        if (!await second.HasSmokeCookieAsync(create: true)) return false;

        var sleep = await first.CheckSmokeBackgroundSleepAsync();
        SmokeTest.Report($"browser: background suspended={sleep.Suspended}, renderer CPU {sleep.AwakeCpuMs:0}ms -> {sleep.AsleepCpuMs:0}ms per 400ms, active tab awake={second.IsSmokeBrowserAwake}");
        if (!sleep.Suspended || !second.IsSmokeBrowserAwake) return false;
        BrowserTabView.SelectedItem = firstItem;
        bool resumed = await first.VerifySmokeResumeAsync();
        SmokeTest.Report("browser: resumed with unsaved page state=" + resumed);
        if (!resumed) return false;
        bool covered;
        try
        {
            BrowserTabControl.SetPrivacyCoverActive(true);
            for (int i = 0; i < 100 && !(first.IsSmokeSuspended && second.IsSmokeSuspended); i++) await Task.Delay(100);
            covered = first.IsAudioMuted && second.IsAudioMuted && first.IsSmokeSuspended && second.IsSmokeSuspended;
        }
        finally { BrowserTabControl.SetPrivacyCoverActive(false); }
        bool coverRestored = !first.IsAudioMuted && !second.IsAudioMuted && await first.VerifySmokeResumeAsync();
        SmokeTest.Report($"browser: privacy cover muted and suspended every tab={covered}; restored selected document={coverRestored}");
        if (!covered || !coverRestored) return false;
        BrowserTabView.SelectedItem = secondItem;
        bool secondActive = second.IsSmokeBrowserAwake && await second.HasSmokeCookieAsync();
        BrowserTabView.SelectedItem = firstItem;
        bool retained = secondActive && CanOpenBrowserWindow && await first.VerifySmokeResumeAsync();
        SmokeTest.Report("browser: ordinary tab switching retains the authenticated session and unsaved DOM=" + retained);
        if (!retained) return false;
        bool recovered = await first.CheckSmokeCrashRecoveryAsync();
        SmokeTest.Report("browser: renderer crash reloads without replacing the download controller=" + recovered);
        if (!recovered) return false;
        BrowserTabView.SelectedItem = secondItem;

        await CloseTabAsync(firstItem);
        bool preserved = await second.HasSmokeCookieAsync();
        SmokeTest.Report("browser: closing one tab preserves the shared session=" + preserved);
        if (!preserved) return false;
        if (!await second.CheckSmokeHttpAsync()) return false;
        if (!await second.CheckSmokeChromeAsync()) return false;
        if (!await second.CheckFaviconFormatsAsync()) return false;
        if (!await second.CheckSmokeDeferredPrivacyAsync()) return false;
        if (!await second.CheckSmokeFindAsync()) return false;
        long memoryBefore = System.Diagnostics.Process.GetCurrentProcess().PrivateMemorySize64;
        var retiredControls = new List<WeakReference<BrowserTabControl>>();
        for (int i = 0; i < 40; i++)
        {
            CreateNewTab();
            if (BrowserTabView.SelectedItem is not TabViewItem stressItem ||
                stressItem.Content is not BrowserTabControl stress || !await stress.RunSmokeNavigationAsync()) return false;
            await CloseTabAsync(stressItem);
            retiredControls.Add(new WeakReference<BrowserTabControl>(stress));
            stress = null!;
            stressItem = null!;
        }
        BrowserTabView.SelectedItem = secondItem;
        await Task.Delay(500);
        // Diagnostic only: prove closed native/managed event cycles are broken.
        // Normal browsing and the time-based endurance run never force a GC.
        GC.Collect();
        await Task.Delay(1000);
        GC.Collect();
        await Task.Delay(500);
        int survivingClosed = retiredControls.Count(reference => reference.TryGetTarget(out _));
        long memoryAfter = System.Diagnostics.Process.GetCurrentProcess().PrivateMemorySize64;
        SmokeTest.Report($"browser: 40 open/load/close cycles; live tabs={BrowserTabControl.LiveTabCount}; closed controls retained after diagnostic GC={survivingClosed}; app private memory MiB={memoryBefore / 1048576.0:F1}->{memoryAfter / 1048576.0:F1}");
        if (BrowserTabControl.LiveTabCount != 1 || survivingClosed > 2) return false;
        string? oldProfile = BrowserProfileManager.ActiveSessionDirectory;

        bool personal = SettingsService.Instance.PersonalBookmarkSession != null;
        bool cleared = await BurnAllTabsAsync() && oldProfile != null &&
            (personal ? Directory.Exists(oldProfile) && BrowserProfileManager.LastPersonalHistoryCleanupSucceeded : !Directory.Exists(oldProfile))
            && BrowserSessionHistory.RecentlyClosed.Count == 0;
        SmokeTest.Report("browser: session history cleanup completed=" + cleared + "; retained personal account directory=" + personal);
        BrowserTabControl? fresh = (BrowserTabView.SelectedItem as TabViewItem)?.Content as BrowserTabControl;
        if (!cleared || fresh == null || fresh.HasBrowserControl || !await fresh.RunSmokeNavigationAsync()) return false;

        bool correctProfile = BrowserProfileManager.ActiveSessionDirectory is { } current &&
            string.Equals(current, oldProfile, StringComparison.OrdinalIgnoreCase) == personal;
        bool cookiePresent = await fresh.HasSmokeCookieAsync();
        // A newly created native cookie manager can finish loading persistent cookies after navigation completes.
        for (int attempt = 0; personal && !cookiePresent && attempt < 20; attempt++)
        {
            await Task.Delay(100);
            cookiePresent = await fresh.HasSmokeCookieAsync();
        }
        bool correctScope = correctProfile && cookiePresent == personal;
        SmokeTest.Report($"browser: fresh tabs and expected persistent test cookie scope={correctScope}; profileMatched={correctProfile}; syntheticCookiePresent={cookiePresent}");
        return correctScope && await CheckTabManagementSmokeAsync();
    }

    internal BrowserTabControl? SmokeSelectedTab => _selectedTab;
    internal bool SmokeSessionIsEmpty => BrowserSessionHistory.RecentlyClosed.Count == 0 && BrowserTabView.TabItems.OfType<TabViewItem>().All(t => t.Content is BrowserTabControl tab && !tab.HasBrowserControl);

    private async Task<bool> CheckTabManagementSmokeAsync()
    {
        await using var fixture = new BrowserHttpFixture();
        CreateNewTab(fixture.Address + "/page");
        var item = (TabViewItem)BrowserTabView.SelectedItem;
        var tab = (BrowserTabControl)item.Content;
        for (int i = 0; i < 100 && (!tab.IsSmokeNavigationComplete || tab.CurrentTitle != "HTTP fixture"); i++) await Task.Delay(100);
        if (tab.CurrentTitle != "HTTP fixture") return false;
        string url = tab.CurrentUrl;
        int position = BrowserTabView.TabItems.IndexOf(item);
        var neighbor = CreateNewTab(fixture.Address + "/page?neighbor")!;
        await WaitAuditAsync(() => ((BrowserTabControl)neighbor.Content).CurrentTitle == "HTTP fixture");
        var trailing = CreateNewTab()!;
        int count = BrowserTabView.TabItems.Count;
        await CloseTabAsync(item);
        await CloseTabAsync(neighbor);
        TabSearchScope.SelectedItem = ClosedTabsSection;
        TabSearchBox.Text = url;
        RefreshTabList();
        var wanted = TabSearchResults.Items.OfType<Models.BrowserTabSearchItem>().SingleOrDefault(row => row.Address == url);
        if (wanted == null) return false;
        ActivateSearchTab(wanted);
        var reopened = (BrowserTabControl)((TabViewItem)BrowserTabView.SelectedItem).Content;
        for (int i = 0; i < 100 && (!reopened.IsSmokeNavigationComplete || reopened.CurrentTitle != "HTTP fixture"); i++) await Task.Delay(100);
        bool restored = BrowserTabView.TabItems.Count == count - 1 && BrowserTabView.SelectedIndex == position &&
            BrowserSessionHistory.RecentlyClosed[0].Url.EndsWith("?neighbor", StringComparison.Ordinal) &&
            reopened.CurrentUrl == url && reopened.CurrentTitle == "HTTP fixture";
        SmokeTest.Report("browser: older closed tab restores its address and strip position, newer record retained=" + restored);
        ReopenClosedTab();
        var latest = (TabViewItem)BrowserTabView.SelectedItem;
        await WaitAuditAsync(() => ((BrowserTabControl)latest.Content).CurrentUrl.EndsWith("?neighbor", StringComparison.Ordinal));
        await CloseTabAsync(latest);
        await CloseTabAsync(trailing);
        BrowserTabView.SelectedItem = BrowserTabView.TabItems.OfType<TabViewItem>().Single(t => ReferenceEquals(t.Content, reopened));
        TabSearchScope.SelectedItem = OpenTabsSection;
        TabSearchBox.Text = "HTTP fixture";
        RefreshTabList();
        bool filtered = TabSearchResults.Items.Count == 1;
        var byTitle = TabSearchResults.SelectedItem;
        TabSearchBox.Text = fixture.Address;
        FilterTabList();
        filtered &= byTitle != null && ReferenceEquals(byTitle, TabSearchResults.SelectedItem);
        ClearTabSearch();
        SmokeTest.Report("browser: tab search finds the same row by title and address without rereading WebViews=" + filtered);
        if (!restored || !filtered) return false;
        return await reopened.RunSmokeNavigationAsync(checkSleep: true);
    }

    #endregion

    #region Tab closing & burning

    private async Task CloseOtherTabsAsync(TabViewItem keep)
    {
        if (_confirmingCloseOthers || _confirmingEnd || _isBurningAll || _isUnloading ||
            !BrowserTabView.TabItems.Contains(keep)) return;
        var others = BrowserTabView.TabItems.OfType<TabViewItem>().Where(t => t != keep).ToArray();
        if (others.Length == 0) return;
        _confirmingCloseOthers = true;
        try
        {
            if (others.Any(t => t.Content is BrowserTabControl { HasBrowserControl: true }))
            {
                var dialog = new ContentDialog
                {
                    XamlRoot = XamlRoot, Title = $"关闭其他 {others.Length} 个标签页？",
                    Content = "将保留此标签页。其他网页未提交的表单内容可能丢失，进行中的下载会继续。",
                    PrimaryButtonText = "关闭其他标签页", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close
                };
                if (await WorkspaceDialogs.ShowAsync(dialog) != ContentDialogResult.Primary) return;
            }
            if (_isUnloading || _isBurningAll || !BrowserTabView.TabItems.Contains(keep) ||
                !VaultService.Instance.IsUnlocked || MainWindow.Current?.IsPrivacyCoverVisible == true) return;
            BrowserTabView.SelectedItem = keep;
            foreach (var other in others) await CloseTabAsync(other);
        }
        catch (Exception ex) { AppLog.Warn("Close other tabs: " + ex.GetType().Name); }
        finally { _confirmingCloseOthers = false; }
    }

    private async Task CloseTabAsync(TabViewItem? tabItem)
    {
        if (tabItem == null) return;
        if (!BrowserTabView.TabItems.Contains(tabItem)) return;
        if (!_closingTabs.Add(tabItem)) return; // already closing / already disposed

        int closedPosition = BrowserTabView.TabItems.IndexOf(tabItem);

        try
        {
            // Remove first: while the WebView2 is being torn down the TabView can no
            // longer re-enter TabCloseRequested/SelectionChanged for this item.
            try
            {
                // Return to the page that opened this tab, without briefly waking
                // an unrelated neighbor (which also reset its idle sleep timer).
                if (ReferenceEquals(BrowserTabView.SelectedItem, tabItem) && _tabOpeners.TryGetValue(tabItem, out var opener) && BrowserTabView.TabItems.Contains(opener))
                    BrowserTabView.SelectedItem = opener;
                foreach (var key in _tabOpeners.Where(entry => ReferenceEquals(entry.Key, tabItem) || ReferenceEquals(entry.Value, tabItem)).Select(entry => entry.Key).ToArray()) _tabOpeners.Remove(key);
                BrowserTabView.TabItems.Remove(tabItem);
                if (!_isBurningAll && !_isUnloading && tabItem.Content is BrowserTabControl closed)
                    BrowserSessionHistory.RememberClosed(closed.CurrentTitle, closed.CurrentUrl, closedPosition);
                else if (!_isBurningAll && !_isUnloading && tabItem.Tag is BookmarkItem pending)
                    BrowserSessionHistory.RememberClosed(pending.ToString(), pending.Url, closedPosition);
            }
            catch (Exception ex)
            {
                AppLog.Warn($"CloseTabAsync: 从 TabView 移除标签失败（{ex.GetType().Name}）");
            }

            var tabControl = tabItem.Content as BrowserTabControl;
            ReleaseClosedTabItem(tabItem);
            if (tabControl != null)
            {
                try
                {
                    if (!_isBurningAll && !_isUnloading && tabControl.HasPendingDownloads)
                        RetainDownloadOwner(tabControl);
                    else await tabControl.DisposeTabAsync();
                }
                catch (Exception ex)
                {
                    AppLog.Error("CloseTabAsync: 释放标签页失败", ex);
                }
            }

            // Disposal finished: make sure the TabView is never left completely empty.
            EnsureTabExists();
            AppLog.Info("CloseTabAsync: 已关闭一个标签页");
        }
        catch (Exception ex)
        {
            AppLog.Error("CloseTabAsync failed", ex);
        }
        finally
        {
            _closingTabs.Remove(tabItem);
            UpdateTabCount();
        }
    }

    private static void ReleaseClosedTabItem(TabViewItem item)
    {
        // Native flyout events capture both the tab and page. Detach the menu
        // contents as well as the visual content so closed tabs can be collected.
        if (item.ContextFlyout is MenuFlyout menu) menu.Items.Clear();
        item.ContextFlyout = null;
        item.Tag = null;
        item.IconSource = null;
        ToolTipService.SetToolTip(item, null);
        item.Content = null;
    }

    private async Task<bool> BurnAllTabsAsync(bool sharedRequest = false)
    {
        if ((!_isPageLoaded && !sharedRequest) || _isBurningAll || _isUnloading) return false;
        if (DetachedHost != null) return await DetachedHost.Primary.BurnAllTabsAsync(sharedRequest: true);
        _isBurningAll = true;
        _windowSessionGeneration++;
        Task closingWindows = BrowserWindow.CloseAllAsync();
        CloseTabSearch();
        _tabOpeners.Clear();
        EndSessionBtn.IsEnabled = false;
        BrowserTabView.IsAddTabButtonVisible = false;
        SessionNotice.Title = "正在结束会话";
        SessionNotice.Message = "正在关闭标签并清除本次浏览数据。";
        SessionNotice.Severity = InfoBarSeverity.Informational;
        UiMotion.Open(SessionNotice);

        try
        {
            bool cleaned = await BrowserProfileManager.EndSessionAsync(() =>
            {
                List<TabViewItem> tabs = BrowserTabView.TabItems.OfType<TabViewItem>().ToList();
                BrowserTabView.TabItems.Clear();
                Task closing = BrowserTabControl.ShutdownAllAsync();
                DetachDownloadOwners();
                foreach (TabViewItem tab in tabs) ReleaseClosedTabItem(tab);
                return Task.WhenAll(closing, closingWindows);
            });

            if (cleaned) SessionNotice.IsOpen = false;
            else
            {
                SessionNotice.Title = "旧会话数据尚未完全清除";
                SessionNotice.Message = VaultService.Instance.IsDecoyMode
                    ? "部分临时文件仍在使用。可以稍后重试。"
                    : "浏览记录未确认清理完成。下次打开网页前会再次清理；网站登录会保留。";
                SessionNotice.Severity = InfoBarSeverity.Warning;
                UiMotion.Open(SessionNotice);
            }
            return cleaned;
        }
        catch (Exception ex)
        {
            AppLog.Error("BurnAllTabs failed", ex);
            SessionNotice.Title = "无法结束会话";
            SessionNotice.Message = "请重试。";
            SessionNotice.Severity = InfoBarSeverity.Error;
            UiMotion.Open(SessionNotice);
            return false;
        }
        finally
        {
            if (_browserFullScreen)
            {
                _browserFullScreen = false;
                BrowserTabView.Margin = new Thickness(0);
                MainWindow.Current?.SetFullScreenMode(false);
            }
            _isBurningAll = false;
            EndSessionBtn.IsEnabled = true;
            BrowserTabView.IsAddTabButtonVisible = true;
            EnsureTabExists();
        }
    }

    private async void BrowserTabView_TabCloseRequested(TabView sender, TabViewTabCloseRequestedEventArgs args)
    {
        await CloseTabAsync(args.Tab);
    }

    private void BrowserTabView_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.NewSize.Width != e.PreviousSize.Width && sender is TabView { IsLoaded: true, SelectedItem: TabViewItem selected })
            RevealCompactTabClose(selected);
    }

    private void RevealCompactTabClose(TabViewItem tab)
    {
        if (BrowserTabView.ActualWidth >= 640) return;
        // The native overflow arrows consume part of the scroll viewport. After the
        // selected header is realized, keep its close action inside the usable area.
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (!tab.IsLoaded || !ReferenceEquals(BrowserTabView.SelectedItem, tab)) return;
            if (Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(tab) > 0 &&
                Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(tab, 0) is FrameworkElement template &&
                template.FindName("CloseButton") is Button { Visibility: Visibility.Visible } close)
                close.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
        });
    }

    private void BrowserTabView_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var item = BrowserTabView.SelectedItem as TabViewItem;
        if (item != null && BrowserTabView.IsLoaded)
        {
            BrowserTabHeader.RevealSelection(BrowserTabView, item);
            RevealCompactTabClose(item);
        }
        if (item?.Tag is BookmarkItem pending && CanOpenBrowserWindow)
        {
            item.Tag = null;
            AttachBrowser(item, pending.Url);
        }
        var selected = item?.Content as BrowserTabControl;
        if (ReferenceEquals(selected, _selectedTab)) return;
        _selectedTab?.SetTabSelected(false);
        _selectedTab = selected;
        _selectedTab?.SetTabSelected(true);
        RefreshPageFullScreen();
    }

    private void BrowserTabView_AddTabButtonClick(TabView sender, object args)
    {
        if (_isBurningAll || _isUnloading) return;
        CreateNewTab();
    }

    private async void BurnAllTabs_Click(object sender, RoutedEventArgs e)
    {
        if (_tabSearchOpen) CloseTabSearch();
        await RequestEndSessionAsync();
    }

    private async Task RequestEndSessionAsync()
    {
        if (_confirmingEnd || _confirmingCloseOthers || _isBurningAll || _isUnloading) return;
        var session = SettingsService.Instance.ActiveBookmarkSession;
        bool IsCurrent() => CanOpenBrowserWindow && BrowserDownloadPath.IsCurrentWorkspace(session);
        if (!IsCurrent()) return;
        int pending = BrowserDownloads.PendingCount;
        if (BrowserProfileManager.ActiveSessionDirectory != null || pending > 0 ||
            BrowserTabView.TabItems.OfType<TabViewItem>().Any(item => item.Content is BrowserTabControl { HasBrowserControl: true }))
        {
            _confirmingEnd = true;
            try
            {
                var dialog = new ContentDialog
                {
                    XamlRoot = XamlRoot, Title = "结束本次浏览会话？",
                    Content = (session?.Temporary == true
                        ? "将关闭所有临时网页并清除浏览记录和登录状态。"
                        : "将关闭所有标签并清除本次浏览记录，网站登录会保留。未提交的表单会丢失。") +
                        (pending > 0 ? $"\n{pending} 个未完成下载也将取消。" : ""),
                    PrimaryButtonText = "结束会话", CloseButtonText = "继续浏览", DefaultButton = ContentDialogButton.Close
                };
                if (await WorkspaceDialogs.ShowAsync(dialog, IsCurrent) != ContentDialogResult.Primary) return;
            }
            catch (Exception ex) { AppLog.Warn("Confirm end session: " + ex.GetType().Name); return; }
            finally { _confirmingEnd = false; }
        }
        if (IsCurrent()) await BurnAllTabsAsync();
    }

    #endregion

    #region Keyboard accelerators

    private void UpdateTabCount()
    {
        TabCountText.Text = BrowserTabView.TabItems.Count.ToString();
        if (_tabSearchOpen) RefreshTabList();
    }

    private void ReopenClosedTab(ClosedBrowserTab? closed = null)
    {
        closed ??= BrowserSessionHistory.RecentlyClosed.FirstOrDefault();
        if (closed != null && BrowserSessionHistory.RecentlyClosed.Contains(closed) &&
            CreateNewTab(closed.Url, position: closed.Position) != null)
            BrowserSessionHistory.RemoveClosed(closed);
    }

    private void FindAccelerator_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (_selectedTab == null || _selectedTab.IsNativeFindDispatching) return;
        _selectedTab.FindFromShortcut(sender.Key == Windows.System.VirtualKey.F3, sender.Modifiers.HasFlag(Windows.System.VirtualKeyModifiers.Shift));
        args.Handled = true;
    }

    #endregion
}

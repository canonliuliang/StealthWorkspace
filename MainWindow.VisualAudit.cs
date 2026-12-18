using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using StealthWorkspace.Pages;
using StealthWorkspace.Controls;
using StealthWorkspace.Services;

namespace StealthWorkspace
{
    public sealed partial class MainWindow
    {
        private void ObserveFirstLockFrame()
        {
            void Rendering(object? sender, object args)
            {
                if (RootGrid.ActualWidth <= 0 || RootGrid.ActualHeight <= 0) return;
                CompositionTarget.Rendering -= Rendering;
                string state = "missing";
                if (NavFrame.Content is LockPage { IsLoaded: true, ActualWidth: > 0, ActualHeight: > 0 } page)
                {
                    foreach (string name in new[] { "OpeningStatus", "UnlockPasswordBox", "RetryButton", "LocalSetupButton", "SetupMasterPwd" })
                    {
                        if (page.FindName(name) is not FrameworkElement { Visibility: Visibility.Visible, ActualWidth: > 0, ActualHeight: > 0 } field)
                            continue;
                        if (field is Control control && (!NavFrame.IsEnabled || !control.IsEnabled)) continue;
                        state = name;
                        break;
                    }
                }
                SmokeTest.Report($"first-lock-frame: state={state}, page={NavFrame.CurrentSourcePageType?.Name}, navigationCreated={_navigation != null}");
            }
            CompositionTarget.Rendering += Rendering;
        }

        private async Task CheckWorkspaceVisualsAsync()
        {
            var vault = VaultService.Instance;
            if (!SmokeTest.UiSmoke || !AppPaths.HasDataRootOverride || vault.HasVault)
                throw new InvalidOperationException("Visual audit requires an empty isolated workspace.");
            async Task Capture(string name)
            {
                await Task.Delay(420);
                RootGrid.UpdateLayout();
                await UiCapture.SaveAsync(RootGrid, name + ".png");
                SmokeTest.Report(FormattableString.Invariant($"layout {name} shell={RootGrid.ActualWidth:F0}x{RootGrid.ActualHeight:F0} scale={RootGrid.XamlRoot.RasterizationScale:F2} highContrast={new Windows.UI.ViewManagement.AccessibilitySettings().HighContrast}"));
            }
            await Capture("setup");
            await vault.InitializeVaultAsync("Fixture-VisualTest#123", "Fixture-VisualOther#456");
            OnUnlocked();
            await WaitAboutAsync(() => NavFrame.Content is BrowserPage { IsLoaded: true }, "browser ready");
            LockWorkspace();
            await WaitAboutAsync(() => NavFrame.Content is LockPage { IsLoaded: true }, "locked vault");
            await Capture("unlock");
            var lockPage = (LockPage)NavFrame.Content;
            var password = (PasswordBox)lockPage.FindName("UnlockPasswordBox");
            var beforeFeedback = password.TransformToVisual(RootGrid).TransformPoint(default);
            MediaAcceptance.Invoke((Button)lockPage.FindName("UnlockButton"));
            await WaitAboutAsync(() => lockPage.FindName("MsgInfoBar") is InfoBar { IsOpen: true }, "empty password feedback");
            await Capture("unlock-feedback");
            var afterFeedback = password.TransformToVisual(RootGrid).TransformPoint(default);
            if (RootGrid.ActualHeight >= 640 && (Math.Abs(afterFeedback.Y - beforeFeedback.Y) > 1 ||
                Math.Abs(afterFeedback.X - beforeFeedback.X) > 1))
                throw new InvalidOperationException("Validation feedback displaced the password field.");
            SmokeTest.Report(FormattableString.Invariant($"motion: password field displacement={afterFeedback.Y - beforeFeedback.Y:F1} DIP"));
            SmokeTest.Report(FormattableString.Invariant($"unlock inputWidth={password.ActualWidth:F0} keyboardTarget={ReferenceEquals(Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(RootGrid.XamlRoot), password)}"));
            using var verify = await vault.VerifyPasswordAsync("Fixture-VisualTest#123");
            if (!vault.ApplyUnlock(verify)) throw new InvalidOperationException("Visual fixture unlock failed.");
            OnUnlocked();
            await WaitAboutAsync(() => NavFrame.Content is BrowserPage { IsLoaded: true }, "unlocked browser");
            var browser = (BrowserPage)NavFrame.Content;
            await using var site = new BrowserHttpFixture();
            foreach (int count in new[] { 3, 8, 18 })
            {
                browser.PrepareVisualAuditTabs(count, site.Address);
                await Capture("tabs-" + count);
                browser.ReportVisualAuditTabs();
            }
            bool immediateExit = Environment.GetCommandLineArgs().Contains("--hold-close-lock");
            if (immediateExit || Environment.GetCommandLineArgs().Contains("--hold-cold-tab"))
                await browser.CheckColdTabCloseAsync(site, immediateExit);
            else await browser.CheckVisualCloseAsync();
            if (immediateExit) { SmokeTest.Report("visual audit complete"); return; }
            if (SettingsService.Instance.PersonalBookmarkSession is { } bmSession)
            {
                SettingsService.Instance.EditBookmarkFolder(bmSession, null, "", "设计灵感", null);
                var designFolder = SettingsService.Instance.GetBookmarkLibrary().Folders.FirstOrDefault(f => f.Name == "设计灵感");
                if (designFolder == null) throw new InvalidOperationException("Missing visual fixture folder.");
                SettingsService.Instance.EditBookmarkFolder(bmSession, null, designFolder.Id, "交互动效", null);
                SettingsService.Instance.EditBookmarkFolder(bmSession, null, "", "产品与开发", null);
                SettingsService.Instance.EditBookmarkFolder(bmSession, null, "", "稍后阅读 · Windows 应用设计指南与无障碍规范", null);
                SettingsService.Instance.EditBookmark(bmSession, null, "Fluent 2 Design System", "https://fluent2.microsoft.design/", designFolder?.Id ?? "");
                SettingsService.Instance.EditBookmark(bmSession, null, "GitHub · StealthWorkspace", "https://github.com/canonliuliang/StealthWorkspace", "");
                SettingsService.Instance.SaveTabGroup(bmSession, "日常开发组合", [
                    new BookmarkItem { Title = "GitHub", Url = "https://github.com/" },
                    new BookmarkItem { Title = "Cloudflare", Url = "https://dash.cloudflare.com/" }
                ]);
                var library = SettingsService.Instance.GetBookmarkLibrary();
                var group = library.Folders.Single(f => f.IsTabGroup);
                if (new BookmarkDirectory(library, group.Id, false, true).Selected.Id != group.Id)
                    throw new InvalidOperationException("Bookmark group lost during browser handoff.");
                var tab = browser.SmokeSelectedTab ?? throw new InvalidOperationException("Missing active browser tab.");
                MediaAcceptance.Invoke((Button)tab.FindName("ManageBarBookmarks"));
                await WaitAboutAsync(() => tab.ActiveBarEditor is { IsLoaded: true, ActualWidth: > 0 }, "bookmark side pane");
                await Task.Delay(400);
                var rail = tab.ActiveBarEditor!;
                await UiCapture.SaveAsync((FrameworkElement)tab.FindName("BookmarkBar"), "bookmarks-browser.png");
                MediaAcceptance.Invoke((Button)rail.FindName("CloseRail"));
                await WaitAboutAsync(() => tab.ActiveBarEditor == null, "bookmark side pane closed");

                var dialog = new BookmarkWorkspaceDialog(bmSession) { XamlRoot = RootGrid.XamlRoot };
                var showDialog = WorkspaceDialogs.ShowAsync(dialog);
                await WaitAboutAsync(() => dialog.IsLoaded && dialog.FindName("ItemsList") is ListView { Items.Count: > 0 }, "populated bookmark dialog");
                await Task.Delay(420);
                await UiCapture.SaveAsync(dialog, "bookmarks-dialog.png");
                dialog.Hide();
                await showDialog;
            }
            double browserWidth = NavFrame.ActualWidth;
            foreach (var (type, name) in new[] { (typeof(BookmarksPage), "bookmarks"), (typeof(VaultPage), "vault"),
                (typeof(PlayerPage), "player"), (typeof(CleanerPage), "cleaner"), (typeof(AccountPage), "account"),
                (typeof(SettingsPage), "settings") })
            {
                NavigateToPage(type, null, name, force: true);
                await WaitAboutAsync(() => NavFrame.Content is Page p && p.GetType() == type && p.IsLoaded, name);
                if (NavFrame.Content is SettingsPage themePage)
                {
                    // The audit overrides the initial theme without changing the saved preference.
                    // Actually use the picker, including a return trip, before taking the screenshot.
                    var theme = RootGrid.RequestedTheme;
                    var light = (RadioButton)themePage.FindName("LightThemeOption");
                    var dark = (RadioButton)themePage.FindName("DarkThemeOption");
                    var system = (RadioButton)themePage.FindName("SystemThemeOption");
                    foreach (var (choice, expected) in new[] { (system, ElementTheme.Default), (light, ElementTheme.Light),
                        (dark, ElementTheme.Dark), (theme == ElementTheme.Light ? light : dark, theme) })
                    {
                        choice.IsChecked = true;
                        if (RootGrid.RequestedTheme != expected || SettingsService.Instance.Data.AppTheme != expected.ToString() ||
                            new[] { system, light, dark }.Count(option => option.IsChecked == true) != 1)
                            throw new InvalidOperationException($"Theme selection did not apply {expected}.");
                    }
                    if (!await SettingsService.Instance.FlushPreferences() || SettingsService.Instance.LoadSettings().AppTheme != theme.ToString())
                        throw new InvalidOperationException("Failed to persist the chosen theme.");
                    SmokeTest.Report("settings: all three theme choices applied and the final choice was read back from isolated storage");
                }
                await Capture(name);
                if (NavFrame.Content is AccountPage account)
                {
                    // A fresh profile opens the guest flow. Never request an email or a challenge.
                    MediaAcceptance.Invoke((Button)account.FindName("SignInButton"));
                    ContentDialog? login = null;
                    await WaitAboutAsync(() => (login = VisualTreeHelper.GetOpenPopupsForXamlRoot(account.XamlRoot)
                        .Select(p => FindAboutPart<ContentDialog>(p.Child)).FirstOrDefault(d => d?.IsLoaded == true)) != null,
                        "open sign-in from guest account");
                    await Task.Delay(420);
                    await UiCapture.SaveAsync(login!, "sign-in.png");
                    login!.Hide();
                    await WaitAboutAsync(() => !login.IsLoaded, "dismiss sign-in without requesting a code");
                }
                if (Math.Abs(NavFrame.ActualWidth - browserWidth) > 1)
                    throw new InvalidOperationException($"Pane change shifted {name} from {browserWidth} to {NavFrame.ActualWidth}.");
                SmokeTest.Report(FormattableString.Invariant($"motion: stable frame width={NavFrame.ActualWidth:F1} DIP on {name}"));
                if (NavFrame.Content is BookmarksPage bookmarks)
                {
                    var bar = (Border)bookmarks.FindName("BatchBar");
                    var rows = (ListView)bookmarks.FindName("ItemsList");
                    var selectAll = (Button)bookmarks.FindName("SelectAllToggleBtn");
                    if (rows.Items.Count == 0 || bar.Visibility != Visibility.Collapsed)
                        throw new InvalidOperationException("Expected populated bookmarks with no batch commands.");
                    MediaAcceptance.Invoke(selectAll);
                    await WaitAboutAsync(() => rows.SelectedItems.Count == rows.Items.Count && bar.Visibility == Visibility.Visible, "show batch commands");
                    if (rows.Items.OfType<BookmarksPageRow>().Any(row => row.CheckVisibility != Visibility.Visible))
                        throw new InvalidOperationException("Missing bookmark selection indicators.");
                    await Capture("bookmarks-selected");
                    MediaAcceptance.Invoke(selectAll);
                    await WaitAboutAsync(() => rows.SelectedItems.Count == 0 && bar.Visibility == Visibility.Collapsed, "clear selection");
                    var split = (SplitView)bookmarks.FindName("SplitRoot");
                    var tree = (ListView)bookmarks.FindName("FolderTreeList");
                    var title = (TextBlock)bookmarks.FindName("ScopeTitleText");
                    void CheckDirectory()
                    {
                        if (tree.SelectedItem is not BookmarkFolderNode node || node.Count != rows.Items.Count || title.Text != node.Name)
                            throw new InvalidOperationException("Bookmark directory and contents disagree.");
                    }
                    CheckDirectory();
                    if (split.DisplayMode == SplitViewDisplayMode.Overlay)
                    {
                        var trigger = (Button)bookmarks.FindName("FolderDrawerButton");
                        MediaAcceptance.Invoke(trigger);
                        await WaitAboutAsync(() => split.IsPaneOpen, "open bookmark directory");
                        await Capture("bookmarks-directory");
                        if (!split.IsPaneOpen || !tree.IsLoaded || tree.ActualWidth < 160 || tree.ActualHeight < 40)
                            throw new InvalidOperationException($"Drawer not visible: open={split.IsPaneOpen} size={tree.ActualWidth}x{tree.ActualHeight}");
                    }
                    tree.SelectedIndex = 1;
                    await WaitAboutAsync(() => (split.DisplayMode == SplitViewDisplayMode.Inline || !split.IsPaneOpen)
                        && title.Text == "收藏栏" && rows.Items.Count > 0, "navigate to root folder");
                    CheckDirectory();
                    tree.SelectedIndex = 2;
                    CheckDirectory();
                    var folder = tree.Items.OfType<BookmarkFolderNode>().Single(n => n.Name == "设计灵感");
                    tree.SelectedItem = folder;
                    await WaitAboutAsync(() => title.Text == folder.Name, "open nested collection");
                    CheckDirectory();
                    await Capture("bookmarks-folder");
                    tree.SelectedItem = tree.Items.OfType<BookmarkFolderNode>().Single(n => n.Depth == 1);
                    CheckDirectory();
                    MediaAcceptance.Invoke((Button)bookmarks.FindName("ScopeBackButton"));
                    await WaitAboutAsync(() => title.Text == folder.Name, "back to parent");
                    CheckDirectory();
                    var filter = (TextBox)bookmarks.FindName("SearchBox");
                    filter.Text = "Cloudflare";
                    await WaitAboutAsync(() => rows.Items.Count == 1 && title.Text == "搜索结果", "search across directories");
                    tree.SelectedIndex = 0;
                    await WaitAboutAsync(() => filter.Text.Length == 0 && title.Text == "全部收藏", "leave search via directory");
                    CheckDirectory();
                    SmokeTest.Report("bookmarks: root, group, nested folder, empty child, back, global search and counts verified");
                }
                if (NavFrame.Content is SettingsPage settings)
                {
                    var categories = (SelectorBar)settings.FindName("SettingsCategories");
                    var search = (TextBox)settings.FindName("SettingsSearch");
                    var about = (Button)settings.FindName("SettingsAboutButton");
                    var scroll = (ScrollViewer)settings.FindName("SettingsScroll");
                    foreach (var item in categories.Items.Skip(1))
                    {
                        categories.SelectedItem = item;
                        await Capture("settings-" + item.Tag);
                        if ((about.Visibility == Visibility.Visible) != Equals(item.Tag, "about"))
                            throw new InvalidOperationException("Wrong section in " + item.Tag);
                    }
                    var privacy = categories.Items.Single(item => Equals(item.Tag, "privacy"));
                    categories.SelectedItem = privacy;
                    settings.UpdateLayout();
                    var offset = Math.Min(144, scroll.ScrollableHeight);
                    scroll.ChangeView(null, offset, null, true);
                    await WaitAboutAsync(() => Math.Abs(scroll.VerticalOffset - offset) <= 1, "scroll privacy settings");
                    search.Text = "版权";
                    await WaitAboutAsync(() => about.Visibility == Visibility.Visible, "search across categories");
                    await Capture("settings-search");
                    search.Text = string.Empty;
                    await WaitAboutAsync(() => about.Visibility == Visibility.Collapsed && categories.SelectedItem == privacy &&
                        Math.Abs(scroll.VerticalOffset - offset) <= 1, "restore category and scroll offset after search");
                    SmokeTest.Report($"settings: cross-category search returned to privacy offset={offset:F0}");
                }
            }
            string file = Path.Combine(Path.GetDirectoryName(SmokeTest.OutputPath!)!, "synthetic-audit-image.png");
            await MediaAcceptance.CreateImageAsync(file, 480, 320, Windows.Graphics.Imaging.BitmapEncoder.PngEncoderId);
            var image = await vault.ImportFileAsync(file, false);
            await vault.SaveCollectionAsync("设计参考与工作区界面记录", [image.Id]);
            NavigateToVault();
            await WaitAboutAsync(() => NavFrame.Content is VaultPage { IsLoaded: true }, "populated library");
            var gallery = (VaultPage)NavFrame.Content;
            var selector = (ComboBox)gallery.FindName("CollectionSelector");
            await WaitAboutAsync(() => selector.Items.Count == 1, "saved collection listed");
            selector.SelectedIndex = 0;
            await Capture("vault-collection");
            var stats = (TextBlock)gallery.FindName("StatsSummaryText");
            SmokeTest.Report(FormattableString.Invariant($"library width={gallery.ActualWidth:F0} collectionRow={Grid.GetRow(selector)} summaryWidth={stats.ActualWidth:F0}"));
            NavigateToPlayer(image);
            await WaitAboutAsync(() => NavFrame.Content is PlayerPage { IsImageReady: true }, "sample image");
            await Capture("player-image");
            LockWorkspace();
            using var other = await vault.VerifyPasswordAsync("Fixture-VisualOther#456");
            if (!vault.ApplyUnlock(other) || !vault.IsDecoyMode) throw new InvalidOperationException("Expected decoy session.");
            OnUnlocked();
            NavigateToAccount();
            if (NavFrame.Content is AccountPage || _navigation == null ||
                _navigation.FooterMenuItems.OfType<NavigationViewItem>().Any(x => x.Tag is "account" && x.Visibility != Visibility.Collapsed))
                throw new InvalidOperationException("Account navigation exposed in the decoy session.");
            SmokeTest.Report("account: decoy hides account entry and blocks direct navigation");
            NavigateToPage(typeof(SettingsPage), null, null, force: true);
            await WaitAboutAsync(() => NavFrame.Content is SettingsPage { IsLoaded: true }, "decoy preferences");
            var decoy = (SettingsPage)NavFrame.Content;
            foreach (string term in new[] { "诱饵", "重置保险箱", "备份", "云同步", "Stealth 账号" })
            {
                ((TextBox)decoy.FindName("SettingsSearch")).Text = term;
                if (((TextBlock)decoy.FindName("SettingsMatches")).Text != "找到 0 项设置" ||
                    new[] { "VaultSecuritySection", "ResetSection", "BackupSection", "CloudSyncSection" }
                        .Any(key => ((FrameworkElement)decoy.FindName(key)).Visibility != Visibility.Collapsed))
                    throw new InvalidOperationException("Primary-space setting surfaced in the decoy session.");
            }
            SmokeTest.Report("settings: primary-space actions excluded from decoy search");
            LockWorkspace();
            SmokeTest.Report("visual audit complete");
        }
    }
}

namespace StealthWorkspace.Pages
{
    public sealed partial class BrowserPage
    {
        internal void PrepareVisualAuditTabs(int count, string address)
        {
            while (BrowserTabView.TabItems.Count < count)
            {
                int index = BrowserTabView.TabItems.Count;
                string title = new[] { "工作进度与待办事项", "Windows 界面设计参考", "家庭相册与周末安排" }[index % 3];
                CreateNewTab(select: false, savedTab: new BookmarkItem { Title = title + " " + index, Url = $"{address}/visual/{index}" });
            }
        }

        // Hold the shared operation before it issues a real native clear. The first tab
        // must be able to retire while a second tab remains unable to navigate.
        internal async Task CheckColdTabCloseAsync(BrowserHttpFixture site, bool immediateExit)
        {
            var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var proceed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var cleared = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int nativeClears = 0;
            BrowserProfileManager.EntryHistoryAudit = async clear =>
            {
                if (++nativeClears != 1) throw new InvalidOperationException("Cold tabs did not share their history cleanup.");
                reached.TrySetResult();
                await proceed.Task;
                await clear();
                cleared.TrySetResult();
            };
            try
            {
                var origin = (TabViewItem)BrowserTabView.TabItems[^1];
                string originPath = new Uri(TabAddress(origin)).AbsolutePath;
                BrowserTabView.SelectedItem = origin;
                await reached.Task.WaitAsync(TimeSpan.FromSeconds(12));
                var retiring = (BrowserTabControl)origin.Content;
                if (!retiring.HasControllerLease) throw new InvalidOperationException("Cold tab reached no controller lease.");
                await CheckVisualCloseAsync();
                var closing = retiring.DisposeTabAsync();
                if (closing.IsCompleted || !retiring.HasControllerLease || cleared.Task.IsCompleted)
                    throw new InvalidOperationException("The native recovery lost its issuing controller.");

                if (immediateExit)
                {
                    MainWindow.Current!.LockWorkspace();
                    Task all = BrowserTabControl.ShutdownAllAsync();
                    DispatcherQueue.TryEnqueue(() => NativeMethods.SendMessage(MainWindow.CurrentHandle, NativeMethods.WM_CLOSE, 0, 0));
                    // Cross the old 2.5 s early-dispose deadline with a real close already requested.
                    await Task.Delay(3100);
                    if (all.IsCompleted || closing.IsCompleted || !retiring.HasControllerLease || site.CountRequests(originPath) != 0)
                        throw new InvalidOperationException("Window shutdown lost track of the retiring native controller.");
                    proceed.TrySetResult();
                    await cleared.Task.WaitAsync(TimeSpan.FromSeconds(12));
                    await all.WaitAsync(TimeSpan.FromSeconds(8));
                    if (retiring.HasControllerLease) throw new InvalidOperationException("Window shutdown retained a finished controller.");
                    SmokeTest.Report("cold tab: original controller released after shared native history completed during immediate lock and window close");
                    return;
                }

                var other = (TabViewItem)BrowserTabView.TabItems[^2];
                string otherPath = new Uri(TabAddress(other)).AbsolutePath;
                BrowserTabView.SelectedItem = other;
                await WaitAuditAsync(() => other.Content is BrowserTabControl { WaitingForEntryHistory: true }, 10000);
                var waiting = (BrowserTabControl)other.Content;
                await CloseTabAsync(other).WaitAsync(TimeSpan.FromSeconds(5));
                if (waiting.HasControllerLease || closing.IsCompleted || site.CountRequests(otherPath) != 0)
                    throw new InvalidOperationException("A waiting tab canceled shared recovery or retained a released lease.");

                var neighbor = (TabViewItem)BrowserTabView.TabItems[^1];
                string expected = TabAddress(neighbor);
                BrowserTabView.SelectedItem = neighbor;
                await WaitAuditAsync(() => neighbor.Content is BrowserTabControl { WaitingForEntryHistory: true }, 10000);
                var survivor = (BrowserTabControl)neighbor.Content;
                string neighborPath = new Uri(expected).AbsolutePath;
                if (survivor.IsSmokeNavigationComplete || nativeClears != 1 || site.CountRequests(neighborPath) != 0 || site.CountRequests(originPath) != 0)
                    throw new InvalidOperationException("A second tab bypassed the shared history gate.");
                proceed.TrySetResult();
                await cleared.Task.WaitAsync(TimeSpan.FromSeconds(12));
                await closing.WaitAsync(TimeSpan.FromSeconds(5));
                if (retiring.HasControllerLease) throw new InvalidOperationException("The completed native recovery retained the closed tab.");
                await WaitAuditAsync(() => survivor.IsSmokeNavigationComplete && survivor.CurrentUrl == expected && site.CountRequests(neighborPath) == 1, 12000);
                if (site.CountRequests(originPath) != 0) throw new InvalidOperationException("A closed cold tab navigated.");
                SmokeTest.Report("cold tab: original controller released after shared native history completed, surviving tab navigated");
            }
            finally
            {
                proceed.TrySetResult();
                BrowserProfileManager.EntryHistoryAudit = null;
            }
        }

        internal async Task CheckVisualCloseAsync()
        {
            var last = (TabViewItem)BrowserTabView.TabItems[^1];
            BrowserTabView.SelectedItem = last;
            await WaitAuditAsync(() => last.IsLoaded && last.IsSelected, 5000);
            if (!last.Focus(FocusState.Keyboard)) throw new InvalidOperationException("Last tab refused keyboard focus.");
            await WaitAuditAsync(() => Find<Button>(last, "CloseButton") is
                { Visibility: Visibility.Visible, ActualWidth: >= 32, ActualHeight: >= 32 });
            var close = Find<Button>(last, "CloseButton");
            if (close is not { Visibility: Visibility.Visible } || close.ActualWidth < 32 || close.ActualHeight < 32)
                throw new InvalidOperationException("Selected tab has no accessible close target.");
            var list = Find<ListView>(BrowserTabView, "TabListView")
                ?? throw new InvalidOperationException("Tab list viewport missing.");
            var viewport = Find<ScrollViewer>(list, "ScrollViewer")
                ?? throw new InvalidOperationException("Tab scroll viewport missing.");
            // Virtualization and keyboard scrolling complete on separate layout passes.
            // Require the actual native target to be on screen before invoking it.
            Windows.Foundation.Rect Bounds() => close.TransformToVisual(viewport).TransformBounds(
                new Windows.Foundation.Rect(0, 0, close.ActualWidth, close.ActualHeight));
            await WaitAuditAsync(() => Bounds().Left >= -1 && Bounds().Right <= viewport.ActualWidth + 1, 3000);
            var closeBounds = Bounds();
            if (closeBounds.Left < -1 || closeBounds.Right > viewport.ActualWidth + 1)
                throw new InvalidOperationException($"Selected tab close outside viewport ({closeBounds} within {viewport.ActualWidth}).");
            int count = BrowserTabView.TabItems.Count;
            MediaAcceptance.Invoke(close);
            await WaitAuditAsync(() => BrowserTabView.TabItems.Count == count - 1, 5000);
            SmokeTest.Report("tab input: selected last tab in overflow, focused header and invoked native close");
        }

        private static T? Find<T>(DependencyObject root, string name) where T : FrameworkElement
        {
            if (root is T found && found.Name == name) return found;
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
                if (Find<T>(VisualTreeHelper.GetChild(root, i), name) is { } match) return match;
            return null;
        }

        internal void ReportVisualAuditTabs()
        {
            foreach (TabViewItem tab in BrowserTabView.TabItems.OfType<TabViewItem>().Take(3))
            {
                var box = Find<Grid>(tab, "TabContainer");
                var close = Find<Button>(tab, "CloseButton");
                if (box == null || close == null) throw new InvalidOperationException("Tab header template missing.");
                if (BrowserTabView.TabItems.Count >= 8 && box.ColumnDefinitions[1].ActualWidth < 60)
                    throw new InvalidOperationException("Tab title lost its readable region.");
                SmokeTest.Report(FormattableString.Invariant($"tab count={BrowserTabView.TabItems.Count} selected={tab.IsSelected} width={tab.ActualWidth:F1} titleArea={box.ColumnDefinitions[1].ActualWidth:F1} close={close.Visibility} closeWidth={close.ActualWidth:F1}"));
            }
        }
    }
}

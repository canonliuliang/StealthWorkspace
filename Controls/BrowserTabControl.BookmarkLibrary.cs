using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;
using StealthWorkspace.Services;

namespace StealthWorkspace.Controls;

public sealed partial class BrowserTabControl
{
    internal Func<BookmarkManager>? SharedBookmarkRail { get; set; }
    internal Func<string?, bool, Task>? GroupActionRequested { get; set; }
    internal Func<IReadOnlyList<BookmarkItem>, Task>? CreateGroupFromBookmarksRequested { get; set; }
    private BookmarkLibrary? _barSnapshot;
    private SettingsService.BookmarkSession? _railSession;
    private BookmarkManager? _railManager;
    private CancellationTokenSource? _bookmarkImport;
    private bool _bookmarkRefreshQueued;
    private bool _bookmarkBarSynced;

    internal BookmarkManager? ActiveBarEditor => BookmarkBar.Visibility == Visibility.Visible && BookmarkBar.IsHitTestVisible ? _railManager : null;

    private void QueueBookmarkRefresh()
    {
        if (_bookmarkRefreshQueued || _isDisposed) return;
        // Moving the shared control during TabView's layout/load walk is rejected by XAML.
        _bookmarkRefreshQueued = DispatcherQueue.TryEnqueue(() =>
        {
            _bookmarkRefreshQueued = false;
            RefreshBookmarkBar();
        });
    }

    private void EnsureStartSiteGroupsLoaded()
    {
        var settings = SettingsService.Instance;
        if (StartSiteGroups == null && settings.PersonalBookmarkSession != null && GroupActionRequested != null &&
            StartSurface.Visibility == Visibility.Visible && ReservedInitialUrl == null && _lastRequestedUrl == null && !_isInitializing)
        {
            if (FindName(nameof(StartSiteGroups)) is WebsiteGroupShelf shelf)
            {
                shelf.Requested += (id, edit) => { if (!_isDisposed && IsForegroundTab) _ = GroupActionRequested?.Invoke(id, edit); };
                shelf.EnsurePopulated();
            }
        }
    }

    private void RefreshBookmarkBar(bool animate = true)
    {
        if (_isDisposed || !_isSelected || !IsLoaded || BookmarkManagerHost == null) return;
        var settings = SettingsService.Instance;
        EnsureStartSiteGroupsLoaded();
        var session = settings.ActiveBookmarkSession;
        if (!ReferenceEquals(_railSession, session))
        {
            ClearBookmarkRail();
            _railSession = session;
        }
        ManageBarBookmarks.IsEnabled = session != null;
        if (session == null) return;

        bool expanded = session.RailExpanded == true;
        BookmarkRailIndicator.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetItemStatus(ManageBarBookmarks, expanded ? "expanded" : "collapsed");
        if (expanded && ResourcePaneHost.Child != null) CloseResourcePane();
        if (expanded) UpdateBookmarkRailWidth();
        if (!_bookmarkBarSynced || !animate)
        {
            _bookmarkBarSynced = true;
            BookmarkBar.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
            UiMotion.Reset(BookmarkBar);
        }
        else
        {
            UiMotion.SetOverlayVisible(BookmarkBar, expanded, MotionCue.Drawer);
        }
        if (!expanded) return;
        var library = settings.GetBookmarkLibrary();
        bool changed = !Equals(_barSnapshot, library);
        _barSnapshot = library;
        if (_railManager == null)
        {
            var manager = SharedBookmarkRail?.Invoke() ?? new BookmarkManager();
            if (manager.Parent is Panel previous && previous != BookmarkManagerHost) previous.Children.Remove(manager);
            if (!BookmarkManagerHost.Children.Contains(manager)) BookmarkManagerHost.Children.Add(manager);
            _railManager = manager;
            manager.Open(session, session.RailFolderId);
            manager.ClosePane = CloseBookmarkPane;
            manager.OpenWorkspace = OpenBookmarkWorkspaceAsync;
            manager.Import = ImportBrowserBookmarksAsync;
            manager.Export = ExportBrowserBookmarksAsync;
            manager.SaveCurrentPage = () =>
            {
                if (!CanBookmarkCurrentPage || !ReferenceEquals(session, settings.ActiveBookmarkSession) ||
                    !TryCreateWebUri(GetCurrentDocumentUrl(), out var address) || address == null) return;
                var existing = settings.FirstBookmark(settings.CurrentBookmarks, address, manager.CurrentFolderId);
                manager.EditPage(existing, existing?.Title ?? CurrentTitle, address.AbsoluteUri);
            };
            manager.OpenLink = (url, target) =>
            {
                if (_isDisposed || !ReferenceEquals(session, settings.ActiveBookmarkSession)) return;
                OpenBrowserLink(url, target);
            };
            UpdateBookmarkStarState();
        }
        else
        {
            if (_isSelected) _railManager.SyncFolderFromSession();
            if (changed) _railManager.RefreshLibrary();
        }
    }

    private void UpdateBookmarkRailWidth() =>
        BookmarkBar.Width = Math.Min(ActualWidth, Math.Clamp(ActualWidth * 0.28, 280, 336));

    private async Task OpenBookmarkWorkspaceAsync()
    {
        if (_isDisposed || !IsLoaded || XamlRoot == null || SettingsService.Instance.ActiveBookmarkSession is not { } session) return;
        // In the main workspace, open the dedicated full-page Bookmarks manager directly.
        if (MainWindow.Current != null && BrowserWindowHandle == MainWindow.CurrentHandle)
        {
            string currentFolder = _railManager?.CurrentFolderId ?? "";
            MainWindow.Current.NavigateToBookmarks(string.IsNullOrEmpty(currentFolder) ? null : currentFolder);
            return;
        }
        var dialog = new BookmarkWorkspaceDialog(session, _railManager?.CurrentFolderId ?? "")
        {
            XamlRoot = XamlRoot,
            ImportRequested = ImportBrowserBookmarksAsync,
            ExportRequested = ExportBrowserBookmarksAsync,
            OpenLinksRequested = urls =>
            {
                if (_isDisposed || !ReferenceEquals(session, SettingsService.Instance.ActiveBookmarkSession)) return;
                foreach (string url in urls) OpenBrowserLink(url, BrowserTarget.BackgroundTab);
            }
        };
        await WorkspaceDialogs.ShowAsync(dialog, () => !_isDisposed && ReferenceEquals(session, SettingsService.Instance.ActiveBookmarkSession));
        if (!_isDisposed && dialog.PendingGroupLinks is { Length: > 0 } links && CreateGroupFromBookmarksRequested != null)
            await CreateGroupFromBookmarksRequested(links);
    }

    private void ClearBookmarkRail()
    {
        if (_railManager is { } manager && BookmarkManagerHost.Children.Contains(manager))
        {
            manager.DetachOwner();
            BookmarkManagerHost.Children.Remove(manager);
        }
        UiMotion.SetVisible(BookmarkBar, false);
        _bookmarkBarSynced = false;
        _railManager = null;
        _railSession = null;
        _barSnapshot = null;
    }

    private void ManageBookmarks_Click(object sender, RoutedEventArgs args)
    {
        CancelInitialAddressFocus();
        if (SettingsService.Instance.ActiveBookmarkSession is not { } session) return;
        if (session.RailExpanded == true) { CloseBookmarkPane(); return; }
        session.RailExpanded = true;
        RefreshBookmarkBar();
        _railManager?.FocusSearch();
    }

    private void ShowBookmarkResult(string message, bool saved)
    {
        if (_isDisposed || !IsLoaded || SettingsService.Instance.ActiveBookmarkSession is not { } session) return;
        session.RailExpanded = true;
        RefreshBookmarkBar();
        _railManager?.ShowImportResult(message, saved);
    }

    private async void StartBookmarks_Click(object sender, RoutedEventArgs args)
    {
        if (_isDisposed || !IsLoaded || !IsForegroundTab) return;
        CancelInitialAddressFocus();
        await OpenBookmarkWorkspaceAsync();
    }

    private void StartVault_Click(object sender, RoutedEventArgs args)
    {
        if (_isDisposed || !IsLoaded || !IsForegroundTab) return;
        CancelInitialAddressFocus();
        MainWindow.Current?.ReturnToVault(null);
    }

    private void StartPageScroller_SizeChanged(object sender, SizeChangedEventArgs args)
    {
        if (args.NewSize.Width == args.PreviousSize.Width) return;
        double width = args.NewSize.Width;
        double gutter = width < 480 ? 16 : 32;
        double verticalMargin = width < 480 ? 16 : 24;
        StartContent.Margin = new Thickness(gutter, verticalMargin, gutter, verticalMargin);
        StartContent.Width = Math.Clamp(width - 2 * gutter, 1, 776);
        bool stacked = WorkspaceTypography.Available(StartContent.Width) < 432;
        StartDestinations.ColumnSpacing = stacked ? 0 : 8;
        StartDestinations.RowSpacing = stacked ? 8 : 0;
        StartVaultColumn.Width = StartDownloadsColumn.Width = stacked ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
        Grid.SetColumn(StartVaultButton, stacked ? 0 : 1);
        Grid.SetRow(StartVaultButton, stacked ? 1 : 0);
        Grid.SetColumn(StartDownloadsButton, stacked ? 0 : 2);
        Grid.SetRow(StartDownloadsButton, stacked ? 2 : 0);
    }

    private void CloseBookmarkPane()
    {
        if (SettingsService.Instance.ActiveBookmarkSession is not { } session) return;
        session.RailExpanded = false;
        RefreshBookmarkBar();
        ManageBarBookmarks.Focus(FocusState.Programmatic);
    }

    private async Task ExportBrowserBookmarksAsync()
    {
        var settings = SettingsService.Instance;
        if (_isDisposed || _bookmarkImport != null || settings.PersonalBookmarkSession is not { } session || MainWindow.Current == null) return;
        using var lifetime = new CancellationTokenSource();
        _bookmarkImport = lifetime;
        string? status = null;
        bool saved = false;
        try
        {
            var warning = new ContentDialog { XamlRoot = XamlRoot, Title = "导出明文收藏？", Content = "任何能读取文件的人都能查看网页标题和完整网址。", PrimaryButtonText = "选择保存位置", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close };
            _bookmarkDialog = warning;
            ContentDialogResult confirmation;
            try { confirmation = await WorkspaceDialogs.ShowAsync(warning); }
            finally { _bookmarkDialog = null; }
            if (confirmation != ContentDialogResult.Primary || lifetime.IsCancellationRequested || !ReferenceEquals(session, settings.PersonalBookmarkSession)) return;
            var picker = new FileSavePicker(XamlRoot.ContentIslandEnvironment.AppWindowId) { SuggestedFileName = "Stealth-bookmarks", DefaultFileExtension = ".html" };
            picker.FileTypeChoices.Add("HTML", new List<string> { ".html", ".htm" });
            var result = await WorkspaceNativeDialogs.PickAsync(picker.PickSaveFileAsync, BrowserWindowHandle);
            if (result == null || lifetime.IsCancellationRequested || !ReferenceEquals(session, settings.PersonalBookmarkSession)) return;
            var library = settings.GetBookmarkLibrary();
            int written = await VaultService.Instance.ExportBookmarksAsync(result.Path, library.Items, lifetime.Token, library.Folders);
            saved = true;
            status = $"已导出 {written} 条收藏。";
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { status = "导出失败，请检查保存位置。"; AppLog.Warn("收藏导出失败: " + ex.GetType().Name); }
        finally { _bookmarkImport = null; }
        if (status != null && !lifetime.IsCancellationRequested && ReferenceEquals(session, settings.PersonalBookmarkSession)) ShowBookmarkResult(status, saved);
    }

    private async Task ImportBrowserBookmarksAsync()
    {
        var settings = SettingsService.Instance;
        if (_isDisposed || _bookmarkImport != null || _bookmarkDialog != null || settings.PersonalBookmarkSession is not { } session || MainWindow.Current == null) return;
        using var lifetime = new CancellationTokenSource();
        _bookmarkImport = lifetime;
        string? message = null;
        bool saved = false;
        try
        {
            var picker = new FileOpenPicker(XamlRoot.ContentIslandEnvironment.AppWindowId) { CommitButtonText = "导入收藏" };
            picker.FileTypeFilter.Add(".html");
            picker.FileTypeFilter.Add(".htm");
            var result = await WorkspaceNativeDialogs.PickAsync(picker.PickSingleFileAsync, BrowserWindowHandle);
            if (result == null || !ReferenceEquals(session,settings.PersonalBookmarkSession) || lifetime.IsCancellationRequested) return;
            var token = lifetime.Token;
            message = await Task.Run(async () =>
            {
                var parsed = await BookmarkHtml.ReadAsync(result.Path, token);
                if (!settings.ImportBookmarkLibrary(parsed, session, token, out int links, out int folders)) throw new IOException("无法保存收藏。");
                return $"已导入 {links} 条收藏、{folders} 个文件夹。重复 {parsed.Items.Count - links} 条，跳过 {parsed.Skipped} 个不支持的网址。";
            }, token);
            saved = true;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            message = ex is InvalidDataException ? ex.Message : "导入未完成。请选择 Chrome 书签管理器导出的 HTML 文件，并确认文件可以读取。";
            AppLog.Warn("浏览器收藏导入未完成: " + ex.GetType().Name);
        }
        finally { _bookmarkImport = null; }
        if (message != null && !lifetime.IsCancellationRequested && ReferenceEquals(settings.PersonalBookmarkSession,session))
            ShowBookmarkResult(message, saved);
    }
}

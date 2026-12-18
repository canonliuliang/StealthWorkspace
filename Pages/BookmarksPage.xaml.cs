using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Navigation;
using Microsoft.Windows.Storage.Pickers;
using StealthWorkspace.Controls;
using StealthWorkspace.Services;
using Windows.System;

namespace StealthWorkspace.Pages;

public sealed record BookmarksPageFolderNode(
    string Id,
    string Name,
    int Depth,
    int Count,
    bool IsAll,
    bool IsGroupsScope,
    bool IsTabGroup)
{
    public override string ToString() => Name;
    public Thickness IndentMargin => new(Depth * 14, 0, 0, 0);
    public string Glyph => IsAll ? "\uE8FD" : IsGroupsScope || IsTabGroup ? "\uE8F1" : "\uE8B7";
    public string CountLabel => Count > 0 ? Count.ToString("N0") : "";
    public Visibility IsRealFolderVisibility => !IsAll && !IsGroupsScope && Id.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility CanAddChildVisibility => !IsAll && !IsGroupsScope && !IsTabGroup ? Visibility.Visible : Visibility.Collapsed;
}

public sealed record BookmarksPageRow(
    object Value,
    string Title,
    string Subtitle,
    string Tooltip,
    bool IsFolder,
    bool IsTabGroup)
{
    public override string ToString() => Title;
    public string Glyph => IsTabGroup ? "\uE8F1" : IsFolder ? "\uE8B7" : "\uE71B";
    public Visibility LinkOnlyVisibility => !IsFolder && Value is BookmarkItem { ContainsLoginInfo: false } ? Visibility.Visible : Visibility.Collapsed;
    public Visibility OpenVisibility => IsTabGroup || (!IsFolder && Value is BookmarkItem { ContainsLoginInfo: false }) ? Visibility.Visible : Visibility.Collapsed;
    public string OpenTooltip => IsTabGroup ? "在浏览器中打开整个网站组" : "在浏览器新标签页打开";
}

public sealed partial class BookmarksPage : Page
{
    private const string AllScopeId = "__ALL__";
    private const string GroupsScopeId = "__GROUPS__";

    private readonly SettingsService _settings = SettingsService.Instance;
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _searchTimer;
    private SettingsService.BookmarkSession? _session;
    private string _selectedScope = AllScopeId;
    private object? _editingTarget;
    private bool _addingLink;
    private bool _syncingTree;
    private bool _showingSearchResults;
    private bool _isLoaded;
    private object[]? _pendingDeleteEntries;
    private CancellationTokenSource? _transferCts;

    public BookmarksPage()
    {
        InitializeComponent();
        _searchTimer = DispatcherQueue.CreateTimer();
        _searchTimer.Interval = TimeSpan.FromMilliseconds(120);
        _searchTimer.IsRepeating = false;
        _searchTimer.Tick += (_, _) => { if (SessionActive) RefreshItems(); };

        var find = new KeyboardAccelerator { Key = VirtualKey.F, Modifiers = VirtualKeyModifiers.Control };
        find.Invoked += (_, e) =>
        {
            SearchStrip.Visibility = Visibility.Visible;
            SearchBox.Focus(FocusState.Keyboard);
            SearchBox.SelectAll();
            e.Handled = true;
        };
        KeyboardAccelerators.Add(find);

        Loaded += BookmarksPage_Loaded;
        Unloaded += BookmarksPage_Unloaded;
        SizeChanged += BookmarksPage_SizeChanged;
    }

    private bool SessionActive => _isLoaded && ReferenceEquals(Frame?.Content, this) && MainWindow.Current?.CanAccessWorkspace == true &&
        BrowserDownloadPath.IsCurrentWorkspace(_session);

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (e.Parameter is string initialFolder && !string.IsNullOrWhiteSpace(initialFolder))
            _selectedScope = initialFolder;
    }

    private void BookmarksPage_Loaded(object sender, RoutedEventArgs e)
    {
        _isLoaded = true;
        _session = _settings.ActiveBookmarkSession;
        bool temporary = _session?.Temporary == true;
        TransferButton.Visibility = temporary ? Visibility.Collapsed : Visibility.Visible;
        AddGroupButton.Visibility = temporary ? Visibility.Collapsed : Visibility.Visible;
        EmptyImportBtn.Visibility = temporary ? Visibility.Collapsed : Visibility.Visible;

        _settings.SettingsChanged -= OnSettingsChanged;
        _settings.SettingsChanged += OnSettingsChanged;
        AdaptLayout(ActualWidth);
        RefreshAll();
    }

    private void BookmarksPage_Unloaded(object sender, RoutedEventArgs e)
    {
        _isLoaded = false;
        _searchTimer.Stop();
        _transferCts?.Cancel();
        _transferCts?.Dispose();
        _transferCts = null;
        _settings.SettingsChanged -= OnSettingsChanged;
        _pendingDeleteEntries = null;
    }

    private void BookmarksPage_SizeChanged(object sender, SizeChangedEventArgs e) => AdaptLayout(e.NewSize.Width);

    private void AdaptLayout(double width)
    {
        if (SplitRoot == null || width <= 0) return;
        double available = WorkspaceTypography.Available(width);
        bool compact = available < 748;
        bool stacked = available < 560;
        bool icons = available < 492;
        Grid.SetRow(LibraryActions, compact ? 1 : 0);
        Grid.SetColumn(LibraryActions, compact ? 0 : 1);
        Grid.SetColumnSpan(LibraryActions, compact ? 2 : 1);
        LibraryActions.Margin = new Thickness(0, compact ? 12 : 0, 0, 0);
        AddFolderLabel.Visibility = AddGroupLabel.Visibility = icons ? Visibility.Collapsed : Visibility.Visible;
        BatchOpenLabel.Visibility = BatchMoveLabel.Visibility = BatchGroupLabel.Visibility =
            BatchDeleteLabel.Visibility = icons ? Visibility.Collapsed : Visibility.Visible;

        Grid.SetColumnSpan(SearchHost, stacked ? 2 : 1);
        Grid.SetRow(Filters, stacked ? 1 : 0);
        Grid.SetColumn(Filters, stacked ? 0 : 1);
        Grid.SetColumnSpan(Filters, stacked ? 2 : 1);
        Filters.Margin = new Thickness(0, stacked ? 8 : 0, 0, 0);

        var mode = compact ? SplitViewDisplayMode.Overlay : SplitViewDisplayMode.Inline;
        if (SplitRoot.DisplayMode != mode)
        {
            SplitRoot.DisplayMode = mode;
            SplitRoot.IsPaneOpen = !compact;
        }
        FolderDrawerButton.Visibility = compact ? Visibility.Visible : Visibility.Collapsed;
        FolderRailCard.Margin = new Thickness(0, 0, compact ? 0 : 12, 0);
    }

    private void SplitRoot_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        // Reserve the scope header and allow access to Save even at minimum height.
        InlineEditorCard.MaxHeight = Math.Max(88, e.NewSize.Height - 92);
    }

    private void FolderDrawer_Click(object sender, RoutedEventArgs e)
    {
        SplitRoot.IsPaneOpen = true;
        FolderTreeList.Focus(FocusState.Programmatic);
    }

    private void OnSettingsChanged() => DispatcherQueue.TryEnqueue(() =>
    {
        if (SessionActive) RefreshAll();
    });

    private void RefreshAll(MotionCue? cue = null)
    {
        if (!SessionActive) return;
        var library = _settings.GetBookmarkLibrary();
        bool temporary = _session!.Temporary;
        int groupCount = library.Folders.Count(f => f.IsTabGroup);
        int normalFolderCount = library.Folders.Count - groupCount;

        LibrarySummary.Text = temporary
            ? $"共 {normalFolderCount} 个文件夹 · {library.Items.Count} 条临时收藏"
            : $"共 {normalFolderCount} 个文件夹 · {library.Items.Count} 条收藏 · {groupCount} 个网站组";

        var nodes = new List<BookmarksPageFolderNode>
        {
            new(AllScopeId, "全部收藏", 0, library.Items.Count, IsAll: true, IsGroupsScope: false, IsTabGroup: false),
            new("", "收藏栏（根目录）", 0, library.Items.Count(i => i.FolderId == ""), IsAll: false, IsGroupsScope: false, IsTabGroup: false)
        };
        if (!temporary)
            nodes.Add(new(GroupsScopeId, "网站组", 0, groupCount, IsAll: false, IsGroupsScope: true, IsTabGroup: false));

        var byParent = library.Folders.Where(f => !f.IsTabGroup).ToLookup(f => f.ParentId, StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        void Walk(string parentId, int depth)
        {
            foreach (var folder in byParent[parentId])
            {
                if (!seen.Add(folder.Id)) continue;
                int count = library.Items.Count(i => i.FolderId == folder.Id);
                nodes.Add(new(folder.Id, folder.Name, depth, count, IsAll: false, IsGroupsScope: false, IsTabGroup: false));
                Walk(folder.Id, depth + 1);
            }
        }
        Walk("", 1);

        if (_selectedScope != AllScopeId && _selectedScope != GroupsScopeId && _selectedScope != "" &&
            !library.Folders.Exists(f => f.Id == _selectedScope))
        {
            _selectedScope = AllScopeId;
        }
        if (temporary && _selectedScope == GroupsScopeId) _selectedScope = AllScopeId;

        _syncingTree = true;
        try
        {
            FolderTreeList.ItemsSource = nodes;
            FolderTreeList.SelectedItem = nodes.FirstOrDefault(n => n.Id == _selectedScope) ?? nodes[0];
        }
        finally { _syncingTree = false; }

        RefreshItems(library, cue);
    }

    private void RefreshItems(BookmarkLibrary? provided = null, MotionCue? cue = null)
    {
        if (!SessionActive) return;
        var library = provided ?? _settings.GetBookmarkLibrary();
        string query = SearchBox.Text.Trim();
        _searchTimer.Stop();
        bool searching = _showingSearchResults = query.Length > 0;
        int typeFilter = TypeFilterCombo?.SelectedIndex ?? 0; // 0=all, 1=links, 2=folders
        int sortMode = SortCombo?.SelectedIndex ?? 0; // 0=default, 1=name, 2=domain, 3=newest

        var pathCache = new Dictionary<string, string>(StringComparer.Ordinal);
        string PathOf(string folderId)
        {
            if (!pathCache.TryGetValue(folderId, out var path)) pathCache[folderId] = path = library.PathName(folderId);
            return path;
        }

        ScopePathText.Visibility = _selectedScope == AllScopeId && !searching ? Visibility.Collapsed : Visibility.Visible;
        if (searching)
        {
            ScopeTitleText.Text = $"搜索：{query}";
            ScopePathText.Text = "在全部收藏、文件夹与网站组中查找";
            ScopeBackButton.Visibility = Visibility.Visible;
        }
        else if (_selectedScope == AllScopeId)
        {
            ScopeTitleText.Text = "全部收藏";
            ScopePathText.Text = "";
            ScopeBackButton.Visibility = Visibility.Collapsed;
        }
        else if (_selectedScope == GroupsScopeId)
        {
            ScopeTitleText.Text = "网站组";
            ScopePathText.Text = "一键批量打开保存的常用网站组合";
            ScopeBackButton.Visibility = Visibility.Collapsed;
        }
        else if (_selectedScope == "")
        {
            ScopeTitleText.Text = "收藏栏（根目录）";
            ScopePathText.Text = "根目录中的文件夹与直属链接";
            ScopeBackButton.Visibility = Visibility.Collapsed;
        }
        else
        {
            var currentFolder = library.Folders.Find(f => f.Id == _selectedScope);
            ScopeTitleText.Text = currentFolder?.Name ?? "文件夹";
            ScopePathText.Text = PathOf(_selectedScope);
            ScopeBackButton.Visibility = Visibility.Visible;
        }

        IEnumerable<object> source;
        if (searching)
        {
            source = library.Folders
                .Where(f => f.Name.Contains(query, StringComparison.OrdinalIgnoreCase))
                .Cast<object>()
                .Concat(library.Items.Where(b =>
                    b.ToString().Contains(query, StringComparison.OrdinalIgnoreCase)
                    || (!b.ContainsLoginInfo && b.Url.Contains(query, StringComparison.OrdinalIgnoreCase))
                    || b.DisplayHost.Contains(query, StringComparison.OrdinalIgnoreCase)
                    || PathOf(b.FolderId).Contains(query, StringComparison.OrdinalIgnoreCase)));
        }
        else if (_selectedScope == AllScopeId)
        {
            source = library.Folders.Cast<object>().Concat(library.Items);
        }
        else if (_selectedScope == GroupsScopeId)
        {
            source = library.Folders.Where(f => f.IsTabGroup).Cast<object>();
        }
        else
        {
            source = library.Children(_selectedScope);
        }

        if (typeFilter == 1) source = source.Where(o => o is BookmarkItem);
        else if (typeFilter == 2) source = source.Where(o => o is BookmarkFolder);

        var folders = source.OfType<BookmarkFolder>().ToList();
        var links = source.OfType<BookmarkItem>().ToList();

        if (sortMode == 1)
        {
            folders = folders.OrderBy(f => f.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
            links = links.OrderBy(b => b.ToString(), StringComparer.CurrentCultureIgnoreCase).ToList();
        }
        else if (sortMode == 2)
        {
            links = links.OrderBy(b => b.DisplayHost, StringComparer.OrdinalIgnoreCase)
                .ThenBy(b => b.ToString(), StringComparer.CurrentCultureIgnoreCase).ToList();
        }
        else if (sortMode == 3)
        {
            links = links.OrderByDescending(b => b.CreatedAt).ToList();
        }

        var rows = new List<BookmarksPageRow>(folders.Count + links.Count);
        foreach (var folder in folders)
        {
            int childLinks = library.Items.Count(i => i.FolderId == folder.Id);
            string sub = folder.IsTabGroup
                ? $"网站组 · {childLinks} 个网址"
                : $"文件夹 · {childLinks} 条链接 · {PathOf(folder.ParentId)}";
            rows.Add(new BookmarksPageRow(folder, folder.Name, sub, sub, IsFolder: true, IsTabGroup: folder.IsTabGroup));
        }
        foreach (var link in links)
        {
            string title = link.ContainsLoginInfo ? link.DisplayHost : link.ToString();
            string host = string.IsNullOrEmpty(link.DisplayHost) ? "网页链接" : link.DisplayHost;
            string sub = $"{host} · {PathOf(link.FolderId)}";
            string tip = link.ContainsLoginInfo ? host : link.Url;
            rows.Add(new BookmarksPageRow(link, title, sub, tip, IsFolder: false, IsTabGroup: false));
        }

        ItemsList.ItemsSource = rows;
        ScopeCountText.Text = $"{rows.Count:N0} 项";

        bool isEmpty = rows.Count == 0;
        bool firstUse = !searching && library.Items.Count == 0 && library.Folders.Count == 0 &&
            typeFilter == 0 && _selectedScope == AllScopeId;
        LibrarySummary.Visibility = ScopeHeader.Visibility = AddLinkButton.Visibility =
            firstUse ? Visibility.Collapsed : Visibility.Visible;
        SearchStrip.Visibility = firstUse && SearchBox.FocusState == FocusState.Unfocused ? Visibility.Collapsed : Visibility.Visible;
        Filters.Visibility = firstUse ? Visibility.Collapsed : Visibility.Visible;
        EmptyStateTitle.Text = searching ? "没有匹配的收藏" : _selectedScope == GroupsScopeId ? "还没有保存的网站组" : "此位置暂无收藏";
        EmptyStateSubtitle.Text = searching
            ? "试试更换关键词，或清空搜索框查看全部条目。"
            : _selectedScope == GroupsScopeId
                ? "勾选几条书签点击「存为网站组」，或点击上方「新建网站组」即可一键组合常用站点。"
                : "添加一个常用网址，或导入浏览器书签。";
        EmptyStateActions.Visibility = firstUse ? Visibility.Visible : Visibility.Collapsed;
        UiMotion.SetVisible(EmptyStatePanel, isEmpty, MotionCue.Fade);

        HideDeleteConfirm();
        UpdateBatchControls();
        if (cue.HasValue && !isEmpty)
            UiMotion.Reveal(ItemsList, cue.Value);
    }

    private void UpdateBatchControls()
    {
        var selected = ItemsList.SelectedItems.OfType<BookmarksPageRow>().ToArray();
        int total = (ItemsList.ItemsSource as ICollection<BookmarksPageRow>)?.Count ?? 0;
        int linkCount = selected.Count(r => r.Value is BookmarkItem b && SettingsService.IsGroupAddress(b.Url));
        bool temporary = _session?.Temporary == true;

        UiMotion.SetVisible(BatchBar, selected.Length > 0, MotionCue.Inline);
        BatchGroupBtn.Visibility = temporary ? Visibility.Collapsed : Visibility.Visible;
        SelectionSummary.Text = $"已选 {selected.Length} 项";
        SelectAllToggleBtn.Content = total > 0 && selected.Length == total ? "取消全选" : "全选";
        SelectAllToggleBtn.Visibility = total > 0 ? Visibility.Visible : Visibility.Collapsed;
        BatchOpenBtn.IsEnabled = linkCount > 0;
        BatchMoveBtn.IsEnabled = selected.Length > 0 && selected.All(r => !r.IsTabGroup);
        BatchGroupBtn.IsEnabled = linkCount > 0 && !temporary;
        BatchDeleteBtn.IsEnabled = selected.Length > 0;
    }

    private void ShowInfo(string message, InfoBarSeverity severity = InfoBarSeverity.Informational)
    {
        BookmarksInfoBar.Title = "";
        BookmarksInfoBar.Message = message;
        BookmarksInfoBar.Severity = severity;
        UiMotion.Open(BookmarksInfoBar);
    }

    private void FolderTree_ItemClick(object sender, ItemClickEventArgs e)
    {
        // Activating the current scope does not raise SelectionChanged.
        if (e.ClickedItem is not BookmarksPageFolderNode node || node.Id != _selectedScope) return;
        if (SplitRoot.DisplayMode == SplitViewDisplayMode.Overlay) SplitRoot.IsPaneOpen = false;
        if (SearchBox.Text.Length > 0) SearchBox.Text = "";
    }

    private void FolderTree_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingTree || FolderTreeList.SelectedItem is not BookmarksPageFolderNode node) return;
        if (SplitRoot.DisplayMode == SplitViewDisplayMode.Overlay) SplitRoot.IsPaneOpen = false;
        if (_selectedScope == node.Id) return;
        bool back = node.Depth < ((e.RemovedItems.FirstOrDefault() as BookmarksPageFolderNode)?.Depth ?? 0);
        _selectedScope = node.Id;
        if (SearchBox.Text.Length > 0) SearchBox.Text = "";
        RefreshItems(cue: back ? MotionCue.ContentBack : MotionCue.ContentForward);
    }

    private void ScopeBack_Click(object sender, RoutedEventArgs e)
    {
        if (!SessionActive) return;
        if (SearchBox.Text.Length > 0)
        {
            SearchBox.Text = "";
            RefreshItems(cue: MotionCue.ContentBack);
            return;
        }
        if (_selectedScope is AllScopeId or GroupsScopeId or "") return;
        var current = _settings.GetBookmarkLibrary().Folders.Find(f => f.Id == _selectedScope);
        _selectedScope = current?.ParentId ?? "";
        RefreshAll(MotionCue.ContentBack);
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!SessionActive) return;
        _searchTimer.Stop();
        // A directory change may have already cleared and refreshed the search.
        if (SearchBox.Text.Length > 0) _searchTimer.Start();
        else if (_showingSearchResults) RefreshItems();
    }

    private void FilterOption_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (SessionActive) RefreshItems();
    }

    private void ItemsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        HideDeleteConfirm();
        UpdateBatchControls();
    }

    private void ItemsList_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (ItemsList.SelectedItems.Count != 1 || ItemsList.SelectedItem is not BookmarksPageRow row) return;
        OpenRow(row);
    }

    private void RowOpen_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is BookmarksPageRow row) OpenRow(row);
    }

    private void OpenRow(BookmarksPageRow row)
    {
        if (!SessionActive) return;
        if (row.Value is BookmarkFolder folder)
        {
            if (folder.IsTabGroup)
            {
                MainWindow.Current?.OpenTabGroupInBrowser(folder.Id);
            }
            else
            {
                _selectedScope = folder.Id;
                SearchBox.Text = "";
                RefreshAll(MotionCue.ContentForward);
            }
        }
        else if (row.Value is BookmarkItem link && SettingsService.IsGroupAddress(link.Url))
        {
            MainWindow.Current?.OpenBookmarksInBrowser([link.Url]);
        }
    }

    private void RowCopyUrl_Click(object sender, RoutedEventArgs e)
    {
        if (!SessionActive || (sender as FrameworkElement)?.Tag is not BookmarksPageRow { Value: BookmarkItem { ContainsLoginInfo: false } link }) return;
        bool ok = BrowserShareLink.TryWritePrivateClipboard(link.Url, Windows.ApplicationModel.DataTransfer.Clipboard.SetContentWithOptions);
        ShowInfo(ok ? "已复制链接到私密剪贴板（不记录历史）。" : "剪贴板暂不可用，请重试。",
            ok ? InfoBarSeverity.Success : InfoBarSeverity.Warning);
    }

    private async void RowEdit_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not BookmarksPageRow row) return;
        if (row.Value is BookmarkFolder { IsTabGroup: true } group)
        {
            await OpenWebsiteGroupEditorAsync(group, null);
            return;
        }
        OpenInlineEditor(row.Value, isLink: !row.IsFolder);
    }

    private void RowDelete_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not BookmarksPageRow row) return;
        ShowDeleteConfirm([row.Value], row.IsFolder
            ? $"确认删除{(row.IsTabGroup ? "网站组" : "文件夹")}「{row.Title}」及其全部内容？"
            : $"确认删除收藏「{row.Title}」？");
    }

    private void FolderNodeAddChild_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not BookmarksPageFolderNode node) return;
        if (!node.IsAll && !node.IsGroupsScope && !node.IsTabGroup) _selectedScope = node.Id;
        OpenInlineEditor(null, isLink: false);
    }

    private void FolderNodeEdit_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not BookmarksPageFolderNode node || node.Id.Length == 0) return;
        var folder = _settings.GetBookmarkLibrary().Folders.Find(f => f.Id == node.Id);
        if (folder != null) OpenInlineEditor(folder, isLink: false);
    }

    private void FolderNodeDelete_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not BookmarksPageFolderNode node || node.Id.Length == 0) return;
        var folder = _settings.GetBookmarkLibrary().Folders.Find(f => f.Id == node.Id);
        if (folder != null) ShowDeleteConfirm([folder], $"确认删除文件夹「{folder.Name}」及其全部子项？");
    }

    private void ToggleSelectAll_Click(object sender, RoutedEventArgs e)
    {
        if (ItemsList.ItemsSource is not IList<BookmarksPageRow> rows || rows.Count == 0) return;
        if (ItemsList.SelectedItems.Count == rows.Count) ItemsList.SelectedItems.Clear();
        else ItemsList.SelectAll();
    }

    private void BatchOpen_Click(object sender, RoutedEventArgs e)
    {
        if (!SessionActive) return;
        var urls = ItemsList.SelectedItems.OfType<BookmarksPageRow>()
            .Select(r => r.Value).OfType<BookmarkItem>()
            .Where(b => SettingsService.IsGroupAddress(b.Url))
            .Select(b => b.Url)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (urls.Length == 0) return;
        MainWindow.Current?.OpenBookmarksInBrowser(urls);
    }

    private List<BookmarkManager.Destination> BuildDestinations(string? excludeFolderId = null)
    {
        var library = _settings.GetBookmarkLibrary();
        var list = new List<BookmarkManager.Destination> { new("", "收藏栏（根目录）") };
        foreach (var folder in library.Folders.Where(f => !f.IsTabGroup))
        {
            if (excludeFolderId != null && library.IsDescendant(folder.Id, excludeFolderId)) continue;
            list.Add(new(folder.Id, library.PathName(folder.Id)));
        }
        return list;
    }

    private void BatchMoveFlyout_Opening(object? sender, object e)
    {
        var destinations = BuildDestinations();
        MoveDestinationBox.ItemsSource = destinations;
        string prefer = _selectedScope is AllScopeId or GroupsScopeId ? "" : _selectedScope;
        MoveDestinationBox.SelectedItem = destinations.FirstOrDefault(d => d.Id == prefer) ?? destinations[0];
    }

    private void ConfirmBatchMove_Click(object sender, RoutedEventArgs e)
    {
        if (!SessionActive || MoveDestinationBox.SelectedItem is not BookmarkManager.Destination dest) return;
        var entries = ItemsList.SelectedItems.OfType<BookmarksPageRow>().Select(r => r.Value).ToArray();
        BatchMoveFlyout.Hide();
        if (_settings.MoveBookmarkEntries(_session!, entries, dest.Id, out int moved, out int skipped))
        {
            ShowInfo(skipped > 0
                ? $"已移动 {moved} 项到「{dest.Name}」（跳过 {skipped} 项重复或同目录条目）。"
                : $"已移动 {moved} 项到「{dest.Name}」。", InfoBarSeverity.Success);
            RefreshAll();
        }
        else
        {
            ShowInfo("所选条目已在目标文件夹中或存在同名冲突，未发生移动。", InfoBarSeverity.Informational);
        }
    }

    private async void BatchCreateGroup_Click(object sender, RoutedEventArgs e)
    {
        var links = ItemsList.SelectedItems.OfType<BookmarksPageRow>()
            .Select(r => r.Value).OfType<BookmarkItem>()
            .Where(b => SettingsService.IsGroupAddress(b.Url))
            .ToArray();
        if (links.Length == 0) return;
        await OpenWebsiteGroupEditorAsync(null, links);
    }

    private async void BeginAddGroup_Click(object sender, RoutedEventArgs e) =>
        await OpenWebsiteGroupEditorAsync(null, null);

    private async Task OpenWebsiteGroupEditorAsync(BookmarkFolder? group, IReadOnlyList<BookmarkItem>? initialMembers)
    {
        var session = _settings.PersonalBookmarkSession;
        if (!SessionActive || session == null || XamlRoot == null) return;
        bool Current() => SessionActive && ReferenceEquals(session, _settings.PersonalBookmarkSession);

        var library = _settings.GetBookmarkLibrary();
        var members = group == null ? [] : library.Children(group.Id).OfType<BookmarkItem>().ToArray();
        if (members.Any(m => !SettingsService.IsGroupAddress(m.Url)))
        {
            ShowInfo("组内包含不支持安全打开的网址，请先清理后再编辑网站组。", InfoBarSeverity.Warning);
            return;
        }

        bool Taken(string name) => library.Folders.Any(f => f.Id != group?.Id && f.ParentId == (group?.ParentId ?? "") &&
            string.Equals(name, f.Name, StringComparison.OrdinalIgnoreCase));

        var editor = new WebsiteGroupEditor();
        editor.SetGroup(group?.Name ?? "", initialMembers ?? members, [], _ => null, Taken);
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = group == null ? "新建网站组" : "编辑网站组",
            Content = editor,
            PrimaryButtonText = "保存",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            IsPrimaryButtonEnabled = editor.CanSave
        };
        dialog.Resources["ContentDialogMaxWidth"] = 580d;
        editor.Changed += () => dialog.IsPrimaryButtonEnabled = editor.CanSave;

        bool saved = false;
        dialog.PrimaryButtonClick += async (_, args) =>
        {
            var deferral = args.GetDeferral();
            try
            {
                if (editor.CanSave && Current())
                {
                    string name = editor.GroupTitle;
                    var sites = editor.Snapshot();
                    saved = await Task.Run(() => _settings.SaveTabGroup(session, name, sites, group, members));
                }
                args.Cancel = !saved && Current();
                if (args.Cancel) editor.ShowError("保存失败。请检查组名是否重名或网址是否有效。");
            }
            catch (Exception ex)
            {
                AppLog.Warn("BookmarksPage group save: " + ex.GetType().Name);
                args.Cancel = Current();
                if (args.Cancel) editor.ShowError("无法写入网站组，原有数据已保留。");
            }
            finally { deferral.Complete(); }
        };

        await WorkspaceDialogs.ShowAsync(dialog, Current);
        if (saved && Current())
        {
            ShowInfo($"网站组「{editor.GroupTitle}」已保存。", InfoBarSeverity.Success);
            RefreshAll();
        }
    }

    private void RequestBatchDelete_Click(object sender, RoutedEventArgs e)
    {
        var selected = ItemsList.SelectedItems.OfType<BookmarksPageRow>().ToArray();
        if (selected.Length == 0) return;
        int folders = selected.Count(r => r.IsFolder);
        int links = selected.Length - folders;
        string msg = folders > 0
            ? $"确认删除所选 {selected.Length} 项（含 {folders} 个文件夹/网站组及其全部子项、{links} 条链接）？"
            : $"确认删除所选 {links} 条收藏链接？";
        ShowDeleteConfirm(selected.Select(r => r.Value).ToArray(), msg);
    }

    private void ShowDeleteConfirm(object[] entries, string prompt)
    {
        _pendingDeleteEntries = entries;
        DeleteConfirmText.Text = prompt;
        UiMotion.SetVisible(DeleteConfirmBar, true, MotionCue.FromAbove);
    }

    private void HideDeleteConfirm()
    {
        _pendingDeleteEntries = null;
        UiMotion.SetVisible(DeleteConfirmBar, false);
    }

    private void CancelDelete_Click(object sender, RoutedEventArgs e) => HideDeleteConfirm();

    private void ConfirmDelete_Click(object sender, RoutedEventArgs e)
    {
        if (!SessionActive || _pendingDeleteEntries is not { Length: > 0 } entries) return;
        HideDeleteConfirm();
        if (_settings.RemoveBookmarkEntries(_session!, entries, out int links, out int folders))
        {
            ShowInfo($"已删除 {links} 条链接" + (folders > 0 ? $"与 {folders} 个文件夹。" : "。"), InfoBarSeverity.Success);
            RefreshAll();
        }
    }

    private void BeginAddLink_Click(object sender, RoutedEventArgs e) => OpenInlineEditor(null, isLink: true);
    private void BeginAddFolder_Click(object sender, RoutedEventArgs e) => OpenInlineEditor(null, isLink: false);

    private void OpenInlineEditor(object? target, bool isLink)
    {
        if (!SessionActive) return;
        ItemsList.SelectedItems.Clear();
        _editingTarget = target;
        _addingLink = isLink;
        HideDeleteConfirm();
        InlineEditorTitle.Text = target == null
            ? (isLink ? "添加收藏链接" : "新建收藏文件夹")
            : (isLink ? "编辑收藏链接" : "编辑文件夹");
        EditUrlBox.Visibility = isLink ? Visibility.Visible : Visibility.Collapsed;

        var destinations = BuildDestinations(target is BookmarkFolder f ? f.Id : null);
        EditFolderBox.ItemsSource = destinations;
        string targetFolder = target switch
        {
            BookmarkItem b => b.FolderId,
            BookmarkFolder folder => folder.ParentId,
            _ => _selectedScope is AllScopeId or GroupsScopeId ? "" : _selectedScope
        };
        EditFolderBox.SelectedItem = destinations.FirstOrDefault(d => d.Id == targetFolder) ?? destinations[0];
        EditNameBox.Text = target switch
        {
            BookmarkItem b => b.Title,
            BookmarkFolder folder => folder.Name,
            _ => ""
        };
        EditUrlBox.Text = target is BookmarkItem link ? link.Url : "";
        UiMotion.SetVisible(InlineEditorCard, true, MotionCue.FromAbove);
        EditNameBox.Focus(FocusState.Programmatic);
        EditNameBox.SelectAll();
    }

    private void CancelInlineEdit_Click(object sender, RoutedEventArgs e)
    {
        _editingTarget = null;
        UiMotion.SetVisible(InlineEditorCard, false);
    }

    private void InlineEditor_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Escape) { CancelInlineEdit_Click(sender, new RoutedEventArgs()); e.Handled = true; }
        else if (e.Key == VirtualKey.Enter) { SaveInlineEdit_Click(sender, new RoutedEventArgs()); e.Handled = true; }
    }

    private void SaveInlineEdit_Click(object sender, RoutedEventArgs e)
    {
        if (!SessionActive) return;
        string folderId = (EditFolderBox.SelectedItem as BookmarkManager.Destination)?.Id ?? "";
        string title = EditNameBox.Text.Trim();
        bool ok;
        if (_addingLink)
        {
            string url = EditUrlBox.Text.Trim();
            ok = _settings.EditBookmark(_session!, _editingTarget as BookmarkItem, title, url, folderId);
            if (!ok) { ShowInfo("请检查网址是否为有效的 HTTP/HTTPS 地址，且目标文件夹内无重复链接。", InfoBarSeverity.Warning); return; }
        }
        else
        {
            var existing = _editingTarget as BookmarkFolder;
            ok = _settings.EditBookmarkFolder(_session!, existing?.Id, folderId, title, existing);
            if (!ok) { ShowInfo("请输入有效且不重名的文件夹名称。", InfoBarSeverity.Warning); return; }
        }
        UiMotion.SetVisible(InlineEditorCard, false);
        _editingTarget = null;
        ShowInfo("已保存更改。", InfoBarSeverity.Success);
        RefreshAll();
    }

    private async void Import_Click(object sender, RoutedEventArgs e)
    {
        var session = _settings.PersonalBookmarkSession;
        if (!SessionActive || _transferCts != null || session == null || XamlRoot == null || MainWindow.CurrentHandle == IntPtr.Zero) return;
        using var cts = new CancellationTokenSource();
        _transferCts = cts;
        try
        {
            var picker = new FileOpenPicker(XamlRoot.ContentIslandEnvironment.AppWindowId) { CommitButtonText = "导入收藏" };
            picker.FileTypeFilter.Add(".html");
            picker.FileTypeFilter.Add(".htm");
            var result = await WorkspaceNativeDialogs.PickAsync(picker.PickSingleFileAsync, MainWindow.CurrentHandle);
            if (result == null || cts.IsCancellationRequested || !ReferenceEquals(session, _settings.PersonalBookmarkSession)) return;

            string msg = await Task.Run(async () =>
            {
                var parsed = await BookmarkHtml.ReadAsync(result.Path, cts.Token);
                if (!_settings.ImportBookmarkLibrary(parsed, session, cts.Token, out int links, out int folders))
                    throw new IOException("无法保存收藏。");
                return $"已导入 {links} 条收藏、{folders} 个文件夹（重复 {parsed.Items.Count - links} 条，跳过 {parsed.Skipped} 条不支持地址）。";
            }, cts.Token);
            if (SessionActive)
            {
                ShowInfo(msg, InfoBarSeverity.Success);
                RefreshAll();
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppLog.Warn("BookmarksPage import failed: " + ex.GetType().Name);
            if (SessionActive)
                ShowInfo(ex is InvalidDataException ? ex.Message : "导入未完成，请选择 Chrome/Edge 导出的书签 HTML 文件。", InfoBarSeverity.Warning);
        }
        finally { _transferCts = null; }
    }

    private async void Export_Click(object sender, RoutedEventArgs e)
    {
        var session = _settings.PersonalBookmarkSession;
        if (!SessionActive || _transferCts != null || session == null || XamlRoot == null || MainWindow.CurrentHandle == IntPtr.Zero) return;
        using var cts = new CancellationTokenSource();
        _transferCts = cts;
        try
        {
            var warning = new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = "导出明文收藏？",
                Content = "任何能读取文件的人都能查看网页标题和完整网址。",
                PrimaryButtonText = "选择保存位置",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Close
            };
            if (await WorkspaceDialogs.ShowAsync(warning, () => SessionActive) != ContentDialogResult.Primary ||
                cts.IsCancellationRequested || !ReferenceEquals(session, _settings.PersonalBookmarkSession)) return;

            var picker = new FileSavePicker(XamlRoot.ContentIslandEnvironment.AppWindowId)
            {
                SuggestedFileName = "Stealth-bookmarks",
                DefaultFileExtension = ".html"
            };
            picker.FileTypeChoices.Add("HTML", new List<string> { ".html", ".htm" });
            var result = await WorkspaceNativeDialogs.PickAsync(picker.PickSaveFileAsync, MainWindow.CurrentHandle);
            if (result == null || cts.IsCancellationRequested || !ReferenceEquals(session, _settings.PersonalBookmarkSession)) return;

            var library = _settings.GetBookmarkLibrary();
            int written = await VaultService.Instance.ExportBookmarksAsync(result.Path, library.Items, cts.Token, library.Folders);
            if (SessionActive) ShowInfo($"已导出 {written} 条收藏。", InfoBarSeverity.Success);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppLog.Warn("BookmarksPage export failed: " + ex.GetType().Name);
            if (SessionActive) ShowInfo("导出失败，请检查保存位置。", InfoBarSeverity.Warning);
        }
        finally { _transferCts = null; }
    }
}

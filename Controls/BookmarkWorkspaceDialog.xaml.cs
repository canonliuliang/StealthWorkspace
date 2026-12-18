using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using StealthWorkspace.Services;

namespace StealthWorkspace.Controls;

public sealed record BookmarkFolderNode(string Id, string Name, int Depth, int Count, bool IsAll)
{
    public Thickness IndentMargin => new(Depth * 14, 0, 0, 0);
    public string Glyph => IsAll ? "\uE8FD" : "\uE8B7";
    public string CountLabel => Count > 0 ? Count.ToString() : "";
}

public sealed record BookmarkWorkspaceRow(object Value, string Title, string Subtitle, bool IsFolder)
{
    public string Glyph => IsFolder ? "\uE8B7" : "\uE71B";
}

public sealed partial class BookmarkWorkspaceDialog : ContentDialog
{
    private void Dismiss_Click(object sender, RoutedEventArgs e) => Hide();

    private const string AllScopeId = "__ALL__";
    private readonly SettingsService _settings = SettingsService.Instance;
    private readonly SettingsService.BookmarkSession _session;
    private string _selectedScope = AllScopeId;
    private object? _editingTarget;
    private bool _addingLink;
    private bool _syncingTree;

    internal Action<IReadOnlyList<string>>? OpenLinksRequested { get; set; }
    internal Func<Task>? ImportRequested { get; set; }
    internal Func<Task>? ExportRequested { get; set; }
    internal BookmarkItem[]? PendingGroupLinks { get; private set; }

    internal BookmarkWorkspaceDialog(SettingsService.BookmarkSession session, string initialFolderId = "")
    {
        _session = session;
        _selectedScope = string.IsNullOrEmpty(initialFolderId) ? AllScopeId : initialFolderId;
        InitializeComponent();
        TransferButton.Visibility = session.Temporary ? Visibility.Collapsed : Visibility.Visible;
        Opened += (_, _) =>
        {
            AdaptSize();
            XamlRoot.Changed += RootChanged;
            _settings.SettingsChanged += OnSettingsChanged;
            RefreshAll();
        };
        Closed += (_, _) =>
        {
            if (XamlRoot != null) XamlRoot.Changed -= RootChanged;
            _settings.SettingsChanged -= OnSettingsChanged;
        };
    }

    private void RootChanged(XamlRoot sender, XamlRootChangedEventArgs args) => AdaptSize();

    private bool _firstUse;

    private void AdaptSize()
    {
        if (XamlRoot == null) return;
        double w = Math.Clamp(XamlRoot.Size.Width - 90, 320, 780);
        double h = Math.Clamp(XamlRoot.Size.Height - 120, 280, 520);
        WorkspaceRoot.Width = w;
        WorkspaceRoot.MaxHeight = h;
        WorkspaceRoot.Height = _firstUse ? double.NaN : h;
        double available = WorkspaceTypography.Available(w);
        bool compact = available < 630;
        AddLinkLabel.Visibility = AddFolderLabel.Visibility = LibrarySummary.Visibility =
            available < 500 ? Visibility.Collapsed : Visibility.Visible;
        FolderColumn.Width = new GridLength(Math.Clamp(w * 0.3, 110, 220));
        Grid.SetColumnSpan(SearchHost, compact || BatchTools.Visibility == Visibility.Collapsed ? 2 : 1);
        Grid.SetRow(BatchTools, compact ? 1 : 0);
        Grid.SetColumn(BatchTools, compact ? 0 : 1);
        Grid.SetColumnSpan(BatchTools, compact ? 2 : 1);
        BatchTools.Margin = new Thickness(0, compact ? 6 : 0, 0, 0);
        OpenBatchLabel.Visibility = MoveBatchLabel.Visibility = GroupBatchLabel.Visibility = DeleteBatchLabel.Visibility =
            (compact ? w : w - 230) < 494 ? Visibility.Collapsed : Visibility.Visible;
        EditScroller.MaxHeight = Math.Clamp(h - (compact ? 214 : 174), 108, 254);
    }

    private void OnSettingsChanged() => DispatcherQueue.TryEnqueue(() =>
    {
        if (ReferenceEquals(_session, _settings.ActiveBookmarkSession)) RefreshAll();
    });

    private void RefreshAll()
    {
        if (!ReferenceEquals(_session, _settings.ActiveBookmarkSession)) return;
        var library = _settings.GetBookmarkLibrary();
        LibrarySummary.Text = $"共 {library.Folders.Count} 个文件夹 · {library.Items.Count} 条收藏";

        var nodes = new List<BookmarkFolderNode>
        {
            new(AllScopeId, "全部收藏", 0, library.Items.Count, true),
            new("", "收藏栏（根目录）", 0, library.Items.Count(i => i.FolderId == ""), false)
        };
        var byParent = library.Folders.ToLookup(f => f.ParentId, StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        void Walk(string parentId, int depth)
        {
            foreach (var folder in byParent[parentId])
            {
                if (!seen.Add(folder.Id)) continue;
                int count = library.Items.Count(i => i.FolderId == folder.Id);
                nodes.Add(new(folder.Id, folder.Name, depth, count, false));
                Walk(folder.Id, depth + 1);
            }
        }
        Walk("", 1);

        if (_selectedScope != AllScopeId && _selectedScope != "" && !library.Folders.Exists(f => f.Id == _selectedScope))
            _selectedScope = AllScopeId;

        _syncingTree = true;
        try
        {
            FolderTreeList.ItemsSource = nodes;
            FolderTreeList.SelectedItem = nodes.FirstOrDefault(n => n.Id == _selectedScope) ?? nodes[0];
        }
        finally { _syncingTree = false; }

        RefreshItems(library);
    }

    private void RefreshItems(BookmarkLibrary? provided = null)
    {
        var library = provided ?? _settings.GetBookmarkLibrary();
        string query = SearchBox.Text.Trim();
        bool searching = query.Length > 0;
        var pathCache = new Dictionary<string, string>(StringComparer.Ordinal);
        string PathOf(string folderId)
        {
            if (!pathCache.TryGetValue(folderId, out var path)) pathCache[folderId] = path = library.PathName(folderId);
            return path;
        }

        IEnumerable<object> source;
        if (searching)
        {
            source = library.Folders.Where(f => f.Name.Contains(query, StringComparison.OrdinalIgnoreCase)).Cast<object>()
                .Concat(library.Items.Where(b =>
                    b.ToString().Contains(query, StringComparison.OrdinalIgnoreCase)
                    || (!b.ContainsLoginInfo && b.Url.Contains(query, StringComparison.OrdinalIgnoreCase))
                    || PathOf(b.FolderId).Contains(query, StringComparison.OrdinalIgnoreCase)));
        }
        else if (_selectedScope == AllScopeId)
        {
            source = library.Folders.Cast<object>().Concat(library.Items);
        }
        else
        {
            source = library.Children(_selectedScope);
        }

        var rows = source.Select(entry => entry switch
        {
            BookmarkFolder folder => new BookmarkWorkspaceRow(folder, folder.Name,
                (folder.IsTabGroup ? "网站组 · " : "文件夹 · ") + PathOf(folder.ParentId), true),
            BookmarkItem link => new BookmarkWorkspaceRow(link, link.ToString(),
                $"{link.DisplayHost} · {PathOf(link.FolderId)}", false),
            _ => null
        }).Where(r => r != null).Cast<BookmarkWorkspaceRow>().ToArray();

        ItemsList.ItemsSource = rows;
        _firstUse = !searching && library.Folders.Count == 0 && library.Items.Count == 0;
        ManagerTools.Visibility = FolderPane.Visibility = _firstUse ? Visibility.Collapsed : Visibility.Visible;
        Grid.SetColumn(EntriesPane, _firstUse ? 0 : 1);
        Grid.SetColumnSpan(EntriesPane, _firstUse ? 2 : 1);
        BatchTools.Visibility = rows.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        ManagerEmpty.Visibility = rows.Length == 0 && InlineEditorCard.Visibility != Visibility.Visible
            ? Visibility.Visible : Visibility.Collapsed;
        AdaptSize();
        ItemsEmptyText.Text = searching ? "没有匹配的收藏或文件夹" : "此位置暂无收藏条目";
        DeleteConfirmBar.Visibility = Visibility.Collapsed;
        UpdateBatchControls();
    }

    private void UpdateBatchControls()
    {
        var selected = ItemsList.SelectedItems.OfType<BookmarkWorkspaceRow>().ToArray();
        int total = (ItemsList.ItemsSource as Array)?.Length ?? 0;
        int linkCount = selected.Count(r => r.Value is BookmarkItem b && SettingsService.IsGroupAddress(b.Url));
        SelectionSummary.Text = selected.Length > 0 ? $"已选 {selected.Length} 项" : "勾选条目进行批量操作";
        SelectAllToggleBtn.Content = total > 0 && selected.Length == total ? "取消全选" : "全选";
        SelectAllToggleBtn.IsEnabled = total > 0;
        BatchOpenBtn.IsEnabled = linkCount > 0;
        BatchMoveBtn.IsEnabled = selected.Length > 0;
        BatchGroupBtn.IsEnabled = linkCount > 0 && !_session.Temporary;
        BatchDeleteBtn.IsEnabled = selected.Length > 0;
    }

    private void ShowNotice(string text)
    {
        StatusNotice.Text = text;
        StatusNotice.Visibility = string.IsNullOrWhiteSpace(text) ? Visibility.Collapsed : Visibility.Visible;
    }

    private void FolderTree_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingTree || FolderTreeList.SelectedItem is not BookmarkFolderNode node) return;
        _selectedScope = node.Id;
        RefreshItems();
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e) => RefreshItems();
    private void ItemsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        DeleteConfirmBar.Visibility = Visibility.Collapsed;
        UpdateBatchControls();
    }

    private void ItemsList_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (ItemsList.SelectedItems.Count != 1 || ItemsList.SelectedItem is not BookmarkWorkspaceRow row) return;
        if (row.Value is BookmarkFolder folder)
        {
            _selectedScope = folder.Id;
            RefreshAll();
        }
        else if (row.Value is BookmarkItem link && SettingsService.IsGroupAddress(link.Url))
        {
            OpenLinksRequested?.Invoke([link.Url]);
            ShowNotice($"已在后台打开：{row.Title}");
        }
    }

    private void ToggleSelectAll_Click(object sender, RoutedEventArgs e)
    {
        if (ItemsList.ItemsSource is not BookmarkWorkspaceRow[] rows || rows.Length == 0) return;
        if (ItemsList.SelectedItems.Count == rows.Length) ItemsList.SelectedItems.Clear();
        else
        {
            ItemsList.SelectedItems.Clear();
            foreach (var r in rows) ItemsList.SelectedItems.Add(r);
        }
        UpdateBatchControls();
    }

    private void BatchOpen_Click(object sender, RoutedEventArgs e)
    {
        var urls = ItemsList.SelectedItems.OfType<BookmarkWorkspaceRow>()
            .Select(r => r.Value).OfType<BookmarkItem>()
            .Where(b => SettingsService.IsGroupAddress(b.Url))
            .Select(b => b.Url)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (urls.Length == 0) return;
        OpenLinksRequested?.Invoke(urls);
        ShowNotice($"已批量打开 {urls.Length} 个网页标签。");
    }

    private List<BookmarkManager.Destination> BuildDestinations(string? excludeFolderId = null)
    {
        var library = _settings.GetBookmarkLibrary();
        var list = new List<BookmarkManager.Destination> { new("", "收藏栏（根目录）") };
        foreach (var folder in library.Folders)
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
        string prefer = _selectedScope == AllScopeId ? "" : _selectedScope;
        MoveDestinationBox.SelectedItem = destinations.FirstOrDefault(d => d.Id == prefer) ?? destinations[0];
    }

    private void ConfirmBatchMove_Click(object sender, RoutedEventArgs e)
    {
        if (MoveDestinationBox.SelectedItem is not BookmarkManager.Destination dest) return;
        var entries = ItemsList.SelectedItems.OfType<BookmarkWorkspaceRow>().Select(r => r.Value).ToArray();
        BatchMoveFlyout.Hide();
        if (_settings.MoveBookmarkEntries(_session, entries, dest.Id, out int moved, out int skipped))
        {
            ShowNotice(skipped > 0 ? $"已移动 {moved} 项到「{dest.Name}」（跳过 {skipped} 项重复或同目录条目）。" : $"已移动 {moved} 项到「{dest.Name}」。");
            RefreshAll();
        }
        else ShowNotice("所选条目已在目标文件夹中或存在同名/重复冲突，未发生移动。");
    }

    private void BatchCreateGroup_Click(object sender, RoutedEventArgs e)
    {
        var links = ItemsList.SelectedItems.OfType<BookmarkWorkspaceRow>()
            .Select(r => r.Value).OfType<BookmarkItem>()
            .Where(b => SettingsService.IsGroupAddress(b.Url))
            .ToArray();
        if (links.Length == 0) return;
        PendingGroupLinks = links;
        Hide();
    }

    private void RequestBatchDelete_Click(object sender, RoutedEventArgs e)
    {
        var selected = ItemsList.SelectedItems.OfType<BookmarkWorkspaceRow>().ToArray();
        if (selected.Length == 0) return;
        int folders = selected.Count(r => r.IsFolder);
        int links = selected.Length - folders;
        DeleteConfirmText.Text = folders > 0
            ? $"确认删除所选 {selected.Length} 项（含 {folders} 个文件夹及其全部子项、{links} 条链接）？"
            : $"确认删除所选 {links} 条收藏链接？";
        DeleteConfirmBar.Visibility = Visibility.Visible;
    }

    private void CancelBatchDelete_Click(object sender, RoutedEventArgs e) => DeleteConfirmBar.Visibility = Visibility.Collapsed;

    private void ConfirmBatchDelete_Click(object sender, RoutedEventArgs e)
    {
        var entries = ItemsList.SelectedItems.OfType<BookmarkWorkspaceRow>().Select(r => r.Value).ToArray();
        DeleteConfirmBar.Visibility = Visibility.Collapsed;
        if (_settings.RemoveBookmarkEntries(_session, entries, out int links, out int folders))
        {
            ShowNotice($"已删除 {links} 条链接" + (folders > 0 ? $"与 {folders} 个文件夹。" : "。"));
            RefreshAll();
        }
    }

    private void BeginAddLink_Click(object sender, RoutedEventArgs e) => OpenInlineEditor(null, isLink: true);
    private void BeginAddFolder_Click(object sender, RoutedEventArgs e) => OpenInlineEditor(null, isLink: false);

    private void InlineEditItem_Click(object sender, RoutedEventArgs e)
    {
        if (((Button)sender).Tag is BookmarkWorkspaceRow row)
            OpenInlineEditor(row.Value, isLink: !row.IsFolder);
    }

    private void OpenInlineEditor(object? target, bool isLink)
    {
        _editingTarget = target;
        _addingLink = isLink;
        DeleteConfirmBar.Visibility = Visibility.Collapsed;
        InlineEditorTitle.Text = target == null ? (isLink ? "添加收藏链接" : "新建收藏文件夹") : (isLink ? "编辑收藏链接" : "编辑文件夹");
        EditUrlBox.Visibility = isLink ? Visibility.Visible : Visibility.Collapsed;
        var destinations = BuildDestinations(target is BookmarkFolder f ? f.Id : null);
        EditFolderBox.ItemsSource = destinations;
        string targetFolder = target switch
        {
            BookmarkItem b => b.FolderId,
            BookmarkFolder folder => folder.ParentId,
            _ => _selectedScope == AllScopeId ? "" : _selectedScope
        };
        EditFolderBox.SelectedItem = destinations.FirstOrDefault(d => d.Id == targetFolder) ?? destinations[0];
        EditNameBox.Text = target switch
        {
            BookmarkItem b => b.Title,
            BookmarkFolder folder => folder.Name,
            _ => ""
        };
        EditUrlBox.Text = target is BookmarkItem link ? link.Url : "";
        ManagerEmpty.Visibility = Visibility.Collapsed;
        InlineEditorCard.Visibility = Visibility.Visible;
        EditNameBox.Focus(FocusState.Programmatic);
    }

    private void CancelInlineEdit_Click(object sender, RoutedEventArgs e)
    {
        _editingTarget = null;
        InlineEditorCard.Visibility = Visibility.Collapsed;
        ManagerEmpty.Visibility = ItemsList.Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SaveInlineEdit_Click(object sender, RoutedEventArgs e)
    {
        string folderId = (EditFolderBox.SelectedItem as BookmarkManager.Destination)?.Id ?? "";
        string title = EditNameBox.Text.Trim();
        bool ok;
        if (_addingLink)
        {
            string url = EditUrlBox.Text.Trim();
            ok = _settings.EditBookmark(_session, _editingTarget as BookmarkItem, title, url, folderId);
            if (!ok) { ShowNotice("请检查网址是否为有效的 HTTP/HTTPS 地址，且目标文件夹内无重复链接。"); return; }
        }
        else
        {
            var existing = _editingTarget as BookmarkFolder;
            ok = _settings.EditBookmarkFolder(_session, existing?.Id, folderId, title, existing);
            if (!ok) { ShowNotice("请输入有效且不重名的文件夹名称。"); return; }
        }
        InlineEditorCard.Visibility = Visibility.Collapsed;
        ManagerEmpty.Visibility = ItemsList.Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        _editingTarget = null;
        ShowNotice("已保存更改。");
        RefreshAll();
    }

    private async void Import_Click(object sender, RoutedEventArgs e)
    {
        if (ImportRequested == null) return;
        Hide();
        await ImportRequested();
    }

    private async void Export_Click(object sender, RoutedEventArgs e)
    {
        if (ExportRequested == null) return;
        Hide();
        await ExportRequested();
    }
}

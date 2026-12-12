using System.Collections.ObjectModel;
using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using StealthWorkspace.Services;

namespace StealthWorkspace.Controls;

public sealed partial class WebsiteGroupEditor : UserControl
{
    private readonly ObservableCollection<WebsiteDraft> _sites = new();
    private IReadOnlyList<BookmarkItem> _open = [];
    private BookmarkGroupChoice[] _allBookmarks = [];
    private Func<string, ImageSource?> _icon = _ => null;
    private Func<string, bool> _nameTaken = _ => false;
    private bool _selecting;
    internal event Action? Changed;
    internal void ShowError(string message) { Feedback.Text = message; Feedback.Visibility = Visibility.Visible; }
    internal string GroupTitle => GroupName.Text.Trim();
    internal bool CanSave => GroupTitle.Length > 0 && !_nameTaken(GroupTitle) && _sites.Count > 0 &&
        _sites.All(site => site.NormalizedUrl != null);
    internal BookmarkItem[] Snapshot() => _sites.Select(s => new BookmarkItem {
        SyncId = s.SyncId, Title = s.Title, Url = s.NormalizedUrl!, CreatedAt = s.CreatedAt }).ToArray();

    public WebsiteGroupEditor() { InitializeComponent(); Sites.ItemsSource = _sites; }

    internal void SetGroup(string name, IReadOnlyList<BookmarkItem> members, IReadOnlyList<BookmarkItem> open,
        Func<string, ImageSource?> icon, Func<string, bool> nameTaken)
    {
        _open = open; _icon = icon; _nameTaken = nameTaken;
        GroupName.Text = name;
        foreach (var member in members) _sites.Add(new WebsiteDraft(member, icon(member.Url)) { SyncId = member.StableId });
        if (_sites.Count == 0) _sites.Add(new WebsiteDraft(new(), null));
        Sites.SelectedIndex = 0;
        IncludeOpen.Visibility = open.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        LoadBookmarkChoices();
        Refresh();
    }

    private void LoadBookmarkChoices()
    {
        var library = SettingsService.Instance.GetBookmarkLibrary();
        var paths = new Dictionary<string, string>(StringComparer.Ordinal);
        string FolderPath(string folderId)
        {
            if (!paths.TryGetValue(folderId, out var path)) paths[folderId] = path = library.PathName(folderId);
            return path;
        }
        var seen = new HashSet<BrowserAddress.PageKey>();
        var list = new List<BookmarkGroupChoice>();
        foreach (var item in library.Items)
        {
            if (!SettingsService.IsGroupAddress(item.Url)) continue;
            var key = BrowserAddress.PageKey.From(item.Url);
            if (!seen.Add(key)) continue;
            list.Add(new BookmarkGroupChoice(item, item.ToString(), item.DisplayHost, FolderPath(item.FolderId), false));
        }
        _allBookmarks = list.ToArray();
        PickBookmarks.IsEnabled = _allBookmarks.Length > 0;
        ToolTipService.SetToolTip(PickBookmarks, _allBookmarks.Length > 0
            ? $"从收藏夹批量选择网站（共 {_allBookmarks.Length} 个可用链接）"
            : "当前收藏夹暂无可添加的网页链接");
    }

    private void RefreshBookmarkPicker()
    {
        var existingKeys = _sites.Where(s => s.NormalizedUrl != null)
            .Select(s => BrowserAddress.PageKey.From(s.NormalizedUrl!))
            .ToHashSet();
        string query = BookmarkSearchBox.Text.Trim();
        var filtered = _allBookmarks
            .Where(b => query.Length == 0
                || b.Title.Contains(query, StringComparison.OrdinalIgnoreCase)
                || b.Host.Contains(query, StringComparison.OrdinalIgnoreCase)
                || b.FolderPath.Contains(query, StringComparison.OrdinalIgnoreCase)
                || b.Item.Url.Contains(query, StringComparison.OrdinalIgnoreCase))
            .Select(b => b with { AlreadyAdded = existingKeys.Contains(BrowserAddress.PageKey.From(b.Item.Url)) })
            .ToArray();
        BookmarkChoices.ItemsSource = filtered;
        BookmarkChoicesEmpty.Visibility = filtered.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        SelectAllBookmarksBtn.IsEnabled = filtered.Any(b => !b.AlreadyAdded);
        UpdateBookmarkSelectionSummary();
    }

    private void ToggleBookmarkPicker_Click(object sender, RoutedEventArgs e)
    {
        bool open = BookmarkPickerCard.Visibility != Visibility.Visible;
        BookmarkPickerCard.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        if (open)
        {
            LoadBookmarkChoices();
            RefreshBookmarkPicker();
            BookmarkSearchBox.Focus(FocusState.Programmatic);
        }
    }

    private void CloseBookmarkPicker_Click(object sender, RoutedEventArgs e) => BookmarkPickerCard.Visibility = Visibility.Collapsed;
    private void BookmarkSearch_Changed(object sender, TextChangedEventArgs e) => RefreshBookmarkPicker();
    private void BookmarkChoices_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateBookmarkSelectionSummary();

    private void UpdateBookmarkSelectionSummary()
    {
        var addable = BookmarkChoices.SelectedItems.OfType<BookmarkGroupChoice>().Where(c => !c.AlreadyAdded).ToArray();
        BookmarkPickedCount.Text = addable.Length > 0 ? $"已选 {addable.Length} 个新网站" : "勾选要添加的收藏网页";
        AddPickedBookmarksBtn.IsEnabled = addable.Length > 0;
        AddPickedBookmarksBtn.Content = addable.Length > 0 ? $"添加所选 ({addable.Length})" : "添加所选";
    }

    private void SelectAllBookmarks_Click(object sender, RoutedEventArgs e)
    {
        BookmarkChoices.SelectedItems.Clear();
        if (BookmarkChoices.ItemsSource is IEnumerable<BookmarkGroupChoice> items)
            foreach (var choice in items.Where(c => !c.AlreadyAdded))
                BookmarkChoices.SelectedItems.Add(choice);
        UpdateBookmarkSelectionSummary();
    }

    private void AddPickedBookmarks_Click(object sender, RoutedEventArgs e)
    {
        var picked = BookmarkChoices.SelectedItems.OfType<BookmarkGroupChoice>().Where(c => !c.AlreadyAdded).ToArray();
        if (picked.Length == 0) return;
        var known = _sites.Where(s => s.NormalizedUrl != null).Select(s => BrowserAddress.PageKey.From(s.NormalizedUrl!)).ToHashSet();
        var empty = _sites.FirstOrDefault(s => s.Address.Length == 0 && s.Title.Length == 0);
        if (empty != null) _sites.Remove(empty);
        WebsiteDraft? lastAdded = null;
        foreach (var choice in picked)
        {
            if (known.Add(BrowserAddress.PageKey.From(choice.Item.Url)))
            {
                lastAdded = new WebsiteDraft(choice.Item, _icon(choice.Item.Url));
                _sites.Add(lastAdded);
            }
        }
        BookmarkPickerCard.Visibility = Visibility.Collapsed;
        BookmarkSearchBox.Text = "";
        if (lastAdded != null) Select(lastAdded);
        else Refresh();
    }

    private void Name_Changed(object sender, TextChangedEventArgs args) { if (Feedback != null) Refresh(); }
    private void Site_Selected(object sender, SelectionChangedEventArgs args)
    {
        if (SiteAddress == null) return;
        _selecting = true;
        var site = Sites.SelectedItem as WebsiteDraft;
        SiteTitle.IsEnabled = SiteAddress.IsEnabled = site != null;
        SiteTitle.Text = site?.Title ?? "";
        SiteAddress.Text = site?.Address ?? "";
        _selecting = false;
        Refresh();
    }

    private void Site_Changed(object sender, TextChangedEventArgs args)
    {
        if (_selecting || Sites.SelectedItem is not WebsiteDraft site || SiteAddress == null) return;
        site.Edit(SiteTitle.Text.Trim(), SiteAddress.Text.Trim(), _icon);
        Refresh();
    }

    private void Refresh()
    {
        int index = Sites.SelectedIndex;
        MoveUp.IsEnabled = index > 0;
        MoveDown.IsEnabled = index >= 0 && index + 1 < _sites.Count;
        Remove.IsEnabled = index >= 0;
        PositionText.Text = index < 0 ? $"{_sites.Count} 个网站" : $"第 {index + 1} 项，共 {_sites.Count} 项";
        string hint = _nameTaken(GroupTitle) ? "此位置已有同名文件夹，请换一个组名。" :
            _sites.Count == 0 ? "请至少添加一个网站。" :
            _sites.Any(s => s.Address.Length > 0 && s.NormalizedUrl == null) ? "请输入有效的 HTTP 或 HTTPS 网址，网址中不能包含登录凭据。" : "";
        Feedback.Text = hint;
        Feedback.Visibility = hint.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        Changed?.Invoke();
    }

    private void Select(WebsiteDraft site)
    {
        Sites.SelectedItem = site;
        Sites.ScrollIntoView(site);
        Refresh();
    }

    private void Add_Click(object sender, RoutedEventArgs e)
    {
        BookmarkPickerCard.Visibility = Visibility.Collapsed;
        var site = _sites.FirstOrDefault(s => s.Address.Length == 0) ?? new WebsiteDraft(new(), null);
        if (!_sites.Contains(site)) _sites.Add(site);
        Select(site);
        SiteAddress.Focus(FocusState.Programmatic);
    }

    private void IncludeOpen_Click(object sender, RoutedEventArgs e)
    {
        var known = _sites.Where(s => s.NormalizedUrl != null).Select(s => BrowserAddress.PageKey.From(s.NormalizedUrl!)).ToHashSet();
        var empty = _sites.FirstOrDefault(s => s.Address.Length == 0 && s.Title.Length == 0);
        if (empty != null) _sites.Remove(empty);
        foreach (var tab in _open)
            if (known.Add(BrowserAddress.PageKey.From(tab.Url))) _sites.Add(new WebsiteDraft(tab, _icon(tab.Url)));
        if (Sites.SelectedIndex < 0 && _sites.Count > 0) Select(_sites[0]);
        Refresh();
    }

    private void MoveUp_Click(object sender, RoutedEventArgs e) => Move(-1);
    private void MoveDown_Click(object sender, RoutedEventArgs e) => Move(1);
    private void Move(int delta)
    {
        int index = Sites.SelectedIndex;
        if (Sites.SelectedItem is not WebsiteDraft site || index + delta < 0 || index + delta >= _sites.Count) return;
        _sites.Move(index, index + delta);
        Select(site);
    }
    private void Remove_Click(object sender, RoutedEventArgs e)
    {
        int index = Sites.SelectedIndex;
        if (index < 0) return;
        _sites.RemoveAt(index);
        if (_sites.Count > 0) Select(_sites[Math.Min(index, _sites.Count - 1)]);
        Refresh();
    }
}

public sealed record BookmarkGroupChoice(BookmarkItem Item, string Title, string Host, string FolderPath, bool AlreadyAdded)
{
    public string Subtitle => string.IsNullOrEmpty(FolderPath) ? Host : $"{Host} · {FolderPath}";
    public Visibility AlreadyAddedVisibility => AlreadyAdded ? Visibility.Visible : Visibility.Collapsed;
}

public sealed class WebsiteDraft : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    internal string? SyncId { get; init; }
    public DateTime CreatedAt { get; }
    public string Title { get; private set; }
    public string Address { get; private set; }
    public ImageSource? Icon { get; private set; }
    public string? NormalizedUrl => SettingsService.IsGroupAddress(Address) ? new Uri(Address, UriKind.Absolute).AbsoluteUri : null;
    public string Label => Title.Length > 0 ? Title : Uri.TryCreate(Address, UriKind.Absolute, out var uri) && uri.Host.Length > 0 ? uri.Host : "新网站";
    public string DisplayAddress => Address.Length > 0 ? Address : "请在下方输入网址，或从收藏夹添加";
    public string Initial => Label.Length > 0 ? Label[..1].ToUpperInvariant() : "网";
    public Visibility IconVisibility => Icon != null ? Visibility.Visible : Visibility.Collapsed;

    public WebsiteDraft(BookmarkItem item, ImageSource? icon)
    {
        CreatedAt = item.CreatedAt; Title = item.Title ?? ""; Address = item.Url ?? ""; Icon = icon;
    }

    public void Edit(string title, string address, Func<string, ImageSource?> icon)
    {
        Title = title; Address = address; Icon = icon(address);
        foreach (string name in new[] { nameof(Title), nameof(Address), nameof(DisplayAddress), nameof(Icon), nameof(IconVisibility), nameof(Label), nameof(Initial) })
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}

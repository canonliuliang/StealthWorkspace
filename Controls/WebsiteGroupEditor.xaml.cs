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
    private Func<string, ImageSource?> _icon = _ => null;
    private Func<string, bool> _nameTaken = _ => false;
    private bool _selecting;
    internal event Action? Changed;
    internal void ShowError(string message) { Feedback.Text = message; Feedback.Visibility = Visibility.Visible; }
    internal string GroupTitle => GroupName.Text.Trim();
    internal bool CanSave => GroupTitle.Length > 0 && !_nameTaken(GroupTitle) && _sites.Count > 0 &&
        _sites.All(site => site.NormalizedUrl != null);
    internal BookmarkItem[] Snapshot() => _sites.Select(s => new BookmarkItem {
        Title = s.Title, Url = s.NormalizedUrl!, CreatedAt = s.CreatedAt }).ToArray();

    public WebsiteGroupEditor() { InitializeComponent(); Sites.ItemsSource = _sites; }

    internal void SetGroup(string name, IReadOnlyList<BookmarkItem> members, IReadOnlyList<BookmarkItem> open,
        Func<string, ImageSource?> icon, Func<string, bool> nameTaken)
    {
        _open = open; _icon = icon; _nameTaken = nameTaken;
        GroupName.Text = name;
        foreach (var member in members) _sites.Add(new WebsiteDraft(member, icon(member.Url)));
        if (_sites.Count == 0) _sites.Add(new WebsiteDraft(new(), null));
        Sites.SelectedIndex = 0;
        IncludeOpen.Visibility = open.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        Refresh();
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

public sealed class WebsiteDraft : INotifyPropertyChanged
{
    internal WebsiteDraft(BookmarkItem item, ImageSource? icon)
    { Title = item.Title; Address = item.Url; CreatedAt = item.CreatedAt; Icon = icon; NormalizedUrl = Normalize(Address); }
    public event PropertyChangedEventHandler? PropertyChanged;
    public string Title { get; private set; }
    public string Address { get; private set; }
    public ImageSource? Icon { get; private set; }
    public Visibility IconVisibility => Icon == null ? Visibility.Collapsed : Visibility.Visible;
    public string Label => !string.IsNullOrWhiteSpace(Title) ? Title : NormalizedUrl is { } url ? new Uri(url).IdnHost : "新网站";
    public string Initial => Icon == null ? System.Globalization.StringInfo.GetNextTextElement(Label).ToUpperInvariant() : "";
    internal DateTime CreatedAt { get; }
    internal string? NormalizedUrl { get; private set; }
    private static string? Normalize(string address) => BrowserAddress.Resolve(address, _ => "", out bool search) is { } uri && !search &&
        SettingsService.IsGroupAddress(uri.AbsoluteUri) ? uri.AbsoluteUri : null;

    internal void Edit(string title, string address, Func<string, ImageSource?> getIcon)
    {
        if (Title == title && Address == address) return;
        if (Address != address)
        {
            NormalizedUrl = Normalize(address);
            Icon = NormalizedUrl == null ? null : getIcon(NormalizedUrl);
        }
        Title = title; Address = address;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
    }
}

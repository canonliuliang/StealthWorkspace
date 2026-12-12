using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using StealthWorkspace.Services;

namespace StealthWorkspace.Controls;

public sealed partial class WebsiteGroupShelf : UserControl
{
    internal event Action<string?, bool>? Requested;
    private BookmarkLibrary? _snapshot;
    private int _refreshQueued;

    public WebsiteGroupShelf()
    {
        InitializeComponent();
        Loaded += (_, _) => { SettingsService.Instance.SettingsChanged += SettingsChanged; Refresh(); };
        Unloaded += (_, _) =>
        {
            SettingsService.Instance.SettingsChanged -= SettingsChanged;
            _snapshot = null;
            GroupList.ItemsSource = null;
        };
    }

    internal void EnableDismiss(Action dismiss)
    {
        DismissGroups.Visibility = Visibility.Visible;
        DismissGroups.Click += (_, _) => dismiss();
    }

    internal void EnsurePopulated() => Refresh();

    private void SettingsChanged()
    {
        if (Interlocked.Exchange(ref _refreshQueued, 1) != 0) return;
        if (!DispatcherQueue.TryEnqueue(() =>
        {
            Interlocked.Exchange(ref _refreshQueued, 0);
            if (IsLoaded) Refresh();
        })) Interlocked.Exchange(ref _refreshQueued, 0);
    }

    private void Refresh()
    {
        var settings = SettingsService.Instance;
        Visibility = settings.PersonalBookmarkSession != null ? Visibility.Visible : Visibility.Collapsed;
        var library = Visibility == Visibility.Visible ? settings.GetBookmarkLibrary() : null;
        if (Equals(library, _snapshot)) return;
        _snapshot = library;
        var groups = library?.Folders.Where(group => group.IsTabGroup)
            .OrderBy(group => group.Name, StringComparer.CurrentCultureIgnoreCase)
            .Select(group =>
            {
                var sites = library.Children(group.Id).OfType<BookmarkItem>().Where(s => SettingsService.IsGroupAddress(s.Url)).ToArray();
                string summary = string.Join(" · ", sites.Take(3).Select(s => s.ToString()));
                return new WebsiteGroupRow(group.Id, group.Name, sites.Length, summary);
            }).ToArray();
        if (groups != null && GroupList.ItemsSource is WebsiteGroupRow[] current && current.SequenceEqual(groups)) return;
        GroupList.ItemsSource = groups;
        bool hasGroups = groups?.Length > 0;
        GroupList.Visibility = hasGroups ? Visibility.Visible : Visibility.Collapsed;
        EmptyGroupNotice.Visibility = hasGroups ? Visibility.Collapsed : Visibility.Visible;
    }

    private void Open_Click(object sender, RoutedEventArgs e) => Requested?.Invoke((string)((Button)sender).Tag, false);
    private void Edit_Click(object sender, RoutedEventArgs e) => Requested?.Invoke((string)((Button)sender).Tag, true);
    private void New_Click(object sender, RoutedEventArgs e) => Requested?.Invoke(null, true);
}

public sealed record WebsiteGroupRow(string Id, string Name, int Count, string Summary)
{
    public bool HasSites => Count != 0;
    public string Detail => HasSites ? $"{Count} 个网站 · {Summary}" : "尚未添加网站";
    public string OpenName => $"打开网站组 {Name}，{Count} 个网站";
    public string OpenId => "OpenSiteGroup_" + Id;
    public string EditId => "EditSiteGroup_" + Id;
    public string EditName => "编辑网站组 " + Name;
}

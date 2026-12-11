using Microsoft.UI.Xaml.Controls;
using StealthWorkspace.Controls;
using StealthWorkspace.Services;

namespace StealthWorkspace.Pages;

public sealed partial class BrowserPage
{
    private long _windowSessionGeneration;
    internal long WindowSessionGeneration => (DetachedHost?.Primary ?? this)._windowSessionGeneration;
    internal bool CanOpenBrowserWindow => _isPageLoaded && !_isUnloading && !_isBurningAll && ReferenceEquals(Frame?.Content, this) &&
        (DetachedHost == null || (DetachedHost.AcceptsNavigation && !DetachedHost.Primary._isUnloading && !DetachedHost.Primary._isBurningAll)) &&
        MainWindow.Current?.CanAccessWorkspace == true;

    internal Task<BrowserTabControl?> OpenKeyboardWindowAsync() => BrowserWindow.OpenAsync(this, null);

    internal void UpdateDetachedVisibility(bool visible) => _selectedTab?.SetTabSelected(visible && _isPageLoaded);

    internal bool HasDetachedDownloads => _downloadOwners.Count != 0 ||
        BrowserTabView.TabItems.OfType<TabViewItem>().Any(item => item.Content is BrowserTabControl { HasPendingDownloads: true });

    internal void RetireDetachedTabs()
    {
        _isUnloading = true;
        CloseTabSearch();
        var tabs = BrowserTabView.TabItems.OfType<TabViewItem>().ToArray();
        BrowserTabView.TabItems.Clear();
        _tabOpeners.Clear();
        foreach (var item in tabs)
        {
            var tab = item.Content as BrowserTabControl;
            ReleaseClosedTabItem(item);
            if (tab == null) continue;
            if (tab.HasPendingDownloads) RetainDownloadOwner(tab);
            else _ = tab.DisposeTabAsync();
        }
    }

    internal async Task ReleaseDetachedAsync()
    {
        _isUnloading = true;
        VaultService.Instance.Locked -= BrowserVaultLocked;
        CloseTabSearch();
        var tabs = BrowserTabView.TabItems.OfType<TabViewItem>().ToArray();
        var owners = _downloadOwners.Keys.ToList();
        foreach (var item in tabs)
        {
            if (item.Content is BrowserTabControl tab) owners.Add(tab);
        }
        await Task.WhenAll(owners.Select(tab => tab.DisposeTabAsync()));
        BrowserTabView.TabItems.Clear();
        foreach (var item in tabs) ReleaseClosedTabItem(item);
        _tabOpeners.Clear();
        DetachDownloadOwners();
        _bookmarkRail?.ReleaseWorkspace();
        _bookmarkRail = null;
    }
}

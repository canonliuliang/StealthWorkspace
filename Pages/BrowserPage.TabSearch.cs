using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using StealthWorkspace.Controls;
using StealthWorkspace.Models;
using StealthWorkspace.Services;
using Windows.System;

namespace StealthWorkspace.Pages;

public sealed partial class BrowserPage
{
    private bool _tabSearchOpen;
    private string? _pendingTabQuery;
    private bool _tabRefreshQueued;
    private readonly List<BrowserTabSearchItem> _tabSearchRows = new();
    private readonly FontIconSource _closedTabIcon = new() { Glyph = "\uE81C" };

    private void BrowserPage_PreviewKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key is not (VirtualKey.A or VirtualKey.J) || !_isPageLoaded || _isUnloading || _isBurningAll) return;
        bool Down(VirtualKey key) => Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(key)
            .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        if (!Down(VirtualKey.Control) || Down(VirtualKey.Menu) || Down(VirtualKey.LeftWindows) || Down(VirtualKey.RightWindows)) return;
        bool shift = Down(VirtualKey.Shift);
        if (args.Key == VirtualKey.J)
        {
            if (shift || BrowserTabView.SelectedItem is not TabViewItem { Content: BrowserTabControl tab }) return;
            args.Handled = true;
            tab.OpenDownloadsFromShortcut();
            return;
        }
        // TextBox consumes Ctrl+Shift+A as Select All before a parent accelerator.
        if (!shift) return;
        args.Handled = true;
        if (!_tabSearchOpen) TabListFlyout.ShowAt(TabSearchButton);
        else TabSearchBox.Focus(FocusState.Keyboard);
    }

    private void TabListFlyout_Opening(object sender, object args)
    {
        if (XamlRoot is { } root) TabSearchContent.Width = Math.Clamp(root.Size.Width - 48, 1, 352);
        TabGroupsButton.Visibility = SettingsService.Instance.PersonalBookmarkSession != null ? Visibility.Visible : Visibility.Collapsed;
        TabSearchScope.SelectedItem = OpenTabsSection;
        bool switching = !string.IsNullOrEmpty(_pendingTabQuery);
        TabSearchBox.Text = _pendingTabQuery ?? "";
        _pendingTabQuery = null;
        _tabSearchOpen = true;
        RefreshTabList();
        if (switching && TabSearchResults.Items.OfType<BrowserTabSearchItem>()
                .FirstOrDefault(row => !ReferenceEquals(row.Tab, BrowserTabView.SelectedItem)) is { } other)
            TabSearchResults.SelectedItem = other;
    }

    private void FindOpenTab(string query)
    {
        if (!_isPageLoaded || _isUnloading || _isBurningAll || !VaultService.Instance.IsUnlocked) return;
        if (_tabSearchOpen)
        {
            TabSearchScope.SelectedItem = OpenTabsSection;
            TabSearchBox.Text = query;
            TabSearchBox.Focus(FocusState.Keyboard);
            return;
        }
        _pendingTabQuery = query;
        TabListFlyout.ShowAt(TabSearchButton);
    }

    private void TabListFlyout_Opened(object sender, object args)
    {
        TabSearchBox.Focus(FocusState.Programmatic);
        TabSearchBox.Select(TabSearchBox.Text.Length, 0);
    }
    private void TabListFlyout_Closed(object sender, object args) => ClearTabSearch();
    private void TabSearchBox_TextChanged(object sender, TextChangedEventArgs args) { if (_tabSearchOpen) FilterTabList(); }
    private void TabSearchScope_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (!_tabSearchOpen) return;
        RefreshTabList();
    }

    private void ClearTabSearch()
    {
        _tabSearchOpen = false;
        _pendingTabQuery = null;
        TabSearchResults.ItemsSource = null;
        _tabSearchRows.Clear();
        TabSearchBox.Text = "";
    }

    private void CloseTabSearch() { TabListFlyout.Hide(); ClearTabSearch(); }

    private void ScheduleOpenTabRefresh()
    {
        if (!_tabSearchOpen || TabSearchScope.SelectedItem != OpenTabsSection || _tabRefreshQueued) return;
        _tabRefreshQueued = DispatcherQueue.TryEnqueue(() =>
        {
            _tabRefreshQueued = false;
            if (_tabSearchOpen && TabSearchScope.SelectedItem == OpenTabsSection) RefreshTabList();
        });
    }

    private void RefreshTabList()
    {
        if (TabSearchResults == null || TabSearchBox == null) return;
        _tabSearchRows.Clear();
        bool recent = TabSearchScope.SelectedItem == ClosedTabsSection;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(TabSearchResults, recent ? "最近关闭的标签页" : "打开的标签页");
        if (recent)
        {
            foreach (var closed in BrowserSessionHistory.RecentlyClosed)
                _tabSearchRows.Add(new BrowserTabSearchItem(closed, _closedTabIcon));
        }
        else
        {
            foreach (var item in BrowserTabView.TabItems.OfType<TabViewItem>())
            {
                string title = item.Header?.ToString() ?? "新标签页";
                string address = TabAddress(item);
                bool blank = string.IsNullOrEmpty(address) || address == "about:blank";
                _tabSearchRows.Add(new BrowserTabSearchItem(item, title,
                    blank ? "" : BrowserTabControl.DisplayAddress(address), item.IconSource,
                    BrowserTabView.TabItems.Count > 1 || !blank || item.Content is BrowserTabControl { HasBrowserControl: true },
                    ReferenceEquals(item, BrowserTabView.SelectedItem)));
            }
        }
        FilterTabList();
    }

    private void FilterTabList()
    {
        // Typing filters the flyout's in-memory snapshot. Reading CoreWebView2.Source
        // and constructing a native IconSource for every tab on each keystroke is costly.
        var previous = TabSearchResults.SelectedItem as BrowserTabSearchItem;
        string query = TabSearchBox.Text.Trim();
        var matches = _tabSearchRows.Where(item => item.Title.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            item.Address.Contains(query, StringComparison.OrdinalIgnoreCase)).ToArray();
        TabSearchResults.ItemsSource = matches;
        TabSearchResults.SelectedItem = matches.FirstOrDefault(item =>
            item.Tab != null && ReferenceEquals(item.Tab, previous?.Tab) || item.Closed != null && ReferenceEquals(item.Closed, previous?.Closed))
            ?? matches.FirstOrDefault(item => ReferenceEquals(item.Tab, BrowserTabView.SelectedItem)) ?? matches.FirstOrDefault();
        TabSearchEmpty.Text = query.Length == 0 && TabSearchScope.SelectedItem == ClosedTabsSection ? "本次会话还没有关闭的网页" : "没有匹配的标签页";
        UiMotion.SetVisible(TabSearchEmpty, matches.Length == 0, MotionCue.Fade);
    }

    private void TabSearchBox_KeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key == VirtualKey.Enter && TabSearchResults.SelectedItem is BrowserTabSearchItem selected)
        {
            ActivateSearchTab(selected);
            args.Handled = true;
        }
        else if (args.Key == VirtualKey.Down && TabSearchResults.SelectedIndex >= 0)
        {
            TabSearchResults.ScrollIntoView(TabSearchResults.SelectedItem);
            if (TabSearchResults.ContainerFromIndex(TabSearchResults.SelectedIndex) is ListViewItem item) item.Focus(FocusState.Keyboard);
            else TabSearchResults.Focus(FocusState.Keyboard);
            args.Handled = true;
        }
    }

    private void ActivateSearchTab(BrowserTabSearchItem item)
    {
        if (item.Closed != null) ReopenClosedTab(item.Closed);
        else if (item.Tab != null && BrowserTabView.TabItems.Contains(item.Tab)) BrowserTabView.SelectedItem = item.Tab;
        else return;
        TabListFlyout.Hide();
    }

    private void TabSearchResults_ItemClick(object sender, ItemClickEventArgs args)
    {
        if (args.ClickedItem is BrowserTabSearchItem item) ActivateSearchTab(item);
    }

    private async void CloseSearchTab_Click(object sender, RoutedEventArgs args)
    {
        if ((sender as FrameworkElement)?.DataContext is not BrowserTabSearchItem item) return;
        await CloseTabAsync(item.Tab);
    }
}

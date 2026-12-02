using System.Collections.Specialized;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using StealthWorkspace.Models;
using Windows.System;

namespace StealthWorkspace.Controls;

public sealed partial class BrowserTabControl
{
    private bool _historySearchActive;
    private bool _focusHistoryOnOpen;
    private bool _historyAfterMenuClose;

    private void PrivacyFlyout_Opened(object sender, object args)
    {
        if (PrivacySections.SelectedItem == PermissionsSection) PermissionShield.PlaySweep();
        if (!_focusHistoryOnOpen) return;
        _focusHistoryOnOpen = false;
        if (!_isDisposed && IsForegroundTab && PrivacySections.SelectedItem == HistorySection)
            HistorySearchBox.Focus(Microsoft.UI.Xaml.FocusState.Keyboard);
    }

    private void SetHistorySearchActive(bool active)
    {
        _sessionHistory.CollectionChanged -= SessionHistory_CollectionChanged;
        _historySearchActive = active && !_isDisposed && HistoryListView != null;
        if (HistorySearchBox == null || HistoryListView == null) return;
        if (!_historySearchActive)
        {
            HistoryListView.ItemsSource = null;
            HistorySearchBox.Text = "";
            return;
        }
        // Bind before observing changes so an unfiltered list has received its
        // collection update by the time we check whether it is empty.
        FilterSessionHistory();
        _sessionHistory.CollectionChanged += SessionHistory_CollectionChanged;
    }

    private void SessionHistory_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs args) => FilterSessionHistory();
    private void HistorySearchBox_TextChanged(object sender, TextChangedEventArgs args) => FilterSessionHistory();

    private void FilterSessionHistory()
    {
        if (!_historySearchActive || HistoryListView == null || HistorySearchBox == null || HistoryEmptyText == null) return;
        string query = HistorySearchBox.Text.Trim();
        HistoryListView.ItemsSource = query.Length == 0 ? _sessionHistory :
            _sessionHistory.Where(item => item.Title.Contains(query, StringComparison.OrdinalIgnoreCase)
                || item.Url.Contains(query, StringComparison.OrdinalIgnoreCase)).ToArray();
        HistoryEmptyText.Text = query.Length == 0 ? "本次还没有浏览记录" : "没有匹配的浏览记录";
        UpdateEmptyNotices();
    }

    private void HistorySearchBox_KeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key is not (VirtualKey.Enter or VirtualKey.Down) ||
            HistoryListView.Items.FirstOrDefault() is not HistorySessionItem first) return;
        if (args.Key == VirtualKey.Down)
        {
            HistoryListView.ScrollIntoView(first);
            void FocusRow()
            {
                if (_historySearchActive && HistorySearchBox.FocusState != Microsoft.UI.Xaml.FocusState.Unfocused &&
                    HistoryListView.ContainerFromItem(first) is ListViewItem row) row.Focus(Microsoft.UI.Xaml.FocusState.Keyboard);
            }
            if (HistoryListView.ContainerFromItem(first) == null) DispatcherQueue.TryEnqueue(FocusRow);
            else FocusRow();
            args.Handled = true;
            return;
        }
        args.Handled = true;
        PrivacyFlyout.Hide();
        NavigateToText(first.Url);
    }
}

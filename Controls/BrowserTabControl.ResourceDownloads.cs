using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using StealthWorkspace.Models;
using StealthWorkspace.Services;

namespace StealthWorkspace.Controls;

public sealed partial class BrowserTabControl
{
    private CancellationTokenSource? _resourceDocument;
    private string? _resourceDocumentAddress;
    private BrowserResourcePicker? _resourcePane;
    private CancellationTokenSource? _resourceWatch;
    private BrowserDownloadBatch? _toastBatch;
    private bool _batchToastUpdateQueued;
    private bool _readingPageResource;
    private readonly Dictionary<string, BrowserDownloadItem> _pendingResourceKeys = new(StringComparer.Ordinal);
    private bool HasResourceDocument => CanAccessDownloads && !_retainedForDownloads && _documentReady &&
        _hookedCore != null && TryCreateWebUri(_hookedCore.Source, out _);
    private bool CanPickPageResources => HasResourceDocument && IsLoaded && IsForegroundTab;
    private CancellationToken ResourceDocumentToken
    {
        get
        {
            if (_resourceDocument == null)
            {
                _resourceDocument = new();
                _resourceDocumentAddress = _hookedCore?.Source;
            }
            return _resourceDocument.Token;
        }
    }

    private void InvalidateResourceDocument()
    {
        CloseResourcePane();
        _resourceScanDocument = null;
        var previous = _resourceDocument;
        _resourceDocument = null;
        _resourceDocumentAddress = null;
        if (previous != null) BrowserDownloads.BatchChanges(previous.Cancel);
        previous?.Dispose();
        _pendingResourceKeys.Clear();
    }

    private static string? DownloadSite(string? address)
    {
        if (!SettingsService.Instance.Data.RememberDownloadSite || !Uri.TryCreate(address, UriKind.Absolute, out var page) ||
            page.Scheme is not ("https" or "http") || page.IdnHost.Length == 0) return null;
        return new UriBuilder(page.Scheme, page.IdnHost).Uri.AbsoluteUri;
    }

    private void PickResources_Click(object sender, RoutedEventArgs args)
    {
        if (_resourcePane != null) CloseResourcePane(restoreFocus: true);
        else OpenResourcePane();
    }

    private async Task PickResourcesAfterFlyoutAsync(Flyout source)
    {
        var token = ResourceDocumentToken;
        try
        {
            await CloseDownloadFlyoutAsync(source);
            if (!token.IsCancellationRequested) OpenResourcePane();
        }
        catch (Exception ex) { AppLog.Warn("打开网页资源面板：" + ex.GetType().Name); }
    }

    private void OpenResourcePane()
    {
        if (_resourcePane != null || !CanPickPageResources || _isBrowserFullScreen) return;
        if (SettingsService.Instance.ActiveBookmarkSession is { } bookmarks &&
            (bookmarks.RailExpanded == true || BookmarkBar.Visibility == Visibility.Visible))
        {
            // Both panes share the same edge; retire its previous owner before
            // presenting resource results. Keep focus on the resource command.
            bookmarks.RailExpanded = false;
            RefreshBookmarkBar(animate: false);
        }
        var token = ResourceDocumentToken;
        BrowserResourcePicker? pane = null;
        bool Current() => pane != null && ReferenceEquals(_resourcePane, pane) && !token.IsCancellationRequested && CanPickPageResources;
        bool Save(IReadOnlyList<BrowserPageResource> selected)
        {
            if (!Current() || selected.Count == 0) return false;
            QueuePageResources(selected);
            return true;
        }
        _resourcePane = pane = new BrowserResourcePicker((limit, ct) => DiscoverPageResourcesAsync(ct, limit: limit), Current, token,
            Save, () => CloseResourcePane(restoreFocus: true), (resource, ct) => resource.GetPreviewAsync(ct));
        UpdateResourcePaneSize();
        ResourcePaneHost.Child = _resourcePane;
        UiMotion.SetOverlayVisible(ResourcePaneHost, true, ResourcePaneCue);
        UpdateResourceWatch();
    }

    private MotionCue ResourcePaneCue => Grid.GetRow(ResourcePaneHost) == 1 ? MotionCue.FromBelow : MotionCue.Drawer;

    private void CloseResourcePane(bool restoreFocus = false)
    {
        if (ResourcePaneHost?.Child is not BrowserResourcePicker pane) return;
        _resourcePane = null;
        StopResourceWatch();
        if (restoreFocus && IsForegroundTab && IsLoaded)
        {
            // Stop scanning and return focus now. Closing the document or locking
            // the workspace can still interrupt the visual and release it immediately.
            pane.Suspend();
            ResourceButton.Focus(FocusState.Programmatic);
            UiMotion.SetOverlayVisible(ResourcePaneHost, false, ResourcePaneCue);
            _ = ReleaseResourcePaneAfterDismissalAsync(pane);
            return;
        }
        UiMotion.SetVisible(ResourcePaneHost, false);
        ResourcePaneHost.Child = null;
        pane.Release();
    }

    private async Task ReleaseResourcePaneAfterDismissalAsync(BrowserResourcePicker pane)
    {
        await UiMotion.ObserveTransitionAsync(ResourcePaneHost);
        if (_resourcePane == null && ReferenceEquals(ResourcePaneHost.Child, pane))
            ResourcePaneHost.Child = null;
        pane.Release();
    }

    private void BrowserBody_SizeChanged(object sender, SizeChangedEventArgs args)
    {
        // Keep the address field usable when the native command buttons would consume most of its row.
        bool narrow = WorkspaceTypography.Available(args.NewSize.Width) < 584;
        if (narrow != (Grid.GetRow(BrowserNavigationButtons) == 1))
        {
            BrowserToolbarLayout.RowSpacing = narrow ? 4 : 0;
            Grid.SetRow(BrowserNavigationButtons, narrow ? 1 : 0);
            Grid.SetRow(BrowserToolbarActions, narrow ? 1 : 0);
            Grid.SetColumn(AddressBarChrome, narrow ? 0 : 1);
            Grid.SetColumnSpan(AddressBarChrome, narrow ? 3 : 1);
        }
        if (args.NewSize.Width != args.PreviousSize.Width)
            FindBar.Width = Math.Clamp(args.NewSize.Width - FindBar.Margin.Left - FindBar.Margin.Right, 0, 446);
        UpdateResourcePaneSize();
    }

    private void UpdateResourcePaneSize()
    {
        if (_resourcePane == null) return;
        double width = BrowserBody.ActualWidth, height = BrowserBody.ActualHeight;
        bool below = width < 700;
        if (below != (Grid.GetRow(ResourcePaneHost) == 1))
        {
            UiMotion.Reset(ResourcePaneHost);
            Grid.SetColumn(ResourcePaneHost, below ? 0 : 1);
            Grid.SetRow(ResourcePaneHost, below ? 1 : 0);
            ResourcePaneHost.BorderThickness = below ? new(0, 1, 0, 0) : new(1, 0, 0, 0);
            if (below) ResourcePaneHost.Width = double.NaN;
            else ResourcePaneHost.Height = double.NaN;
        }
        if (below) ResourcePaneHost.Height = Math.Min(Math.Max(height * .53, 244), height * .68);
        else ResourcePaneHost.Width = Math.Clamp(width * .38, 342, 460);
    }

    private IReadOnlyList<BrowserDownloadItem> QueuePageResources(IReadOnlyList<BrowserPageResource> selection)
    {
        var records = new List<BrowserDownloadItem>(selection.Count);
        if (!CanPickPageResources) return records;
        var token = ResourceDocumentToken;
        string? site = DownloadSite(_hookedCore!.Source);
        var members = new List<BrowserDownloadItem>(selection.Count);
        BrowserDownloadBatch? batch = null;
        BrowserDownloads.BatchChanges(() =>
        {
            foreach (var resource in selection.DistinctBy(r => r.Key, StringComparer.Ordinal))
            {
                string key = resource.Key;
                if (resource.Document.Lifetime != token || resource.Document.Lifetime.IsCancellationRequested)
                {
                    var unavailable = new BrowserDownloadItem(resource.DisplayName);
                    unavailable.MarkSourceUnavailable();
                    records.Add(unavailable);
                    members.Add(unavailable);
                    continue;
                }
                if (_pendingResourceKeys.TryGetValue(key, out var existing))
                {
                    if (existing.CanRetryVault) existing.TogglePauseResume();
                    if (existing.IsPending) { members.Add(existing); continue; }
                }
                var record = new BrowserDownloadItem(resource.DisplayName);
                _pendingResourceKeys[key] = record;
                void RemoveKey(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
                {
                    if (record.IsPending || record.CanRetryVault) return;
                    if (_pendingResourceKeys.GetValueOrDefault(key) == record) _pendingResourceKeys.Remove(key);
                    record.PropertyChanged -= RemoveKey;
                }
                record.PropertyChanged += RemoveKey;
                record.QueueForVault((progress, ct) => ImportPageResourceAsync(resource, site, progress, ct), token);
                records.Add(record);
                members.Add(record);
            }
            BrowserDownloads.AddResources(records);
            batch = BrowserDownloads.AddBatch(members, reusedTasksOnly: records.Count == 0);
        });
        if (records.Count == 0 && members.Count == 1) ShowDownloadToast("\uE896", "所选资源已在收藏队列中", "打开下载列表可查看进度。");
        else NotifyResourceQueue(records, batch);
        return records;
    }

    private async Task<VaultDownloadResult> ImportPageResourceAsync(BrowserPageResource resource, string? site,
        IProgress<double> progress, CancellationToken ct)
    {
        _readingPageResource = true;
        try
        {
            ResumeBrowser();
            var opened = await OpenPageResourceAsync(resource, ct);
            await using var content = opened.Content;
            ct.ThrowIfCancellationRequested();
            var (item, duplicate) = await VaultService.Instance.ImportWebResourceAsync(content, opened.Name,
                site, progress, ct, opened.ContentLength);
            return new(item, duplicate, opened.UsedFallback, opened.IsDisplayedVersion,
                HasVersionChoice: resource.HasOriginalCandidate, HasDeclaredOriginal: resource.HasDeclaredOriginal);
        }
        finally { _readingPageResource = false; ScheduleBackgroundSleep(); }
    }

    private void NotifyResourceQueue(IReadOnlyList<BrowserDownloadItem> records, BrowserDownloadBatch? batch = null)
    {
        if (batch != null)
            ShowResourceBatchToast(batch);
        else if (records.Count == 1)
            ShowDownloadToast("\uE896", records[0].FileName, "加密收藏", records[0]);
    }

    private static async Task CloseDownloadFlyoutAsync(Flyout source)
    {
        if (!source.IsOpen) return;
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnClosed(object? sender, object args) => closed.TrySetResult();
        source.Closed += OnClosed;
        try
        {
            source.Hide();
            await closed.Task.WaitAsync(TimeSpan.FromSeconds(6));
        }
        finally { source.Closed -= OnClosed; }
    }

    private void ShowResourceBatchToast(BrowserDownloadBatch batch)
    {
        ShowDownloadToast("\uE896", "正在收藏", batch.Summary);
        _toastBatch = batch;
        batch.Changed += QueueBatchToastUpdate;
        UpdateBatchToast();
    }

    private void QueueBatchToastUpdate()
    {
        if (_batchToastUpdateQueued) return;
        _batchToastUpdateQueued = DispatcherQueue.TryEnqueue(() =>
        {
            _batchToastUpdateQueued = false;
            UpdateBatchToast();
        });
    }

    private void UpdateBatchToast()
    {
        if (_toastBatch is not { } batch) return;
        if (!batch.IsCurrent || _isDisposed)
        {
            DetachBatchToast();
            UiMotion.SetVisible(DownloadToast, false);
            return;
        }
        bool ended = batch.PendingCount == 0;
        DownloadToastTitle.Text = $"{(ended ? "本批收藏结果" : "正在收藏")} · {batch.TotalCount} 项";
        DownloadToastDesc.Text = batch.Summary;
        DownloadToastIcon.Glyph = !ended ? "\uE896" : batch.FailedCount > 0 ? "\uE7BA" : "\uE73E";
        ToastViewBatch.Visibility = batch.SavedIds.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        ToastRetryBatch.Visibility = batch.RetryableCount > 0 ? Visibility.Visible : Visibility.Collapsed;
        ToastBatchActions.Visibility = batch.SavedIds.Count > 0 || batch.RetryableCount > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void DetachBatchToast()
    {
        if (_toastBatch is not { } batch) return;
        batch.Changed -= QueueBatchToastUpdate;
        _toastBatch = null;
        ToastBatchActions.Visibility = Visibility.Collapsed;
    }

    private void ToastViewBatch_Click(object sender, RoutedEventArgs args)
    {
        if (CanAccessDownloads && IsForegroundTab) _toastBatch?.OpenInVault();
    }

    private void ToastRetryBatch_Click(object sender, RoutedEventArgs args)
    {
        if (CanAccessDownloads && IsForegroundTab) _toastBatch?.RetryFailed();
    }
}

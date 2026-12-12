using System.Collections.Specialized;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using StealthWorkspace.Models;
using StealthWorkspace.Services;

namespace StealthWorkspace.Controls;

public sealed partial class DownloadListControl : UserControl
{
    private readonly SettingsService.BookmarkSession? _workspace = SettingsService.Instance.ActiveBookmarkSession;
    private BrowserDownloadBatch? _batch;
    private bool _bound, _summaryQueued;
    private bool IsCurrent => BrowserDownloadPath.IsCurrentWorkspace(_workspace);
    internal event Action? OpenFolderRequested;
    internal event Action? PickResourcesRequested;
    internal event Action<BrowserDownloadItem>? ShowVaultItemRequested;
    internal event Action<BrowserDownloadBatch>? ShowVaultBatchRequested;
    internal Func<Task>? ClearEngineHistory { get; set; }

    public DownloadListControl()
    {
        InitializeComponent();
        if (_workspace?.Temporary == true) RetentionNote.Text = "收藏存入当前空间的媒体库。锁定后会清理本次任务和下载文件夹里的临时文件。";
        Loaded += (_, _) =>
        {
            if (!IsCurrent) { Detach(); return; }
            _bound = true;
            BatchSelector.ItemsSource = BrowserDownloads.Batches;
            BrowserDownloads.Batches.CollectionChanged -= BatchesChanged;
            BrowserDownloads.Batches.CollectionChanged += BatchesChanged;
            BrowserDownloads.Items.CollectionChanged -= DownloadsChanged;
            BrowserDownloads.Items.CollectionChanged += DownloadsChanged;
            BrowserDownloads.PendingCountChanged -= UpdateQueue;
            BrowserDownloads.PendingCountChanged += UpdateQueue;
            var latest = BrowserDownloads.Batches.FirstOrDefault();
            BatchSelector.SelectedItem = latest != null && BrowserDownloads.Items.FirstOrDefault() is { } first && latest.Contains(first) ? latest : null;
            SelectBatch(BatchSelector.SelectedItem as BrowserDownloadBatch);
            UpdateQueue();
        };
        Unloaded += (_, _) => Detach();
    }

    internal void Detach()
    {
        _bound = false;
        BrowserDownloads.Batches.CollectionChanged -= BatchesChanged;
        BrowserDownloads.Items.CollectionChanged -= DownloadsChanged;
        BrowserDownloads.PendingCountChanged -= UpdateQueue;
        if (_batch != null) _batch.Changed -= QueueBatchSummary;
        _batch = null;
        BatchSelector.SelectedIndex = -1;
        BatchSelector.ItemsSource = null;
        BatchSummary.Text = "";
        BatchPanel.Visibility = Visibility.Collapsed;
        DownloadList.ItemsSource = null;
    }

    private void BatchesChanged(object? sender, NotifyCollectionChangedEventArgs args)
    {
        // A receipt arriving from another tab must not replace the list the user is reading.
        if (_batch is { IsCurrent: false })
            BatchSelector.SelectedItem = null;
        SelectBatch(BatchSelector.SelectedItem as BrowserDownloadBatch);
    }

    private void BatchSelector_SelectionChanged(object sender, SelectionChangedEventArgs args) =>
        SelectBatch(BatchSelector.SelectedItem as BrowserDownloadBatch);

    private void SelectBatch(BrowserDownloadBatch? batch)
    {
        if (!_bound) return;
        if (batch?.IsCurrent != true) batch = null;
        if (!ReferenceEquals(_batch, batch))
        {
            if (_batch != null) _batch.Changed -= QueueBatchSummary;
            _batch = batch;
            if (_batch != null) _batch.Changed += QueueBatchSummary;
        }
        BatchPanel.Visibility = BrowserDownloads.Batches.Count > 0 && IsCurrent ? Visibility.Visible : Visibility.Collapsed;
        UiMotion.SetVisible(BatchActions, batch != null, MotionCue.FromAbove);
        AllTasksButton.Visibility = batch != null ? Visibility.Visible : Visibility.Collapsed;
        DownloadList.MaxHeight = batch != null ? 250 : 360;
        DownloadList.ItemsSource = batch != null ? batch.Members : BrowserDownloads.Items;
        UpdateBatchSummary();
        UpdateEmpty();
    }

    private void QueueBatchSummary()
    {
        if (_summaryQueued || !_bound) return;
        _summaryQueued = true;
        if (!DispatcherQueue.TryEnqueue(() => { _summaryQueued = false; UpdateBatchSummary(); }))
            _summaryQueued = false;
    }

    private void UpdateBatchSummary()
    {
        if (!_bound || _batch is not { IsCurrent: true } batch) return;
        BatchSummary.Text = batch.Summary;
        ViewBatchButton.IsEnabled = batch.SavedIds.Count > 0;
        RetryBatchButton.Visibility = batch.RetryableCount > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void AllTasks_Click(object sender, RoutedEventArgs args) => BatchSelector.SelectedItem = null;

    private void ShowBatch_Click(object sender, RoutedEventArgs args)
    {
        if (_batch is { IsCurrent: true } batch && batch.SavedIds.Count > 0) ShowVaultBatchRequested?.Invoke(batch);
    }

    private void RetryBatch_Click(object sender, RoutedEventArgs args)
    {
        if (_batch is { IsCurrent: true } batch) batch.RetryFailed();
    }

    private void DownloadsChanged(object? sender, NotifyCollectionChangedEventArgs args) { UpdateEmpty(); UpdateQueue(); }
    internal void SetPageAvailable(bool available)
    {
        ChooseResources.IsEnabled = available;
        ChooseResources.Visibility = available ? Visibility.Visible : Visibility.Collapsed;
        UpdateClearAction();
        ToolTipService.SetToolTip(ChooseResources, available ? "预览当前页面的图片、媒体与文档" : "打开网页后可选择资源");
    }
    private void UpdateQueue()
    {
        QueueButton.Content = BrowserDownloads.QueuePaused ? "继续收藏队列" : "暂停收藏队列";
        ToolTipService.SetToolTip(QueueButton, BrowserDownloads.QueuePaused ? "继续处理等待中的收藏" : "当前收藏完成后暂停后续收藏");
        QueueButton.Visibility = BrowserDownloads.QueuePaused || BrowserDownloads.Items.Any(i => i.IsVaultPending)
            ? Visibility.Visible : Visibility.Collapsed;
    }
    private void ChooseResources_Click(object sender, RoutedEventArgs args) { if (IsCurrent) PickResourcesRequested?.Invoke(); }
    private void ToggleQueue_Click(object sender, RoutedEventArgs args) { if (IsCurrent) BrowserDownloads.ToggleQueuePause(); }
    private void ShowVault_Click(object sender, RoutedEventArgs args) => Apply(sender, item => ShowVaultItemRequested?.Invoke(item));
    private void UpdateClearAction()
    {
        // An active WebView may still hold native download records after the UI list is empty.
        ClearTasks.Visibility = ChooseResources.IsEnabled || BrowserDownloads.Items.Count > 0
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateEmpty()
    {
        UpdateClearAction();
        bool empty = (_batch?.TotalCount ?? BrowserDownloads.Items.Count) == 0;
        EmptyText.Text = _batch == null ? "本次会话暂无下载" : "此批次暂无任务";
        DownloadList.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
        RetentionNote.Visibility = empty && _workspace?.Temporary != true ? Visibility.Collapsed : Visibility.Visible;
        UiMotion.SetVisible(EmptyState, empty, MotionCue.Fade);
    }
    private async void ClearFinished_Click(object sender, RoutedEventArgs args)
    {
        if (!IsCurrent) return;
        BrowserDownloads.ClearFinished();
        try { if (ClearEngineHistory != null) await ClearEngineHistory(); }
        catch (Exception ex)
        {
            if (IsCurrent) ShowFailure("任务列表已清理，浏览器内核记录将在结束会话时再次清理。", ex);
        }
    }
    private void PauseResume_Click(object sender, RoutedEventArgs args) => Apply(sender, item => item.TogglePauseResume());
    private void Cancel_Click(object sender, RoutedEventArgs args) => Apply(sender, item => item.Cancel());
    private async void StoreDownload_Click(object sender, RoutedEventArgs args)
    {
        if (IsCurrent && (sender as FrameworkElement)?.DataContext is BrowserDownloadItem item &&
            BrowserDownloads.Items.Contains(item)) await item.StoreInVaultAsync();
    }

    private void Apply(object sender, Action<BrowserDownloadItem> action)
    {
        if (!IsCurrent || (sender as FrameworkElement)?.DataContext is not BrowserDownloadItem item ||
            (!BrowserDownloads.Items.Contains(item) && _batch?.Contains(item) != true)) return;
        try { action(item); ActionError.IsOpen = false; }
        catch (Exception ex) { ShowFailure("暂时无法更改下载状态，请重试。", ex); }
    }

    private void ShowFile_Click(object sender, RoutedEventArgs args)
    {
        if (!IsCurrent || (sender as FrameworkElement)?.DataContext is not BrowserDownloadItem item || !BrowserDownloads.Items.Contains(item)) return;
        try
        {
            BrowserDownloadFolders.SelectFile(item.FilePath);
            ActionError.IsOpen = false;
        }
        catch (Exception ex) { ShowFailure("无法定位文件，可能已被移动或清理。", ex); }
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs args)
    {
        if (SmokeTest.BrowserAudit) SmokeTest.Report($"downloads folder button: current={IsCurrent}, owner={OpenFolderRequested != null}");
        if (!IsCurrent) return;
        OpenFolderRequested?.Invoke();
    }

    private void ShowFailure(string message, Exception ex)
    {
        ActionError.Message = message;
        UiMotion.Open(ActionError);
        AppLog.Warn("Download list action: " + ex.GetType().Name);
    }
}

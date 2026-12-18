using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using StealthWorkspace.Services;

namespace StealthWorkspace.Pages;

public sealed partial class CleanupScope(string title, IEnumerable<CleanerItem> items) : ObservableCollection<CleanerItem>(items)
{
    public string Title { get; } = title;
}

public sealed partial class CleanerPage : Page
{
    private enum CleanupImpact { TemporaryFiles, ActivityRecords, PersonalFiles }

    private bool _isBusy;
    private bool _isPageLoaded;
    private string _activeGroupFilter = "";
    private CancellationTokenSource? _operation;

    public ObservableCollection<CleanerItem> Items { get; } = new();
    private IEnumerable<CleanerItem> VisibleItems => Items.Where(item =>
        _activeGroupFilter.Length == 0 || item.GroupName == _activeGroupFilter);

    public CleanerPage()
    {
        InitializeComponent();
        CleanerListView.ContainerContentChanging += (_, args) =>
        {
            if (!args.InRecycleQueue) args.ItemContainer.IsEnabled = !_isBusy;
        };
        Loaded += CleanerPage_Loaded;
        Unloaded += CleanerPage_Unloaded;
    }

    private async void CleanerPage_Loaded(object sender, RoutedEventArgs e)
    {
        try
        {
            _isPageLoaded = true;
            bool restricted = CleanerAccess.IsRestricted;
            AccessPanel.Visibility = restricted ? Visibility.Visible : Visibility.Collapsed;
            AccessBadgeText.Text = restricted ? "受限低权限" : "标准桌面权限";
            AccessBadgeIcon.Glyph = restricted ? "\uE7BA" : "\uE72E";

            if (Items.Count > 0)
            {
                RefreshVisibleItems();
                return;
            }

            foreach (CleanerItem category in CleanerService.Instance.GetDefaultCategories())
            {
                if (category.Category == CleanerCategory.ThumbnailCache)
                    RestartExplorerCheck.IsEnabled = category.CanClean;
                category.PropertyChanged += (_, args) =>
                {
                    if (args.PropertyName == nameof(CleanerItem.IsSelected) || string.IsNullOrEmpty(args.PropertyName))
                        UpdateCleanAction();
                };
                Items.Add(category);
            }

            RefreshVisibleItems();
            await ScanAllAsync();
        }
        catch (Exception ex)
        {
            AppLog.Error("初始化清理页面失败", ex);
            ShowOperationError("初始化失败", "清理页面初始化过程中发生错误，请重新打开页面。");
        }
    }

    private void CleanerPage_Unloaded(object sender, RoutedEventArgs e)
    {
        _isPageLoaded = false;
        CancelOperation();
    }

    internal void CancelOperation() => _operation?.Cancel();

    private void CancelBtn_Click(object sender, RoutedEventArgs e) => CancelOperation();

    private void GroupFilterBar_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        _activeGroupFilter = (sender.SelectedItem as SelectorBarItem)?.Tag?.ToString() ?? "";
        // The selector is inside the list header. Keep it anchored during filtering.
        if (_isPageLoaded) RefreshVisibleItems();
    }

    private void RefreshVisibleItems()
    {
        CleanupGroups.Source = VisibleItems.GroupBy(item => ImpactFor(item.Category))
            .OrderBy(group => group.Key)
            .Select(group => new CleanupScope(group.Key switch
            {
                CleanupImpact.TemporaryFiles => "临时文件与缓存",
                CleanupImpact.ActivityRecords => "历史记录与诊断数据",
                _ => "永久删除文件"
            }, group)).ToList();
    }

    private static CleanupImpact ImpactFor(CleanerCategory category) => category switch
    {
        CleanerCategory.RecycleBin or CleanerCategory.IsolatedDownloads => CleanupImpact.PersonalFiles,
        CleanerCategory.RecentAndJumpList or CleanerCategory.ExplorerSearchAndRunHistory or
        CleanerCategory.MediaAndRemoteHistory or CleanerCategory.PowerShellHistory or
        CleanerCategory.Clipboard or CleanerCategory.CrashDumpsAndWer or
        CleanerCategory.StaleWorkspaceSessions => CleanupImpact.ActivityRecords,
        _ => CleanupImpact.TemporaryFiles
    };

    private void ScopeHeader_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (ScopeActions == null) return;
        bool narrow = WorkspaceTypography.Available(e.NewSize.Width) < 400;
        Grid.SetRow(ScopeActions, narrow ? 1 : 0);
        Grid.SetColumn(ScopeActions, narrow ? 0 : 1);
        Grid.SetColumnSpan(ScopeActions, narrow ? 2 : 1);
    }

    private void ImpactOption_Changed(object sender, RoutedEventArgs e)
    {
        if (_isPageLoaded) UpdateCleanAction();
    }

    private CleanerOptions BuildOptions()
    {
        return new CleanerOptions
        {
            RestartExplorerForThumbnails = RestartExplorerCheck.IsChecked ?? false,
            DeepCleanTemp = DeepTempCheck.IsChecked ?? false,
            SecureShredFiles = SecureShredCheck.IsChecked ?? false
        };
    }

    private async void ScanBtn_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await ScanAllAsync();
        }
        catch (Exception ex)
        {
            AppLog.Error("扫描按钮处理失败", ex);
            ShowOperationError("扫描失败", "扫描过程中发生错误，请稍后重试（详情见诊断日志）。");
        }
    }

    private async void DeepTempCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (!_isPageLoaded || _isBusy || Items.Count == 0) return;
        UpdateCleanAction();
        await ScanAllAsync();
    }

    private void PresetRecommendedBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;
        GroupFilterBar.SelectedItem = FilterAll;
        ApplySelection(item => item.Category is
            CleanerCategory.TempFiles or CleanerCategory.ThumbnailCache or
            CleanerCategory.DirectXShaderCache or CleanerCategory.WinInetCache or
            CleanerCategory.CrashDumpsAndWer or CleanerCategory.StaleWorkspaceSessions
            && (item.DetectedCount > 0 || item.DetectedSizeBytes > 0));
        if (!Items.Any(i => i.IsSelected))
            ApplySelection(item => item.Category == CleanerCategory.TempFiles);
    }

    private void PresetPrivacyBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;
        GroupFilterBar.SelectedItem = FilterAll;
        ApplySelection(item => item.Category is
            CleanerCategory.RecentAndJumpList or CleanerCategory.ExplorerSearchAndRunHistory or
            CleanerCategory.MediaAndRemoteHistory or CleanerCategory.ThumbnailCache or
            CleanerCategory.Clipboard or CleanerCategory.DnsCache or
            CleanerCategory.StaleWorkspaceSessions);
    }

    private void SelectAllBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;
        var scope = VisibleItems.ToHashSet();
        foreach (CleanerItem item in Items)
            if (scope.Contains(item)) item.IsSelected = item.CanClean;
    }

    private void DeselectAllBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;
        ApplySelection(_ => false);
    }

    private void ApplySelection(Func<CleanerItem, bool> predicate)
    {
        foreach (CleanerItem item in Items)
            item.IsSelected = item.CanClean && predicate(item);
        UpdateCleanAction();
    }

    private async void DetailsBtn_Click(object sender, RoutedEventArgs e)
    {
        if (!_isPageLoaded || this.XamlRoot is null) return;
        if (sender is not Button { Tag: CleanerItem item } || !item.HasDetails) return;

        var allEntries = item.PreviewEntries.ToList();
        var filtered = new ObservableCollection<string>(allEntries);
        var list = new ListView
        {
            ItemsSource = filtered,
            SelectionMode = ListViewSelectionMode.None,
            MaxHeight = 320,
            ItemTemplate = (DataTemplate)Resources["ScanPathTemplate"]
        };

        var searchBox = new TextBox
        {
            Style = (Style)Application.Current.Resources["PanelSearchStyle"],
            PlaceholderText = "筛选路径或条目名称",
            Margin = new Thickness(0, 0, 0, 4)
        };
        var noMatches = new TextBlock
        {
            Text = "没有匹配的条目",
            Style = (Style)Application.Current.Resources["EmptyMessageStyle"],
            Margin = new Thickness(0, 16, 0, 16),
            Visibility = Visibility.Collapsed
        };
        searchBox.TextChanged += (_, _) =>
        {
            string q = searchBox.Text.Trim();
            filtered.Clear();
            foreach (string entry in allEntries)
                if (q.Length == 0 || entry.Contains(q, StringComparison.OrdinalIgnoreCase))
                    filtered.Add(entry);
            list.Visibility = filtered.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            noMatches.Visibility = filtered.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        };

        var content = new StackPanel { Spacing = 8, Width = Math.Clamp(XamlRoot.Size.Width - 96, 260, 532) };
        content.Children.Add(new TextBlock
        {
            Text = item.IsSizeKnown
                ? $"共发现 {item.DetectedCount} 项（约 {CleanerService.FormatSize(item.DetectedSizeBytes)}），以下为前 {allEntries.Count} 条样本："
                : $"共发现 {item.DetectedCount} 条记录，以下为前 {allEntries.Count} 条样本：",
            TextWrapping = TextWrapping.Wrap,
            Style = (Style)Application.Current.Resources["StealthCaptionStyle"]
        });
        content.Children.Add(searchBox);
        content.Children.Add(list);
        content.Children.Add(noMatches);

        var dialog = WorkspaceDialogs.Details(XamlRoot, $"{item.Name} · 扫描明细", content);
        dialog.Resources["ContentDialogMaxWidth"] = 640d;

        try { await WorkspaceDialogs.ShowAsync(dialog); }
        catch (Exception ex) { AppLog.Warn("显示清理明细对话框失败", ex); }
    }

    private async void SingleCleanBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy || !_isPageLoaded || !VaultService.Instance.IsUnlocked) return;
        if (sender is not Button { Tag: CleanerItem target } || !target.CanClean) return;
        var clone = new CleanerItem
        {
            Category = target.Category,
            GroupName = target.GroupName,
            IconGlyph = target.IconGlyph,
            Name = target.Name,
            Description = target.Description,
            IsSelected = true,
            Status = target.Status,
            DetectedCount = target.DetectedCount,
            DetectedSizeBytes = target.DetectedSizeBytes,
            IsSizeKnown = target.IsSizeKnown,
            PreviewEntries = target.PreviewEntries
        };
        await ExecuteCleanAsync([clone]);
    }

    private async void CleanBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy || !_isPageLoaded || !VaultService.Instance.IsUnlocked) return;
        List<CleanerItem> selected = Items.Where(item => item.CanClean && item.IsSelected).ToList();
        if (selected.Count == 0)
        {
            ShowOperationWarning("未选择清理项", "请先勾选至少一个需要清理的类别。");
            return;
        }
        await ExecuteCleanAsync(selected);
    }

    private async Task ExecuteCleanAsync(List<CleanerItem> selected)
    {
        CleanerOptions options = BuildOptions();
        using var operation = new CancellationTokenSource();
        _operation = operation;
        SetBusy(true, showProgress: false);
        MainWindow.Current?.SetPageNavigationBlocked(this, true);
        HideInfoBar();

        try
        {
            selected = await CleanerService.Instance.ScanAsync(selected, options: options, cancellationToken: operation.Token);
            if (!_isPageLoaded || !VaultService.Instance.IsUnlocked) return;
            long bytesBefore = selected.Where(i => i.IsSizeKnown).Sum(i => i.DetectedSizeBytes);

            bool confirmed = await ShowCleanConfirmationAsync(selected, options);
            if (!confirmed || operation.IsCancellationRequested)
            {
                if (_isPageLoaded) SummaryText.Text = "已取消清理，未对系统做任何改动。";
                return;
            }

            if (!_isPageLoaded || !VaultService.Instance.IsUnlocked) return;

            bool touchesDownloads = selected.Any(item => item.Category == CleanerCategory.IsolatedDownloads);
            using var downloadWork = touchesDownloads ? VaultWork.TryBegin("清理下载文件") : null;
            if (touchesDownloads && downloadWork == null)
            {
                ShowOperationWarning("保险箱任务进行中", "请在当前任务结束后再清理下载文件。");
                return;
            }
            OpProgressRing.IsActive = true;
            OpProgressBar.Visibility = Visibility.Visible;
            var progress = CreateProgress(operation.Token);
            SummaryText.Text = "正在执行清理…";

            List<CleanerItem> cleanResults = await CleanerService.Instance.CleanAsync(selected, options, progress, operation.Token);
            if (!_isPageLoaded) return;

            long bytesAfter = cleanResults.Where(i => i.IsSizeKnown).Sum(i => i.DetectedSizeBytes);
            long freedBytes = Math.Max(0, bytesBefore - bytesAfter);
            string cleanSummary = BuildCleanSummary(cleanResults);
            if (freedBytes > 0) cleanSummary = $"已释放 {CleanerService.FormatSize(freedBytes)} · " + cleanSummary;

            Dictionary<CleanerCategory, CleanerItem> cleanedByCategory = cleanResults
                .Where(item => item.IsSelected)
                .ToDictionary(item => item.Category);

            foreach (CleanerItem existing in Items)
            {
                if (cleanedByCategory.TryGetValue(existing.Category, out CleanerItem? cleaned))
                    existing.ApplyScanResult(cleaned);
            }

            bool hasFailure = cleanResults.Any(r => r.IsSelected && r.Outcome == CleanOutcome.Failed);
            bool hasSkipped = cleanResults.Any(r => r.IsSelected && r.Outcome == CleanOutcome.Skipped);
            UpdateStatsBadge(Items.ToList());
            SummaryText.Text = freedBytes > 0
                ? $"本次共释放 {CleanerService.FormatSize(freedBytes)}，可在下方查看各类别明细。"
                : "可以在类别列表中查看各项处理结果。";
            if (hasFailure)
                ShowInfoBar(InfoBarSeverity.Warning, "部分清理未完成", cleanSummary);
            else if (hasSkipped)
                ShowInfoBar(InfoBarSeverity.Informational, "部分项目已保留", cleanSummary);
            else
            {
                bool noWork = cleanResults.Where(item => item.IsSelected).All(item => item.Outcome == CleanOutcome.NothingToClean);
                ShowInfoBar(noWork ? InfoBarSeverity.Informational : InfoBarSeverity.Success,
                    noWork ? "所选类别没有待清理的项目" : "清理已完成", noWork ? string.Empty : cleanSummary);
            }
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested)
        {
            if (_isPageLoaded) SummaryText.Text = "清理已停止。已完成的清理仍然生效，可重新扫描查看剩余项目。";
        }
        catch (Exception ex)
        {
            AppLog.Error("执行清理失败", ex);
            ShowOperationError("清理失败", "清理过程中发生错误，部分项目可能未完成（详情见诊断日志）。");
        }
        finally
        {
            _operation = null;
            MainWindow.Current?.SetPageNavigationBlocked(this, false);
            SetBusy(false);
        }
    }

    private async Task ScanAllAsync()
    {
        if (_isBusy || !_isPageLoaded) return;

        using var operation = new CancellationTokenSource();
        _operation = operation;
        SetBusy(true);
        HideInfoBar();
        SummaryText.Text = "正在扫描可清理的缓存与系统记录…";

        try
        {
            CleanerOptions options = BuildOptions();
            var progress = CreateProgress(operation.Token);
            List<CleanerItem> results = await CleanerService.Instance.ScanAsync(Items.ToList(), progress, options, operation.Token);
            if (!_isPageLoaded) return;

            ApplyResults(results);
            UpdateStatsBadge(results);
            SummaryText.Text = BuildScanSummary(results);
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested)
        {
            if (_isPageLoaded) SummaryText.Text = "扫描已停止，可重新扫描。";
        }
        catch (Exception ex)
        {
            AppLog.Error("扫描系统痕迹失败", ex);
            ShowOperationError("扫描失败", "扫描过程中发生错误，请稍后重试（详情见诊断日志）。");
        }
        finally
        {
            _operation = null;
            SetBusy(false);
        }
    }

    private async Task<bool> ShowCleanConfirmationAsync(IReadOnlyList<CleanerItem> selected, CleanerOptions options)
    {
        if (!_isPageLoaded || this.XamlRoot is null) return false;

        var content = new StackPanel { Spacing = 8 };
        content.Children.Add(new TextBlock
        {
            Text = $"即将清理以下 {selected.Count} 个类别，操作不可撤销：",
            TextWrapping = TextWrapping.Wrap
        });

        foreach (CleanerItem item in selected)
        {
            content.Children.Add(new TextBlock
            {
                Text = $"• {item.Name}{DescribePending(item)}",
                TextWrapping = TextWrapping.Wrap
            });
        }

        if (selected.Any(i => i.Category == CleanerCategory.ThumbnailCache))
        {
            content.Children.Add(new TextBlock
            {
                Text = options.RestartExplorerForThumbnails
                    ? "提示：为解锁缩略图文件，将短暂结束资源管理器进程，清理完成后自动重启。"
                    : "提示：未勾选“允许短暂重启资源管理器”，正被占用的缩略图文件会被跳过。",
                TextWrapping = TextWrapping.Wrap
            });
        }

        if (selected.Any(i => i.Category == CleanerCategory.RecycleBin))
        {
            content.Children.Add(new TextBlock
            {
                Text = "注意：Windows 回收站中的文件将被永久清空，无法从回收站还原。",
                TextWrapping = TextWrapping.Wrap
            });
        }

        if (selected.Any(i => i.Category == CleanerCategory.TempFiles))
        {
            content.Children.Add(new TextBlock
            {
                Text = options.DeepCleanTemp
                    ? "提示：已开启深度 %TEMP% 模式，将清理包括 24 小时内生成的文件与非空子目录（自动避开当前运行中的浏览器沙箱）。"
                    : "提示：仅清理 %TEMP% 根目录中最后修改时间早于 24 小时的文件。",
                TextWrapping = TextWrapping.Wrap
            });
        }

        if (selected.Any(i => i.Category == CleanerCategory.PowerShellHistory))
        {
            content.Children.Add(new TextBlock
            {
                Text = "注意：PowerShell 历史命令文件将被清空，无法恢复之前的终端输入历史。",
                TextWrapping = TextWrapping.Wrap
            });
        }

        if (selected.Any(i => i.Category == CleanerCategory.IsolatedDownloads))
        {
            content.Children.Add(new TextBlock
            {
                Text = "注意：已勾选“工作台沙箱隔离下载文件”，沙箱内保存的下载文件将被永久删除。",
                TextWrapping = TextWrapping.Wrap
            });
        }

        if (options.SecureShredFiles)
        {
            content.Children.Add(new TextBlock
            {
                Text = "提示：已启用安全覆写粉碎，删除文件前将执行多轮覆写，耗时可能增加。",
                TextWrapping = TextWrapping.Wrap
            });
        }

        var dialog = new ContentDialog
        {
            XamlRoot = this.XamlRoot,
            Title = "确认清理所选数据？",
            Content = content,
            PrimaryButtonText = "确认清理",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close
        };

        try
        {
            ContentDialogResult result = await WorkspaceDialogs.ShowAsync(dialog);
            return result == ContentDialogResult.Primary;
        }
        catch (Exception ex)
        {
            AppLog.Error("显示清理确认对话框失败", ex);
            ShowOperationError("无法确认清理", "确认对话框未能显示，已取消本次清理。");
            return false;
        }
    }

    private IProgress<string> CreateProgress(CancellationToken token) => new Progress<string>(message =>
    {
        if (_operation?.Token != token || token.IsCancellationRequested || !_isPageLoaded || !OpProgressRing.IsActive) return;
        SummaryText.Text = message;
    });

    private void SetBusy(bool busy, bool showProgress = true)
    {
        _isBusy = busy;
        ScanBtn.IsEnabled = !busy;
        ScanBtn.Visibility = busy ? Visibility.Collapsed : Visibility.Visible;
        CancelBtn.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        CleanBtn.Visibility = busy ? Visibility.Collapsed : Visibility.Visible;
        UpdateCleanAction();
        PresetRecommendedBtn.IsEnabled = !busy;
        PresetPrivacyBtn.IsEnabled = !busy;
        SelectAllBtn.IsEnabled = !busy;
        DeselectAllBtn.IsEnabled = !busy;
        GroupFilterBar.IsEnabled = !busy;
        RestartExplorerCheck.IsEnabled = !busy && !CleanerAccess.IsRestricted && !AppPaths.HasDataRootOverride;
        DeepTempCheck.IsEnabled = !busy;
        SecureShredCheck.IsEnabled = !busy;
        foreach (var item in Items)
            if (CleanerListView.ContainerFromItem(item) is ListViewItem container) container.IsEnabled = !busy;
        OpProgressRing.IsActive = busy && showProgress;
        OpProgressBar.Visibility = busy && showProgress ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateCleanAction()
    {
        var selected = Items.Where(item => item.CanClean && item.IsSelected).ToList();
        CleanBtn.IsEnabled = !_isBusy && selected.Count > 0;

        long selectedBytes = selected.Where(i => i.IsSizeKnown).Sum(i => i.DetectedSizeBytes);
        SelectedSummaryText.Text = selected.Count == 0
            ? "未勾选任何清理类别"
            : selectedBytes > 0
                ? $"已勾选 {selected.Count} 个类别 · 预计释放 {CleanerService.FormatSize(selectedBytes)}"
                : $"已勾选 {selected.Count} 个类别";
        var effects = new List<string>();
        if (selected.Any(i => i.Category == CleanerCategory.IsolatedDownloads)) effects.Add("永久删除下载文件");
        if (selected.Any(i => i.Category == CleanerCategory.RecycleBin)) effects.Add("清空回收站");
        if (DeepTempCheck.IsChecked == true && selected.Any(i => i.Category == CleanerCategory.TempFiles)) effects.Add("包括近期临时文件");
        if (RestartExplorerCheck.IsChecked == true && selected.Any(i => i.Category == CleanerCategory.ThumbnailCache)) effects.Add("重启资源管理器");
        if (SecureShredCheck.IsChecked == true && selected.Count > 0) effects.Add("已启用删除前覆写");
        SelectionImpact.Text = string.Join(" · ", effects);
        SelectionImpact.Visibility = effects.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void OpenStorage_Click(object sender, RoutedEventArgs e)
    {
        bool opened = false;
        try { opened = await Windows.System.Launcher.LaunchUriAsync(new Uri("ms-settings:storagesense")); }
        catch (Exception ex) { AppLog.Warn("打开 Windows 存储设置失败", ex); }
        if (!opened && _isPageLoaded)
            ShowOperationWarning("Windows 存储设置未打开", "请在 Windows 设置中打开「系统 → 存储 → 临时文件」。");
    }

    private void ApplyResults(IReadOnlyList<CleanerItem> results)
    {
        for (int i = 0; i < results.Count; i++)
            Items[i].ApplyScanResult(results[i]);
    }

    private void UpdateStatsBadge(IReadOnlyList<CleanerItem> results)
    {
        int totalCount = results.Sum(r => r.DetectedCount);
        long totalBytes = results.Where(r => r.IsSizeKnown).Sum(r => r.DetectedSizeBytes);

        ReclaimableSizeText.Text = CleanerService.FormatSize(totalBytes);
        string label = totalCount > 0 ? $"已发现 {totalCount} 项" : "已统计 0 项";
        if (StatsBadgeText.Text != label)
        {
            StatsBadgeText.Text = label;
            UiMotion.Reveal(StatsBadgeText, MotionCue.Fade);
        }
        UpdateCleanAction();
    }

    private void HideInfoBar() => StatusInfoBar.IsOpen = false;

    private void ShowInfoBar(InfoBarSeverity severity, string title, string message)
    {
        if (!_isPageLoaded) return;
        StatusInfoBar.Severity = severity;
        StatusInfoBar.Title = title;
        StatusInfoBar.Message = message;
        UiMotion.Open(StatusInfoBar);
    }

    private void ShowOperationWarning(string title, string message)
    {
        if (!_isPageLoaded) return;
        SummaryText.Text = message;
        ShowInfoBar(InfoBarSeverity.Warning, title, message);
    }

    private void ShowOperationError(string title, string message)
    {
        if (!_isPageLoaded) return;
        SummaryText.Text = message;
        ShowInfoBar(InfoBarSeverity.Error, title, message);
    }

    private static string BuildScanSummary(IReadOnlyList<CleanerItem> results)
    {
        int count = results.Where(item => item.CanClean).Sum(item => item.DetectedCount);
        long bytes = results.Where(item => item.CanClean && item.IsSizeKnown).Sum(item => item.DetectedSizeBytes);
        bool partial = results.Any(item => item.CanClean && item.Outcome is CleanOutcome.Failed or CleanOutcome.Skipped);
        if (partial) return $"已统计 {count} 项（约 {CleanerService.FormatSize(bytes)}）。部分内容受限或正被占用，各类别中已说明原因。";
        return count == 0 ? "可扫描的类别中未发现待处理文件或记录。" :
            $"已统计 {count} 项（可释放约 {CleanerService.FormatSize(bytes)}）。可点击「推荐清理」或「隐私痕迹」快速勾选。";
    }

    internal static string BuildCleanSummary(IReadOnlyList<CleanerItem> results)
    {
        var selected = results.Where(r => r.IsSelected).ToList();
        if (selected.Count == 0) return "未选择类别。";
        var parts = new List<string>();
        foreach (var (state, label) in new[] {
            (CleanOutcome.Complete, "完成"), (CleanOutcome.NothingToClean, "无需处理"),
            (CleanOutcome.Skipped, "有保留"), (CleanOutcome.Failed, "未完成") })
        {
            int count = selected.Count(item => item.Outcome == state);
            if (count > 0) parts.Add($"{label} {count} 类");
        }
        return string.Join(" · ", parts);
    }

    private static string DescribePending(CleanerItem item)
    {
        return item.Category switch
        {
            CleanerCategory.Clipboard => "（将立即清空）",
            CleanerCategory.DnsCache => "（将调用系统接口刷新）",
            _ => item.DetectedCount > 0
                ? (item.IsSizeKnown
                    ? $"（{item.DetectedCount} 项，{CleanerService.FormatSize(item.DetectedSizeBytes)}）"
                    : $"（{item.DetectedCount} 条记录）")
                : "（当前未发现待清理项）"
        };
    }
}

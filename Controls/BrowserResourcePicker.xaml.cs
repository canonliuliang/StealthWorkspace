using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using StealthWorkspace.Models;
using StealthWorkspace.Services;
using Windows.System;

namespace StealthWorkspace.Controls;

public sealed class BrowserResourceTile : INotifyPropertyChanged
{
    internal BrowserPageResource Resource { get; private set; }
    internal bool OnPage { get; private set; } = true;
    internal string Format { get; private set; } = "";
    internal bool HasSize => Resource.Width > 0 && Resource.Height > 0;
    internal long Area => (long)Resource.Width * Resource.Height;
    internal int AddressCost => Resource.Addresses.Sum(url => url.Length) + (Resource.LoadedImage?.Length ?? 0);
    internal bool IsSmallImage => Resource.Kind == BrowserResourceKind.Image && !Resource.HasOriginalCandidate &&
        Resource.Width is > 0 and < 128 && Resource.Height is > 0 and < 128;

    public string Name => Resource.DisplayName;
    public string Detail { get; private set; } = "";
    public string Glyph { get; private set; } = "";
    public string OriginalLabel { get; private set; } = "";
    public string AccessibleName { get; private set; } = "";
    public string PreviewName => "预览 " + Name;
    public override string ToString() => AccessibleName;
    public Visibility OriginalHintVisibility => OriginalLabel.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    public Visibility ImageVisibility => Resource.Kind == BrowserResourceKind.Image ? Visibility.Visible : Visibility.Collapsed;
    public event PropertyChangedEventHandler? PropertyChanged;

    internal BrowserResourceTile(BrowserPageResource resource)
    {
        Resource = resource;
        Update(resource, true);
    }

    internal void Update(BrowserPageResource resource, bool onPage)
    {
        string oldLabel = AccessibleName;
        Resource = resource;
        OnPage = onPage;
        (string kind, Glyph) = resource.Kind switch
        {
            BrowserResourceKind.Image => ("图片", "\uEB9F"), BrowserResourceKind.Video => ("视频", "\uE714"),
            BrowserResourceKind.Audio => ("音频", "\uE8D6"), _ => ("文件", "\uE8A5")
        };
        string ext = Path.GetExtension(Name).TrimStart('.');
        Format = ext.Length is > 0 and <= 8 && ext.All(char.IsAsciiLetterOrDigit)
            ? ext.ToUpperInvariant() switch { "JPG" or "JFIF" => "JPEG", "TIF" => "TIFF", var value => value }
            : "未知格式";
        bool visual = resource.Kind is BrowserResourceKind.Image or BrowserResourceKind.Video;
        string size = HasSize ? $"页面 {resource.Width} × {resource.Height}" : "页面尺寸未知";
        Detail = visual ? $"{size} · {Format}" : Format;
        if (!onPage) Detail += " · 已离开列表";
        OriginalLabel = !resource.HasOriginalCandidate ? "" : resource.HasDeclaredOriginal
            ? resource.HasVerifiedOriginal ? "原图可读" : "原图线索"
            : resource.HasVerifiedOriginal ? "候选图可读" : "高清候选";
        AccessibleName = $"{Name}，{kind}，{Detail}" + (OriginalLabel.Length == 0 ? "" : "，" + OriginalLabel);
        if (AccessibleName != oldLabel) PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(""));
    }
}

public sealed partial class BrowserResourcePicker : UserControl
{
    private const int MaxScanLimit = 4096;
    private const int MaxSelectionChars = 4 * 1024 * 1024;
    private readonly Func<int, CancellationToken, Task<BrowserResourceSnapshot>> _scan;
    private readonly Func<bool> _isCurrent;
    private readonly Func<IReadOnlyList<BrowserPageResource>, bool> _save;
    private readonly Action _close;
    private readonly Func<BrowserPageResource, CancellationToken, Task<byte[]?>> _preview;
    private readonly CancellationTokenSource _lifetime;
    private CancellationTokenRegistration _documentRegistration;
    private CancellationTokenSource? _scanRequest;
    private readonly DispatcherTimer _refreshTimer = new();
    private readonly ObservableRangeCollection<BrowserResourceTile> _rows = new();
    private readonly Dictionary<string, BrowserResourceTile> _picked = new(StringComparer.Ordinal);
    private BrowserResourceTile[] _all = [], _visible = [];
    private BrowserResourceTile[]? _pendingSelectionView;
    private string[] _formatKeys = [""], _formatLabels = [];
    private string _chosenFormat = "";
    private int _scanLimit = 256, _selectionChars;
    private bool _ready, _released, _suspended, _truncated, _scanFailed, _sync, _selectionSyncQueued, _refreshPending, _compact;

    internal BrowserResourcePicker(Func<int, CancellationToken, Task<BrowserResourceSnapshot>> scan,
        Func<bool> isCurrent, CancellationToken documentToken, Func<IReadOnlyList<BrowserPageResource>, bool> save,
        Action close, Func<BrowserPageResource, CancellationToken, Task<byte[]?>>? preview = null)
    {
        _scan = scan;
        _isCurrent = isCurrent;
        _save = save;
        _close = close;
        _preview = preview ?? ((item, token) => item.GetPreviewAsync(token));
        _lifetime = CancellationTokenSource.CreateLinkedTokenSource(documentToken);
        InitializeComponent();
        ResourceGrid.ItemsSource = _rows;
        _refreshTimer.Tick += RefreshTimer_Tick;
        Loaded += Panel_Loaded;
        Unloaded += Panel_Unloaded;
        SizeChanged += Panel_SizeChanged;
        _ready = true;
        var panel = this;
        _documentRegistration = documentToken.Register(() => panel.DispatcherQueue.TryEnqueue(() => panel.Release()));
        UpdateFormats();
        UpdateState();
    }

    private async void Panel_Loaded(object sender, RoutedEventArgs args)
    {
        if (!CanUse) return;
        _suspended = false;
        RefreshThumbnails([], retryMissing: true);
        if (_all.Length == 0 && _scanRequest == null) await ScanAsync(_scanLimit, manual: true);
        else NotifyPageChanged();
    }

    private void Panel_Unloaded(object sender, RoutedEventArgs args) => Suspend();

    internal void Suspend()
    {
        if (_released || _suspended) return;
        _suspended = true;
        _refreshPending = false;
        _refreshTimer.Stop();
        _scanRequest?.Cancel();
        FilterFlyout.Hide();
        PreviewFlyout.Hide();
        CancelPreview();
        SuspendThumbnails();
    }

    internal void Release()
    {
        if (_released) return;
        _released = true;
        _ready = false;
        _refreshTimer.Stop();
        _refreshTimer.Tick -= RefreshTimer_Tick;
        Loaded -= Panel_Loaded;
        Unloaded -= Panel_Unloaded;
        SizeChanged -= Panel_SizeChanged;
        _documentRegistration.Dispose();
        _lifetime.Cancel();
        FilterFlyout.Hide();
        PreviewFlyout.Hide();
        CancelPreview();
        CancelThumbnails();
        ResourceGrid.ItemsSource = null;
        _rows.Clear();
        _picked.Clear();
        _all = _visible = [];
        _pendingSelectionView = null;
        SearchField.Text = "";
        FormatFilter.ItemsSource = null;
        _formatLabels = _formatKeys = [];
        _chosenFormat = "";
        SelectionSummary.Text = ScanNotice.Text = "";
        _lifetime.Dispose();
    }

    private bool CanUse => !_released && IsLoaded && !_lifetime.IsCancellationRequested && _isCurrent();

    internal void NotifyPageChanged()
    {
        if (!CanUse) return;
        if (_suspended)
        {
            _suspended = false;
            RefreshThumbnails([], retryMissing: true);
        }
        _refreshPending = true;
        // Coalesce page scrolls and mutations. At most one scan and one trailing update can exist.
        if (_scanRequest == null && !_refreshTimer.IsEnabled)
        {
            _refreshTimer.Interval = TimeSpan.FromMilliseconds(_scanLimit > 512 ? 1800 : 900);
            _refreshTimer.Start();
        }
    }

    private async void RefreshTimer_Tick(object? sender, object args)
    {
        _refreshTimer.Stop();
        if (_refreshPending && CanUse) await ScanAsync(_scanLimit, manual: false);
    }

    private async void Refresh_Click(object sender, RoutedEventArgs args) => await ScanAsync(_scanLimit, manual: true);
    private async void LoadMore_Click(object sender, RoutedEventArgs args) =>
        await ScanAsync(Math.Min(MaxScanLimit, _scanLimit * 2), manual: true);

    private async Task ScanAsync(int limit, bool manual)
    {
        if (!CanUse || _scanRequest != null) return;
        _refreshPending = false;
        _refreshTimer.Stop();
        using var request = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _scanRequest = request;
        UpdateState();
        try
        {
            var snapshot = await _scan(limit, request.Token);
            if (!CanUse || request.IsCancellationRequested) return;
            ReadVisibleSelection();
            var prior = _all.ToDictionary(tile => tile.Resource.Key, StringComparer.Ordinal);
            var keys = new HashSet<string>(StringComparer.Ordinal);
            var next = new List<BrowserResourceTile>();
            var changedThumbnails = new HashSet<BrowserResourceTile>();
            foreach (var item in snapshot.Items.Take(limit))
            {
                if (!keys.Add(item.Key)) continue;
                if (!prior.TryGetValue(item.Key, out var tile) && !_picked.TryGetValue(item.Key, out tile))
                    tile = _previewTile?.Resource.Key == item.Key ? _previewTile : null;
                if (tile == null) tile = new BrowserResourceTile(item);
                else
                {
                    if (tile.Resource.PreviewId != item.PreviewId || tile.Resource.LoadedImage != item.LoadedImage ||
                        !tile.OnPage || !tile.HasSize && item.Width > 0 && item.Height > 0)
                        changedThumbnails.Add(tile);
                    tile.Update(item, true);
                }
                next.Add(tile);
            }
            // A virtualized gallery can remove a scrolled-away node. Retain only explicit
            // selections. The transfer still validates its originating document and permissions.
            foreach (var tile in _picked.Values)
                if (tile.OnPage && !keys.Contains(tile.Resource.Key)) tile.Update(tile.Resource, false);
            if (_previewTile is { OnPage: true } preview && !keys.Contains(preview.Resource.Key)) preview.Update(preview.Resource, false);
            _all = next.ToArray();
            _selectionChars = _picked.Values.Sum(tile => tile.AddressCost);
            _truncated = snapshot.Truncated;
            _scanLimit = limit;
            bool recovered = _scanFailed;
            _scanFailed = false;
            if (_truncated && limit == MaxScanLimit) SetNotice($"本次扫描已达到 {limit} 项上限。");
            else if (manual || recovered) SetNotice("");
            UpdateFormats();
            ApplyFilters(readNative: false, retainPosition: true);
            RefreshThumbnails(changedThumbnails, retryMissing: manual);
            if (_previewTile != null && changedThumbnails.Contains(_previewTile)) BeginLargePreview(_previewTile);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested || !CanUse) { }
        catch (Exception ex)
        {
            if (!CanUse) return;
            _scanFailed = true;
            SetNotice(_all.Length > 0 ? "刷新失败，可继续选择上次的结果。" : "暂时无法读取网页，请稍后刷新。");
            AppLog.Warn("读取网页收藏列表失败：" + ex.GetType().Name);
        }
        finally
        {
            _scanRequest = null;
            if (!_released)
            {
                UpdateState();
                if (_refreshPending) NotifyPageChanged();
            }
        }
    }

    private void UpdateFormats()
    {
        var choices = _all.Concat(_picked.Values.Where(tile => !tile.OnPage))
            .GroupBy(tile => tile.Format).OrderByDescending(group => group.Count()).ThenBy(group => group.Key, StringComparer.Ordinal)
            .Select(group => (Key: group.Key, Label: $"{group.Key} · {group.Count()}")).ToList();
        if (_chosenFormat.Length > 0 && !choices.Any(choice => choice.Key == _chosenFormat))
            choices.Add((_chosenFormat, _chosenFormat + " · 0"));
        string[] labels = ["全部格式", .. choices.Select(choice => choice.Label)];
        if (_formatLabels.SequenceEqual(labels)) return;
        _formatLabels = labels;
        _formatKeys = ["", .. choices.Select(choice => choice.Key)];
        _sync = true;
        try
        {
            FormatFilter.ItemsSource = labels;
            FormatFilter.SelectedIndex = Array.IndexOf(_formatKeys, _chosenFormat);
        }
        finally { _sync = false; }
    }

    private void Panel_SizeChanged(object sender, SizeChangedEventArgs args)
    {
        _compact = args.NewSize.Height < 380;
        bool singleToolbar = _compact && WorkspaceTypography.Available(args.NewSize.Width) >= 420;
        Grid.SetRow(SearchTools, singleToolbar ? 0 : 1);
        Grid.SetColumn(SearchTools, singleToolbar ? 1 : 0);
        Grid.SetColumnSpan(SearchTools, singleToolbar ? 1 : 3);
        SearchTools.Margin = singleToolbar ? new Thickness(0, 0, 6, 0) : new Thickness(0, 4, 2, 0);
        UpdateGridSize(ResourceGrid.ActualWidth);
    }

    private void Grid_SizeChanged(object sender, SizeChangedEventArgs args) => UpdateGridSize(args.NewSize.Width);
    private void UpdateGridSize(double width)
    {
        if (ResourceGrid.ItemsPanelRoot is not ItemsWrapGrid panel || width < 1) return;
        double usable = Math.Max(1, width - 18);
        int columns = Math.Max(1, (int)(usable / 134));
        panel.ItemWidth = Math.Floor(usable / columns);
        panel.ItemHeight = _compact ? 109 : 143;
    }

    internal void ShowVideos() => TypeFilter.SelectedIndex = 2;

    private void TypeFilter_Changed(object sender, SelectionChangedEventArgs args) => ChangeFilter();
    private void Sort_Changed(object sender, SelectionChangedEventArgs args) => ChangeFilter();
    private void Search_Changed(object sender, TextChangedEventArgs args) => ChangeFilter();
    private void Dimensions_Changed(NumberBox sender, NumberBoxValueChangedEventArgs args) => ChangeFilter();
    private void Filter_Click(object sender, RoutedEventArgs args) => ChangeFilter();
    private void OnlySelected_Click(object sender, RoutedEventArgs args) => ChangeFilter();
    private void FormatFilter_Changed(object sender, SelectionChangedEventArgs args)
    {
        if (!_ready || _sync || FormatFilter.SelectedIndex < 0 || FormatFilter.SelectedIndex >= _formatKeys.Length) return;
        _chosenFormat = _formatKeys[FormatFilter.SelectedIndex];
        ChangeFilter();
    }
    private void ChangeFilter()
    {
        if (_ready && !_released && !_sync) ApplyFilters();
    }

    private void ResetFilters_Click(object sender, RoutedEventArgs args)
    {
        ReadVisibleSelection();
        _sync = true;
        try
        {
            SearchField.Text = "";
            TypeFilter.SelectedIndex = SortFilter.SelectedIndex = FormatFilter.SelectedIndex = 0;
            _chosenFormat = "";
            MinWidthBox.Value = MinHeightBox.Value = double.NaN;
            IncludeUnknownSize.IsChecked = HideSmallImages.IsChecked = OnlySelectedButton.IsChecked = false;
        }
        finally { _sync = false; }
        ApplyFilters(readNative: false);
    }

    private void ApplyFilters(bool readNative = true, bool retainPosition = false, bool forceSelection = false)
    {
        if (_released || _sync) return;
        if (readNative) ReadVisibleSelection();
        BrowserResourceKind? kind = TypeFilter.SelectedIndex switch
        {
            1 => BrowserResourceKind.Image, 2 => BrowserResourceKind.Video,
            3 => BrowserResourceKind.Audio, 4 => BrowserResourceKind.Document, _ => null
        };
        bool visualType = kind is null or BrowserResourceKind.Image or BrowserResourceKind.Video;
        DimensionFilters.Opacity = visualType ? 1 : 0.55;
        MinWidthBox.IsEnabled = MinHeightBox.IsEnabled = HideSmallImages.IsEnabled = visualType;
        double width = double.IsNaN(MinWidthBox.Value) ? 0 : MinWidthBox.Value;
        double height = double.IsNaN(MinHeightBox.Value) ? 0 : MinHeightBox.Value;
        bool sizeFilter = visualType && (width > 0 || height > 0);
        IncludeUnknownSize.IsEnabled = sizeFilter;
        string query = SearchField.Text.Trim();
        bool onlySelected = OnlySelectedButton.IsChecked == true;
        SearchField.IsEnabled = FilterButton.IsEnabled = !onlySelected;
        IEnumerable<BrowserResourceTile> matches = onlySelected ? _picked.Values : _all.Where(tile =>
            (kind == null || tile.Resource.Kind == kind) &&
            (_chosenFormat.Length == 0 || tile.Format == _chosenFormat) &&
            (HideSmallImages.IsChecked != true || !tile.IsSmallImage) &&
            (!sizeFilter || (tile.Resource.Kind is BrowserResourceKind.Image or BrowserResourceKind.Video &&
                (tile.HasSize ? tile.Resource.Width >= width && tile.Resource.Height >= height : IncludeUnknownSize.IsChecked == true))) &&
            (query.Length == 0 || tile.Name.Contains(query, StringComparison.OrdinalIgnoreCase) || tile.Detail.Contains(query, StringComparison.OrdinalIgnoreCase)));
        int sort = SortFilter.SelectedIndex;
        if (sort == 7) matches = matches.OrderBy(tile => tile.Resource.Kind);
        else if (sort == 8) matches = matches.OrderBy(tile => tile.Format == "未知格式").ThenBy(tile => tile.Format, StringComparer.Ordinal);
        else if (sort > 0)
        {
            long Measure(BrowserResourceTile tile) => sort switch { 1 or 2 => tile.Area, 3 or 4 => tile.Resource.Width, _ => tile.Resource.Height };
            var sizedFirst = matches.OrderByDescending(tile => tile.HasSize);
            matches = sort % 2 == 1 ? sizedFirst.ThenByDescending(Measure) : sizedFirst.ThenBy(Measure);
        }
        var next = matches.ToArray();
        int anchorIndex = retainPosition && ResourceGrid.ItemsPanelRoot is ItemsWrapGrid oldPanel ? oldPanel.FirstVisibleIndex : -1;
        BrowserResourceTile? anchor = anchorIndex > 0 && anchorIndex < _visible.Length ? _visible[anchorIndex] : null;
        _sync = true;
        try
        {
            bool changed = !_visible.SequenceEqual(next);
            if (changed)
            {
                // Clear the old index ranges before rows move. A recycled row index can
                // otherwise temporarily refer to a different resource in the next view.
                _pendingSelectionView = null;
                if (_visible.Length > 0 && ResourceGrid.SelectedRanges.Count != 0)
                    ResourceGrid.DeselectRange(new ItemIndexRange(0, (uint)_visible.Length));
                _rows.Reconcile(next);
                _visible = next;
            }
            if (changed || forceSelection) RestoreSelection();
            if (changed && anchor != null && next.Contains(anchor))
                ResourceGrid.ScrollIntoView(anchor, ScrollIntoViewAlignment.Leading);
        }
        finally { _sync = false; }
        int filters = (kind.HasValue ? 1 : 0) + (_chosenFormat.Length > 0 ? 1 : 0) + (sizeFilter ? 1 : 0) +
            (visualType && HideSmallImages.IsChecked == true ? 1 : 0);
        FilterLabel.Text = filters == 0 ? "筛选" : $"筛选 {filters}";
        UpdateState();
    }

    private void RestoreSelection()
    {
        _pendingSelectionView = null;
        var native = NativeSelection();
        for (int i = 0; i < native.Length;)
        {
            bool choose = _picked.ContainsKey(_visible[i].Resource.Key);
            if (native[i] == choose) { i++; continue; }
            int first = i++;
            while (i < native.Length && native[i] != choose && _picked.ContainsKey(_visible[i].Resource.Key) == choose) i++;
            var range = new ItemIndexRange(first, (uint)(i - first));
            if (choose) ResourceGrid.SelectRange(range);
            else ResourceGrid.DeselectRange(range);
        }
    }

    private void Resources_SelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (!_ready || _released || _sync) return;
        _pendingSelectionView = _visible;
        if (_selectionSyncQueued) return;
        _selectionSyncQueued = DispatcherQueue.TryEnqueue(() =>
        {
            _selectionSyncQueued = false;
            if (_released || _sync || !ReadVisibleSelection()) return;
            if (OnlySelectedButton.IsChecked == true) ApplyFilters(readNative: false);
            else UpdateState();
        });
    }

    private bool[] NativeSelection()
    {
        var selected = new bool[_visible.Length];
        foreach (var range in ResourceGrid.SelectedRanges)
            for (int i = Math.Max(0, range.FirstIndex); i < selected.Length && i <= range.LastIndex; i++) selected[i] = true;
        return selected;
    }

    private bool ReadVisibleSelection()
    {
        // Native selection settles at the end of its routed event. The callback can
        // outlive a filter change; never interpret an old event using the new row order.
        if (!ReferenceEquals(_pendingSelectionView, _visible)) return false;
        _pendingSelectionView = null;
        var selected = NativeSelection();
        for (int i = 0; i < selected.Length; i++)
            if (!selected[i]) RemoveChoice(_visible[i]);
        bool limited = false;
        for (int i = 0; i < selected.Length; i++)
            if (selected[i] && !AddChoice(_visible[i])) limited = true;
        if (limited)
        {
            _sync = true;
            try { RestoreSelection(); }
            finally { _sync = false; }
        }
        return true;
    }

    private bool AddChoice(BrowserResourceTile tile)
    {
        string key = tile.Resource.Key;
        if (_picked.ContainsKey(key)) return true;
        if (_picked.Count >= MaxScanLimit || _selectionChars + tile.AddressCost > MaxSelectionChars)
        {
            SetNotice("本批选择已满，请先保存一批再继续。");
            return false;
        }
        _picked.Add(key, tile);
        _selectionChars += tile.AddressCost;
        return true;
    }

    private void RemoveChoice(BrowserResourceTile tile)
    {
        if (_picked.Remove(tile.Resource.Key, out var old)) _selectionChars -= old.AddressCost;
    }

    private void SelectVisible_Click(object sender, RoutedEventArgs args)
    {
        ReadVisibleSelection();
        bool remove = _visible.Length > 0 && _visible.All(tile => _picked.ContainsKey(tile.Resource.Key));
        foreach (var tile in _visible)
        {
            if (remove) RemoveChoice(tile);
            else if (!AddChoice(tile)) break;
        }
        ApplyFilters(readNative: false, forceSelection: true);
    }

    private void InvertSelection_Click(object sender, RoutedEventArgs args)
    {
        ReadVisibleSelection();
        var unselected = _visible.Where(tile => !_picked.ContainsKey(tile.Resource.Key)).ToArray();
        foreach (var tile in _visible) RemoveChoice(tile);
        foreach (var tile in unselected) if (!AddChoice(tile)) break;
        ApplyFilters(readNative: false, forceSelection: true);
    }

    private void ClearSelection_Click(object sender, RoutedEventArgs args)
    {
        _picked.Clear();
        _selectionChars = 0;
        ApplyFilters(readNative: false, forceSelection: true);
    }

    private void Save_Click(object sender, RoutedEventArgs args) => SaveSelection();

    private void SaveSelection()
    {
        if (!CanUse) return;
        ReadVisibleSelection();
        if (_picked.Count == 0) return;
        var batch = _picked.Values.Select(tile => tile.Resource).ToArray();
        try
        {
            if (!_save(batch)) { SetNotice("暂时无法加入收藏队列，已保留本次选择。"); return; }
        }
        catch (Exception ex)
        {
            AppLog.Warn("加入网页收藏队列失败：" + ex.GetType().Name);
            SetNotice("加入收藏队列失败，已保留本次选择。");
            return;
        }
        if (_released) return;
        _picked.Clear();
        _selectionChars = 0;
        OnlySelectedButton.IsChecked = false;
        UpdateFormats();
        ApplyFilters(readNative: false, forceSelection: true);
        SetNotice($"已提交 {batch.Length} 项，可在下载列表查看进度。");
    }

    private void UpdateState()
    {
        if (_released) return;
        int hidden = _picked.Count - _visible.Count(tile => _picked.ContainsKey(tile.Resource.Key));
        int offPage = _picked.Values.Count(tile => !tile.OnPage);
        bool onlySelected = OnlySelectedButton.IsChecked == true;
        string outside = hidden > 0 ? $"（含列表外 {hidden} 项）" : "";
        int count = _visible.Length;
        string displayed = count == _all.Length ? $"显示 {count} 项" : $"显示 {count} / {_all.Length} 项";
        SelectionSummary.Text = onlySelected
            ? $"已选 {_picked.Count} 项" + (offPage > 0 ? $" · {offPage} 项已离开网页列表" : "")
            : $"{displayed} · 已选 {_picked.Count} 项{outside}";
        bool allChosen = count > 0 && _visible.All(tile => _picked.ContainsKey(tile.Resource.Key));
        SelectVisibleButton.Content = allChosen ? "取消当前全选" : "全选当前";
        SelectVisibleButton.IsEnabled = InvertSelectionButton.IsEnabled = count > 0;
        ClearSelectionButton.IsEnabled = SaveButton.IsEnabled = _picked.Count > 0;
        ToolTipService.SetToolTip(OnlySelectedButton, offPage > 0
            ? $"查看全部选择，其中 {offPage} 项已离开网页列表。"
            : "查看全部选择，包括当前筛选隐藏的资源。");
        OnlySelectedButton.IsEnabled = _picked.Count > 0 || OnlySelectedButton.IsChecked == true;
        RefreshButton.IsEnabled = _scanRequest == null;
        LoadMoreButton.Visibility = _truncated && _scanLimit < MaxScanLimit ? Visibility.Visible : Visibility.Collapsed;
        LoadMoreButton.IsEnabled = _scanRequest == null;
        ScanProgress.IsIndeterminate = _scanRequest != null;
        ScanProgress.Visibility = _scanRequest != null ? Visibility.Visible : Visibility.Collapsed;
        EmptyState.Visibility = count == 0 && _scanRequest == null ? Visibility.Visible : Visibility.Collapsed;
        EmptyText.Text = onlySelected && _picked.Count == 0 ? "选择清单已清空。" :
            !_scanFailed && TypeFilter.SelectedIndex == 2 && !_all.Any(tile => tile.Resource.Kind == BrowserResourceKind.Video)
                ? "当前列表没有可下载的视频。可播放视频后刷新；直播、分段播放和受保护的视频请使用网站提供的下载入口。" :
            _all.Length > 0 || _picked.Count > 0 ? "没有符合筛选条件的资源。" :
            _scanFailed ? "暂时无法读取本页资源。" : "本页暂未发现资源，向下浏览后可刷新。";
        ResetFiltersButton.Content = onlySelected ? "返回网页列表" : "清除筛选";
        ResetFiltersButton.Visibility = onlySelected || _all.Length != 0 || _picked.Count != 0 ? Visibility.Visible : Visibility.Collapsed;
        if (_previewTile != null) UpdatePreviewText();
    }

    private void SetNotice(string text)
    {
        if (ScanNotice.Text == text) return;
        ScanNotice.Text = text;
        ScanNotice.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void Close_Click(object sender, RoutedEventArgs args) => _close();

    private void EmptyAction_Click(object sender, RoutedEventArgs args)
    {
        if (OnlySelectedButton.IsChecked != true) { ResetFilters_Click(sender, args); return; }
        OnlySelectedButton.IsChecked = false;
        ApplyFilters();
    }

    private void Panel_KeyDown(object sender, KeyRoutedEventArgs args)
    {
        bool control = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control)
            .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        if (args.Key == VirtualKey.Escape) { args.Handled = true; _close(); }
        else if (args.Key == VirtualKey.F5) { args.Handled = true; _ = ScanAsync(_scanLimit, manual: true); }
        else if (control && args.Key == VirtualKey.Enter) { args.Handled = true; SaveSelection(); }
        else if (control && args.Key == VirtualKey.F)
        {
            args.Handled = true;
            if (OnlySelectedButton.IsChecked == true)
            {
                OnlySelectedButton.IsChecked = false;
                ApplyFilters();
            }
            SearchField.Focus(FocusState.Keyboard);
        }
    }

    private void Grid_KeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key != VirtualKey.Enter || args.OriginalSource is Button) return;
        if (Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down)) return;
        for (var element = FocusManager.GetFocusedElement(XamlRoot) as DependencyObject;
            element != null && element != ResourceGrid; element = VisualTreeHelper.GetParent(element))
        {
            if (element is Button) return;
            if (element is GridViewItem { Content: BrowserResourceTile tile } container)
            {
                if (tile.Resource.Kind == BrowserResourceKind.Image)
                {
                    args.Handled = true;
                    OpenPreview(tile, container);
                }
                return;
            }
        }
    }
}

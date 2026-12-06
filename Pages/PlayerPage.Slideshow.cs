using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using StealthWorkspace.Controls;
using StealthWorkspace.Models;
using StealthWorkspace.Services;
using Windows.Graphics.Imaging;

namespace StealthWorkspace.Pages;

public sealed partial class PlayerPage
{
    private sealed class PrefetchedImage : IDisposable
    {
        internal required string ItemId;
        internal required long FileSize;
        internal required SoftwareBitmap Bitmap;
        internal required int Width;
        internal required int Height;
        internal required uint OriginalPixelWidth;

        public void Dispose()
        {
            try { Bitmap.Dispose(); } catch { }
        }
    }

    private readonly object _prefetchGate = new();
    private CancellationTokenSource? _prefetchCts;
    private PrefetchedImage? _prefetched;

    private DispatcherQueueTimer? _slideshowTimer;
    private bool _slideshowActive;
    private bool _pendingStartSlideshow;
    private bool _updatingSlideshowUi;
    private long _slideshowLastTickMs;
    private double _slideshowElapsedMs;
    private int _slideshowConsecutiveErrors;
    private readonly List<int> _shuffleOrder = new();
    private int _shuffleCursor = -1;

    internal bool IsSlideshowActive => _slideshowActive;
    internal double SlideshowIntervalSeconds => Math.Clamp(SettingsService.Instance.Data.VaultSlideshowIntervalSeconds, 1.0, 120.0);
    internal bool SlideshowLoopEnabled => SettingsService.Instance.Data.VaultSlideshowLoop;
    internal bool SlideshowShuffleEnabled => SettingsService.Instance.Data.VaultSlideshowShuffle;

    internal void StartSlideshow()
    {
        if (_cleanedUp || !_showingImage || _queue.Count < 2 || !VaultService.Instance.IsUnlocked)
            return;

        _slideshowActive = true;
        _slideshowConsecutiveErrors = 0;
        ResetSlideshowCountdown();
        RebuildShuffleOrderIfNeeded(currentIndex: _index);

        if (_slideshowTimer == null)
        {
            _slideshowTimer = DispatcherQueue.CreateTimer();
            _slideshowTimer.Interval = TimeSpan.FromMilliseconds(50);
            _slideshowTimer.IsRepeating = true;
            _slideshowTimer.Tick += SlideshowTimer_Tick;
        }
        _slideshowLastTickMs = Stopwatch.GetTimestamp();
        if (!_slideshowTimer.IsRunning) _slideshowTimer.Start();

        UpdateSlideshowUi();
        UpdateNavigation();
        ScheduleNextImagePrefetch();
    }

    internal void StopSlideshow(string? statusHint = null)
    {
        _slideshowActive = false;
        _slideshowElapsedMs = 0;
        _slideshowConsecutiveErrors = 0;
        if (_slideshowTimer != null)
        {
            _slideshowTimer.Stop();
        }
        if (SlideshowProgressTrack != null)
            SlideshowProgressTrack.Visibility = Visibility.Collapsed;
        if (SlideshowProgressFill != null)
            SlideshowProgressFill.Width = 0;
        UpdateSlideshowUi();
        if (!_cleanedUp) UpdateNavigation();
        if (!string.IsNullOrEmpty(statusHint) && NavigationHint != null && _showingImage)
            NavigationHint.Text = statusHint;
    }

    internal void ToggleSlideshow()
    {
        if (_slideshowActive) StopSlideshow();
        else StartSlideshow();
    }

    private void ResetSlideshowCountdown()
    {
        _slideshowElapsedMs = 0;
        _slideshowLastTickMs = Stopwatch.GetTimestamp();
        if (SlideshowProgressFill != null) SlideshowProgressFill.Width = 0;
    }

    private void UpdateSlideshowUi()
    {
        if (_cleanedUp || SlideshowToggleBtn == null) return;
        bool showControls = _showingImage && CurrentItem != null;
        bool canRun = showControls && _queue.Count > 1;

        SlideshowToggleBtn.Visibility = showControls ? Visibility.Visible : Visibility.Collapsed;
        SlideshowSettingsBtn.Visibility = showControls ? Visibility.Visible : Visibility.Collapsed;
        SlideshowToggleBtn.IsEnabled = canRun;
        SlideshowSettingsBtn.IsEnabled = showControls;

        string secLabel = FormatSecondsShort(SlideshowIntervalSeconds);
        bool isDark = ActualTheme == ElementTheme.Dark;

        if (_slideshowActive)
        {
            SlideshowToggleIcon.Glyph = "\uE769"; // Pause
            SlideshowToggleLabel.Text = $"暂停 · {secLabel}";
            SlideshowToggleBtn.Background = CloudSyncDetailsDialog.ResolveThemeBrush(isDark, "StealthBrandSubtleBrush");
            SlideshowToggleIcon.Foreground = SlideshowToggleLabel.Foreground = CloudSyncDetailsDialog.ResolveThemeBrush(isDark, "StealthBrandBrush");
            ToolTipService.SetToolTip(SlideshowToggleBtn, $"正在轮播（每 {secLabel} 切换，按空格键暂停）");
        }
        else
        {
            SlideshowToggleIcon.Glyph = "\uE768"; // Play
            SlideshowToggleLabel.Text = "轮播";
            SlideshowToggleBtn.ClearValue(Control.BackgroundProperty);
            SlideshowToggleIcon.ClearValue(IconElement.ForegroundProperty);
            SlideshowToggleLabel.ClearValue(TextBlock.ForegroundProperty);
            ToolTipService.SetToolTip(SlideshowToggleBtn, canRun ? $"自动轮播图片（间隔 {secLabel}，按空格键开始）" : "当前列表至少需要 2 张图片才能轮播");
        }

        if (FullScreenSlideshowBtn != null)
        {
            FullScreenSlideshowBtn.Visibility = _fullScreen && canRun ? Visibility.Visible : Visibility.Collapsed;
            FullScreenSlideshowIcon.Glyph = _slideshowActive ? "\uE769" : "\uE768";
            FullScreenSlideshowLabel.Text = _slideshowActive ? $"暂停 · {secLabel}" : "轮播";
        }

        if (SlideshowProgressTrack != null)
        {
            SlideshowProgressTrack.Visibility = _slideshowActive && SettingsService.Instance.Data.VaultSlideshowShowProgress
                ? Visibility.Visible
                : Visibility.Collapsed;
        }

        if (_showingImage && NavigationHint != null)
        {
            if (_slideshowActive)
            {
                string mode = SlideshowShuffleEnabled ? "随机" : "顺序";
                string loop = SlideshowLoopEnabled ? "循环" : "单轮";
                NavigationHint.Text = $"轮播中（{mode}{loop} · 每 {secLabel}）· 空格暂停 · ← / → 切换";
            }
            else
            {
                NavigationHint.Text = _queue.Count > 1 ? "← / → 切换图片 · 空格开始轮播 · F 全屏" : "";
            }
        }
    }

    private static string FormatSecondsShort(double seconds)
    {
        double rounded = Math.Round(seconds, 1);
        return Math.Abs(rounded - Math.Round(rounded)) < 0.05
            ? $"{(int)Math.Round(rounded)}秒"
            : $"{rounded:0.0}秒";
    }

    private void SlideshowTimer_Tick(DispatcherQueueTimer sender, object args)
    {
        if (_cleanedUp || !_slideshowActive || !_showingImage || _queue.Count < 2 || !VaultService.Instance.IsUnlocked)
        {
            StopSlideshow();
            return;
        }

        long now = Stopwatch.GetTimestamp();
        double deltaMs = (now - _slideshowLastTickMs) * 1000.0 / Stopwatch.Frequency;
        _slideshowLastTickMs = now;
        if (deltaMs < 0 || deltaMs > 1000) deltaMs = 50;

        // Pause countdown naturally while user is inspecting details (zoomed/dragging), editing settings, or covered.
        bool pausedByInteraction =
            _deleting ||
            _imageLoad != null ||
            _imageDragPointer != null ||
            (SlideshowSettingsFlyout?.IsOpen == true) ||
            MainWindow.Current?.IsPrivacyCoverVisible == true ||
            (ImageContainer != null && ImageContainer.ZoomFactor > 1.05f);

        if (pausedByInteraction)
            return;

        double targetMs = SlideshowIntervalSeconds * 1000.0;
        // If current item failed to decode, skip faster (650ms) so slideshow doesn't stall on a broken file.
        if (MediaError != null) targetMs = Math.Min(targetMs, 650.0);

        _slideshowElapsedMs += deltaMs;

        if (SlideshowProgressTrack != null && SlideshowProgressFill != null &&
            SlideshowProgressTrack.Visibility == Visibility.Visible)
        {
            double trackW = SlideshowProgressTrack.ActualWidth;
            if (trackW > 0)
            {
                double frac = Math.Clamp(_slideshowElapsedMs / Math.Max(100.0, targetMs), 0.0, 1.0);
                SlideshowProgressFill.Width = trackW * frac;
            }
        }

        if (_slideshowElapsedMs >= targetMs)
        {
            _ = AdvanceSlideshowAsync();
        }
    }

    private async Task AdvanceSlideshowAsync()
    {
        if (_cleanedUp || !_slideshowActive || !_showingImage || _queue.Count < 2)
            return;

        if (MediaError != null)
        {
            _slideshowConsecutiveErrors++;
            if (_slideshowConsecutiveErrors >= _queue.Count)
            {
                StopSlideshow("列表中的图片均无法显示，已停止轮播");
                return;
            }
        }
        else
        {
            _slideshowConsecutiveErrors = 0;
        }

        int? next = ComputeNextSlideshowIndex();
        if (next == null)
        {
            StopSlideshow("已播放完最后一张图片");
            return;
        }

        ResetSlideshowCountdown();
        await SelectMediaAsync(next.Value, directionOverride: 1, fromSlideshow: true);
    }

    private int? ComputeNextSlideshowIndex()
    {
        int count = _queue.Count;
        if (count < 2) return null;

        if (SlideshowShuffleEnabled)
        {
            RebuildShuffleOrderIfNeeded(_index);
            if (_shuffleCursor + 1 < _shuffleOrder.Count)
            {
                _shuffleCursor++;
                return _shuffleOrder[_shuffleCursor];
            }
            if (!SlideshowLoopEnabled) return null;
            BuildFreshShuffleCycle(avoidFirstIndex: _index);
            _shuffleCursor = 0;
            return _shuffleOrder[0];
        }

        if (_index + 1 < count) return _index + 1;
        return SlideshowLoopEnabled ? 0 : null;
    }

    private int? PeekNextSlideshowIndex()
    {
        int count = _queue.Count;
        if (count < 2) return null;

        if (_slideshowActive && SlideshowShuffleEnabled)
        {
            RebuildShuffleOrderIfNeeded(_index);
            if (_shuffleCursor + 1 < _shuffleOrder.Count)
                return _shuffleOrder[_shuffleCursor + 1];
            return null;
        }

        if (_index + 1 < count) return _index + 1;
        return (_slideshowActive && SlideshowLoopEnabled) ? 0 : null;
    }

    private void RebuildShuffleOrderIfNeeded(int currentIndex)
    {
        if (!SlideshowShuffleEnabled)
        {
            _shuffleOrder.Clear();
            _shuffleCursor = -1;
            return;
        }
        if (_shuffleOrder.Count == _queue.Count && _shuffleCursor >= 0 && _shuffleCursor < _shuffleOrder.Count && _shuffleOrder[_shuffleCursor] == currentIndex)
            return;

        _shuffleOrder.Clear();
        for (int i = 0; i < _queue.Count; i++)
        {
            if (i != currentIndex) _shuffleOrder.Add(i);
        }
        FisherYatesShuffle(_shuffleOrder);
        _shuffleOrder.Insert(0, currentIndex);
        _shuffleCursor = 0;
    }

    private void BuildFreshShuffleCycle(int avoidFirstIndex)
    {
        _shuffleOrder.Clear();
        for (int i = 0; i < _queue.Count; i++) _shuffleOrder.Add(i);
        FisherYatesShuffle(_shuffleOrder);
        if (_shuffleOrder.Count > 1 && _shuffleOrder[0] == avoidFirstIndex)
        {
            (_shuffleOrder[0], _shuffleOrder[^1]) = (_shuffleOrder[^1], _shuffleOrder[0]);
        }
    }

    internal static void FisherYatesShuffle(IList<int> list)
    {
        for (int i = list.Count - 1; i > 0; i--)
        {
            int j = Random.Shared.Next(i + 1);
            (list[i], list[j]) = (list[j], list[i]);
        }
    }

    // --- Slideshow Settings Flyout UI ---
    private void SlideshowToggle_Click(object sender, RoutedEventArgs e)
    {
        if (!CanUseControls || !_showingImage) return;
        ToggleSlideshow();
    }

    private void SlideshowSettingsFlyout_Opening(object? sender, object e)
    {
        if (_cleanedUp) return;
        if (SlideshowSettingsContent == null)
        {
            _updatingSlideshowUi = true;
            try { FindName(nameof(SlideshowSettingsContent)); }
            finally { _updatingSlideshowUi = false; }
        }
        SyncSlideshowFlyoutUi();
    }

    private void SlideshowSettingsFlyout_Closed(object? sender, object e)
    {
        _slideshowLastTickMs = Stopwatch.GetTimestamp();
    }

    private void SyncSlideshowFlyoutUi()
    {
        if (SlideshowSettingsContent == null) return;
        _updatingSlideshowUi = true;
        try
        {
            var cfg = SettingsService.Instance.Data;
            double sec = Math.Clamp(cfg.VaultSlideshowIntervalSeconds, 1.0, 120.0);
            string secText = FormatSecondsShort(sec);
            SlideshowStatusBadge.Text = $"{(cfg.VaultSlideshowLoop ? "循环" : "单轮")} · {secText}";
            SlideshowIntervalValText.Text = secText;
            SlideshowIntervalSlider.Value = Math.Clamp(sec, 1.0, 60.0);
            SlideshowIntervalNumberBox.Value = sec;
            SlideshowLoopToggle.IsOn = cfg.VaultSlideshowLoop;
            SlideshowShuffleToggle.IsOn = cfg.VaultSlideshowShuffle;
            SlideshowProgressToggle.IsOn = cfg.VaultSlideshowShowProgress;
        }
        finally
        {
            _updatingSlideshowUi = false;
        }
    }

    private void ApplySlideshowInterval(double seconds)
    {
        double clamped = Math.Clamp(Math.Round(seconds, 1), 1.0, 120.0);
        SettingsService.Instance.Data.VaultSlideshowIntervalSeconds = clamped;
        _ = SettingsService.Instance.QueuePreferences();
        ResetSlideshowCountdown();
        SyncSlideshowFlyoutUi();
        UpdateSlideshowUi();
    }

    private void SlideshowPreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag } && double.TryParse(tag, NumberStyles.Float, CultureInfo.InvariantCulture, out double sec))
            ApplySlideshowInterval(sec);
    }

    private void SlideshowIntervalSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_updatingSlideshowUi || _cleanedUp) return;
        ApplySlideshowInterval(e.NewValue);
    }

    private void SlideshowIntervalNumberBox_ValueChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (_updatingSlideshowUi || _cleanedUp || double.IsNaN(args.NewValue)) return;
        ApplySlideshowInterval(args.NewValue);
    }

    private void SlideshowOption_Toggled(object sender, RoutedEventArgs e)
    {
        if (_updatingSlideshowUi || _cleanedUp || SlideshowLoopToggle == null || SlideshowShuffleToggle == null || SlideshowProgressToggle == null)
            return;
        var cfg = SettingsService.Instance.Data;
        cfg.VaultSlideshowLoop = SlideshowLoopToggle.IsOn;
        cfg.VaultSlideshowShuffle = SlideshowShuffleToggle.IsOn;
        cfg.VaultSlideshowShowProgress = SlideshowProgressToggle.IsOn;
        _ = SettingsService.Instance.QueuePreferences();
        RebuildShuffleOrderIfNeeded(_index);
        SyncSlideshowFlyoutUi();
        UpdateSlideshowUi();
        UpdateNavigation();
        ScheduleNextImagePrefetch();
    }

    // --- Single-Slot Background Next-Image Prefetcher (Zero-Wait Instant Switching) ---
    private void ScheduleNextImagePrefetch()
    {
        if (_cleanedUp || !_showingImage || !VaultService.Instance.IsUnlocked || _queue.Count < 2)
            return;

        int? nextIdx = PeekNextSlideshowIndex();
        if (nextIdx == null || nextIdx.Value < 0 || nextIdx.Value >= _queue.Count || nextIdx.Value == _index)
            return;

        VaultItem nextItem = _queue[nextIdx.Value];
        if (nextItem.MediaType != "Image") return;

        // Skip prefetch for animated formats so full animation stream opens directly.
        string ext = (nextItem.FileExtension ?? string.Empty).ToLowerInvariant();
        if (ext is ".gif" or ".webp") return;

        CancellationToken token;
        lock (_prefetchGate)
        {
            if (_prefetched != null && _prefetched.ItemId == nextItem.Id && _prefetched.FileSize == nextItem.FileSizeBytes)
                return; // Already prefetched!

            _prefetchCts?.Cancel();
            _prefetchCts?.Dispose();
            _prefetchCts = new CancellationTokenSource();
            token = _prefetchCts.Token;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(80, token).ConfigureAwait(false);
                if (token.IsCancellationRequested || _cleanedUp || !VaultService.Instance.IsUnlocked) return;

                using var read = new MediaPreviewReads(nextItem.Id, token);
                using var opened = await VaultImageDecoder.OpenAsync(nextItem, read.Lifetime.Token).ConfigureAwait(false);
                if (opened.FrameCount > 1) return; // Multi-frame image: open normally on demand.

                var bitmap = await VaultImageDecoder.DecodeToSoftwareBitmapAsync(opened, 16384, read.Lifetime.Token).ConfigureAwait(false);
                if (token.IsCancellationRequested || _cleanedUp || !VaultService.Instance.IsUnlocked)
                {
                    bitmap.Dispose();
                    return;
                }

                var entry = new PrefetchedImage
                {
                    ItemId = nextItem.Id,
                    FileSize = nextItem.FileSizeBytes,
                    Bitmap = bitmap,
                    Width = bitmap.PixelWidth,
                    Height = bitmap.PixelHeight,
                    OriginalPixelWidth = opened.OrientedPixelWidth
                };

                PrefetchedImage? old = null;
                lock (_prefetchGate)
                {
                    if (token.IsCancellationRequested || _cleanedUp || !VaultService.Instance.IsUnlocked)
                    {
                        entry.Dispose();
                        return;
                    }
                    old = _prefetched;
                    _prefetched = entry;
                }
                old?.Dispose();
            }
            catch (OperationCanceledException) { }
            catch { }
        }, token);
    }

    private PrefetchedImage? TryTakePrefetchedImage(VaultItem item)
    {
        lock (_prefetchGate)
        {
            if (_prefetched != null && _prefetched.ItemId == item.Id && _prefetched.FileSize == item.FileSizeBytes)
            {
                var taken = _prefetched;
                _prefetched = null;
                return taken;
            }
        }
        return null;
    }

    private void ClearPrefetch()
    {
        PrefetchedImage? old;
        lock (_prefetchGate)
        {
            _prefetchCts?.Cancel();
            _prefetchCts?.Dispose();
            _prefetchCts = null;
            old = _prefetched;
            _prefetched = null;
        }
        old?.Dispose();
    }
}

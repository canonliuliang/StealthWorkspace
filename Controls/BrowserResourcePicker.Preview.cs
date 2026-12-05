using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media.Imaging;
using StealthWorkspace.Models;
using StealthWorkspace.Services;

namespace StealthWorkspace.Controls;

public sealed partial class BrowserResourcePicker
{
    private const int MaxThumbnailBytes = 48 * 1024;
    private const int MaxPreviewBytes = 1024 * 1024;
    private readonly SemaphoreSlim _previewSlots = new(4);
    private readonly Dictionary<Image, (BrowserResourceTile Tile, FontIcon Glyph, SelectorItem Container)> _cells = [];
    private readonly Dictionary<Image, CancellationTokenSource> _thumbnailRequests = [];
    private CancellationTokenSource? _largeRequest;
    private BrowserResourceTile? _previewTile;
    private bool _smallPreview;

    private void Tile_Changing(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        var tile = args.InRecycleQueue ? null : args.Item as BrowserResourceTile;
        // A callback requested before filtering can run after this container was
        // assigned to a different item. Bind its thumbnail and accessible name together.
        if (tile != null && !ReferenceEquals(args.ItemContainer.Content, tile))
        {
            if (!_released && args.Phase == 0) args.RegisterUpdateCallback(Tile_Changing);
            return;
        }
        AutomationProperties.SetName(args.ItemContainer, tile?.AccessibleName ?? "");
        if (args.ItemContainer.ContentTemplateRoot is not FrameworkElement root ||
            root.FindName("PreviewImage") is not Image image || root.FindName("PlaceholderGlyph") is not FontIcon glyph)
        {
            if (!_released && tile != null && args.Phase == 0) args.RegisterUpdateCallback(Tile_Changing);
            return;
        }
        if (tile != null && _cells.TryGetValue(image, out var current) && ReferenceEquals(tile, current.Tile)) return;
        UnbindThumbnail(image);
        glyph.Visibility = Visibility.Visible;
        if (_released || tile == null) return;
        _cells[image] = (tile, glyph, args.ItemContainer);
        if (tile.Resource.Kind == BrowserResourceKind.Image) StartThumbnail(image, tile, glyph);
    }

    private void UnbindThumbnail(Image image)
    {
        if (_thumbnailRequests.Remove(image, out var request)) request.Cancel();
        _cells.Remove(image);
        image.Source = null;
    }

    private void CancelThumbnails()
    {
        foreach (var pair in _cells.ToArray())
        {
            UnbindThumbnail(pair.Key);
            pair.Value.Glyph.Visibility = Visibility.Visible;
        }
    }

    private void SuspendThumbnails()
    {
        foreach (var (image, cell) in _cells.ToArray())
        {
            if (_thumbnailRequests.Remove(image, out var request)) request.Cancel();
            image.Source = null;
            cell.Glyph.Visibility = Visibility.Visible;
        }
    }

    private void RefreshThumbnails(HashSet<BrowserResourceTile> changed, bool retryMissing)
    {
        foreach (var (image, cell) in _cells.ToArray())
        {
            if (!ReferenceEquals(cell.Container.Content, cell.Tile)) continue;
            if (AutomationProperties.GetName(cell.Container) != cell.Tile.AccessibleName)
                AutomationProperties.SetName(cell.Container, cell.Tile.AccessibleName);
            if (cell.Tile.Resource.Kind != BrowserResourceKind.Image) continue;
            if (changed.Contains(cell.Tile) || (retryMissing && image.Source == null && !_thumbnailRequests.ContainsKey(image)))
                StartThumbnail(image, cell.Tile, cell.Glyph);
        }
    }

    private void StartThumbnail(Image image, BrowserResourceTile tile, FontIcon glyph)
    {
        if (!CanUse) return;
        if (_thumbnailRequests.Remove(image, out var previous)) previous.Cancel();
        image.Source = null;
        glyph.Visibility = Visibility.Visible;
        var request = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _thumbnailRequests[image] = request;
        _ = LoadThumbnailAsync(image, glyph, tile, request);
    }

    private async Task LoadThumbnailAsync(Image image, FontIcon glyph, BrowserResourceTile tile, CancellationTokenSource request)
    {
        var token = request.Token;
        try
        {
            await _previewSlots.WaitAsync(token);
            try
            {
                if (!CanUse) return;
                var bytes = await tile.Resource.GetThumbnailAsync(token);
                if (bytes is not { Length: > 0 and <= MaxThumbnailBytes } || token.IsCancellationRequested) return;
                var bitmap = await DecodeAsync(bytes, token);
                if (CanUse && !token.IsCancellationRequested && _cells.TryGetValue(image, out var cell) &&
                    cell.Tile == tile && ReferenceEquals(cell.Container.Content, tile))
                {
                    image.Source = bitmap;
                    glyph.Visibility = Visibility.Collapsed;
                    if (image.IsLoaded) UiMotion.Reveal(image, MotionCue.Fade);
                }
            }
            finally { _previewSlots.Release(); }
        }
        catch (OperationCanceledException) { }
        catch (Exception) { /* A failed sample keeps the type icon. */ }
        finally
        {
            if (_thumbnailRequests.TryGetValue(image, out var current) && current == request) _thumbnailRequests.Remove(image);
            request.Dispose();
        }
    }

    private static async Task<BitmapImage> DecodeAsync(byte[] bytes, CancellationToken token)
    {
        try
        {
            using var memory = new MemoryStream(bytes, writable: false);
            using var stream = memory.AsRandomAccessStream();
            var bitmap = new BitmapImage { AutoPlay = false };
            await bitmap.SetSourceAsync(stream).AsTask(token);
            return bitmap;
        }
        catch when (!token.IsCancellationRequested)
        {
            byte[]? pngBytes = await Task.Run(() => SkiaImageFallback.TryConvertBytesToPng(bytes, 1024), token);
            if (pngBytes == null) throw;
            using var fallbackMemory = new MemoryStream(pngBytes, writable: false);
            using var fallbackStream = fallbackMemory.AsRandomAccessStream();
            var bitmap = new BitmapImage { AutoPlay = false };
            await bitmap.SetSourceAsync(fallbackStream).AsTask(token);
            return bitmap;
        }
    }

    private void OpenPreview_Click(object sender, RoutedEventArgs args)
    {
        if (sender is Button { Tag: BrowserResourceTile tile } button) OpenPreview(tile, button);
    }

    private void OpenPreview(BrowserResourceTile tile, FrameworkElement anchor)
    {
        if (!CanUse || tile.Resource.Kind != BrowserResourceKind.Image || XamlRoot == null) return;
        CancelPreview();
        PreviewSurface.Width = Math.Clamp(XamlRoot.Size.Width - 68, 100, 540);
        PreviewSurface.Height = Math.Clamp(XamlRoot.Size.Height - 126, 110, 425);
        PreviewFlyout.ShowAt(anchor, new FlyoutShowOptions { Placement = _compact ? FlyoutPlacementMode.Top : FlyoutPlacementMode.Left });
        BeginLargePreview(tile);
    }

    private void BeginLargePreview(BrowserResourceTile tile)
    {
        _largeRequest?.Cancel();
        _previewTile = tile;
        _smallPreview = false;
        LargePreviewImage.Source = null;
        PreviewUnavailable.Visibility = Visibility.Collapsed;
        PreviewProgress.Visibility = Visibility.Visible;
        PreviewProgress.IsActive = true;
        UpdatePreviewText();
        var request = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _largeRequest = request;
        _ = LoadLargePreviewAsync(tile, request);
    }

    private async Task LoadLargePreviewAsync(BrowserResourceTile tile, CancellationTokenSource request)
    {
        var token = request.Token;
        try
        {
            var bytes = await _preview(tile.Resource, token);
            token.ThrowIfCancellationRequested();
            bool small = bytes is not { Length: > 0 and <= MaxPreviewBytes };
            if (small) bytes = await tile.Resource.GetThumbnailAsync(token);
            if (bytes == null || bytes.Length == 0 || bytes.Length > (small ? MaxThumbnailBytes : MaxPreviewBytes)) return;
            var bitmap = await DecodeAsync(bytes, token);
            if (CanUse && !token.IsCancellationRequested && _largeRequest == request && _previewTile == tile)
            {
                _smallPreview = small;
                LargePreviewImage.Source = bitmap;
                UiMotion.Reveal(LargePreviewImage, MotionCue.Fade);
                UpdatePreviewText();
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception) { /* Saving can still work when a display preview is unavailable. */ }
        finally
        {
            if (_largeRequest == request)
            {
                _largeRequest = null;
                PreviewProgress.IsActive = false;
                PreviewProgress.Visibility = Visibility.Collapsed;
                PreviewUnavailable.Visibility = LargePreviewImage.Source == null ? Visibility.Visible : Visibility.Collapsed;
            }
            request.Dispose();
        }
    }

    private void UpdatePreviewText()
    {
        if (_previewTile is not { } tile) return;
        var item = tile.Resource;
        PreviewTitle.Text = tile.Name;
        PreviewCaption.Text = (tile.HasSize ? $"网页显示图 · {item.Width} × {item.Height}" : "网页显示图 · 尺寸未知") +
            (_smallPreview ? " · 缩略预览" : "") + (tile.OnPage ? "" : " · 已离开网页列表");
        PreviewDetail.Text = !item.HasOriginalCandidate ? "将保存网页提供的这个版本。" :
            item.HasDeclaredOriginal ? item.HasVerifiedOriginal ? "原图链接已验证可读取，原图尺寸未知。" :
                "网页提供了原图链接，保存时会尝试读取，原图尺寸未知。" :
            item.HasVerifiedOriginal ? "网页候选图已验证可读取，候选图尺寸未知。" :
                "网页提供了较高清晰度的候选图，保存时会尝试读取，候选图尺寸未知。";
        PreviewSelectButton.Content = _picked.ContainsKey(item.Key) ? "取消选择" : "选择这张";
    }

    private void PreviewSelect_Click(object sender, RoutedEventArgs args)
    {
        if (_previewTile is not { } tile || !CanUse) return;
        ReadVisibleSelection();
        if (_picked.ContainsKey(tile.Resource.Key)) RemoveChoice(tile);
        else AddChoice(tile);
        ApplyFilters(readNative: false, forceSelection: true);
    }

    private void ClosePreview_Click(object sender, RoutedEventArgs args) => PreviewFlyout.Hide();

    private void Preview_Closed(object? sender, object args) => CancelPreview();
    private void CancelPreview()
    {
        var active = _largeRequest;
        _largeRequest = null;
        active?.Cancel();
        _previewTile = null;
        LargePreviewImage.Source = null;
        PreviewProgress.IsActive = false;
        PreviewProgress.Visibility = Visibility.Collapsed;
        PreviewUnavailable.Visibility = Visibility.Collapsed;
        PreviewTitle.Text = PreviewCaption.Text = PreviewDetail.Text = "";
    }
}

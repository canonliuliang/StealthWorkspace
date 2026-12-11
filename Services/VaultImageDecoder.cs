using Microsoft.UI.Xaml.Media.Imaging;
using StealthWorkspace.Models;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace StealthWorkspace.Services;

internal static class VaultImageDecoder
{
    internal readonly record struct DecodedImage(SoftwareBitmapSource Source, int Width, int Height);

    internal sealed class OpenedImage : IDisposable
    {
        internal OpenedImage(SkiaImageFallback.OpenedSkiaImage skia)
        {
            Skia = skia;
        }

        private readonly Stream? _input;
        private readonly IRandomAccessStream? _stream;

        internal OpenedImage(Stream input, IRandomAccessStream stream, BitmapDecoder decoder)
        {
            _input = input;
            _stream = stream;
            Decoder = decoder;
        }

        internal IRandomAccessStream? Stream => _stream;
        internal BitmapDecoder? Decoder { get; }
        internal SkiaImageFallback.OpenedSkiaImage? Skia { get; }
        internal bool IsSkiaFallback => Skia != null;
        internal uint OrientedPixelWidth => Skia?.OrientedPixelWidth ?? Decoder!.OrientedPixelWidth;
        internal uint OrientedPixelHeight => Skia?.OrientedPixelHeight ?? Decoder!.OrientedPixelHeight;
        internal uint FrameCount => Skia?.FrameCount ?? Decoder!.FrameCount;

        public void Dispose()
        {
            try { Skia?.Dispose(); }
            finally
            {
                try { _stream?.Dispose(); }
                finally { _input?.Dispose(); }
            }
        }
    }

    internal static Task<OpenedImage> OpenAsync(VaultItem item, CancellationToken token) => Task.Run(async () =>
    {
        token.ThrowIfCancellationRequested();
        Stream input = VaultService.Instance.OpenDecryptedStream(item, token);
        IRandomAccessStream? stream = null;
        try
        {
            stream = input.AsRandomAccessStream();
            return new OpenedImage(input, stream, await BitmapDecoder.CreateAsync(stream).AsTask(token).ConfigureAwait(false));
        }
        catch (Exception wicEx) when (!token.IsCancellationRequested)
        {
            // Read via Skia BEFORE disposing stream, since AsRandomAccessStream().Dispose() closes input.
            var skia = SkiaImageFallback.TryOpen(input);
            try { stream?.Dispose(); } finally { input.Dispose(); }
            if (skia != null)
                return new OpenedImage(skia);
            throw new InvalidDataException($"无法解码图片（0x{wicEx.HResult:X8}）。", wicEx);
        }
        catch
        {
            try { stream?.Dispose(); } finally { input.Dispose(); }
            throw;
        }
    }, token);

    internal static async Task<SoftwareBitmapSource> DecodeThumbnailAsync(VaultItem item, uint maxEdge, CancellationToken token)
    {
        if (await VaultThumbnailCache.TryCreateSourceAsync(item, token) is { } cached)
            return cached;

        using var opened = await OpenAsync(item, token);
        SoftwareBitmap bitmap = await DecodeToSoftwareBitmapAsync(opened, maxEdge, token, 16 * 1024 * 1024, fastThumbnail: true);
        VaultThumbnailCache.StoreFromSoftwareBitmap(item, bitmap);
        return await CreateSourceAsync(bitmap, token);
    }

    internal static async Task<SoftwareBitmap> DecodeToSoftwareBitmapAsync(OpenedImage opened, uint maxEdge, CancellationToken token,
        ulong maxPixels = 16 * 1024 * 1024, bool fastThumbnail = false)
    {
        if (opened.Skia is { } skia)
        {
            return await Task.Run(() =>
            {
                token.ThrowIfCancellationRequested();
                return skia.DecodeFrameToSoftwareBitmap(0, maxEdge, maxPixels, BitmapAlphaMode.Premultiplied);
            }, token);
        }
        return await DecodeToSoftwareBitmapAsync(opened.Decoder!, maxEdge, token, maxPixels, fastThumbnail);
    }

    internal static Task<SoftwareBitmap> DecodeToSoftwareBitmapAsync(BitmapDecoder decoder, uint maxEdge, CancellationToken token,
        ulong maxPixels = 16 * 1024 * 1024, bool fastThumbnail = false) => Task.Run(async () =>
    {
        var size = GetDecodeSize(decoder.PixelWidth, decoder.PixelHeight, maxEdge, maxPixels);
        bool isThumb = fastThumbnail || maxEdge <= 480;
        var transform = new BitmapTransform
        {
            ScaledWidth = size.Width,
            ScaledHeight = size.Height,
            InterpolationMode = isThumb ? BitmapInterpolationMode.Linear : BitmapInterpolationMode.Fant
        };
        return await decoder.GetSoftwareBitmapAsync(
            BitmapPixelFormat.Bgra8,
            BitmapAlphaMode.Premultiplied,
            transform,
            ExifOrientationMode.RespectExifOrientation,
            isThumb ? ColorManagementMode.DoNotColorManage : ColorManagementMode.ColorManageToSRgb).AsTask(token).ConfigureAwait(false);
    }, token);

    internal static async Task<DecodedImage> DecodeAsync(VaultItem item, uint maxEdge, CancellationToken cancellationToken,
        ulong maxPixels = 16 * 1024 * 1024)
    {
        using var image = await OpenAsync(item, cancellationToken);
        return await DecodeAsync(image, maxEdge, cancellationToken, maxPixels);
    }

    internal static async Task<DecodedImage> DecodeAsync(OpenedImage opened, uint maxEdge, CancellationToken token,
        ulong maxPixels = 16 * 1024 * 1024)
    {
        SoftwareBitmap bitmap = await DecodeToSoftwareBitmapAsync(opened, maxEdge, token, maxPixels, fastThumbnail: maxEdge <= 480);
        int width = bitmap.PixelWidth, height = bitmap.PixelHeight;
        return new(await CreateSourceAsync(bitmap, token), width, height);
    }

    internal static async Task<DecodedImage> DecodeAsync(BitmapDecoder decoder, uint maxEdge, CancellationToken token,
        ulong maxPixels = 16 * 1024 * 1024)
    {
        SoftwareBitmap bitmap = await DecodeToSoftwareBitmapAsync(decoder, maxEdge, token, maxPixels, fastThumbnail: maxEdge <= 480);
        int width = bitmap.PixelWidth, height = bitmap.PixelHeight;
        return new(await CreateSourceAsync(bitmap, token), width, height);
    }

    // WinUI retains this exact SoftwareBitmap so it can later render into a
    // software surface (for example, after a GPU reset or a RenderTargetBitmap).
    // Accept ownership: once handed to XAML, only the source may close its pixels.
    internal static async Task<SoftwareBitmapSource> CreateSourceAsync(SoftwareBitmap bitmap, CancellationToken token)
    {
        var source = new SoftwareBitmapSource();
        try
        {
            await SetPixelsAsync(source, bitmap, token);
            token.ThrowIfCancellationRequested();
            return source;
        }
        catch
        {
            source.Dispose();
            throw;
        }
    }

    internal static async Task SetPixelsAsync(SoftwareBitmapSource source, SoftwareBitmap bitmap, CancellationToken token)
    {
        bool handedToXaml = false;
        try
        {
            token.ThrowIfCancellationRequested();
            var upload = source.SetBitmapAsync(bitmap);
            await upload;
            handedToXaml = true;
        }
        finally { if (!handedToXaml) bitmap.Dispose(); }
    }

    internal static async Task ReleaseAsync(Microsoft.UI.Xaml.Controls.Image image, Task? pendingFrames = null)
    {
        var source = image.Source as SoftwareBitmapSource;
        image.Source = null;
        if (source == null) return;
        var dispatcher = image.DispatcherQueue;
        if (pendingFrames != null)
        {
            try { await pendingFrames; }
            catch (Exception ex) { AppLog.Warn("停止图像帧更新：" + ex.GetType().Name); }
        }
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // A method group on the WinRT source can be projected as the source
        // itself. Queue a managed closure so it marshals as a DispatcherQueueHandler.
        void CloseSource()
        {
            try { source.Dispose(); }
            catch (Exception ex) { AppLog.Warn("释放图像表面：" + ex.GetType().Name); }
            finally { closed.TrySetResult(); }
        }
        if (!dispatcher.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, CloseSource)) CloseSource();
        await closed.Task;
    }

    internal static (uint Width, uint Height) GetDecodeSize(uint width, uint height, uint maxEdge, ulong maxPixels)
    {
        if (width == 0 || height == 0 || maxEdge == 0 || maxPixels == 0)
            throw new InvalidDataException("图片尺寸无效。");
        // Preserve narrow long images instead of reducing all images to a 4096px
        // long edge. A separate pixel budget bounds the uncompressed allocation.
        double scale = Math.Min(1.0, Math.Min(maxEdge / (double)Math.Max(width, height),
            Math.Sqrt(maxPixels / ((double)width * height))));
        return (Math.Max(1u, (uint)(width * scale)), Math.Max(1u, (uint)(height * scale)));
    }
}

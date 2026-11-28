using Microsoft.UI.Xaml.Media.Imaging;
using StealthWorkspace.Models;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace StealthWorkspace.Services;

internal static class VaultImageDecoder
{
    internal readonly record struct DecodedImage(SoftwareBitmapSource Source, int Width, int Height);

    internal sealed class OpenedImage(Stream input, IRandomAccessStream stream, BitmapDecoder decoder) : IDisposable
    {
        internal IRandomAccessStream Stream { get; } = stream;
        internal BitmapDecoder Decoder { get; } = decoder;
        public void Dispose() { try { Stream.Dispose(); } finally { input.Dispose(); } }
    }

    internal static Task<OpenedImage> OpenAsync(VaultItem item, CancellationToken token) => Task.Run(async () =>
    {
        token.ThrowIfCancellationRequested();
        Stream input = VaultService.Instance.OpenDecryptedStream(item);
        IRandomAccessStream? stream = null;
        try
        {
            stream = input.AsRandomAccessStream();
            return new OpenedImage(input, stream, await BitmapDecoder.CreateAsync(stream).AsTask(token).ConfigureAwait(false));
        }
        catch { stream?.Dispose(); input.Dispose(); throw; }
    }, token);

    internal static async Task<DecodedImage> DecodeAsync(VaultItem item, uint maxEdge, CancellationToken cancellationToken,
        ulong maxPixels = 16 * 1024 * 1024)
    {
        using var image = await OpenAsync(item, cancellationToken);
        return await DecodeAsync(image.Decoder, maxEdge, cancellationToken, maxPixels);
    }

    internal static async Task<DecodedImage> DecodeAsync(BitmapDecoder decoder, uint maxEdge, CancellationToken token,
        ulong maxPixels = 16 * 1024 * 1024)
    {
        SoftwareBitmap bitmap = await Task.Run(async () =>
        {
            var size = GetDecodeSize(decoder.PixelWidth, decoder.PixelHeight, maxEdge, maxPixels);
            var transform = new BitmapTransform { ScaledWidth = size.Width, ScaledHeight = size.Height, InterpolationMode = BitmapInterpolationMode.Fant };
            return await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
                transform, ExifOrientationMode.RespectExifOrientation, ColorManagementMode.ColorManageToSRgb).AsTask(token).ConfigureAwait(false);
        }, token);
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

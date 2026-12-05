using System.Text.Json;
using StealthWorkspace.Models;
using StealthWorkspace.Services;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace StealthWorkspace.Controls;

public sealed partial class BrowserTabControl
{
    private async Task<byte[]?> ReadResourcePreviewAsync(BrowserPageResource item, bool expanded, CancellationToken token)
    {
        if (!IsForegroundTab || _hookedCore is not { } core || item.Kind != BrowserResourceKind.Image ||
            item.LoadedImage is not { Length: > 0 } source) return null;
        RequireResourceDocument(core, item.Document, token);
        try
        {
            if (item.PreviewId > 0)
            {
                // A cancelled popup drops its result. Let an in-progress
                // browser encode finish before admitting another large canvas.
                var result = await ResourceProtocolAsync(core, "Runtime.evaluate", new
                {
                    expression = $"{ResourceThumbnailScript.Value}({item.PreviewId},{JsonSerializer.Serialize(source)},{(expanded ? "true" : "false")})",
                    contextId = item.Document.ContextId, awaitPromise = true, returnByValue = true
                }, expanded ? item.Document.Lifetime : token, expanded ? 8 : 4);
                RequireResourceDocument(core, item.Document, token);
                string? encoded = ResourceValue(result).GetString();
                if (encoded is { Length: > 0 } && encoded.Length <= (expanded ? 1_398_104 : 48000))
                    return Convert.FromBase64String(encoded);
            }

            // A remote CDN image can be displayed by the browser but cannot be
            // sampled by a page canvas. A recycled element can disappear, too.
            // In either case only consult the already-loaded top-frame raster.
            if ((long)item.Width * item.Height > (expanded ? 64_000_000 : 16_000_000) ||
                !Uri.TryCreate(source, UriKind.Absolute, out var url) || url.Scheme is not ("http" or "https")) return null;
            var cached = await TryReadCachedResourceAsync(core, item, source, token,
                byteLimit: expanded ? 16 * 1024 * 1024 : 4 * 1024 * 1024, bitmapOnly: true);
            if (cached == null) return null;
            using Stream input = cached.Value.Stream;
            var preview = await Task.Run(() => ScaleCachedPreviewAsync(input, expanded, token), token);
            RequireResourceDocument(core, item.Document, token);
            return preview;
        }
        catch (OperationCanceledException) { throw; }
        catch { return null; } // Previews are optional; the original may still be saved.
    }

    private static async Task<byte[]?> ScaleCachedPreviewAsync(Stream input, bool expanded, CancellationToken token)
    {
        using var source = input.AsRandomAccessStream();
        try
        {
            var decoder = await BitmapDecoder.CreateAsync(source).AsTask(token);
            if ((long)decoder.PixelWidth * decoder.PixelHeight > (expanded ? 64_000_000 : 16_000_000)) return null;
            uint edge = expanded ? 1024u : 256u;
            var size = VaultImageDecoder.GetDecodeSize(decoder.PixelWidth, decoder.PixelHeight, edge, (ulong)edge * edge);
            var transform = new BitmapTransform { ScaledWidth = size.Width, ScaledHeight = size.Height, InterpolationMode = BitmapInterpolationMode.Fant };
            using var pixels = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, expanded ? BitmapAlphaMode.Premultiplied : BitmapAlphaMode.Ignore, transform,
                ExifOrientationMode.RespectExifOrientation, ColorManagementMode.ColorManageToSRgb).AsTask(token);
            async Task<byte[]?> EncodeAsync(Guid format, ulong limit)
            {
                using var output = new InMemoryRandomAccessStream();
                var encoder = await BitmapEncoder.CreateAsync(format, output).AsTask(token);
                encoder.SetSoftwareBitmap(pixels);
                await encoder.FlushAsync().AsTask(token);
                if (output.Size == 0 || output.Size > limit) return null;
                output.Seek(0);
                using var stream = output.AsStreamForRead();
                var bytes = new byte[(int)output.Size];
                await stream.ReadExactlyAsync(bytes, token);
                return bytes;
            }
            if (expanded && await EncodeAsync(BitmapEncoder.PngEncoderId, 1024 * 1024) is { } png) return png;
            return await EncodeAsync(BitmapEncoder.JpegEncoderId, expanded ? 1024 * 1024u : 48 * 1024u);
        }
        catch when (!token.IsCancellationRequested)
        {
            // Fallback to built-in SkiaSharp (libwebp) when Windows lacks WebP Image Extensions.
            return SkiaImageFallback.TryScaleToPreviewBytes(input, expanded);
        }
    }
}

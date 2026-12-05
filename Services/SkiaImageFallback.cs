using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using SkiaSharp;
using Windows.Graphics.Imaging;

namespace StealthWorkspace.Services;

/// <summary>
/// Built-in SkiaSharp (libwebp) image decoder used as an automatic fallback when
/// Windows Imaging Component (WIC) lacks a codec (for example, WebP Image Extensions
/// not installed on clean Windows 10/11 systems) or cannot decode an image stream.
/// Decodes strictly in memory without writing temporary plaintext files to disk.
/// </summary>
internal static class SkiaImageFallback
{
    private const int MaxFallbackBytes = 128 * 1024 * 1024; // 128 MiB safety cap

    internal sealed class OpenedSkiaImage : IDisposable
    {
        private readonly SKData _data;
        private readonly SKCodec _codec;
        private readonly SKCodecFrameInfo[] _frames;
        private SKBitmap? _animCanvas;
        private int _lastDecodedFrame = -1;
        private bool _disposed;

        internal OpenedSkiaImage(SKData data, SKCodec codec)
        {
            _data = data;
            _codec = codec;
            _frames = codec.FrameInfo ?? Array.Empty<SKCodecFrameInfo>();
        }

        internal SKEncodedImageFormat EncodedFormat => _codec.EncodedFormat;
        internal SKEncodedOrigin Origin => _codec.EncodedOrigin;
        internal int RawWidth => _codec.Info.Width;
        internal int RawHeight => _codec.Info.Height;

        internal bool SwapsAxes => Origin is SKEncodedOrigin.LeftTop or SKEncodedOrigin.RightTop
            or SKEncodedOrigin.RightBottom or SKEncodedOrigin.LeftBottom;

        internal uint OrientedPixelWidth => (uint)(SwapsAxes ? RawHeight : RawWidth);
        internal uint OrientedPixelHeight => (uint)(SwapsAxes ? RawWidth : RawHeight);
        internal uint FrameCount => (uint)Math.Max(1, _codec.FrameCount);

        /// <summary>0 means infinite loop (matching WIC /anim/LoopCount semantics); positive N means play N times.</summary>
        internal uint LoopCount
        {
            get
            {
                int rep = _codec.RepetitionCount;
                if (rep < 0) return 0; // infinite
                return (uint)(rep + 1);
            }
        }

        internal uint GetFrameDurationMs(int frameIndex)
        {
            if (frameIndex >= 0 && frameIndex < _frames.Length)
            {
                int ms = _frames[frameIndex].Duration;
                if (ms > 0) return (uint)Math.Max(ms, 10);
            }
            return 100u;
        }

        internal SoftwareBitmap DecodeFrameToSoftwareBitmap(int frameIndex, uint maxEdge, ulong maxPixels, BitmapAlphaMode alphaMode)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (RawWidth <= 0 || RawHeight <= 0)
                throw new InvalidDataException("图片尺寸无效。");

            var (targetW, targetH) = VaultImageDecoder.GetDecodeSize(OrientedPixelWidth, OrientedPixelHeight, maxEdge, maxPixels);
            var skAlpha = alphaMode == BitmapAlphaMode.Premultiplied ? SKAlphaType.Premul : SKAlphaType.Unpremul;
            var rawInfo = new SKImageInfo(RawWidth, RawHeight, SKColorType.Bgra8888, skAlpha);

            SKBitmap sourceBitmap;
            bool ownsSource;

            if (FrameCount > 1)
            {
                if (_animCanvas == null || _animCanvas.Width != RawWidth || _animCanvas.Height != RawHeight || _animCanvas.AlphaType != skAlpha)
                {
                    _animCanvas?.Dispose();
                    _animCanvas = new SKBitmap(rawInfo);
                    _lastDecodedFrame = -1;
                }

                int idx = Math.Clamp(frameIndex, 0, (int)FrameCount - 1);
                int required = idx < _frames.Length ? _frames[idx].RequiredFrame : -1;

                // Ensure prior frame dependency is satisfied on our persistent animation canvas.
                if (required < 0)
                {
                    _animCanvas.Erase(SKColors.Transparent);
                    var opts = new SKCodecOptions(idx);
                    var res = _codec.GetPixels(rawInfo, _animCanvas.GetPixels(), opts);
                    if (res is not (SKCodecResult.Success or SKCodecResult.IncompleteInput))
                        throw new InvalidDataException($"内置解码器无法解码第 {idx} 帧（{res}）。");
                }
                else
                {
                    // If caller skipped ahead, replay from frame 0 or last decoded frame.
                    int start = (_lastDecodedFrame >= 0 && _lastDecodedFrame < idx && required <= _lastDecodedFrame)
                        ? _lastDecodedFrame + 1
                        : 0;
                    if (start == 0) _animCanvas.Erase(SKColors.Transparent);
                    for (int f = start; f <= idx; f++)
                    {
                        int req = f < _frames.Length ? _frames[f].RequiredFrame : -1;
                        if (req < 0) _animCanvas.Erase(SKColors.Transparent);
                        var opts = req >= 0 ? new SKCodecOptions(f, req) : new SKCodecOptions(f);
                        var res = _codec.GetPixels(rawInfo, _animCanvas.GetPixels(), opts);
                        if (res is not (SKCodecResult.Success or SKCodecResult.IncompleteInput))
                            throw new InvalidDataException($"内置解码器无法解码第 {f} 帧（{res}）。");
                    }
                }
                _lastDecodedFrame = idx;
                sourceBitmap = _animCanvas;
                ownsSource = false;
            }
            else
            {
                sourceBitmap = new SKBitmap(rawInfo);
                ownsSource = true;
                var res = _codec.GetPixels(rawInfo, sourceBitmap.GetPixels());
                if (res is not (SKCodecResult.Success or SKCodecResult.IncompleteInput))
                {
                    sourceBitmap.Dispose();
                    throw new InvalidDataException($"内置解码器无法解码图像（{res}）。");
                }
            }

            SKBitmap? transformed = null;
            try
            {
                bool needsTransform = Origin != SKEncodedOrigin.TopLeft ||
                                      (uint)sourceBitmap.Width != targetW ||
                                      (uint)sourceBitmap.Height != targetH;
                SKBitmap finalBitmap = sourceBitmap;

                if (needsTransform)
                {
                    var dstInfo = new SKImageInfo((int)targetW, (int)targetH, SKColorType.Bgra8888, skAlpha);
                    transformed = new SKBitmap(dstInfo);
                    using var canvas = new SKCanvas(transformed);
                    canvas.Clear(SKColors.Transparent);

                    ApplyOrientationAndScale(canvas, Origin, RawWidth, RawHeight, (int)targetW, (int)targetH);
                    using var img = SKImage.FromBitmap(sourceBitmap);
                    using var paint = new SKPaint { IsAntialias = true };
                    canvas.DrawImage(img, 0, 0, new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear), paint);
                    canvas.Flush();
                    finalBitmap = transformed;
                }

                return CopyToSoftwareBitmap(finalBitmap, alphaMode);
            }
            finally
            {
                transformed?.Dispose();
                if (ownsSource) sourceBitmap.Dispose();
            }
        }

        internal bool TryDecodeRawFrame0(SKImageInfo rawInfo, SKBitmap target)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var res = FrameCount > 1
                ? _codec.GetPixels(rawInfo, target.GetPixels(), new SKCodecOptions(0))
                : _codec.GetPixels(rawInfo, target.GetPixels());
            return res is SKCodecResult.Success or SKCodecResult.IncompleteInput;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _animCanvas?.Dispose();
            _animCanvas = null;
            _codec.Dispose();
            _data.Dispose();
        }
    }

    internal static byte[]? TryScaleToPreviewBytes(Stream input, bool expanded)
    {
        try
        {
            using var opened = TryOpen(input);
            if (opened == null) return null;
            long totalPixels = (long)opened.OrientedPixelWidth * opened.OrientedPixelHeight;
            if (totalPixels <= 0 || totalPixels > (expanded ? 64_000_000L : 16_000_000L)) return null;

            uint edge = expanded ? 1024u : 256u;
            var (targetW, targetH) = VaultImageDecoder.GetDecodeSize(opened.OrientedPixelWidth, opened.OrientedPixelHeight, edge, (ulong)edge * edge);

            var rawInfo = new SKImageInfo(opened.RawWidth, opened.RawHeight, SKColorType.Bgra8888, SKAlphaType.Premul);
            using var rawBitmap = new SKBitmap(rawInfo);
            var res = DecodeFrame0Raw(opened, rawInfo, rawBitmap);
            if (!res) return null;

            var dstInfo = new SKImageInfo((int)targetW, (int)targetH, SKColorType.Bgra8888, expanded ? SKAlphaType.Premul : SKAlphaType.Opaque);
            using var dstBitmap = new SKBitmap(dstInfo);
            using (var canvas = new SKCanvas(dstBitmap))
            {
                canvas.Clear(expanded ? SKColors.Transparent : SKColors.White);
                ApplyOrientationAndScale(canvas, opened.Origin, opened.RawWidth, opened.RawHeight, (int)targetW, (int)targetH);
                using var img = SKImage.FromBitmap(rawBitmap);
                using var paint = new SKPaint { IsAntialias = true };
                canvas.DrawImage(img, 0, 0, new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear), paint);
                canvas.Flush();
            }

            using var finalImage = SKImage.FromBitmap(dstBitmap);
            if (expanded)
            {
                using var png = finalImage.Encode(SKEncodedImageFormat.Png, 100);
                if (png != null && png.Size is > 0 and <= 1024 * 1024) return png.ToArray();
                using var jpg = finalImage.Encode(SKEncodedImageFormat.Jpeg, 86);
                if (jpg != null && jpg.Size is > 0 and <= 1024 * 1024) return jpg.ToArray();
                return null;
            }
            else
            {
                foreach (int quality in new[] { 82, 70, 56 })
                {
                    using var jpg = finalImage.Encode(SKEncodedImageFormat.Jpeg, quality);
                    if (jpg != null && jpg.Size is > 0 and <= 48 * 1024) return jpg.ToArray();
                }
                return null;
            }
        }
        catch
        {
            return null;
        }
    }

    internal static byte[]? TryConvertBytesToPng(byte[] bytes, uint maxEdge = 1024)
    {
        if (bytes == null || bytes.Length < 12) return null;
        try
        {
            using var ms = new MemoryStream(bytes, writable: false);
            using var opened = TryOpen(ms);
            if (opened == null) return null;
            var (targetW, targetH) = VaultImageDecoder.GetDecodeSize(opened.OrientedPixelWidth, opened.OrientedPixelHeight, maxEdge, (ulong)maxEdge * maxEdge);
            var rawInfo = new SKImageInfo(opened.RawWidth, opened.RawHeight, SKColorType.Bgra8888, SKAlphaType.Premul);
            using var rawBitmap = new SKBitmap(rawInfo);
            if (!DecodeFrame0Raw(opened, rawInfo, rawBitmap)) return null;

            var dstInfo = new SKImageInfo((int)targetW, (int)targetH, SKColorType.Bgra8888, SKAlphaType.Premul);
            using var dstBitmap = new SKBitmap(dstInfo);
            using (var canvas = new SKCanvas(dstBitmap))
            {
                canvas.Clear(SKColors.Transparent);
                ApplyOrientationAndScale(canvas, opened.Origin, opened.RawWidth, opened.RawHeight, (int)targetW, (int)targetH);
                using var img = SKImage.FromBitmap(rawBitmap);
                using var paint = new SKPaint { IsAntialias = true };
                canvas.DrawImage(img, 0, 0, new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear), paint);
                canvas.Flush();
            }

            using var finalImage = SKImage.FromBitmap(dstBitmap);
            using var png = finalImage.Encode(SKEncodedImageFormat.Png, 100);
            return png is { Size: > 0 } ? png.ToArray() : null;
        }
        catch
        {
            return null;
        }
    }

    internal static async Task<VaultImageDecoder.DecodedImage?> TryDecodeFilePreviewAsync(string filePath, uint maxEdge, CancellationToken token)
    {
        try
        {
            SoftwareBitmap? bitmap = await Task.Run(async () =>
            {
                token.ThrowIfCancellationRequested();
                if (!SafeFileSystem.IsPlainPath(filePath) || SafeFileSystem.HasLinkReparsePoint(filePath)) return null;
                var info = new FileInfo(filePath);
                if (!info.Exists || info.Length is <= 0 or > MaxFallbackBytes) return null;

                await using var input = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var ras = input.AsRandomAccessStream();
                try
                {
                    var decoder = await BitmapDecoder.CreateAsync(ras).AsTask(token).ConfigureAwait(false);
                    var size = VaultImageDecoder.GetDecodeSize(decoder.PixelWidth, decoder.PixelHeight, maxEdge, (ulong)maxEdge * maxEdge);
                    var transform = new BitmapTransform { ScaledWidth = size.Width, ScaledHeight = size.Height, InterpolationMode = BitmapInterpolationMode.Fant };
                    return await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
                        transform, ExifOrientationMode.RespectExifOrientation, ColorManagementMode.ColorManageToSRgb).AsTask(token).ConfigureAwait(false);
                }
                catch when (!token.IsCancellationRequested)
                {
                    using var skia = TryOpen(input);
                    if (skia == null) return null;
                    return skia.DecodeFrameToSoftwareBitmap(0, maxEdge, (ulong)maxEdge * maxEdge, BitmapAlphaMode.Premultiplied);
                }
            }, token);

            if (bitmap == null) return null;
            int w = bitmap.PixelWidth, h = bitmap.PixelHeight;
            var source = await VaultImageDecoder.CreateSourceAsync(bitmap, token);
            return new VaultImageDecoder.DecodedImage(source, w, h);
        }
        catch (OperationCanceledException) { throw; }
        catch { return null; }
    }

    private static bool DecodeFrame0Raw(OpenedSkiaImage opened, SKImageInfo rawInfo, SKBitmap target)
    {
        // Decode directly through a fresh SKCodec call inside OpenedSkiaImage.
        return opened.TryDecodeRawFrame0(rawInfo, target);
    }

    internal static OpenedSkiaImage? TryOpen(Stream input)
    {
        if (input == null) return null;
        try
        {
            if (input.CanSeek) input.Position = 0;
            if (input.CanSeek && input.Length > MaxFallbackBytes) return null;

            using var ms = new MemoryStream(input.CanSeek ? (int)Math.Min(input.Length, MaxFallbackBytes) : 65536);
            byte[] buf = new byte[65536];
            int total = 0;
            int read;
            while ((read = input.Read(buf, 0, buf.Length)) > 0)
            {
                total += read;
                if (total > MaxFallbackBytes) return null;
                ms.Write(buf, 0, read);
            }
            if (total < 12) return null;

            SKData data = SKData.CreateCopy(ms.GetBuffer().AsSpan(0, total));
            SKCodec? codec = SKCodec.Create(data);
            if (codec == null || codec.Info.Width <= 0 || codec.Info.Height <= 0)
            {
                codec?.Dispose();
                data.Dispose();
                return null;
            }
            return new OpenedSkiaImage(data, codec);
        }
        catch
        {
            return null;
        }
    }

    private static void ApplyOrientationAndScale(SKCanvas canvas, SKEncodedOrigin origin, int rawW, int rawH, int dstW, int dstH)
    {
        bool swaps = origin is SKEncodedOrigin.LeftTop or SKEncodedOrigin.RightTop
            or SKEncodedOrigin.RightBottom or SKEncodedOrigin.LeftBottom;
        float orientedW = swaps ? rawH : rawW;
        float orientedH = swaps ? rawW : rawH;
        canvas.Scale(dstW / orientedW, dstH / orientedH);

        switch (origin)
        {
            case SKEncodedOrigin.TopRight:
                canvas.Translate(rawW, 0);
                canvas.Scale(-1, 1);
                break;
            case SKEncodedOrigin.BottomRight:
                canvas.Translate(rawW, rawH);
                canvas.RotateDegrees(180);
                break;
            case SKEncodedOrigin.BottomLeft:
                canvas.Translate(0, rawH);
                canvas.Scale(1, -1);
                break;
            case SKEncodedOrigin.LeftTop:
                canvas.Translate(rawH, 0);
                canvas.RotateDegrees(90);
                canvas.Translate(0, rawH);
                canvas.Scale(1, -1);
                break;
            case SKEncodedOrigin.RightTop:
                canvas.Translate(rawH, 0);
                canvas.RotateDegrees(90);
                break;
            case SKEncodedOrigin.RightBottom:
                canvas.Translate(0, rawW);
                canvas.RotateDegrees(270);
                canvas.Translate(0, rawH);
                canvas.Scale(1, -1);
                break;
            case SKEncodedOrigin.LeftBottom:
                canvas.Translate(0, rawW);
                canvas.RotateDegrees(270);
                break;
        }
    }

    private static SoftwareBitmap CopyToSoftwareBitmap(SKBitmap bitmap, BitmapAlphaMode alphaMode)
    {
        int byteCount = bitmap.ByteCount;
        byte[] managed = new byte[byteCount];
        Marshal.Copy(bitmap.GetPixels(), managed, 0, byteCount);
        return SoftwareBitmap.CreateCopyFromBuffer(
            managed.AsBuffer(),
            BitmapPixelFormat.Bgra8,
            bitmap.Width,
            bitmap.Height,
            alphaMode);
    }
}

using Microsoft.UI.Xaml.Media.Imaging;
using StealthWorkspace.Models;
using StealthWorkspace.Services;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace StealthWorkspace.Pages;

public sealed partial class PlayerPage
{
    private CancellationTokenSource? _webpPlayback;
    private Task _webpFrames = Task.CompletedTask;

    // Windows' WebP decoder returns composited canvas frames (including blending
    // and disposal). WinUI's BitmapImage plays GIFs but displays WebP frame zero.
    private async Task PlayWebpAsync(VaultImageDecoder.OpenedImage opened, MediaPreviewReads read, int version, uint width, uint height, SoftwareBitmapSource source)
    {
        var lifetime = read.Lifetime;
        _webpPlayback = lifetime;
        CancellationToken token = lifetime.Token;
        try
        {
            if (opened.Skia is { } skia)
            {
                uint repeats = skia.LoopCount;
                uint frameCount = skia.FrameCount;
                uint index = 0, completed = 0;
                uint maxEdge = Math.Max(width, height);
                while (true)
                {
                    uint duration = skia.GetFrameDurationMs((int)index);
                    await Task.Delay(TimeSpan.FromMilliseconds(Math.Max(duration, 10u)), token);
                    if (++index == frameCount)
                    {
                        if (++completed == repeats && repeats != 0) break;
                        index = 0;
                    }
                    int nextIdx = (int)index;
                    var pixels = await Task.Run(() =>
                    {
                        token.ThrowIfCancellationRequested();
                        return skia.DecodeFrameToSoftwareBitmap(nextIdx, maxEdge, 16 * 1024 * 1024, BitmapAlphaMode.Premultiplied);
                    }, token);
                    await VaultImageDecoder.SetPixelsAsync(source, pixels, token);
                }
                return;
            }

            var decoder = opened.Decoder!;
            uint wicRepeats = await ReadWebpPropertyAsync(decoder.BitmapContainerProperties, "/anim/LoopCount", token);
            var transform = new BitmapTransform { ScaledWidth = width, ScaledHeight = height, InterpolationMode = BitmapInterpolationMode.Fant };
            uint wicIndex = 0, wicCompleted = 0;
            var frame = await decoder.GetFrameAsync(wicIndex).AsTask(token);
            while (true)
            {
                // Wait on the displayed frame, including the final frame of a finite loop.
                uint duration = await ReadWebpPropertyAsync(frame.BitmapProperties, "/anmf/FrameDuration", token);
                await Task.Delay(TimeSpan.FromMilliseconds(Math.Max(duration, 10u)), token);
                if (++wicIndex == decoder.FrameCount)
                {
                    if (++wicCompleted == wicRepeats && wicRepeats != 0) break;
                    wicIndex = 0;
                }
                var pixels = await Task.Run(async () =>
                {
                    frame = await decoder.GetFrameAsync(wicIndex).AsTask(token).ConfigureAwait(false);
                    return await frame.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
                        transform, ExifOrientationMode.RespectExifOrientation, ColorManagementMode.ColorManageToSRgb).AsTask(token).ConfigureAwait(false);
                }, token);
                // Keep one displayed source for this animation. Replacing the
                // frame does not close a source still used by the compositor.
                await VaultImageDecoder.SetPixelsAsync(source, pixels, token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) when (!token.IsCancellationRequested && version == _loadVersion && !_cleanedUp)
        {
            AppLog.Warn("动态 WebP 播放中断：" + ex.GetType().Name);
            ShowPlaybackError("无法播放后续图像帧。");
        }
        catch (Exception) when (token.IsCancellationRequested || version != _loadVersion || _cleanedUp) { }
        finally
        {
            if (ReferenceEquals(_webpPlayback, lifetime)) _webpPlayback = null;
            try { opened.Dispose(); } finally { read.Dispose(); }
        }
    }

    private static async Task<uint> ReadWebpPropertyAsync(BitmapPropertiesView properties, string name, CancellationToken token)
    {
        var result = await properties.GetPropertiesAsync([name]).AsTask(token);
        return result.TryGetValue(name, out var value) ? Convert.ToUInt32(value.Value) : 0;
    }
}

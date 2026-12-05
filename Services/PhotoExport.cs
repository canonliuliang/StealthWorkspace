using Windows.Graphics.Imaging;

namespace StealthWorkspace.Services;

internal static class PhotoExport
{
    internal readonly record struct Metadata(bool Location, bool Camera);
    private const ulong MaxPixels = 64_000_000;

    internal static string CopyName(string name)
    {
        const string suffix = "-分享.png";
        string stem = Path.GetFileNameWithoutExtension(name);
        int length = Math.Min(stem.Length, 255 - suffix.Length);
        if (length > 0 && char.IsHighSurrogate(stem[length - 1])) length--;
        return stem[..length] + suffix;
    }

    internal static async Task<Metadata> InspectAsync(Stream input, CancellationToken token)
    {
        using var stream = input.AsRandomAccessStream();
        try
        {
            var decoder = await BitmapDecoder.CreateAsync(stream).AsTask(token).ConfigureAwait(false);
            var properties = await decoder.BitmapProperties.GetPropertiesAsync(
                ["System.GPS.Latitude", "System.GPS.Longitude", "System.GPS.LatitudeNumerator", "System.GPS.LongitudeNumerator",
                 "System.GPS.LatitudeRef", "System.GPS.LongitudeRef", "System.Photo.CameraManufacturer", "System.Photo.CameraModel"])
                .AsTask(token).ConfigureAwait(false);
            bool Has(string name) => properties.TryGetValue(name, out var property) && property?.Value != null;
            return new(properties.Any(p => p.Key.StartsWith("System.GPS.", StringComparison.Ordinal) && p.Value?.Value != null),
                Has("System.Photo.CameraManufacturer") || Has("System.Photo.CameraModel"));
        }
        catch when (!token.IsCancellationRequested)
        {
            using var skia = SkiaImageFallback.TryOpen(input);
            if (skia != null) return new(false, false);
            throw;
        }
    }

    internal static async Task WriteAsync(Stream input, Stream output, CancellationToken token)
    {
        SoftwareBitmap bitmap;
        using (var source = input.AsRandomAccessStream())
        {
            try
            {
                var decoder = await BitmapDecoder.CreateAsync(source).AsTask(token).ConfigureAwait(false);
                if ((ulong)decoder.PixelWidth * decoder.PixelHeight > MaxPixels)
                    throw new InvalidDataException("照片超过 6400 万像素，无法生成分享副本。");

                // A new encoder receives only the displayed pixels. EXIF, XMP, IPTC,
                // embedded thumbnails, comments and trailing payloads never reach the output.
                bitmap = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight,
                    new BitmapTransform(), ExifOrientationMode.RespectExifOrientation, ColorManagementMode.ColorManageToSRgb)
                    .AsTask(token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not InvalidDataException && !token.IsCancellationRequested)
            {
                using var skia = SkiaImageFallback.TryOpen(input);
                if (skia == null) throw;
                if ((ulong)skia.OrientedPixelWidth * skia.OrientedPixelHeight > MaxPixels)
                    throw new InvalidDataException("照片超过 6400 万像素，无法生成分享副本。");
                bitmap = skia.DecodeFrameToSoftwareBitmap(0, 65535, MaxPixels, BitmapAlphaMode.Straight);
            }
        }

        using (bitmap)
        {
            token.ThrowIfCancellationRequested();
            using var target = output.AsRandomAccessStream();
            var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, target).AsTask(token).ConfigureAwait(false);
            encoder.SetSoftwareBitmap(bitmap);
            await encoder.FlushAsync().AsTask(token).ConfigureAwait(false);
        }
    }
}

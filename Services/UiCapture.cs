using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics.Imaging;

namespace StealthWorkspace.Services;

internal static class UiCapture
{
    internal static async Task CaptureFixtureWindowAsync(string stem, string? currentAddress, string expectedAddress)
    {
        if (!SmokeTest.UiSmoke || !AppPaths.HasDataRootOverride || currentAddress != expectedAddress ||
            !Uri.TryCreate(expectedAddress, UriKind.Absolute, out var uri) || !uri.IsLoopback)
            throw new InvalidOperationException("A capture requires the isolated loopback fixture.");
        string output = Path.GetDirectoryName(SmokeTest.OutputPath!)!;
        var protection = BossKeyService.Instance;
        bool restore = protection.IsDisplayAffinityProtected;
        if (restore && !protection.SetDisplayAffinityProtection(false))
            throw new InvalidOperationException("The synthetic window could not be prepared for capture.");
        try
        {
            await File.WriteAllTextAsync(Path.Combine(output, stem + ".request"), "");
            string ready = Path.Combine(output, stem + ".ready");
            var elapsed = System.Diagnostics.Stopwatch.StartNew();
            while (!File.Exists(ready) && elapsed.Elapsed < TimeSpan.FromSeconds(20)) await Task.Delay(50);
            if (!File.Exists(ready)) throw new TimeoutException("The native window screenshot was not captured.");
        }
        finally
        {
            if (restore && !protection.SetDisplayAffinityProtection(true))
                throw new InvalidOperationException("The synthetic window's capture setting could not be restored.");
        }
    }

    // Render only synthetic test visuals, without driving or capturing the desktop.
    internal static async Task<byte[]> PixelsAsync(UIElement element)
    {
        if (!SmokeTest.Enabled) throw new InvalidOperationException("Test-only capture");
        var bitmap = new RenderTargetBitmap();
        await bitmap.RenderAsync(element);
        return (await bitmap.GetPixelsAsync()).ToArray();
    }

    internal static async Task SaveAsync(UIElement element, string name)
    {
        if (!SmokeTest.Enabled) throw new InvalidOperationException("Test-only capture");
        var bitmap = new RenderTargetBitmap();
        await bitmap.RenderAsync(element);
        byte[] pixels = (await bitmap.GetPixelsAsync()).ToArray();
        string path = Path.Combine(Path.GetDirectoryName(SmokeTest.OutputPath!)!, name);
        using var file = File.Create(path);
        using var random = file.AsRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, random);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
            (uint)bitmap.PixelWidth, (uint)bitmap.PixelHeight, 96, 96, pixels);
        await encoder.FlushAsync();
        SmokeTest.Report("visual capture: " + name);
    }
}

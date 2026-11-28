using StealthWorkspace.Pages;
using StealthWorkspace.Services;
using Windows.Graphics.Imaging;

namespace StealthWorkspace;

public sealed partial class MainWindow
{
    // Used only by --ui-smoke --ui-interactive --ui-fixture. Leave the rendered image
    // in the real window for an external WM_CLOSE instead of simulating Window.Close.
    private async Task OpenImageShutdownFixtureAsync()
    {
        if (!SmokeTest.InteractiveFixture || !AppPaths.HasDataRootOverride) throw new InvalidOperationException();
        var vault = VaultService.Instance;
        var item = vault.VisibleItems.Where(entry => entry.MediaType == "Image")
            .OrderByDescending(entry => entry.FileSizeBytes).FirstOrDefault();
        if (item == null)
        {
            string path = Path.Combine(Path.GetDirectoryName(SmokeTest.OutputPath!)!, $"StealthViewerFixture-{Guid.NewGuid():N}.jpg");
            try
            {
                await MediaAcceptance.CreateImageAsync(path, 6000, 4000, BitmapEncoder.JpegEncoderId);
                item = await vault.ImportFileAsync(path, shredOriginal: false);
            }
            finally { File.Delete(path); }
        }
        NavigateToVault();
        await Task.Delay(350);
        NavigateToPlayer(item);
        var player = (PlayerPage)NavFrame.Content;
        for (int i = 0; i < 300 && !player.IsImageReady && player.MediaError == null; i++) await Task.Delay(50);
        if (!player.IsImageReady) throw new InvalidOperationException("Image viewer did not render the shutdown fixture.");
        AppWindow.Closing += (_, _) =>
        {
            if (_windowClosed) return;
            var currentPage = NavFrame.Content;
            DispatcherQueue.TryEnqueue(() =>
            {
                if (_windowClosed) return;
                var destination = currentPage is SettingsPage ? typeof(VaultPage) : typeof(SettingsPage);
                NavigateToPage(destination, null, null, force: true);
                SmokeTest.Report("viewer close fixture: late navigation rejected=" + ReferenceEquals(NavFrame.Content, currentPage));
            });
        };
        SmokeTest.Report($"viewer close fixture ready: image={player.ImageDecodedSize.Width}x{player.ImageDecodedSize.Height}, bytes={item.FileSizeBytes}");
    }
}

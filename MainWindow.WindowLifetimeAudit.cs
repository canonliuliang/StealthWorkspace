using StealthWorkspace.Pages;
using StealthWorkspace.Services;

namespace StealthWorkspace
{
    public sealed partial class MainWindow
    {
        private async Task CheckWindowLifetimeAsync()
        {
            if (!SmokeTest.InteractiveFixture || !AppPaths.HasDataRootOverride)
                throw new InvalidOperationException("An isolated fixture is required.");
            try
            {
                await WaitAboutAsync(() => NavFrame.Content is BrowserPage { IsLoaded: true }, "initial browser");
                var page = (BrowserPage)NavFrame.Content;
                await using var fixture = new BrowserHttpFixture();
                await page.CheckWindowEndRaceAsync(fixture.Address);
                var settings = SettingsService.Instance.Data;
                settings.BossKeyAction = 0;
                settings.MuteOnBossKey = false;
                HandleBossKey();
                if (!_bossKeyMinimized || await BrowserWindow.OpenAsync(page, null) != null)
                    throw new InvalidOperationException("A queued open was accepted while the workspace was hidden.");
                RestoreFromBossKey();
                await WaitAboutAsync(() => CanOpenBrowserWindow, "restore after minimize");
                SmokeTest.Report("lifetime: minimized workspace rejects queued window and restores its opening policy");
                var open = BrowserWindow.OpenAsync(page, null);
                bool pendingAtLock = !open.IsCompleted;
                LockWorkspace();
                var result = await open;
                if (!pendingAtLock || result != null || BrowserWindow.All.Any() || VaultService.Instance.IsUnlocked)
                    throw new InvalidOperationException($"Window crossed a lock boundary (pending={pendingAtLock}).");
                SmokeTest.Report("lifetime: pending native open interrupted by lock");
                using var credential = await VaultService.Instance.VerifyPasswordAsync("Fixture-SmokeTest#123");
                if (!VaultService.Instance.ApplyUnlock(credential)) throw new InvalidOperationException("Fixture unlock failed.");
                OnUnlocked();
                await WaitAboutAsync(() => NavFrame.Content is BrowserPage { IsLoaded: true }, "next browser session");
                var child = await BrowserWindow.OpenAsync((BrowserPage)NavFrame.Content, fixture.Address + "/after-lock");
                if (child == null || BrowserWindow.All.Count() != 1) throw new InvalidOperationException("Reopening failed.");
                ShowCamouflage();
                if (BrowserWindow.All.Single().AppWindow.IsVisible) throw new InvalidOperationException("Covered child remained visible.");
                HideCamouflage();
                if (!BrowserWindow.All.Single().AppWindow.IsVisible) throw new InvalidOperationException("Child failed to restore.");
                SmokeTest.Report($"lifetime: close-ready primary={CurrentHandle} child={WinRT.Interop.WindowNative.GetWindowHandle(BrowserWindow.All.Single())}");
            }
            catch (Exception error)
            {
                SmokeTest.Report("lifetime failed: " + error);
                throw;
            }
        }
    }
}

namespace StealthWorkspace.Pages
{
    public sealed partial class BrowserPage
    {
        internal async Task CheckWindowEndRaceAsync(string url)
        {
            await SmokeSelectedTab!.NavigateAuditAsync(url + "/before-end");
            if (await BrowserWindow.OpenAsync(this, null) == null)
                throw new InvalidOperationException("Initial child failed to open.");
            var ending = BurnAllTabsAsync();
            bool pending = !ending.IsCompleted;
            var duringEnd = await BrowserWindow.OpenAsync(this, null);
            bool clean = await ending;
            if (!pending || !clean || duringEnd != null || BrowserWindow.All.Any())
                throw new InvalidOperationException($"Window crossed session end (pending={pending}, clean={clean}).");
            SmokeTest.Report("lifetime: open during pending session end rejected, previous window closed");
        }
    }
}

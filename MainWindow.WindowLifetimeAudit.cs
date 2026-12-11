using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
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
                async Task<BrowserPage> AuthenticateAsync()
                {
                    using var credential = await VaultService.Instance.VerifyPasswordAsync("Fixture-SmokeTest#123");
                    if (!VaultService.Instance.ApplyUnlock(credential)) throw new InvalidOperationException("Fixture authentication failed.");
                    OnUnlocked();
                    await WaitAboutAsync(() => NavFrame.Content is BrowserPage { CanOpenBrowserWindow: true, SmokeSelectedTab.IsLoaded: true }, "fresh authenticated browser");
                    return (BrowserPage)NavFrame.Content;
                }
                var settings = SettingsService.Instance.Data;
                settings.BossKeyAction = 0;
                settings.MuteOnBossKey = false;
                HandleBossKey();
                if (!_bossKeyMinimized || WorkspaceContent.Visibility != Visibility.Collapsed || await BrowserWindow.OpenAsync(page, null) != null)
                    throw new InvalidOperationException("A queued open was accepted while the workspace was hidden.");
                RestoreFromBossKey();
                await WaitAboutAsync(() => !_bossKeyMinimized && WorkspaceContent.Visibility == Visibility.Visible, "restore lock screen after minimize");
                if (CanAccessWorkspace || VaultService.Instance.IsUnlocked || NavFrame.Content is not LockPage)
                    throw new InvalidOperationException("Boss-key restoration did not require authentication.");
                SmokeTest.Report("lifetime: former minimize-only preference revokes the session and restores the lock screen");
                page = await AuthenticateAsync();
                var primaryPresenter = (OverlappedPresenter)AppWindow.Presenter;
                primaryPresenter.Minimize();
                await WaitAboutAsync(() => !VaultService.Instance.IsUnlocked && NavFrame.Content is LockPage, "main window minimized");
                primaryPresenter.Restore();
                await WaitAboutAsync(() => primaryPresenter.State != OverlappedPresenterState.Minimized, "main window restored");
                if (CanAccessWorkspace || NavFrame.Content is not LockPage || await BrowserWindow.OpenAsync(page, null) != null)
                    throw new InvalidOperationException("Ordinary restore re-opened a private page or window.");
                SmokeTest.Report("lifetime: ordinary primary minimize revokes authentication, native restore leaves only the lock page");
                page = await AuthenticateAsync();
                var open = BrowserWindow.OpenAsync(page, null);
                bool pendingAtLock = !open.IsCompleted;
                LockWorkspace();
                var result = await open;
                if (!pendingAtLock || result != null || BrowserWindow.All.Any() || VaultService.Instance.IsUnlocked)
                    throw new InvalidOperationException($"Window crossed a lock boundary (pending={pendingAtLock}).");
                OnUnlocked();
                NavigateToVault();
                NavFrame.Navigate(typeof(BookmarksPage));
                SetFullScreenMode(true);
                if (CanAccessWorkspace || NavFrame.Content is not LockPage || NavFrame.CanGoBack || _contentFullScreen ||
                    _navigation is { Visibility: Visibility.Visible }) throw new InvalidOperationException("Locked shell accepted private content.");
                int pickerCalls = 0;
                var selected = await WorkspaceNativeDialogs.PickAsync(() => { pickerCalls++; return Task.FromResult("fixture").AsAsyncOperation(); });
                var dialog = new Microsoft.UI.Xaml.Controls.ContentDialog { XamlRoot = RootGrid.XamlRoot, CloseButtonText = "关闭" };
                if (pickerCalls != 0 || selected != null || await WorkspaceDialogs.ShowAsync(dialog) != Microsoft.UI.Xaml.Controls.ContentDialogResult.None ||
                    !CanPresentDialog(allowOnLockPage: true)) throw new InvalidOperationException("Dialog authorization on the lock page was incorrect.");
                SmokeTest.Report("lifetime: pending open interrupted by lock, private routes, fullscreen, dialogs and pickers denied");
                page = await AuthenticateAsync();
                var child = await BrowserWindow.OpenAsync(page, fixture.Address + "/after-lock");
                if (child == null || BrowserWindow.All.Count() != 1) throw new InvalidOperationException("Reopening failed.");
                var window = BrowserWindow.All.Single();
                ((OverlappedPresenter)window.AppWindow.Presenter).Minimize();
                await WaitAboutAsync(() => !VaultService.Instance.IsUnlocked && NavFrame.Content is LockPage, "secondary window minimized");
                if (window.AcceptsNavigation || BrowserWindow.All.Any()) throw new InvalidOperationException("A private window survived secondary minimize.");
                SmokeTest.Report("lifetime: ordinary secondary minimize revokes the shared workspace and retires its HWND");
                page = await AuthenticateAsync();
                if (await BrowserWindow.OpenAsync(page, fixture.Address + "/before-cover") == null) throw new InvalidOperationException("Opening before cover failed.");
                window = BrowserWindow.All.Single();
                ShowCamouflage();
                NavigateToVault();
                NavFrame.Navigate(typeof(BookmarksPage));
                if (window.AppWindow.IsVisible || window.Content.Visibility != Visibility.Collapsed || window.AcceptsNavigation || NavFrame.Content is not LockPage || VaultService.Instance.IsUnlocked)
                    throw new InvalidOperationException("Covered workspace exposed a private surface.");
                HideCamouflage();
                if (CanAccessWorkspace || window.BrowserVisible || window.AcceptsNavigation || NavFrame.Content is not LockPage)
                    throw new InvalidOperationException("Dismissing the cover recovered a private surface.");
                SmokeTest.Report("lifetime: emergency cover revokes native and XAML content, dismissing it returns only to the lock page");
                page = await AuthenticateAsync();
                if (await BrowserWindow.OpenAsync(page, fixture.Address + "/service-lock") == null) throw new InvalidOperationException("New session failed to open.");
                window = BrowserWindow.All.Single();
                VaultService.Instance.Lock();
                if (!_isLocked || CanAccessWorkspace || NavFrame.Content is not LockPage || window.Content.Visibility != Visibility.Collapsed || window.AcceptsNavigation)
                    throw new InvalidOperationException("Service lock left a private surface active.");
                page = await AuthenticateAsync();
                var fresh = await BrowserWindow.OpenAsync(page, fixture.Address + "/fresh-session");
                if (fresh == null || window.AcceptsNavigation) throw new InvalidOperationException("Retired child regained access.");
                SmokeTest.Report("lifetime: direct key revocation returned to lock page and retired child stays revoked after fresh authentication");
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

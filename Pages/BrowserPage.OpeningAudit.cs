using Microsoft.UI.Xaml.Controls;
using StealthWorkspace.Controls;
using StealthWorkspace.Services;

namespace StealthWorkspace.Pages;

public sealed partial class BrowserPage
{
    private async Task CheckBrowserOpeningAsync()
    {
        await using var fixture = new BrowserHttpFixture();
        var settings = SettingsService.Instance;
        var source = SmokeSelectedTab ?? throw new InvalidOperationException();
        var origin = (TabViewItem)BrowserTabView.SelectedItem;
        string blankFirst = fixture.Address + "/reuse-blank";
        int blankCount = BrowserTabView.TabItems.Count;
        source.OpenBrowserLink(blankFirst, BrowserTarget.BookmarkDefault);
        source.OpenBrowserLink(fixture.Address + "/next-favorite", BrowserTarget.BookmarkDefault);
        await WaitAuditAsync(() => source.CurrentUrl == blankFirst && fixture.CountRequests("/next-favorite") == 1);
        AuditRequire(BrowserTabView.TabItems.Count == blankCount + 1 && ReferenceEquals(BrowserTabView.SelectedItem, origin),
            "first ordinary favorite reuses blank, rapid second click preserves pending first page and opens background tab");
        var explicitBlank = CreateNewTab()!;
        ((BrowserTabControl)explicitBlank.Content).OpenBrowserLink(fixture.Address + "/explicit-background", BrowserTarget.BackgroundTab);
        await WaitAuditAsync(() => fixture.CountRequests("/explicit-background") == 1);
        AuditRequire(ReferenceEquals(BrowserTabView.SelectedItem, explicitBlank) && ((BrowserTabControl)explicitBlank.Content).IsUnusedStartPage,
            "explicit background open preserves selected blank tab");
        BrowserTabView.SelectedItem = origin;
        // Timed popup creation is covered by the separate popup audit.
        string manualPage = fixture.Address + "/popup?manual-only";
        await source.NavigateAuditAsync(manualPage);
        await source.CheckNativeLinkMenuAsync();
        string url = fixture.Address + "/bookmark";
        int tabs = BrowserTabView.TabItems.Count;
        source.OpenBrowserLink(url, BrowserOpening.Bookmark);
        await WaitAuditAsync(() => BrowserTabView.TabItems.Count == tabs + 1 && fixture.CountRequests("/bookmark") == 1, 15000);
        AuditRequire(ReferenceEquals(BrowserTabView.SelectedItem, origin), "default bookmark opens another tab and preserves selection");
        settings.Data.ActivateNewBrowserTabs = true;
        source.OpenBrowserLink(url + "?foreground", BrowserOpening.Bookmark);
        await WaitAuditAsync(() => BrowserTabView.TabItems.Count == tabs + 2 && !ReferenceEquals(BrowserTabView.SelectedItem, origin));
        BrowserTabView.SelectedItem = origin;
        settings.Data.BookmarkDestination = "current";
        source.OpenBrowserLink(url + "?same", BrowserOpening.Bookmark);
        await WaitAuditAsync(() => source.CurrentUrl.EndsWith("?same") && BrowserTabView.TabItems.Count == tabs + 2);
        settings.Data.BookmarkDestination = "window";
        AuditRequire(await settings.QueuePreferences(), "link preferences save to encrypted local settings");
        var reloaded = new SettingsService(AppPaths.DataRoot, null).Data;
        AuditRequire(reloaded.BookmarkDestination == "window" && reloaded.ActivateNewBrowserTabs, "a fresh settings instance loads both opening preferences");
        source.OpenBrowserLink(url + "?window", BrowserOpening.Bookmark);
        await WaitAuditAsync(() => BrowserWindow.All.FirstOrDefault()?.Page.SmokeSelectedTab?.CurrentUrl.EndsWith("?window") == true, 20000);
        var child = BrowserWindow.All.Single();
        AuditRequire(child.AppWindow.Id != MainWindow.Current!.AppWindow.Id && child.BrowserVisible && ReferenceEquals(BrowserTabView.SelectedItem, origin),
            "independent HWND has its own navigation and source tab stays open");
        settings.Data.EncryptBrowserDownloads = false;
        var attachment = await child.Page.SmokeSelectedTab!.BeginDownloadAuditAsync(fixture.Address + "/download-slow");
        await WaitAuditAsync(() => attachment.BytesReceived > 0);
        child.RequestClose();
        await WaitAuditAsync(() => !BrowserWindow.All.Any());
        AuditRequire(source.CurrentUrl.EndsWith("?same") && VaultService.Instance.IsUnlocked, "secondary close preserves primary session");
        await WaitAuditAsync(() => attachment.State == Microsoft.Web.WebView2.Core.CoreWebView2DownloadState.Completed, 30_000);
        AuditRequire(new FileInfo(attachment.ResultFilePath).Length == 4_194_304, "closing independent window preserves its active shared download");
        settings.Data.ActivateNewBrowserTabs = false;
        await source.NavigateAuditAsync(manualPage);
        await source.ClickWindowLinkForAuditAsync("post");
        await WaitAuditAsync(() => BrowserWindow.All.FirstOrDefault()?.Page.SmokeSelectedTab?.CurrentTitle == "Child fixture", 20000);
        AuditRequire(fixture.LastPopupMethod == "POST", "standalone form keeps POST submission");
        BrowserWindow.All.Single().RequestClose();
        await WaitAuditAsync(() => !BrowserWindow.All.Any() && !source.AuditPopupPending);
        await source.ClickWindowLinkForAuditAsync("open");
        await WaitAuditAsync(() => BrowserWindow.All.FirstOrDefault()?.Page.SmokeSelectedTab?.CurrentTitle == "Child fixture", 20000);
        var windowTab = BrowserWindow.All.Single().Page.SmokeSelectedTab!;
        AuditRequire(await windowTab.EvaluateAuditAsync("!!window.opener && sessionStorage.getItem('popup-context')==='kept'") == "true",
            "standalone named window preserves opener and copied sessionStorage");
        var beforeCover = BrowserWindow.All.Single();
        MainWindow.Current.ShowCamouflage();
        await WaitAuditAsync(() => !BrowserWindow.All.Any() && !VaultService.Instance.IsUnlocked);
        AuditRequire(!beforeCover.AcceptsNavigation && !beforeCover.BrowserVisible, "emergency cover revokes and retires standalone windows");
        MainWindow.Current.HideCamouflage();
        AuditRequire(MainWindow.Current.CurrentPage is LockPage && !VaultService.Instance.IsUnlocked && !BrowserWindow.All.Any(),
            "dismissing emergency cover exposes only the lock page");
    }
}

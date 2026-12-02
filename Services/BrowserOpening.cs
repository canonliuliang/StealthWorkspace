namespace StealthWorkspace.Services;

internal enum BrowserTarget { Current, BackgroundTab, ForegroundTab, Window, BookmarkDefault }

internal static class BrowserOpening
{
    internal static BrowserTarget NewTab => SettingsService.Instance.Data.ActivateNewBrowserTabs
        ? BrowserTarget.ForegroundTab : BrowserTarget.BackgroundTab;

    internal static BrowserTarget Bookmark => SettingsService.Instance.Data.BookmarkDestination switch
    {
        "current" => BrowserTarget.Current,
        "window" => BrowserTarget.Window,
        _ => NewTab
    };

    internal static BrowserTarget Gesture(bool newTab, bool shift, BrowserTarget defaultTarget) =>
        newTab ? shift ? BrowserTarget.ForegroundTab : NewTab : shift ? BrowserTarget.Window : defaultTarget;
}

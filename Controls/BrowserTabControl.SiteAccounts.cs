using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;
using StealthWorkspace.Services;

namespace StealthWorkspace.Controls;

public sealed partial class BrowserTabControl
{
    private string PrivacyModeExplanation => _workspace?.Temporary == true
        ? "临时空间使用独立的网站数据，关闭后清除登录和浏览记录。"
        : "退出后清除浏览记录，保留网站登录。已登录的网站仍能认出你。";

    private void UpdateAccountActionAvailability()
    {
        if (AccountScope == null || ThisAccountSite == null || ClearAccountDataButton == null) return;
        bool canManage = !_isDisposed && !_isInitializing && IsForegroundTab && BrowserDownloadPath.IsCurrentWorkspace(_workspace);
        bool hasWebsite = canManage && _hookedCore is { } core && TryCreateWebUri(core.Source, out _);
        ThisAccountSite.IsEnabled = hasWebsite;
        if (!hasWebsite && AccountScope.SelectedIndex == 0) AccountScope.SelectedIndex = 1;
        ClearAccountDataButton.IsEnabled = canManage && (AccountScope.SelectedIndex == 1 || hasWebsite);
    }

    private async Task<CoreWebView2?> GetCoreForProfileActionAsync()
    {
        if (_hookedCore != null) return _hookedCore;
        if (_isInitializing && _initializationTask != null) await _initializationTask;
        else await InitializeAsync(null, keepStartSurface: true);
        if (_isDisposed || !IsForegroundTab ||
            !ReferenceEquals(_workspace, SettingsService.Instance.ActiveBookmarkSession)) return null;
        if (_hookedCore == null) SetHubStatus("浏览器未能启动，网站数据仍保留");
        return _hookedCore;
    }

    private void AccountScope_Changed(object sender, SelectionChangedEventArgs args) => UpdateAccountActionAvailability();

    private async void ClearAccountData_Click(object sender, RoutedEventArgs args)
    {
        var core = _hookedCore;
        bool all = AccountScope.SelectedIndex == 1;
        Uri? site = null;
        if (!all && (core == null || !TryCreateWebUri(core.Source, out site) || site == null)) return;
        ulong document = _imageDocumentId;
        bool Current() => !_isDisposed && IsForegroundTab && core == _hookedCore &&
            BrowserDownloadPath.IsCurrentWorkspace(_workspace) && (all || document == _imageDocumentId);
        if (!Current()) return;
        const string cookiesHint = "网站可能需要重新登录。离线文件和本地草稿会保留。";
        var cookies = new RadioButton { Content = "仅 Cookie", IsChecked = true };
        var storage = new RadioButton { Name = "RemoveAccountStorage", Content = "登录、Cookie 和网站存储" };
        var detail = new TextBlock { TextWrapping = TextWrapping.Wrap, Text = cookiesHint };
        storage.Checked += (_, _) => detail.Text = "离线文件和未同步的草稿也将清除。收藏和下载的文件会保留。";
        cookies.Checked += (_, _) => detail.Text = cookiesHint;
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(cookies);
        panel.Children.Add(storage);
        panel.Children.Add(detail);
        if (!all) panel.Children.Add(new TextBlock { Text = "共用登录 Cookie 的子域名也可能退出。", TextWrapping = TextWrapping.Wrap });
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot, Title = all ? "清除所有网站的数据？" : $"清除 {site!.IdnHost} 的数据？",
            Content = panel, PrimaryButtonText = "确认清除", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close
        };
        WorkspaceDialogs.MarkDestructive(dialog);
        try
        {
            if (await WorkspaceDialogs.ShowAsync(dialog, Current) != ContentDialogResult.Primary || !Current()) return;
            core ??= await GetCoreForProfileActionAsync();
            if (core == null || !Current()) return;
            bool full = storage.IsChecked == true;
            if (all) await core.Profile.ClearBrowsingDataAsync(full ? CoreWebView2BrowsingDataKinds.AllSite : CoreWebView2BrowsingDataKinds.Cookies);
            else if (full) await BrowserSiteData.ClearSiteAccountAsync(core, site!, Current);
            else await BrowserSiteData.DeleteCookiesForHostAsync(core, site!.IdnHost, Current);
            if (!Current()) return;
            ClearCookieRows();
            SetHubStatus(full ? all ? "已清除所有网站的登录和离线数据" : "已清除该网站的登录和离线数据"
                : all ? "已清除所有网站的 Cookie，网页本地存储已保留" : "已清除本站 Cookie，网页本地存储已保留");
            if (full && _imageDocumentId == document && TryCreateWebUri(core.Source, out _)) core.Reload();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppLog.Warn("清除网站数据未完成：" + ex.GetType().Name);
            if (Current()) SetHubStatus("网站数据未全部清除，请重试");
        }
    }
}

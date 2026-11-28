using Microsoft.UI;
using Microsoft.Web.WebView2.Core;
using StealthWorkspace.Services;

namespace StealthWorkspace.Controls;

public sealed partial class BrowserTabControl
{
    private CoreWebView2ContextMenuItem? _linkWindowCommand, _linkTabCommand, _linkMenuSeparator;
    private Uri? _contextLink;
    private ulong _contextLinkDocument;
    internal void RequestTabClose() => CloseRequested?.Invoke();

    private async void NewBrowserWindow_Click(object sender, Microsoft.UI.Xaml.RoutedEventArgs e)
    {
        MoreActionsFlyout.Hide();
        if (WindowRequested != null) await WindowRequested(null);
    }

    private nint BrowserWindowHandle => XamlRoot?.ContentIslandEnvironment is { } island
        ? Win32Interop.GetWindowFromWindowId(island.AppWindowId) : MainWindow.CurrentHandle;

    internal void OpenBrowserLink(string address, BrowserTarget target)
    {
        if (_isDisposed || _retainedForDownloads || _privacyCoverActive || !BrowserDownloadPath.IsCurrentWorkspace(_workspace) ||
            !TryCreateWebUri(address, out _)) return;
        switch (target)
        {
            case BrowserTarget.Current: NavigateToText(address); break;
            case BrowserTarget.Window: _ = OpenDetachedAddressAsync(address); break;
            default: NewTabRequested?.Invoke(address, target == BrowserTarget.BackgroundTab); break;
        }
    }

    private async Task OpenDetachedAddressAsync(string address)
    {
        if (WindowRequested != null && await WindowRequested(address) == null && IsLoaded &&
            !_isDisposed && BrowserDownloadPath.IsCurrentWorkspace(_workspace))
            ShowBrowserError("无法打开独立窗口", "请检查窗口的显示保护设置，然后重试。");
    }

    private void PrependLinkCommands(CoreWebView2 core, CoreWebView2ContextMenuRequestedEventArgs args)
    {
        try
        {
            _contextLink = null;
            if (!args.ContextMenuTarget.HasLinkUri || !TryCreateWebUri(args.ContextMenuTarget.LinkUri, out var link) || link == null) return;
            var items = args.MenuItems;
            for (int i = items.Count - 1; i >= 0; i--)
                if (items[i].Name is "openLinkInNewWindow" or "openLinkInNewTab") items.RemoveAt(i);
            _contextLink = link;
            _contextLinkDocument = _imageDocumentId;
            if (_linkWindowCommand == null)
            {
                _linkWindowCommand = core.Environment.CreateContextMenuItem("在新窗口打开链接", null, CoreWebView2ContextMenuItemKind.Command);
                _linkTabCommand = core.Environment.CreateContextMenuItem("在新标签页打开链接", null, CoreWebView2ContextMenuItemKind.Command);
                _linkMenuSeparator = core.Environment.CreateContextMenuItem("", null, CoreWebView2ContextMenuItemKind.Separator);
                _linkWindowCommand.CustomItemSelected += LinkWindowSelected;
                _linkTabCommand.CustomItemSelected += LinkTabSelected;
            }
            if (items.Count > 0 && items[0].Kind != CoreWebView2ContextMenuItemKind.Separator)
                items.Insert(0, _linkMenuSeparator!);
            items.Insert(0, _linkTabCommand!);
            items.Insert(0, _linkWindowCommand);
        }
        catch (Exception ex) { AppLog.Warn("Link context menu: " + ex.GetType().Name); }
    }

    private void LinkWindowSelected(CoreWebView2ContextMenuItem sender, object args) => OpenContextLink(BrowserTarget.Window);
    private void LinkTabSelected(CoreWebView2ContextMenuItem sender, object args) => OpenContextLink(BrowserOpening.NewTab);

    private void OpenContextLink(BrowserTarget target)
    {
        var link = _contextLink;
        ulong document = _contextLinkDocument;
        if (link != null) DispatcherQueue.TryEnqueue(() =>
        {
            if (document == _imageDocumentId) OpenBrowserLink(link.AbsoluteUri, target);
        });
    }

    private void ReleaseLinkCommands()
    {
        if (_linkWindowCommand != null) _linkWindowCommand.CustomItemSelected -= LinkWindowSelected;
        if (_linkTabCommand != null) _linkTabCommand.CustomItemSelected -= LinkTabSelected;
        _linkWindowCommand = _linkTabCommand = _linkMenuSeparator = null;
        _contextLink = null;
    }
}

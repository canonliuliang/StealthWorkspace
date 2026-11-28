using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;
using StealthWorkspace.Models;
using StealthWorkspace.Services;

namespace StealthWorkspace.Controls;

public sealed partial class BrowserTabControl
{
    private async void PageVideos_Click(object sender, RoutedEventArgs args)
    {
        var token = ResourceDocumentToken;
        try
        {
            await CloseDownloadFlyoutAsync(MoreActionsFlyout);
            if (token.IsCancellationRequested || !CanPickPageResources) return;
            OpenResourcePane();
            _resourcePane?.ShowVideos();
        }
        catch (Exception ex) { AppLog.Warn("打开视频列表：" + ex.GetType().Name); }
    }

    private void AddVideoDownloadCommand(CoreWebView2 core, CoreWebView2ContextMenuRequestedEventArgs args, string? source)
    {
        var token = ResourceDocumentToken;
        var command = core.Environment.CreateContextMenuItem("下载视频到媒体库", null, CoreWebView2ContextMenuItemKind.Command);
        command.CustomItemSelected += (_, _) => DispatcherQueue.TryEnqueue(async () =>
        {
            if (token.IsCancellationRequested || !CanPickPageResources || core != _hookedCore) return;
            try
            {
                BrowserPageResource? video = null;
                if (source is { Length: > 0 and <= 8192 } && TryCreateWebUri(source, out _))
                {
                    var snapshot = await DiscoverPageResourcesAsync(token, source, limit: 1, matchVideo: true);
                    video = snapshot.Items.FirstOrDefault(item => item.Kind == BrowserResourceKind.Video);
                }
                if (token.IsCancellationRequested || !CanPickPageResources) return;
                if (video != null) QueuePageResources([video]);
                else ShowImageSaveNotice("此视频无法直接下载",
                    "可保存网页提供的完整视频文件。嵌入式播放器、直播、分段播放及限制下载的视频请使用网站的下载入口。", InfoBarSeverity.Informational);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                AppLog.Warn("下载网页视频：" + ex.GetType().Name);
                if (!token.IsCancellationRequested && CanPickPageResources)
                    ShowImageSaveNotice("未能读取视频", "请等待播放器加载完成，再重试或使用网站的下载入口。", InfoBarSeverity.Warning);
            }
        });
        args.MenuItems.Insert(0, command);
    }
}

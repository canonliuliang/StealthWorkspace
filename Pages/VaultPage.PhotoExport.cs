using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using StealthWorkspace.Models;
using StealthWorkspace.Services;

namespace StealthWorkspace.Pages;

public sealed partial class VaultPage
{
    private async Task<ContentDialogResult> ChoosePhotoExportAsync(VaultItem[] photos, int selected, long epoch)
    {
        if (_thumbnailLifetime == null || XamlRoot == null) return ContentDialogResult.None;
        using var inspection = CancellationTokenSource.CreateLinkedTokenSource(_thumbnailLifetime.Token);
        var token = inspection.Token;
        bool Current() => !token.IsCancellationRequested && _loaded && VaultService.Instance.CollectionEpoch == epoch;
        var panel = new StackPanel { Spacing = 8 };
        var summary = new TextBlock { Text = $"已选 {photos.Length} 张图片。", TextWrapping = TextWrapping.Wrap };
        panel.Children.Add(summary);
        if (selected != photos.Length)
        {
            panel.Children.Add(new TextBlock
            {
                Text = $"选择「清除并导出」时，将跳过另外 {selected - photos.Length} 个非图片文件。",
                TextWrapping = TextWrapping.Wrap
            });
        }
        panel.Children.Add(new TextBlock
        {
            Text = "分享副本只保存画面，移除位置、拍摄设备及其他原始元数据。图片将另存为 PNG，动图或多页图片仅保存第一帧。",
            TextWrapping = TextWrapping.Wrap
        });

        // Reading network-backed or large vault files must never hold up the export choice or cancel button.
        async Task InspectAsync()
        {
            try
            {
                var metadata = await Task.Run(async () =>
                {
                    using var input = VaultService.Instance.OpenDecryptedStream(photos[0]);
                    return await PhotoExport.InspectAsync(input, token);
                }, token);
                if (Current()) summary.Text = (metadata.Location ? "检测到 GPS 位置。" : "未检出标准 GPS 字段。") +
                    (metadata.Camera ? "检测到相机信息。" : "未检出标准相机字段。");
            }
            catch (OperationCanceledException) { }
            catch (Exception) { if (Current()) summary.Text = "无法读取这张图片的元数据。"; }
        }

        if (photos.Length == 1)
        {
            summary.Text = "正在检查照片的位置与相机信息…";
            _ = InspectAsync();
        }
        try
        {
            return await WorkspaceDialogs.ShowAsync(new ContentDialog
            {
                XamlRoot = XamlRoot, Title = "导出照片", Content = panel,
                PrimaryButtonText = "清除并导出", SecondaryButtonText = "保留原格式", CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Primary
            }, Current);
        }
        finally { inspection.Cancel(); }
    }
}

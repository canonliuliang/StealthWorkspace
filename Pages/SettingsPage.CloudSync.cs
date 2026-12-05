using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using StealthWorkspace.Controls;
using StealthWorkspace.Services;
using StealthWorkspace.Services.CloudSync;

namespace StealthWorkspace.Pages;

public sealed partial class SettingsPage
{
    private CancellationTokenSource? _cloudSyncCts;

    private void RefreshCloudSyncUi()
    {
        if (CloudSyncSection == null) return;
        bool decoy = VaultService.Instance.IsDecoyMode;
        CloudSyncSection.Visibility = decoy ? Visibility.Collapsed : Visibility.Visible;
        if (decoy) return;

        var (config, state) = CloudSyncService.Instance.LoadProfile();
        bool busy = CloudSyncService.Instance.IsSyncing;
        bool configured = config.IsConfigured;

        CloudSyncBadgeText.Text = !configured
            ? "未配置"
            : config.Provider == CloudSyncProvider.S3Compatible
                ? "S3 / R2 已配置"
                : "WebDAV 已配置";

        if (!configured)
        {
            CloudSyncStatusText.Text = "尚未连接云端存储。配置 Cloudflare R2、S3 或 WebDAV 后，即可在多台设备间端到端加密同步收藏夹、网站组与保险库。";
        }
        else if (!string.IsNullOrWhiteSpace(state.LastSummary))
        {
            string timeText = state.LastSyncedUtc.HasValue
                ? $"上次同步：{state.LastSyncedUtc.Value.ToLocalTime():yyyy-MM-dd HH:mm} · "
                : string.Empty;
            string scopeText = config.SyncMediaVault ? "收藏夹 + 加密保险库" : "仅收藏夹与网站组";
            CloudSyncStatusText.Text = $"{timeText}{scopeText} · {state.LastSummary}";
        }
        else
        {
            string scopeText = config.SyncMediaVault ? "收藏夹 + 加密保险库" : "仅收藏夹与网站组";
            CloudSyncStatusText.Text = $"已就绪（{scopeText}），点击「立即同步」即可与云端同步。";
        }

        CloudSyncNowBtn.IsEnabled = configured && !busy;
        CloudSyncConfigBtn.IsEnabled = !busy;
        CloudSyncMoreBtn.IsEnabled = configured && !busy;
        CloudSyncCancelBtn.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        CloudSyncProgressBar.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void CloudSyncConfig_Click(object sender, RoutedEventArgs e)
    {
        if (CloudSyncService.Instance.IsSyncing || VaultService.Instance.IsDecoyMode || XamlRoot == null) return;
        var (current, _) = CloudSyncService.Instance.LoadProfile();
        CloudSyncConfig? updated = await CloudSyncConfigDialog.ShowAsync(XamlRoot, current, restoreMode: false);
        if (updated == null) return;
        CloudSyncService.Instance.SaveConfig(updated);
        RefreshCloudSyncUi();
        ShowInfo("云端同步配置已加密保存（仅存本机 DPAPI）。", InfoBarSeverity.Success);
    }

    private async void CloudSyncNow_Click(object sender, RoutedEventArgs e)
    {
        await RunCloudSyncAsync(CloudSyncMode.SmartMerge);
    }

    private async void CloudSyncForceUpload_Click(object sender, RoutedEventArgs e)
    {
        if (!await ConfirmCloudSyncActionAsync(
            "强制上传并覆盖云端？",
            "将把当前本机的收藏夹、网站组与加密保险库强制上传为最新云端版本，并清理云端不再被引用的旧媒体块。"))
            return;
        await RunCloudSyncAsync(CloudSyncMode.ForceUpload);
    }

    private async void CloudSyncForceDownload_Click(object sender, RoutedEventArgs e)
    {
        if (!await ConfirmCloudSyncActionAsync(
            "强制从云端拉取并覆盖本机？",
            "将使用云端最新版本的收藏夹、网站组与保险库目录覆盖本机当前列表。未上传到云端的本机新增项将会被隐藏。"))
            return;
        await RunCloudSyncAsync(CloudSyncMode.ForceDownload);
    }

    private async void CloudSyncDisconnect_Click(object sender, RoutedEventArgs e)
    {
        if (CloudSyncService.Instance.IsSyncing) return;
        if (!await ConfirmCloudSyncActionAsync(
            "断开云端同步？",
            "仅清除本机保存的云端访问密钥与同步口令，不会删除本机或云端已有的任何加密数据。"))
            return;
        CloudSyncService.Instance.ClearConfig();
        RefreshCloudSyncUi();
        ShowInfo("已断开云端同步并清除本机凭据。", InfoBarSeverity.Informational);
    }

    private void CloudSyncCancel_Click(object sender, RoutedEventArgs e)
    {
        _cloudSyncCts?.Cancel();
    }

    private async Task<bool> ConfirmCloudSyncActionAsync(string title, string message)
    {
        if (XamlRoot == null) return false;
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = title,
            Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap },
            PrimaryButtonText = "确认执行",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close
        };
        return await WorkspaceDialogs.ShowAsync(dialog) == ContentDialogResult.Primary;
    }

    private async Task RunCloudSyncAsync(CloudSyncMode mode)
    {
        if (CloudSyncService.Instance.IsSyncing || VaultService.Instance.IsDecoyMode) return;
        using var work = VaultWork.TryBegin("云端加密同步");
        if (work == null)
        {
            ShowInfo("当前有其他保险箱任务正在运行，请稍后再同步。", InfoBarSeverity.Warning);
            return;
        }

        _cloudSyncCts?.Dispose();
        _cloudSyncCts = new CancellationTokenSource();
        CloudSyncProgressBar.IsIndeterminate = false;
        CloudSyncProgressBar.Value = 5;
        CloudSyncProgressBar.Visibility = Visibility.Visible;
        CloudSyncCancelBtn.Visibility = Visibility.Visible;
        CloudSyncNowBtn.IsEnabled = false;
        CloudSyncConfigBtn.IsEnabled = false;
        CloudSyncMoreBtn.IsEnabled = false;
        CloudSyncStatusText.Text = "正在启动零知识加密同步…";

        var progress = new Progress<CloudSyncProgress>(p =>
        {
            CloudSyncStatusText.Text = p.Message;
            CloudSyncProgressBar.Value = Math.Clamp(p.Fraction * 100.0, 2.0, 100.0);
        });

        try
        {
            CloudSyncResult result = await CloudSyncService.Instance.SyncAsync(mode, progress, _cloudSyncCts.Token);
            ShowInfo(result.Summary, InfoBarSeverity.Success);
        }
        catch (OperationCanceledException)
        {
            ShowInfo("云端同步已取消。", InfoBarSeverity.Informational);
        }
        catch (Exception ex)
        {
            AppLog.Error("云端同步失败", ex);
            ShowInfo("云端同步失败：" + ex.Message, InfoBarSeverity.Error);
        }
        finally
        {
            _cloudSyncCts?.Dispose();
            _cloudSyncCts = null;
            RefreshCloudSyncUi();
        }
    }
}

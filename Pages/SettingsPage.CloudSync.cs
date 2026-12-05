using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using StealthWorkspace.Controls;
using StealthWorkspace.Services;
using StealthWorkspace.Services.CloudSync;

namespace StealthWorkspace.Pages;

public sealed partial class SettingsPage
{
    private CancellationTokenSource? _cloudSyncCts;
    private bool _updatingCloudSyncToggles;
    private bool _cloudSyncEventsSubscribed;

    private void SubscribeCloudSyncEvents()
    {
        if (_cloudSyncEventsSubscribed) return;
        CloudSyncService.Instance.StateChanged += OnCloudSyncStateChanged;
        _cloudSyncEventsSubscribed = true;
    }

    private void UnsubscribeCloudSyncEvents()
    {
        if (!_cloudSyncEventsSubscribed) return;
        CloudSyncService.Instance.StateChanged -= OnCloudSyncStateChanged;
        _cloudSyncEventsSubscribed = false;
    }

    private void OnCloudSyncStateChanged()
    {
        DispatcherQueue?.TryEnqueue(() =>
        {
            if (IsLoaded) RefreshCloudSyncUi();
        });
    }

    private void RefreshCloudSyncUi()
    {
        if (CloudSyncSection == null) return;
        bool decoy = VaultService.Instance.IsDecoyMode;
        CloudSyncSection.Visibility = decoy ? Visibility.Collapsed : Visibility.Visible;
        if (decoy) return;

        var (config, state) = CloudSyncService.Instance.LoadProfile();
        bool busy = CloudSyncService.Instance.IsSyncing;
        bool signedIn = config.IsSignedIn;
        bool revoked = signedIn && state.SessionRevoked;

        if (!signedIn)
        {
            CloudSyncBadgeText.Text = "未登录";
            SetCloudSyncBadgeTone(isWarning: false);
            CloudSyncStatusText.Text = "登录邮箱即可在多台电脑间自动双向同步收藏夹、网站组与加密保险库。直接复用主密码本机端到端加密，无需第二套口令。";
            CloudSyncMetricsStrip.Visibility = Visibility.Collapsed;
        }
        else if (revoked)
        {
            CloudSyncBadgeText.Text = "登录已失效";
            SetCloudSyncBadgeTone(isWarning: true);
            CloudSyncStatusText.Text = !string.IsNullOrWhiteSpace(state.LastSummary)
                ? state.LastSummary
                : "当前设备登录已失效或已在其他设备下线，请重新登录云端同步。";
            CloudSyncMetricsStrip.Visibility = Visibility.Visible;
            CloudSyncMetricsText.Text = $"账号：{config.Email} · 本机：{config.DeviceName} · 点击「重新登录」恢复同步（本机保险箱数据完好）";
        }
        else
        {
            CloudSyncBadgeText.Text = $"已登录 · {config.Email}";
            SetCloudSyncBadgeTone(isWarning: false);

            if (!string.IsNullOrWhiteSpace(state.LastSummary))
            {
                string timeText = state.LastSyncedUtc.HasValue
                    ? $"上次同步：{state.LastSyncedUtc.Value.ToLocalTime():yyyy-MM-dd HH:mm} · "
                    : string.Empty;
                CloudSyncStatusText.Text = timeText + state.LastSummary;
            }
            else
            {
                CloudSyncStatusText.Text = "账号已连接，收藏夹、网站组与加密保险库将自动全量双向同步。";
            }

            var metrics = new List<string>();
            if (state.LastSyncedRevision > 0) metrics.Add($"云端版本 #{state.LastSyncedRevision}");
            if (state.LastKnownBookmarkCount > 0 || state.LastKnownMediaCount > 0)
                metrics.Add($"{state.LastKnownBookmarkCount} 条收藏 / {state.LastKnownMediaCount} 个媒体");
            metrics.Add($"当前设备：{config.DeviceName}");
            if (state.History.Count > 0) metrics.Add($"近期记录 {state.History.Count} 条");
            CloudSyncMetricsText.Text = string.Join(" · ", metrics);
            CloudSyncMetricsStrip.Visibility = Visibility.Visible;
        }

        _updatingCloudSyncToggles = true;
        CloudSyncAutoCheck.IsChecked = config.AutoSync;
        CloudSyncAutoCheck.Visibility = signedIn && !revoked ? Visibility.Visible : Visibility.Collapsed;
        CloudSyncAutoCheck.IsEnabled = !busy;
        _updatingCloudSyncToggles = false;

        CloudSyncConnectBtn.Content = revoked ? "重新登录" : "开启云端同步";
        CloudSyncConnectBtn.Visibility = (!signedIn || revoked) ? Visibility.Visible : Visibility.Collapsed;
        CloudSyncConnectBtn.IsEnabled = !busy;
        CloudSyncNowBtn.Visibility = (signedIn && !revoked) ? Visibility.Visible : Visibility.Collapsed;
        CloudSyncNowBtn.IsEnabled = signedIn && !revoked && !busy;
        CloudSyncDetailsBtn.Visibility = signedIn ? Visibility.Visible : Visibility.Collapsed;
        CloudSyncDetailsBtn.IsEnabled = signedIn && !busy;
        CloudSyncMoreBtn.Visibility = signedIn ? Visibility.Visible : Visibility.Collapsed;
        CloudSyncMoreBtn.IsEnabled = signedIn && !busy;
        CloudSyncCancelBtn.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        CloudSyncProgressBar.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SetCloudSyncBadgeTone(bool isWarning)
    {
        if (CloudSyncBadgeBorder == null || CloudSyncBadgeText == null) return;
        bool isDark = ActualTheme == ElementTheme.Dark;
        string bgKey = isWarning ? "SystemFillColorCautionBackgroundBrush" : "StealthBrandSubtleBrush";
        string fgKey = isWarning ? "SystemFillColorCautionBrush" : "StealthBrandBrush";
        if (CloudSyncDetailsDialog.ResolveThemeBrush(isDark, bgKey) is Brush bgBrush)
            CloudSyncBadgeBorder.Background = bgBrush;
        if (CloudSyncDetailsDialog.ResolveThemeBrush(isDark, fgKey) is Brush fgBrush)
            CloudSyncBadgeText.Foreground = fgBrush;
    }

    private void CloudSyncAutoCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (_updatingCloudSyncToggles || VaultService.Instance.IsDecoyMode) return;
        var (cfg, _) = CloudSyncService.Instance.LoadProfile();
        if (!cfg.IsSignedIn) return;
        CloudSyncService.Instance.UpdatePreferences(CloudSyncAutoCheck.IsChecked ?? true, syncMediaVault: true);
    }

    private async void CloudSyncConnect_Click(object sender, RoutedEventArgs e)
    {
        if (CloudSyncService.Instance.IsSyncing || VaultService.Instance.IsDecoyMode || XamlRoot == null) return;
        var (current, state) = CloudSyncService.Instance.LoadProfile();
        bool preferLogin = current.IsSignedIn && state.SessionRevoked;
        CloudAccountDialogResult? input = await CloudSyncConfigDialog.ShowConnectAsync(
            XamlRoot,
            current.Email,
            current.EffectiveServerUrl,
            preferLogin);
        if (input == null) return;

        using var work = VaultWork.TryBegin("连接云端同步");
        if (work == null)
        {
            ShowInfo("当前有其他保险箱任务正在运行，请稍后再试。", InfoBarSeverity.Warning);
            return;
        }

        _cloudSyncCts?.Dispose();
        _cloudSyncCts = new CancellationTokenSource();
        BeginCloudSyncBusy(input.IsRegister ? "正在注册账号并执行首次加密同步…" : "正在登录账号并双向同步…");
        var progress = CreateCloudSyncProgress();
        try
        {
            CloudSyncResult result = input.IsRegister
                ? await CloudSyncService.Instance.RegisterAndSyncAsync(input.Email, input.ServerUrl, progress, _cloudSyncCts.Token)
                : await CloudSyncService.Instance.LoginAndSyncAsync(input.Email, input.ServerUrl, progress, _cloudSyncCts.Token);
            ShowInfo(result.Summary, InfoBarSeverity.Success);
        }
        catch (OperationCanceledException)
        {
            ShowInfo("云端同步已取消。", InfoBarSeverity.Informational);
        }
        catch (Exception ex)
        {
            AppLog.Error("连接云端同步失败", ex);
            ShowInfo("连接云端同步失败：" + ex.Message, InfoBarSeverity.Error);
        }
        finally
        {
            EndCloudSyncBusy();
        }
    }

    private async void CloudSyncNow_Click(object sender, RoutedEventArgs e) =>
        await RunCloudSyncAsync(CloudSyncMode.SmartMerge);

    private async void CloudSyncDetails_Click(object sender, RoutedEventArgs e)
    {
        if (CloudSyncService.Instance.IsSyncing || VaultService.Instance.IsDecoyMode || XamlRoot == null) return;
        await CloudSyncDetailsDialog.ShowAsync(XamlRoot);
        RefreshCloudSyncUi();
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
            "将使用云端最新版本的收藏夹、网站组与保险库目录覆盖本机当前列表。"))
            return;
        await RunCloudSyncAsync(CloudSyncMode.ForceDownload);
    }

    private async void CloudSyncDisconnect_Click(object sender, RoutedEventArgs e)
    {
        if (CloudSyncService.Instance.IsSyncing) return;
        if (!await ConfirmCloudSyncActionAsync(
            "退出云端同步账号？",
            "将退出当前云端同步会话，但不会删除本机或云端已保存的任何加密数据。"))
            return;
        await CloudSyncService.Instance.LogoutAsync();
        RefreshCloudSyncUi();
        ShowInfo("已退出云端同步账号。", InfoBarSeverity.Informational);
    }

    private void CloudSyncCancel_Click(object sender, RoutedEventArgs e) => _cloudSyncCts?.Cancel();

    private void BeginCloudSyncBusy(string message)
    {
        CloudSyncProgressBar.IsIndeterminate = false;
        CloudSyncProgressBar.Value = 5;
        CloudSyncProgressBar.Visibility = Visibility.Visible;
        CloudSyncCancelBtn.Visibility = Visibility.Visible;
        CloudSyncConnectBtn.IsEnabled = false;
        CloudSyncNowBtn.IsEnabled = false;
        CloudSyncDetailsBtn.IsEnabled = false;
        CloudSyncMoreBtn.IsEnabled = false;
        CloudSyncAutoCheck.IsEnabled = false;
        CloudSyncStatusText.Text = message;
    }

    private void EndCloudSyncBusy()
    {
        _cloudSyncCts?.Dispose();
        _cloudSyncCts = null;
        RefreshCloudSyncUi();
    }

    private IProgress<CloudSyncProgress> CreateCloudSyncProgress() => new Progress<CloudSyncProgress>(p =>
    {
        CloudSyncStatusText.Text = p.Message;
        CloudSyncProgressBar.Value = Math.Clamp(p.Fraction * 100.0, 2.0, 100.0);
    });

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
        BeginCloudSyncBusy("正在同步收藏夹与加密保险库…");
        try
        {
            CloudSyncResult result = await CloudSyncService.Instance.SyncAsync(mode, CreateCloudSyncProgress(), _cloudSyncCts.Token);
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
            EndCloudSyncBusy();
        }
    }
}

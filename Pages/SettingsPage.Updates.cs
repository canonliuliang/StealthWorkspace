using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using StealthWorkspace.Services;

namespace StealthWorkspace.Pages;

public sealed partial class SettingsPage
{
    private CancellationTokenSource? _updateCts;
    private bool _updatingAutoUpdateToggle;

    private void SubscribeUpdateEvents()
    {
        AppUpdateService.Instance.StateChanged -= OnAppUpdateStateChanged;
        AppUpdateService.Instance.StateChanged += OnAppUpdateStateChanged;
    }

    private void UnsubscribeUpdateEvents()
    {
        AppUpdateService.Instance.StateChanged -= OnAppUpdateStateChanged;
        _updateCts?.Cancel();
        _updateCts?.Dispose();
        _updateCts = null;
    }

    private void OnAppUpdateStateChanged()
    {
        if (DispatcherQueue.HasThreadAccess)
            RefreshAppUpdateUi();
        else
            DispatcherQueue.TryEnqueue(RefreshAppUpdateUi);
    }

    private void RefreshAppUpdateUi()
    {
        if (AppUpdateSection == null) return;
        var svc = AppUpdateService.Instance;
        var state = svc.State;
        var info = svc.AvailableUpdate;

        _updatingAutoUpdateToggle = true;
        AutoCheckUpdatesCheck.IsChecked = SettingsService.Instance.Data.AutoCheckUpdates;
        _updatingAutoUpdateToggle = false;

        UpdateBadgeText.Text = state switch
        {
            AppUpdateState.Checking => "检查中",
            AppUpdateState.UpToDate => $"已是最新 · {AppInfo.DisplayVersion}",
            AppUpdateState.UpdateAvailable => $"新版本 {info?.Version}",
            AppUpdateState.Downloading => "自动下载中",
            AppUpdateState.ReadyToRestart => $"就绪 · {svc.StagedUpdate?.Info.Version}",
            AppUpdateState.Error => "更新异常",
            _ => $"{AppInfo.DisplayVersion} · {AppUpdateService.ResolveCurrentRuntimeIdentifier()}"
        };

        UpdateStatusText.Text = !string.IsNullOrWhiteSpace(svc.StatusMessage)
            ? svc.StatusMessage
            : $"当前版本 {AppInfo.DisplayVersion}（{AppUpdateService.ResolveCurrentRuntimeIdentifier()}）。点一下下方按钮即可自动检查、下载校验并重启完成升级，保留全部加密数据。";

        UpdateNotesPanel.Children.Clear();
        if (state is AppUpdateState.UpdateAvailable or AppUpdateState.Downloading or AppUpdateState.ReadyToRestart &&
            info is { Notes.Count: > 0 })
        {
            foreach (string note in info.Notes)
            {
                UpdateNotesPanel.Children.Add(new TextBlock
                {
                    Text = "•  " + note,
                    TextWrapping = TextWrapping.Wrap,
                    Style = (Style)Application.Current.Resources["StealthCaptionStyle"]
                });
            }
            UpdateNotesPanel.Visibility = Visibility.Visible;
        }
        else
        {
            UpdateNotesPanel.Visibility = Visibility.Collapsed;
        }

        bool busy = svc.IsBusy;
        bool hasNewer = info != null && AppUpdateVersion.IsNewer(info.Version, AppInfo.ProductVersion);

        CheckUpdateBtn.Content = state switch
        {
            AppUpdateState.Checking => "正在检查更新…",
            AppUpdateState.Downloading => "正在下载更新…",
            AppUpdateState.UpdateAvailable when hasNewer && info!.CanAutoApply => $"一键更新至 {info.Version}",
            _ => "检查并自动更新"
        };
        CheckUpdateBtn.IsEnabled = !busy;
        CheckUpdateBtn.Visibility = state == AppUpdateState.ReadyToRestart ? Visibility.Collapsed : Visibility.Visible;

        RestartUpdateBtn.Visibility = state == AppUpdateState.ReadyToRestart && svc.StagedUpdate != null
            ? Visibility.Visible
            : Visibility.Collapsed;

        OpenReleasePageBtn.Visibility = hasNewer && !info!.CanAutoApply && !string.IsNullOrWhiteSpace(info.ReleaseUrl)
            ? Visibility.Visible
            : Visibility.Collapsed;

        CancelUpdateBtn.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;

        if (state == AppUpdateState.Downloading)
        {
            UpdateProgressBar.Visibility = Visibility.Visible;
            if (svc.LastProgress is { Fraction: > 0 } p)
            {
                UpdateProgressBar.IsIndeterminate = false;
                UpdateProgressBar.Value = Math.Clamp(p.Fraction * 100.0, 2, 100);
            }
            else
            {
                UpdateProgressBar.IsIndeterminate = true;
            }
        }
        else if (state == AppUpdateState.Checking)
        {
            UpdateProgressBar.Visibility = Visibility.Visible;
            UpdateProgressBar.IsIndeterminate = true;
        }
        else
        {
            UpdateProgressBar.IsIndeterminate = false;
            UpdateProgressBar.Visibility = Visibility.Collapsed;
        }
    }

    private void AutoCheckUpdatesCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (_updatingAutoUpdateToggle || !_isLoaded) return;
        SettingsService.Instance.Data.AutoCheckUpdates = AutoCheckUpdatesCheck.IsChecked ?? true;
        SavePreferences();
    }

    private async void CheckUpdate_Click(object sender, RoutedEventArgs e)
    {
        var svc = AppUpdateService.Instance;
        if (svc.IsBusy) return;

        _updateCts?.Cancel();
        _updateCts?.Dispose();
        _updateCts = new CancellationTokenSource();
        var progress = new Progress<AppUpdateProgress>(_ => RefreshAppUpdateUi());

        try
        {
            var result = await svc.OneClickUpdateAsync(progress, _updateCts.Token);
            if (result.Status == OneClickUpdateStatus.UpToDate)
            {
                ShowInfo(result.Message, InfoBarSeverity.Success);
            }
            else if (result.Status == OneClickUpdateStatus.ManualDownloadRequired)
            {
                ShowInfo(result.Message, InfoBarSeverity.Informational);
            }
            else if (result.Status == OneClickUpdateStatus.ReadyToApply)
            {
                ShowInfo(result.Message, InfoBarSeverity.Success);
                RefreshAppUpdateUi();
                await Task.Delay(900, _updateCts.Token);
                if (svc.LaunchApplyUpdateAndRequestExit())
                {
                    MainWindow.Current?.RequestCloseForUpdate();
                }
            }
        }
        catch (OperationCanceledException)
        {
            ShowInfo("已取消自动更新。", InfoBarSeverity.Informational);
        }
        catch (Exception ex)
        {
            AppLog.Error("一键自动更新失败", ex);
            ShowInfo("自动更新失败：" + ex.Message, InfoBarSeverity.Warning);
        }
        finally
        {
            RefreshAppUpdateUi();
        }
    }

    private void RestartUpdate_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (AppUpdateService.Instance.LaunchApplyUpdateAndRequestExit())
            {
                MainWindow.Current?.RequestCloseForUpdate();
            }
        }
        catch (Exception ex)
        {
            AppLog.Error("启动自更新失败", ex);
            ShowInfo("启动自动更新失败：" + ex.Message, InfoBarSeverity.Error);
        }
    }

    private void OpenReleasePage_Click(object sender, RoutedEventArgs e)
    {
        string? url = AppUpdateService.Instance.AvailableUpdate?.ReleaseUrl;
        if (string.IsNullOrWhiteSpace(url)) return;
        try
        {
            var uri = AppUpdateService.ValidateUpdateUrl(url, allowLoopbackHttp: false);
            Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            ShowInfo("无法打开浏览器：" + ex.Message, InfoBarSeverity.Warning);
        }
    }

    private void CancelUpdate_Click(object sender, RoutedEventArgs e) => _updateCts?.Cancel();
}

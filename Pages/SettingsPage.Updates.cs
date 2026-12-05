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
            AppUpdateState.Downloading => "下载中",
            AppUpdateState.ReadyToRestart => $"待重启 · {svc.StagedUpdate?.Info.Version}",
            AppUpdateState.Error => "检查异常",
            _ => $"{AppInfo.DisplayVersion} · {AppUpdateService.ResolveCurrentRuntimeIdentifier()}"
        };

        UpdateStatusText.Text = !string.IsNullOrWhiteSpace(svc.StatusMessage)
            ? svc.StatusMessage
            : $"当前版本 {AppInfo.DisplayVersion}（{AppUpdateService.ResolveCurrentRuntimeIdentifier()}）。支持应用内自动检查、SHA-256 校验与原子升级，升级时保留全部加密数据。";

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

        CheckUpdateBtn.IsEnabled = !busy;
        CheckUpdateBtn.Visibility = state == AppUpdateState.ReadyToRestart ? Visibility.Collapsed : Visibility.Visible;

        DownloadUpdateBtn.Visibility = state is AppUpdateState.UpdateAvailable or AppUpdateState.Error && hasNewer && info!.CanAutoApply
            ? Visibility.Visible
            : Visibility.Collapsed;
        DownloadUpdateBtn.IsEnabled = !busy;

        RestartUpdateBtn.Visibility = state == AppUpdateState.ReadyToRestart && svc.StagedUpdate != null
            ? Visibility.Visible
            : Visibility.Collapsed;

        OpenReleasePageBtn.Visibility = hasNewer && !string.IsNullOrWhiteSpace(info?.ReleaseUrl)
            ? Visibility.Visible
            : Visibility.Collapsed;

        CancelUpdateBtn.Visibility = state == AppUpdateState.Downloading ? Visibility.Visible : Visibility.Collapsed;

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
        if (AppUpdateService.Instance.IsBusy) return;
        _updateCts?.Cancel();
        _updateCts?.Dispose();
        _updateCts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        try
        {
            var result = await AppUpdateService.Instance.CheckForUpdatesAsync(silent: false, _updateCts.Token);
            ShowInfo(result.Summary, result.UpdateAvailable ? InfoBarSeverity.Informational : InfoBarSeverity.Success);
        }
        catch (OperationCanceledException)
        {
            ShowInfo("已取消检查更新。", InfoBarSeverity.Informational);
        }
        catch (Exception ex)
        {
            ShowInfo("检查更新失败：" + ex.Message, InfoBarSeverity.Warning);
        }
        finally
        {
            RefreshAppUpdateUi();
        }
    }

    private async void DownloadUpdate_Click(object sender, RoutedEventArgs e)
    {
        var svc = AppUpdateService.Instance;
        var info = svc.AvailableUpdate;
        if (svc.IsBusy || info == null) return;

        _updateCts?.Cancel();
        _updateCts?.Dispose();
        _updateCts = new CancellationTokenSource();
        var progress = new Progress<AppUpdateProgress>(_ => RefreshAppUpdateUi());
        try
        {
            await svc.DownloadAndStageUpdateAsync(info, progress, _updateCts.Token);
            ShowInfo($"新版本 {info.Version} 已校验完成，点击“立即重启完成更新”即可完成升级。", InfoBarSeverity.Success);
        }
        catch (OperationCanceledException)
        {
            ShowInfo("已取消更新下载。", InfoBarSeverity.Informational);
        }
        catch (Exception ex)
        {
            AppLog.Error("下载更新包失败", ex);
            ShowInfo("下载更新失败：" + ex.Message, InfoBarSeverity.Error);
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

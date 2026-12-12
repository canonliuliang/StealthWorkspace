using Microsoft.UI.Xaml;
using StealthWorkspace.Services;
using StealthWorkspace.Services.CloudSync;

namespace StealthWorkspace.Pages;

public sealed partial class SettingsPage
{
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
        if (!VaultService.Instance.IsUnlocked || VaultService.Instance.IsDecoyMode)
        {
            CloudSyncSection.Visibility = Visibility.Collapsed;
            CloudSyncStatusText.Text = "";
            return;
        }
        var (account, state) = CloudSyncService.Instance.LoadProfile();
        CloudSyncStatusText.Text = !account.IsSignedIn ? "登录、换机恢复与设备管理"
            : state.SessionRevoked ? "登录已失效，请重新登录"
            : account.PasswordPending ? "需要更新云端保险箱主密码"
            : !account.SyncEnabled ? "已登录，尚未开启同步"
            : !string.IsNullOrWhiteSpace(state.LastError) ? "上次同步未完成，查看详情"
            : account.AutoSync ? "已开启自动同步，管理同步内容和设备" : "手动同步，管理同步内容和设备";
    }

    private void OpenAccount_Click(object sender, RoutedEventArgs e) => MainWindow.Current?.NavigateToAccount();
}

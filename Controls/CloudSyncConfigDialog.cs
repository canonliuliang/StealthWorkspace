using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using StealthWorkspace.Services;
using StealthWorkspace.Services.CloudSync;

namespace StealthWorkspace.Controls;

internal static class CloudSyncConfigDialog
{
    internal static async Task<CloudSyncConfig?> ShowAsync(
        XamlRoot xamlRoot,
        CloudSyncConfig? initial = null,
        bool restoreMode = false)
    {
        CloudSyncConfig draft = initial?.Clone() ?? new CloudSyncConfig();

        var providerCombo = new ComboBox
        {
            Header = "云端存储类型",
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        providerCombo.Items.Add("S3 兼容存储（Cloudflare R2 / AWS S3 / MinIO / 阿里云 OSS）");
        providerCombo.Items.Add("WebDAV 网盘（坚果云 / Nextcloud / 私有 NAS）");
        providerCombo.SelectedIndex = draft.Provider == CloudSyncProvider.WebDav ? 1 : 0;

        // S3 fields
        var endpointBox = new TextBox
        {
            Header = "端点地址 (Endpoint)",
            PlaceholderText = "例如 https://<account-id>.r2.cloudflarestorage.com",
            Text = draft.Endpoint
        };
        var bucketBox = new TextBox
        {
            Header = "存储桶名称 (Bucket)",
            PlaceholderText = "例如 stealth-sync",
            Text = draft.Bucket
        };
        var regionBox = new TextBox
        {
            Header = "区域 (Region)",
            PlaceholderText = "Cloudflare R2 填写 auto，S3 填写如 us-east-1",
            Text = string.IsNullOrWhiteSpace(draft.Region) ? "auto" : draft.Region
        };
        var accessKeyBox = new TextBox
        {
            Header = "Access Key ID",
            PlaceholderText = "填写存储访问密钥 ID",
            Text = draft.AccessKeyId
        };
        var secretKeyBox = new PasswordBox
        {
            Header = "Secret Access Key",
            PlaceholderText = "填写对应的 Secret Access Key",
            Password = draft.SecretAccessKey,
            PasswordRevealMode = PasswordRevealMode.Peek
        };

        var s3Panel = new StackPanel { Spacing = 10 };
        s3Panel.Children.Add(endpointBox);
        var bucketRegionGrid = new Grid { ColumnSpacing = 10 };
        bucketRegionGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.4, GridUnitType.Star) });
        bucketRegionGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(bucketBox, 0);
        Grid.SetColumn(regionBox, 1);
        bucketRegionGrid.Children.Add(bucketBox);
        bucketRegionGrid.Children.Add(regionBox);
        s3Panel.Children.Add(bucketRegionGrid);
        s3Panel.Children.Add(accessKeyBox);
        s3Panel.Children.Add(secretKeyBox);

        // WebDAV fields
        var webDavUrlBox = new TextBox
        {
            Header = "WebDAV 目录地址",
            PlaceholderText = "例如 https://dav.jianguoyun.com/dav/Stealth/",
            Text = draft.WebDavUrl
        };
        var webDavUserBox = new TextBox
        {
            Header = "账号 / 用户名",
            PlaceholderText = "WebDAV 登录账号",
            Text = draft.WebDavUsername
        };
        var webDavPassBox = new PasswordBox
        {
            Header = "应用密码",
            PlaceholderText = "坚果云等请填写专用应用密码",
            Password = draft.WebDavPassword,
            PasswordRevealMode = PasswordRevealMode.Peek
        };

        var webDavPanel = new StackPanel { Spacing = 10 };
        webDavPanel.Children.Add(webDavUrlBox);
        webDavPanel.Children.Add(webDavUserBox);
        webDavPanel.Children.Add(webDavPassBox);

        // Common fields
        var prefixBox = new TextBox
        {
            Header = "云端目录前缀",
            PlaceholderText = "默认 stealth-vault（多设备保持一致即可）",
            Text = string.IsNullOrWhiteSpace(draft.Prefix) ? "stealth-vault" : draft.Prefix
        };
        var syncPassBox = new PasswordBox
        {
            Header = "零知识同步加密口令（至少 10 个字符）",
            PlaceholderText = restoreMode
                ? "输入原设备设置过的同步加密口令"
                : "仅在本机加密目录清单，绝不上传至云端",
            Password = draft.SyncPassword,
            PasswordRevealMode = PasswordRevealMode.Peek
        };

        var syncMediaCheck = new CheckBox
        {
            Content = "同步加密保险库媒体文件（不勾选则仅同步收藏夹、网站组与目录）",
            IsChecked = draft.SyncMediaVault,
            Visibility = restoreMode ? Visibility.Collapsed : Visibility.Visible
        };
        var autoSyncCheck = new CheckBox
        {
            Content = "解锁主保险箱后自动在后台同步",
            IsChecked = draft.AutoSyncOnUnlock,
            Visibility = restoreMode ? Visibility.Collapsed : Visibility.Visible
        };
        var allowHttpCheck = new CheckBox
        {
            Content = "允许局域网 HTTP 地址（仅限内网自建 NAS / MinIO）",
            IsChecked = draft.AllowInsecureLocalHttp
        };

        var testRing = new ProgressRing { Width = 16, Height = 16, IsActive = false };
        var testStatus = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12.5,
            VerticalAlignment = VerticalAlignment.Center
        };
        var testButton = new Button { Content = "测试连接" };

        var testRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        testRow.Children.Add(testButton);
        testRow.Children.Add(testRing);
        testRow.Children.Add(testStatus);

        void RefreshProviderPanels()
        {
            bool isWebDav = providerCombo.SelectedIndex == 1;
            s3Panel.Visibility = isWebDav ? Visibility.Collapsed : Visibility.Visible;
            webDavPanel.Visibility = isWebDav ? Visibility.Visible : Visibility.Collapsed;
        }
        providerCombo.SelectionChanged += (_, _) => RefreshProviderPanels();
        RefreshProviderPanels();

        CloudSyncConfig BuildConfig() => new()
        {
            Provider = providerCombo.SelectedIndex == 1 ? CloudSyncProvider.WebDav : CloudSyncProvider.S3Compatible,
            Endpoint = endpointBox.Text.Trim(),
            Bucket = bucketBox.Text.Trim(),
            Region = string.IsNullOrWhiteSpace(regionBox.Text) ? "auto" : regionBox.Text.Trim(),
            Prefix = string.IsNullOrWhiteSpace(prefixBox.Text) ? "stealth-vault" : prefixBox.Text.Trim(),
            AccessKeyId = accessKeyBox.Text.Trim(),
            SecretAccessKey = secretKeyBox.Password.Trim(),
            WebDavUrl = webDavUrlBox.Text.Trim(),
            WebDavUsername = webDavUserBox.Text.Trim(),
            WebDavPassword = webDavPassBox.Password.Trim(),
            SyncPassword = syncPassBox.Password,
            SyncMediaVault = restoreMode || (syncMediaCheck.IsChecked ?? true),
            AutoSyncOnUnlock = !restoreMode && (autoSyncCheck.IsChecked ?? false),
            AllowInsecureLocalHttp = allowHttpCheck.IsChecked ?? false,
            DeviceId = draft.DeviceId,
            DeviceName = draft.DeviceName
        };

        CancellationTokenSource? testCts = null;
        testButton.Click += async (_, _) =>
        {
            testCts?.Cancel();
            testCts?.Dispose();
            testCts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            testButton.IsEnabled = false;
            testRing.IsActive = true;
            testStatus.Text = "正在验证存储连接与同步口令…";
            try
            {
                await CloudSyncService.Instance.TestConnectionAsync(BuildConfig(), testCts.Token);
                testStatus.Text = "连接成功，口令与读写路径均有效。";
            }
            catch (OperationCanceledException)
            {
                testStatus.Text = "连接超时，请检查网络或端点地址。";
            }
            catch (Exception ex)
            {
                testStatus.Text = "连接失败：" + ex.Message;
            }
            finally
            {
                testRing.IsActive = false;
                testButton.IsEnabled = true;
            }
        };

        var body = new StackPanel { Spacing = 10, MinWidth = 440 };
        body.Children.Add(new TextBlock
        {
            Text = restoreMode
                ? "填写另一台设备使用的云端存储与同步口令，将自动拉取加密目录与媒体文件并恢复到本机。"
                : "Stealth 采用零知识端到端加密：所有收藏夹、网站组与媒体文件都在本机加密后再上传，云端无法读取任何明文。",
            TextWrapping = TextWrapping.Wrap,
            Style = (Style)Application.Current.Resources["StealthCaptionStyle"]
        });
        body.Children.Add(providerCombo);
        body.Children.Add(s3Panel);
        body.Children.Add(webDavPanel);
        body.Children.Add(prefixBox);
        body.Children.Add(syncPassBox);
        body.Children.Add(syncMediaCheck);
        body.Children.Add(autoSyncCheck);
        body.Children.Add(allowHttpCheck);
        body.Children.Add(testRow);

        var scroll = new ScrollViewer
        {
            Content = body,
            MaxHeight = 520,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };

        var dialog = new ContentDialog
        {
            XamlRoot = xamlRoot,
            Title = restoreMode ? "从云端同步恢复保险箱" : "配置零知识云端同步",
            Content = scroll,
            PrimaryButtonText = restoreMode ? "开始拉取并恢复" : "保存配置",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary
        };
        dialog.Resources["ContentDialogMaxWidth"] = 580d;

        CloudSyncConfig? confirmed = null;
        dialog.PrimaryButtonClick += (_, args) =>
        {
            CloudSyncConfig candidate = BuildConfig();
            if (string.IsNullOrWhiteSpace(candidate.SyncPassword) || candidate.SyncPassword.Length < CloudSyncCrypto.MinimumPasswordLength)
            {
                testStatus.Text = $"同步加密口令至少需要 {CloudSyncCrypto.MinimumPasswordLength} 个字符。";
                args.Cancel = true;
                return;
            }
            if (!candidate.IsConfigured)
            {
                testStatus.Text = candidate.Provider == CloudSyncProvider.S3Compatible
                    ? "请完整填写端点地址、Bucket、Access Key ID 与 Secret Access Key。"
                    : "请填写 WebDAV 目录地址。";
                args.Cancel = true;
                return;
            }
            try
            {
                using var testBackend = CloudSyncBackendFactory.Create(candidate);
                confirmed = candidate;
            }
            catch (Exception ex)
            {
                testStatus.Text = ex.Message;
                args.Cancel = true;
            }
        };

        try
        {
            var result = await WorkspaceDialogs.ShowAsync(dialog);
            return result == ContentDialogResult.Primary ? confirmed : null;
        }
        finally
        {
            testCts?.Cancel();
            testCts?.Dispose();
        }
    }
}

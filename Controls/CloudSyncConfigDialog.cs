using System;
using System.Security.Cryptography;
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
        if (string.IsNullOrWhiteSpace(draft.SyncFolderPath) && !restoreMode)
            draft.SyncFolderPath = CloudSyncConfig.DetectRecommendedSyncFolder() ?? string.Empty;

        // Clean mode tabs so users never face a 7-field wall
        var tabFolder = new SelectorBarItem { Text = "同步文件夹 (推荐)", Tag = "folder" };
        var tabPairing = new SelectorBarItem { Text = "配对码导入", Tag = "pairing" };
        var tabS3 = new SelectorBarItem { Text = "R2 / S3", Tag = "s3" };
        var tabWebDav = new SelectorBarItem { Text = "WebDAV", Tag = "webdav" };

        var modeBar = new SelectorBar { Margin = new Thickness(-6, 0, 0, 0) };
        if (restoreMode)
        {
            modeBar.Items.Add(tabPairing);
            modeBar.Items.Add(tabFolder);
            modeBar.Items.Add(tabS3);
            modeBar.Items.Add(tabWebDav);
            modeBar.SelectedItem = tabPairing;
        }
        else
        {
            modeBar.Items.Add(tabFolder);
            modeBar.Items.Add(tabPairing);
            modeBar.Items.Add(tabS3);
            modeBar.Items.Add(tabWebDav);
            modeBar.SelectedItem = initial is { IsConfigured: true }
                ? draft.Provider switch
                {
                    CloudSyncProvider.S3Compatible => tabS3,
                    CloudSyncProvider.WebDav => tabWebDav,
                    _ => tabFolder
                }
                : tabFolder;
        }

        // --- Panel 1: Sync Folder (OneDrive / iCloud / Dropbox / LAN share) ---
        var folderBox = new TextBox
        {
            PlaceholderText = "例如 C:\\Users\\你\\OneDrive\\StealthSync",
            Text = draft.SyncFolderPath
        };
        var pickFolderBtn = new Button { Content = "选择文件夹", VerticalAlignment = VerticalAlignment.Stretch };
        var folderRow = new Grid { ColumnSpacing = 8 };
        folderRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        folderRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(folderBox, 0);
        Grid.SetColumn(pickFolderBtn, 1);
        folderRow.Children.Add(folderBox);
        folderRow.Children.Add(pickFolderBtn);

        var folderPanel = new StackPanel { Spacing = 8 };
        folderPanel.Children.Add(new TextBlock
        {
            Text = "最简单方式：选一个 OneDrive / iCloud / Dropbox / 坚果云同步盘里的文件夹即可。Stealth 只向里面写入加密密文，网盘本身完全看不到任何明文。",
            TextWrapping = TextWrapping.Wrap,
            Style = (Style)Application.Current.Resources["StealthCaptionStyle"]
        });
        folderPanel.Children.Add(folderRow);

        pickFolderBtn.Click += async (_, _) =>
        {
            try
            {
                var picker = new Microsoft.Windows.Storage.Pickers.FolderPicker(
                    Microsoft.UI.Win32Interop.GetWindowIdFromWindow(MainWindow.CurrentHandle));
                var picked = await WorkspaceNativeDialogs.PickAsync(picker.PickSingleFolderAsync);
                if (picked != null && !string.IsNullOrWhiteSpace(picked.Path))
                    folderBox.Text = picked.Path;
            }
            catch (Exception ex)
            {
                AppLog.Warn("选择同步文件夹失败：" + ex.Message);
            }
        };

        // --- Panel 2: Pairing Code (1-paste multi-device setup) ---
        var pairingBox = new TextBox
        {
            Header = "设备配对码",
            PlaceholderText = "粘贴从另一台电脑复制的 stealth-sync://v1/... 配对码",
            AcceptsReturn = false,
            TextWrapping = TextWrapping.Wrap,
            MaxHeight = 84
        };
        var pairingPanel = new StackPanel { Spacing = 8 };
        pairingPanel.Children.Add(new TextBlock
        {
            Text = "在已配置的电脑点击「复制配对码」，粘贴到这里并输入同步口令即可直接连接，免手打所有端点和密钥。",
            TextWrapping = TextWrapping.Wrap,
            Style = (Style)Application.Current.Resources["StealthCaptionStyle"]
        });
        pairingPanel.Children.Add(pairingBox);

        // --- Panel 3: S3 / Cloudflare R2 (streamlined; advanced folded) ---
        var endpointBox = new TextBox
        {
            Header = "端点地址 (Endpoint)",
            PlaceholderText = "https://<account-id>.r2.cloudflarestorage.com",
            Text = draft.Endpoint
        };
        var bucketBox = new TextBox
        {
            Header = "存储桶 (Bucket)",
            PlaceholderText = "stealth-sync",
            Text = draft.Bucket
        };
        var accessKeyBox = new TextBox
        {
            Header = "Access Key ID",
            PlaceholderText = "访问密钥 ID",
            Text = draft.AccessKeyId
        };
        var secretKeyBox = new PasswordBox
        {
            Header = "Secret Access Key",
            PlaceholderText = "访问密钥 Secret",
            Password = draft.SecretAccessKey,
            PasswordRevealMode = PasswordRevealMode.Peek
        };

        // Smart auto-split when user pastes endpoint/bucket together
        endpointBox.LostFocus += (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(bucketBox.Text) &&
                Uri.TryCreate(endpointBox.Text.Trim(), UriKind.Absolute, out var uri))
            {
                string trimmedPath = uri.AbsolutePath.Trim('/');
                if (trimmedPath.Length > 0 && !trimmedPath.Contains('/'))
                {
                    bucketBox.Text = trimmedPath;
                    endpointBox.Text = uri.GetLeftPart(UriPartial.Authority);
                }
            }
        };

        var s3KeyGrid = new Grid { ColumnSpacing = 8 };
        s3KeyGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        s3KeyGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(accessKeyBox, 0);
        Grid.SetColumn(secretKeyBox, 1);
        s3KeyGrid.Children.Add(accessKeyBox);
        s3KeyGrid.Children.Add(secretKeyBox);

        var s3Panel = new StackPanel { Spacing = 8 };
        s3Panel.Children.Add(endpointBox);
        s3Panel.Children.Add(bucketBox);
        s3Panel.Children.Add(s3KeyGrid);

        // --- Panel 4: WebDAV (quick presets + 3 clean fields) ---
        var webDavUrlBox = new TextBox
        {
            Header = "WebDAV 地址",
            PlaceholderText = "https://dav.jianguoyun.com/dav/Stealth/",
            Text = draft.WebDavUrl
        };
        var webDavUserBox = new TextBox
        {
            Header = "账号",
            PlaceholderText = "WebDAV 登录账号",
            Text = draft.WebDavUsername
        };
        var webDavPassBox = new PasswordBox
        {
            Header = "应用密码",
            PlaceholderText = "专用应用密码",
            Password = draft.WebDavPassword,
            PasswordRevealMode = PasswordRevealMode.Peek
        };

        var presetJgyBtn = new Button { Content = "填入坚果云模板", Padding = new Thickness(8, 3, 8, 3), FontSize = 12 };
        presetJgyBtn.Click += (_, _) => webDavUrlBox.Text = "https://dav.jianguoyun.com/dav/Stealth/";

        var webDavCredGrid = new Grid { ColumnSpacing = 8 };
        webDavCredGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        webDavCredGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(webDavUserBox, 0);
        Grid.SetColumn(webDavPassBox, 1);
        webDavCredGrid.Children.Add(webDavUserBox);
        webDavCredGrid.Children.Add(webDavPassBox);

        var webDavPanel = new StackPanel { Spacing = 8 };
        webDavPanel.Children.Add(presetJgyBtn);
        webDavPanel.Children.Add(webDavUrlBox);
        webDavPanel.Children.Add(webDavCredGrid);

        // --- Advanced Options Expander (Region / Prefix / LAN HTTP tucked away cleanly) ---
        var regionBox = new TextBox
        {
            Header = "区域 (Region)",
            PlaceholderText = "Cloudflare R2 默认 auto",
            Text = string.IsNullOrWhiteSpace(draft.Region) ? "auto" : draft.Region
        };
        var prefixBox = new TextBox
        {
            Header = "远端目录前缀",
            PlaceholderText = "默认 stealth-vault",
            Text = string.IsNullOrWhiteSpace(draft.Prefix) ? "stealth-vault" : draft.Prefix
        };
        var allowHttpCheck = new CheckBox
        {
            Content = "允许局域网 HTTP 地址（仅限内网 NAS / MinIO）",
            IsChecked = draft.AllowInsecureLocalHttp
        };
        var advGrid = new Grid { ColumnSpacing = 8 };
        advGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        advGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(regionBox, 0);
        Grid.SetColumn(prefixBox, 1);
        advGrid.Children.Add(regionBox);
        advGrid.Children.Add(prefixBox);
        var advBody = new StackPanel { Spacing = 8 };
        advBody.Children.Add(advGrid);
        advBody.Children.Add(allowHttpCheck);
        var advancedExpander = new Expander
        {
            Header = "高级选项（区域 / 目录前缀 / 局域网 HTTP）",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            IsExpanded = false,
            Content = advBody
        };

        // --- Shared Zero-Knowledge Passphrase + Options + Always-Visible Test Bar ---
        var syncPassBox = new PasswordBox
        {
            Header = "同步加密口令（至少 10 个字符）",
            PlaceholderText = restoreMode ? "输入原设备的同步加密口令" : "用于端到端加密，云端不可见",
            Password = draft.SyncPassword,
            PasswordRevealMode = PasswordRevealMode.Peek
        };
        var genPassBtn = new Button
        {
            Content = "随机生成",
            VerticalAlignment = VerticalAlignment.Bottom,
            Visibility = restoreMode ? Visibility.Collapsed : Visibility.Visible
        };
        ToolTipService.SetToolTip(genPassBtn, "自动生成一段 19 位高强度易读口令（点击眼睛图标可查看记下）");
        genPassBtn.Click += (_, _) =>
        {
            syncPassBox.Password = GenerateReadablePassphrase();
            syncPassBox.PasswordRevealMode = PasswordRevealMode.Visible;
        };

        var passRow = new Grid { ColumnSpacing = 8 };
        passRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        passRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(syncPassBox, 0);
        Grid.SetColumn(genPassBtn, 1);
        passRow.Children.Add(syncPassBox);
        passRow.Children.Add(genPassBtn);

        var syncMediaCheck = new CheckBox
        {
            Content = "同时同步保险库媒体",
            IsChecked = draft.SyncMediaVault
        };
        var autoSyncCheck = new CheckBox
        {
            Content = "解锁后自动同步",
            IsChecked = draft.AutoSyncOnUnlock
        };
        var optionsRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 16,
            Visibility = restoreMode ? Visibility.Collapsed : Visibility.Visible
        };
        optionsRow.Children.Add(syncMediaCheck);
        optionsRow.Children.Add(autoSyncCheck);

        var testRing = new ProgressRing { Width = 16, Height = 16, IsActive = false };
        var testStatus = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12.5,
            VerticalAlignment = VerticalAlignment.Center
        };
        var testButton = new Button { Content = "测试连接" };
        var testRow = new Grid { ColumnSpacing = 10 };
        testRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        testRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        testRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(testButton, 0);
        Grid.SetColumn(testRing, 1);
        Grid.SetColumn(testStatus, 2);
        testRow.Children.Add(testButton);
        testRow.Children.Add(testRing);
        testRow.Children.Add(testStatus);

        string ActiveTab() => (modeBar.SelectedItem as SelectorBarItem)?.Tag?.ToString() ?? "folder";

        void RefreshModePanels()
        {
            string tab = ActiveTab();
            folderPanel.Visibility = tab == "folder" ? Visibility.Visible : Visibility.Collapsed;
            pairingPanel.Visibility = tab == "pairing" ? Visibility.Visible : Visibility.Collapsed;
            s3Panel.Visibility = tab == "s3" ? Visibility.Visible : Visibility.Collapsed;
            webDavPanel.Visibility = tab == "webdav" ? Visibility.Visible : Visibility.Collapsed;
            advancedExpander.Visibility = tab is "s3" or "webdav" ? Visibility.Visible : Visibility.Collapsed;
            regionBox.Visibility = tab == "s3" ? Visibility.Visible : Visibility.Collapsed;
            genPassBtn.Visibility = !restoreMode && tab != "pairing" ? Visibility.Visible : Visibility.Collapsed;
            testStatus.Text = string.Empty;
        }
        modeBar.SelectionChanged += (_, _) => RefreshModePanels();
        RefreshModePanels();

        CloudSyncConfig BuildConfig()
        {
            string tab = ActiveTab();
            if (tab == "pairing")
            {
                var decoded = CloudSyncCrypto.OpenPairingCode(pairingBox.Text, syncPassBox.Password);
                if (!restoreMode)
                {
                    decoded.SyncMediaVault = syncMediaCheck.IsChecked ?? decoded.SyncMediaVault;
                    decoded.AutoSyncOnUnlock = autoSyncCheck.IsChecked ?? false;
                }
                return decoded;
            }
            CloudSyncProvider provider = tab switch
            {
                "s3" => CloudSyncProvider.S3Compatible,
                "webdav" => CloudSyncProvider.WebDav,
                _ => CloudSyncProvider.SyncFolder
            };
            return new CloudSyncConfig
            {
                Provider = provider,
                SyncFolderPath = folderBox.Text.Trim(),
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
        }

        CancellationTokenSource? testCts = null;
        testButton.Click += async (_, _) =>
        {
            testCts?.Cancel();
            testCts?.Dispose();
            testCts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            testButton.IsEnabled = false;
            testRing.IsActive = true;
            testStatus.Text = "正在验证连接与口令…";
            try
            {
                CloudSyncConfig candidate = BuildConfig();
                await CloudSyncService.Instance.TestConnectionAsync(candidate, testCts.Token);
                testStatus.Text = "连接正常，口令与读写路径有效。";
            }
            catch (OperationCanceledException)
            {
                testStatus.Text = "连接超时，请检查网络或目录路径。";
            }
            catch (Exception ex)
            {
                testStatus.Text = "验证失败：" + ex.Message;
            }
            finally
            {
                testRing.IsActive = false;
                testButton.IsEnabled = true;
            }
        };

        var body = new StackPanel { Spacing = 10, MinWidth = 460 };
        body.Children.Add(modeBar);
        body.Children.Add(folderPanel);
        body.Children.Add(pairingPanel);
        body.Children.Add(s3Panel);
        body.Children.Add(webDavPanel);
        body.Children.Add(advancedExpander);
        body.Children.Add(passRow);
        body.Children.Add(optionsRow);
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
            Title = restoreMode ? "从云端或同步文件夹恢复" : "配置零知识云端同步",
            Content = scroll,
            PrimaryButtonText = restoreMode ? "开始拉取并恢复" : "保存配置",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary
        };
        dialog.Resources["ContentDialogMaxWidth"] = 580d;

        CloudSyncConfig? confirmed = null;
        dialog.PrimaryButtonClick += (_, args) =>
        {
            try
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
                    testStatus.Text = candidate.Provider switch
                    {
                        CloudSyncProvider.SyncFolder => "请先选择同步文件夹路径。",
                        CloudSyncProvider.S3Compatible => "请填写端点地址、存储桶、Access Key ID 与 Secret Access Key。",
                        _ => "请填写 WebDAV 地址。"
                    };
                    args.Cancel = true;
                    return;
                }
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

    private static string GenerateReadablePassphrase()
    {
        const string alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
        char[] chars = new char[19];
        for (int i = 0; i < 19; i++)
        {
            chars[i] = i is 4 or 9 or 14 ? '-' : alphabet[RandomNumberGenerator.GetInt32(alphabet.Length)];
        }
        return new string(chars);
    }
}

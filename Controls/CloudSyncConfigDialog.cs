using System;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using StealthWorkspace.Services;
using StealthWorkspace.Services.CloudSync;

namespace StealthWorkspace.Controls;

internal sealed record CloudAccountDialogResult(bool IsRegister, string Email, string MasterPassword, string ServerUrl);

internal static class CloudSyncConfigDialog
{
    /// <summary>
    /// Ultra-simple sign-in / registration dialog from Settings (vault already unlocked):
    /// Only asks for Email — automatically reuses the unlocked vault master key locally.
    /// </summary>
    internal static Task<CloudAccountDialogResult?> ShowConnectAsync(
        XamlRoot xamlRoot,
        string? defaultEmail = null,
        string? defaultServer = null,
        bool preferLogin = false) =>
        ShowCoreAsync(xamlRoot, restoreMode: false, defaultEmail, defaultServer, preferLogin);

    /// <summary>
    /// Ultra-simple new-device restore dialog from LockPage:
    /// Only asks for Email + original Vault Master Password.
    /// </summary>
    internal static Task<CloudAccountDialogResult?> ShowRestoreAsync(XamlRoot xamlRoot, string? defaultServer = null) =>
        ShowCoreAsync(xamlRoot, restoreMode: true, null, defaultServer, preferLogin: false);

    private static async Task<CloudAccountDialogResult?> ShowCoreAsync(
        XamlRoot xamlRoot,
        bool restoreMode,
        string? defaultEmail,
        string? defaultServer,
        bool preferLogin)
    {
        var registerTab = new SelectorBarItem { Text = "注册新账号", Tag = "register", IsSelected = !preferLogin };
        var loginTab = new SelectorBarItem { Text = "登录已有账号", Tag = "login", IsSelected = preferLogin };
        var modeBar = new SelectorBar
        {
            Margin = new Thickness(-6, 0, 0, 0),
            Visibility = restoreMode ? Visibility.Collapsed : Visibility.Visible
        };
        modeBar.Items.Add(registerTab);
        modeBar.Items.Add(loginTab);

        var emailBox = new TextBox
        {
            Header = "邮箱地址",
            PlaceholderText = "例如 you@example.com",
            Text = defaultEmail ?? string.Empty
        };

        var masterPwdBox = new PasswordBox
        {
            Header = "原保险箱主密码",
            PlaceholderText = "输入旧设备使用的主密码",
            PasswordRevealMode = PasswordRevealMode.Hidden,
            Visibility = restoreMode ? Visibility.Visible : Visibility.Collapsed
        };

        var serverBox = new TextBox
        {
            Header = "同步服务器地址（默认内置官方 Cloudflare 节点）",
            PlaceholderText = CloudSyncConfig.DefaultServerUrl,
            Text = string.IsNullOrWhiteSpace(defaultServer) ? CloudSyncConfig.DefaultServerUrl : defaultServer
        };
        var advancedExpander = new Expander
        {
            Header = "高级：自定义服务器地址（可选）",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            IsExpanded = false,
            Content = serverBox
        };

        var errorText = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12.5,
            Visibility = Visibility.Collapsed
        };

        var body = new StackPanel { Spacing = 12, Width = Math.Clamp(xamlRoot.Size.Width - 96, 260, 400) };
        body.Children.Add(new TextBlock
        {
            Text = restoreMode
                ? "输入旧电脑的同步邮箱与原保险箱主密码，将自动拉取收藏夹、网站组与加密保险库并直接解锁。主密码仅在本机派生密钥，绝不上传云端。"
                : "无需额外同步口令：直接复用当前主密码在本地完成端到端加密，云端仅保存密文，收藏夹与保险库将自动双向同步。",
            TextWrapping = TextWrapping.Wrap,
            Style = (Style)Application.Current.Resources["StealthCaptionStyle"]
        });
        body.Children.Add(modeBar);
        body.Children.Add(emailBox);
        body.Children.Add(masterPwdBox);
        body.Children.Add(advancedExpander);
        body.Children.Add(errorText);

        var dialog = new ContentDialog
        {
            XamlRoot = xamlRoot,
            Title = restoreMode ? "登录云端同步恢复" : (preferLogin ? "重新登录 Stealth 云端同步" : "开启 Stealth 云端同步"),
            Content = body,
            PrimaryButtonText = restoreMode ? "登录并恢复" : (preferLogin ? "登录并同步" : "注册并开启同步"),
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary
        };
        dialog.Resources["ContentDialogMaxWidth"] = 500d;

        if (!restoreMode)
        {
            modeBar.SelectionChanged += (_, _) =>
            {
                bool isRegister = ReferenceEquals(modeBar.SelectedItem, registerTab);
                dialog.PrimaryButtonText = isRegister ? "注册并开启同步" : "登录并同步";
                errorText.Visibility = Visibility.Collapsed;
            };
        }

        CloudAccountDialogResult? confirmed = null;
        dialog.PrimaryButtonClick += (_, args) =>
        {
            string email = CloudSyncCrypto.NormalizeEmail(emailBox.Text);
            if (email.Length < 5 || !email.Contains('@') || !email.Split('@')[1].Contains('.'))
            {
                errorText.Text = "请输入有效的邮箱地址。";
                errorText.Visibility = Visibility.Visible;
                args.Cancel = true;
                return;
            }
            if (restoreMode && string.IsNullOrEmpty(masterPwdBox.Password))
            {
                errorText.Text = "请输入原保险箱主密码。";
                errorText.Visibility = Visibility.Visible;
                args.Cancel = true;
                return;
            }
            string serverUrl = string.IsNullOrWhiteSpace(serverBox.Text) ? CloudSyncConfig.DefaultServerUrl : serverBox.Text.Trim();
            try
            {
                StealthCloudApiClient.ValidateServerUrl(serverUrl);
            }
            catch (Exception ex)
            {
                errorText.Text = ex.Message;
                errorText.Visibility = Visibility.Visible;
                args.Cancel = true;
                return;
            }

            bool isRegister = !restoreMode && ReferenceEquals(modeBar.SelectedItem, registerTab);
            confirmed = new CloudAccountDialogResult(isRegister, email, masterPwdBox.Password, serverUrl);
        };

        try { return await WorkspaceDialogs.ShowAsync(dialog, allowOnLockPage: restoreMode) == ContentDialogResult.Primary ? confirmed : null; }
        finally { masterPwdBox.Password = ""; }
    }
}

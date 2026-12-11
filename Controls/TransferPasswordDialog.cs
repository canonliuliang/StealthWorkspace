using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using StealthWorkspace.Services;

namespace StealthWorkspace.Controls;

internal static class TransferPasswordDialog
{
    internal static async Task<string?> AskAsync(XamlRoot root, bool create, bool allowOnLockPage = false)
    {
        var panel = new StackPanel { Spacing = 12 };
        panel.Children.Add(new TextBlock
        {
            Text = create ? "请为迁移包设置独立口令并妥善保存。新电脑需要迁移口令来恢复，再用原保险箱密码解锁。"
                : "请输入创建迁移包时设置的口令。",
            TextWrapping = TextWrapping.Wrap
        });
        var password = new PasswordBox { PasswordRevealMode = PasswordRevealMode.Hidden, Header = "迁移口令", PlaceholderText = create ? $"至少 {TransferEnvelope.MinimumPasswordLength} 个字符" : "" };
        var confirm = new PasswordBox { PasswordRevealMode = PasswordRevealMode.Hidden, Header = "再次输入迁移口令" };
        panel.Children.Add(password);
        if (create) panel.Children.Add(confirm);
        var dialog = new ContentDialog
        {
            XamlRoot = root, Title = create ? "设置迁移口令" : "打开换机迁移包", Content = panel,
            PrimaryButtonText = "继续", CloseButtonText = "取消", IsPrimaryButtonEnabled = false,
            DefaultButton = ContentDialogButton.Primary
        };
        void Check(object sender, RoutedEventArgs args) =>
            dialog.IsPrimaryButtonEnabled = !string.IsNullOrWhiteSpace(password.Password) &&
                (!create || (VaultService.HasNewPasswordLength(password.Password) && password.Password == confirm.Password));
        password.PasswordChanged += Check;
        confirm.PasswordChanged += Check;
        try { return await WorkspaceDialogs.ShowAsync(dialog, allowOnLockPage: allowOnLockPage) == ContentDialogResult.Primary ? password.Password : null; }
        finally { password.Password = confirm.Password = ""; }
    }
}

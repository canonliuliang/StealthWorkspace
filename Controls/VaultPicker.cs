using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using StealthWorkspace.Services;

namespace StealthWorkspace.Controls;

internal static class VaultPicker
{
    internal static async Task ShowAsync(XamlRoot host, bool locked, VaultSpace? preferred = null)
    {
        var vault = VaultService.Instance;
        long epoch = vault.CollectionEpoch;
        if (vault.IsDecoyMode || !locked && !vault.IsUnlocked) return;
        var options = VaultSpaces.List().Where(space => !space.IsCurrent).ToList();
        if (options.Count == 0) throw new InvalidOperationException("没有可切换的其他保险箱。");
        var target = new ComboBox
        {
            Header = "切换到", ItemsSource = options, DisplayMemberPath = nameof(VaultSpace.Title),
            SelectedIndex = Math.Max(0,options.FindIndex(space => space.Id == preferred?.Id)),
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        AutomationProperties.SetAutomationId(target,"VaultTarget");
        var panel = new StackPanel { Spacing=14, MaxWidth=340 };
        panel.Children.Add(target);
        panel.Children.Add(new TextBlock
        {
            Text = "Stealth 将关闭当前窗口并重新打开。两个保险箱的密码、文件和浏览器数据各自独立。",
            TextWrapping=TextWrapping.Wrap, Style=(Style)Application.Current.Resources["StealthCaptionStyle"]
        });
        var dialog = new ContentDialog
        {
            Title = preferred == null ? "切换保险箱" : "已恢复到独立保险箱",
            Content = panel, PrimaryButtonText = locked ? "重新打开" : "锁定并切换",
            CloseButtonText = preferred == null ? "取消" : "稍后再说", XamlRoot=host
        };
        if (await WorkspaceDialogs.ShowAsync(dialog,allowOnLockPage:locked) == ContentDialogResult.Primary
            && target.SelectedItem is VaultSpace space && epoch == vault.CollectionEpoch && !vault.IsDecoyMode
            && (locked || vault.IsUnlocked))
            VaultSpaces.SwitchTo(space);
    }
}

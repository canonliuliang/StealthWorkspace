using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using StealthWorkspace.Controls;
using StealthWorkspace.Services;
using Windows.System;

namespace StealthWorkspace.Pages;

public sealed partial class SettingsPage
{
    private sealed record SettingItem(FrameworkElement View, string Text, bool Frequent = false);
    private sealed record SettingSection(FrameworkElement View, string Category, List<SettingItem> Items, string Heading = "");
    private readonly List<SettingSection> _searchSections = [];
    private bool _searching;
    private double _previousOffset;
    private int _categoryIndex;

    private void IndexVisibleSettings()
    {
        _searchSections.Clear();
        void Add(FrameworkElement view, string category, string terms, bool frequent = false) =>
            _searchSections.Add(new(view, category, [new(view, terms, frequent)]));

        Add(ThemeSection, "appearance", "外观 应用主题 界面颜色 跟随系统 Windows 深色 浅色 暗色 夜间模式", true);
        Add(SettingsAboutButton, "about", $"关于 Stealth {SettingsAboutVersion.Text} 版本 构建 开发者 诊断 更新日志 版权 开源 许可证 官网 反馈 GitHub");
        Add(AppUpdateSection, "about", "应用更新 启动时自动检查新版本 检查更新 自动更新 升级 安装包 下载校验 发布页 重启");
        // Never index primary-space actions or live account/status text in a decoy session.
        if (!VaultService.Instance.IsDecoyMode)
        {
            Add(VaultSecuritySection, "privacy", "保险箱密码 修改主密码 设置诱饵密码 移除诱饵空间 密码更换 验证 加密");
            Add(ResetSection, "privacy", "重置保险箱 销毁全部保险箱数据 主密码");
            Add(BackupSection, "data", "保险箱备份与换机 创建加密备份 检查备份 迁移包 本机备份 恢复 Windows 账户 收藏 标签组");
            Add(CloudSyncSection, "data", "云端同步 云同步 Stealth 账号 登录 注册 验证码 换机 退出 邮箱 Cloudflare 收藏夹 网站组 保险库 设备 同步记录 同步状态 空间 下线 自动双向同步 上传 下载");
        }
        else
        {
            foreach (var view in new[] { VaultSecuritySection, ResetSection, BackupSection, CloudSyncSection })
                view.Visibility = Visibility.Collapsed;
        }

        foreach (var group in SettingsSections.Children.OfType<StackPanel>())
        {
            if (group.Tag is not string category) continue;
            var heading = group.Children.OfType<TextBlock>().Single();
            var panel = group.Children.OfType<StackPanel>().Single();
            var items = new List<SettingItem>();
            foreach (var row in panel.Children.OfType<SettingRow>())
            {
                var choices = row.Editor is ComboBox combo
                    ? string.Join(" ", combo.Items.OfType<ComboBoxItem>().Select(item => item.Content)) : "";
                items.Add(new(row, $"{row.Title} {row.Description} {row.Keywords} {choices}", row.Frequent));
            }
            _searchSections.Add(new(group, category, items, heading.Text));
        }
        ApplySettingsFilter();
    }

    private void SettingsHeader_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.NewSize.Width <= 0 || SearchSettingControls == null) return;
        double available = WorkspaceTypography.Available(e.NewSize.Width);
        bool narrow = available < 364;
        Grid.SetColumn(SearchSettingControls, narrow ? 0 : 1);
        Grid.SetColumnSpan(SearchSettingControls, narrow ? 2 : 1);
        Grid.SetRow(SearchSettingControls, narrow ? 1 : 0);
        SearchSettingControls.Width = narrow ? double.NaN : Math.Min(288, e.NewSize.Width * .58);
        foreach (var actions in new[] { CheckUpdateBtnCommands, BackupButtonCommands, ChangeMasterPwdBtnCommands })
            if (actions != null) actions.Orientation = available < 540 ? Orientation.Vertical : Orientation.Horizontal;
    }

    private void SettingsCategories_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (!_isLoaded || sender.SelectedItem == null) return;
        int index = sender.Items.IndexOf(sender.SelectedItem);
        ApplySettingsFilter();
        SettingsScroll.ChangeView(null, 0, null, true);
        if (index != _categoryIndex)
            UiMotion.Reveal(SettingsSections, index > _categoryIndex ? MotionCue.ContentForward : MotionCue.ContentBack);
        _categoryIndex = index;
    }

    private void SearchChanged()
    {
        if (!_isLoaded) return;
        bool searching = !string.IsNullOrWhiteSpace(SettingsSearch.Text);
        if (!_searching && searching) _previousOffset = SettingsScroll.VerticalOffset;
        bool restore = _searching && !searching;
        _searching = searching;
        ApplySettingsFilter();
        if (restore) SettingsScroll.UpdateLayout();
        SettingsScroll.ChangeView(null, restore ? _previousOffset : 0, null, true);
    }

    private void SettingsSearch_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Escape || !_searching) return;
        SettingsSearch.Text = string.Empty;
        e.Handled = true;
    }

    private void ClearSearch_Click(object sender, RoutedEventArgs e)
    {
        SettingsSearch.Focus(FocusState.Programmatic);
        SettingsSearch.Text = string.Empty;
    }

    private static void HighlightText(object? element, string query)
    {
        switch (element)
        {
            case TextBlock text:
                text.TextHighlighters.Clear();
                if (query.Length == 0) break;
                var highlight = new TextHighlighter();
                for (int i = 0; (i = text.Text.IndexOf(query, i, StringComparison.OrdinalIgnoreCase)) >= 0; i += query.Length)
                    highlight.Ranges.Add(new TextRange { StartIndex = i, Length = query.Length });
                if (highlight.Ranges.Count > 0) text.TextHighlighters.Add(highlight);
                break;
            case Panel panel:
                foreach (var child in panel.Children) HighlightText(child, query);
                break;
            case Border border: HighlightText(border.Child, query); break;
            case SettingRow row: HighlightText(row.Content, query); break;
            case Button button: HighlightText(button.Content, query); break;
        }
    }

    private void ApplySettingsFilter()
    {
        string query = SettingsSearch.Text.Trim();
        string category = SettingsCategories.SelectedItem?.Tag as string ?? "frequent";
        var searchedCategory = SettingsCategories.Items.FirstOrDefault(item => item.Text == query)?.Tag as string;
        int matches = 0;
        foreach (var section in _searchSections)
        {
            bool wholeSection = searchedCategory == section.Category || query.Equals(section.Heading, StringComparison.OrdinalIgnoreCase);
            int visible = 0;
            foreach (var item in section.Items)
            {
                bool match = query.Length > 0
                    ? wholeSection || (searchedCategory == "frequent" && item.Frequent) ||
                        item.Text.Contains(query, StringComparison.OrdinalIgnoreCase)
                    : category == "frequent" ? item.Frequent : category == section.Category;
                item.View.Visibility = match ? Visibility.Visible : Visibility.Collapsed;
                if (match && item.View is SettingRow row) row.ShowDivider(visible > 0);
                if (match) visible++;
            }
            section.View.Visibility = visible > 0 ? Visibility.Visible : Visibility.Collapsed;
            HighlightText(section.View, visible > 0 ? query : "");
            matches += visible;
        }
        SettingsCategories.Visibility = query.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        ResultsBar.Visibility = query.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyResults.Visibility = matches == 0 ? Visibility.Visible : Visibility.Collapsed;
        SettingsMatches.Text = $"找到 {matches} 项设置";
    }
}

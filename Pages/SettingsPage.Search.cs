using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using StealthWorkspace.Services;

namespace StealthWorkspace.Pages;

public sealed partial class SettingsPage
{
    private sealed record SettingCard(FrameworkElement View, string Text);
    private readonly List<(FrameworkElement Section, List<SettingCard> Cards)> _searchSections = [];
    private readonly Dictionary<Expander, bool> _expandedBeforeSearch = new();

    private void IndexVisibleSettings(bool preserveSearch = false)
    {
        _searchSections.Clear();
        if (!_isLoaded && !preserveSearch) SettingsSearch.Text = string.Empty;
        bool decoy = Services.VaultService.Instance.IsDecoyMode;
        _searchSections.Add((SettingsAboutButton, [new(SettingsAboutButton, $"关于 Stealth {SettingsAboutVersion.Text} 版本 构建 开发者 诊断 更新日志 版权 开源 许可证 官网 反馈 GitHub")]));
        _searchSections.Add((AppUpdateSection, [new(AppUpdateSection, ReadControlText(AppUpdateSection) + " 检查更新 自动更新 升级 安装包 新版本")]));
        if (!decoy)
        {
            _searchSections.Add((BackupSection, [new(BackupSection, ReadControlText(BackupSection))]));
            _searchSections.Add((CloudSyncSection, [new(CloudSyncSection, ReadControlText(CloudSyncSection) + " 云同步 账号 登录 邮箱 Cloudflare 收藏夹 保险库 零知识 设备 同步记录 同步状态 空间 下线")]));
        }
        foreach (var group in SettingsSections.Children.OfType<Expander>())
        {
            if (group == VaultSecuritySection && decoy || group.Content is not StackPanel panel) continue;
            string heading = ReadControlText(group.Header);
            var cards = panel.Children.OfType<Border>()
                .Select(card => new SettingCard(card, heading + " " + ReadControlText(card))).ToList();
            _searchSections.Add((group, cards));
        }
        ApplySettingsFilter();
    }

    private void SettingsHeader_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.NewSize.Width <= 0 || SearchSettingControls == null) return;
        bool narrow = e.NewSize.Width < 480;
        Grid.SetColumn(SearchSettingControls, narrow ? 0 : 1);
        Grid.SetColumnSpan(SearchSettingControls, narrow ? 2 : 1);
        Grid.SetRow(SearchSettingControls, narrow ? 1 : 0);
        SearchSettingControls.Width = narrow ? double.NaN : 272;
        foreach (var actions in new[] { CheckUpdateBtnCommands, BackupButtonCommands, CloudSyncConnectBtnCommands, ChangeMasterPwdBtnCommands })
            if (actions != null) actions.Orientation = narrow ? Orientation.Vertical : Orientation.Horizontal;
    }

    private void SettingsCategories_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (!_isLoaded) return;
        ApplySettingsFilter();
        SettingsScroll.ChangeView(null, 0, null, true);
    }

    private static string ReadControlText(object? element) => element switch
    {
        string label => label,
        TextBlock text => text.Text,
        ToggleSwitch toggle => string.Join(" ", new[] { toggle.Header, toggle.OnContent, toggle.OffContent }.Select(ReadControlText)),
        CheckBox check => ReadControlText(check.Content),
        ComboBox combo => string.Join(" ", combo.Items.Select(ReadControlText).Prepend(ReadControlText(combo.Header))),
        Panel panel => string.Join(" ", panel.Children.Select(ReadControlText)),
        Border border => ReadControlText(border.Child),
        ContentControl control => ReadControlText(control.Content),
        _ => ""
    };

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
        }
    }

    private void SettingsSearch_TextChanged(object sender, TextChangedEventArgs e)
    {
        ApplySettingsFilter();
        SettingsScroll?.ChangeView(null, 0, null, true);
    }

    private void ApplySettingsFilter()
    {
        if (_searchSections.Count == 0)
        {
            if (SettingsAboutButton == null) return;
            IndexVisibleSettings(preserveSearch: true);
            return;
        }
        string query = SettingsSearch.Text.Trim();
        string category = SettingsCategories.SelectedItem?.Tag as string ?? "";
        var shownCategories = new HashSet<string>();
        int matches = 0;
        foreach (var (section, cards) in _searchSections)
        {
            string sectionCategory = (string)section.Tag;
            bool showCategory = query.Length > 0 || category.Length == 0 || category == sectionCategory;
            int visible = 0;
            foreach (var card in cards)
            {
                bool match = showCategory && card.Text.Contains(query, StringComparison.OrdinalIgnoreCase);
                card.View.Visibility = match ? Visibility.Visible : Visibility.Collapsed;
                HighlightText(card.View, match ? query : "");
                if (match) visible++;
            }
            section.Visibility = visible > 0 ? Visibility.Visible : Visibility.Collapsed;
            if (section is Expander group)
            {
                HighlightText(group.Header, query);
                if (query.Length > 0)
                {
                    _expandedBeforeSearch.TryAdd(group, group.IsExpanded);
                    if (visible > 0) group.IsExpanded = true;
                }
                else if (_expandedBeforeSearch.Remove(group, out bool expanded)) group.IsExpanded = expanded;
            }
            if (visible > 0) shownCategories.Add(sectionCategory);
            matches += visible;
        }
        bool showHeadings = category.Length == 0 || query.Length > 0;
        PrivacyHeading.Visibility = showHeadings && shownCategories.Contains("privacy") ? Visibility.Visible : Visibility.Collapsed;
        BrowserHeading.Visibility = showHeadings && shownCategories.Contains("browser") ? Visibility.Visible : Visibility.Collapsed;
        ApplicationHeading.Visibility = showHeadings && shownCategories.Contains("app") ? Visibility.Visible : Visibility.Collapsed;
        SettingsCategories.Visibility = query.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        SettingsMatches.Text = matches > 0 ? $"找到 {matches} 项设置" : "没有匹配的设置，请换一个关键词。";
        UiMotion.SetVisible(SettingsMatches, query.Length > 0, MotionCue.Fade);
    }
}

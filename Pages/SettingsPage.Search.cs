using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;

namespace StealthWorkspace.Pages;

public sealed partial class SettingsPage
{
    private static readonly string[] Categories = ["安全与锁定", "浏览", "媒体库", "痕迹", "外观", "关于"];
    private string _category = Categories[0];
    private bool _syncCategory;

    internal void OpenBrowserCategory()
    {
        SelectCategory("浏览");
        DispatcherQueue.TryEnqueue(() => { if (IsLoaded) TrackingCard.StartBringIntoView(); });
    }

    private void SelectCategory(string category)
    {
        _syncCategory = true;
        try
        {
            _category = category;
            CategoryRail.SelectedItem = CategoryCompact.SelectedItem = category;
            SettingsSearch.Text = "";
            ApplySettingsFilter();
            SettingsScroll.ChangeView(null, 0, null, true);
        }
        finally { _syncCategory = false; }
    }

    private void Category_Changed(object sender, SelectionChangedEventArgs args)
    {
        if (!_syncCategory && args.AddedItems.FirstOrDefault() is string category && category != _category) SelectCategory(category);
    }

    private void SettingsBody_SizeChanged(object sender, SizeChangedEventArgs args)
    {
        bool wide = args.NewSize.Width >= 660;
        CategoryRail.Visibility = wide ? Visibility.Visible : Visibility.Collapsed;
        CategoryCompact.Visibility = wide ? Visibility.Collapsed : Visibility.Visible;
        SettingsBody.ColumnSpacing = wide ? 16 : 0;
    }

    private sealed record SettingCard(FrameworkElement View, string Text);
    private readonly List<(FrameworkElement Section, List<SettingCard> Cards)> _searchSections = [];
    private readonly Dictionary<Expander, bool> _expandedBeforeSearch = new();

    private void IndexVisibleSettings()
    {
        _searchSections.Clear();
        if (!_isLoaded) SettingsSearch.Text = string.Empty;
        bool decoy = Services.VaultService.Instance.IsDecoyMode;
        _searchSections.Add((SettingsAboutButton, [new(SettingsAboutButton, $"关于 Stealth {SettingsAboutVersion.Text} 版本 构建 开发者 诊断 更新日志 版权 开源 许可证 官网 反馈 GitHub")]));
        if (!decoy) _searchSections.Add((BackupSection, [new(BackupSection, ReadControlText(BackupSection))]));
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

    private static string ReadControlText(object? element) => element switch
    {
        string label => label,
        TextBlock text => text.Text,
        ToggleSwitch toggle => string.Join(" ", new[] { toggle.Header, toggle.OnContent, toggle.OffContent }.Select(ReadControlText)),
        ComboBox combo => string.Join(" ", combo.Items.Select(ReadControlText)),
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

    private void SettingsSearch_TextChanged(object sender, TextChangedEventArgs e) => ApplySettingsFilter();

    private void ApplySettingsFilter()
    {
        if (_searchSections.Count == 0) return;
        string query = SettingsSearch.Text.Trim();
        int matches = 0;
        foreach (var (section, cards) in _searchSections)
        {
            bool inCategory = query.Length > 0 || section.Tag as string == _category;
            int visible = 0;
            foreach (var card in cards)
            {
                bool match = inCategory && card.Text.Contains(query, StringComparison.OrdinalIgnoreCase);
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
            matches += visible;
        }
        SettingsMatches.Text = matches > 0 ? $"找到 {matches} 项设置" : "没有匹配的设置，请换一个关键词。";
        SettingsMatches.Visibility = query.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }
}

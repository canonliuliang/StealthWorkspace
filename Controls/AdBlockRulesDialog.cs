using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using StealthWorkspace.Services;
using StealthWorkspace.Services.BrowserAdBlock;

namespace StealthWorkspace.Controls;

/// <summary>
/// Fluent 2 dialog for managing Epic Ad Blocker custom rules (uBlock / ABP syntax),
/// per-site allowlist, and viewing lifetime blocking statistics.
/// </summary>
internal static class AdBlockRulesDialog
{
    internal static async Task ShowAsync(XamlRoot xamlRoot)
    {
        if (xamlRoot == null) return;
        bool isDark = (xamlRoot.Content as FrameworkElement)?.ActualTheme == ElementTheme.Dark;
        Brush? Brush(string key) => CloudSyncDetailsDialog.ResolveThemeBrush(isDark, key);
        Style? Style(string key) => Application.Current.Resources.TryGetValue(key, out object? v) ? v as Style : null;

        AdBlockEngine.Instance.FlushLifetimeStats();
        var cfg = SettingsService.Instance.Data;

        // --- Top Lifetime KPI Strip ---
        var kpiGrid = new Grid { ColumnSpacing = 10 };
        kpiGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        kpiGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        kpiGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var cardAds = BuildStatCard("累计拦截请求", cfg.TotalAdsBlocked.ToString("N0"), $"含 {cfg.TotalTrackersBlocked:N0} 次追踪", Brush, Style);
        var cardCos = BuildStatCard("隐藏广告元素", cfg.TotalCosmeticHidden.ToString("N0"), $"内置 {AdBlockEngine.Instance.ActiveRuleCount:N0} 条规则", Brush, Style);
        var cardBytes = BuildStatCard("估算节省流量", CloudSyncDetailsDialog.FormatBytes(cfg.TotalBytesSavedEstimate), "零延迟本地拦截", Brush, Style);
        Grid.SetColumn(cardAds, 0);
        Grid.SetColumn(cardCos, 1);
        Grid.SetColumn(cardBytes, 2);
        kpiGrid.Children.Add(cardAds);
        kpiGrid.Children.Add(cardCos);
        kpiGrid.Children.Add(cardBytes);

        // --- Tabs ---
        var rulesTab = new SelectorBarItem { Text = "自定义规则", IsSelected = true };
        var allowTab = new SelectorBarItem { Text = $"白名单 ({cfg.AdBlockAllowlistHosts.Count})" };
        var tabs = new SelectorBar { Margin = new Thickness(-8, 0, 0, 0) };
        tabs.Items.Add(rulesTab);
        tabs.Items.Add(allowTab);

        // --- Tab 1: Custom Filter Rules Editor ---
        var rulesBox = new TextBox
        {
            Text = cfg.AdBlockCustomRules ?? string.Empty,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.NoWrap,
            Height = 210,
            FontFamily = new FontFamily("Cascadia Mono, Consolas, Microsoft YaHei UI"),
            FontSize = 12.5,
            IsSpellCheckEnabled = false,
            PlaceholderText = "! 支持 uBlock Origin / EasyList 语法，每行一条规则：\n||ads.example.com^\n@@||trusted.example.com^\nexample.com##.promo-banner\n/popunder.js$script,third-party"
        };
        ScrollViewer.SetVerticalScrollBarVisibility(rulesBox, ScrollBarVisibility.Auto);
        ScrollViewer.SetHorizontalScrollBarVisibility(rulesBox, ScrollBarVisibility.Auto);

        var validationText = new TextBlock
        {
            Style = Style("StealthCaptionStyle"),
            TextWrapping = TextWrapping.Wrap
        };

        void UpdateValidation()
        {
            var report = AdBlockEngine.ValidateCustomRules(rulesBox.Text);
            string summary = $"已解析：{report.NetworkRuleCount} 条网络规则 · {report.CosmeticRuleCount} 条元素隐藏 · {report.ExceptionRuleCount} 条放行例外";
            if (report.Warnings.Count > 0)
                summary += "\n提示：" + string.Join("；", report.Warnings.Take(3));
            validationText.Text = summary;
        }
        rulesBox.TextChanged += (_, _) => UpdateValidation();
        UpdateValidation();

        var rulesPanel = new StackPanel { Spacing = 8 };
        rulesPanel.Children.Add(new TextBlock
        {
            Text = "支持域名规则（||domain.com^）、放行规则（@@||...）、通配符与修饰符（$script,third-party,important）以及元素隐藏（domain##.selector）。",
            Style = Style("StealthCaptionStyle"),
            TextWrapping = TextWrapping.Wrap
        });
        rulesPanel.Children.Add(rulesBox);
        rulesPanel.Children.Add(validationText);

        // --- Tab 2: Allowlist Manager ---
        var allowlistWorking = new List<string>(cfg.AdBlockAllowlistHosts ?? []);
        var allowInput = new TextBox { PlaceholderText = "输入要暂停拦截的域名，例如 example.com" };
        var addAllowBtn = new Button { Content = "添加" };
        var addRow = new Grid { ColumnSpacing = 8 };
        addRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        addRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        addRow.Children.Add(allowInput);
        Grid.SetColumn(addAllowBtn, 1);
        addRow.Children.Add(addAllowBtn);

        var allowListStack = new StackPanel { Spacing = 6 };
        var allowScroll = new ScrollViewer
        {
            MaxHeight = 200,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = allowListStack
        };

        void RenderAllowlist()
        {
            allowListStack.Children.Clear();
            allowTab.Text = $"白名单 ({allowlistWorking.Count})";
            if (allowlistWorking.Count == 0)
            {
                allowListStack.Children.Add(new TextBlock
                {
                    Text = "当前没有暂停拦截的站点，所有网站均受保护。",
                    Style = Style("StealthCaptionStyle"),
                    Margin = new Thickness(4, 12, 4, 12)
                });
                return;
            }
            foreach (string host in allowlistWorking.OrderBy(h => h, StringComparer.OrdinalIgnoreCase))
            {
                string captured = host;
                var row = new Grid { ColumnSpacing = 8 };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.Children.Add(new TextBlock { Text = captured, VerticalAlignment = VerticalAlignment.Center, FontSize = 13 });
                var removeBtn = new Button { Content = "恢复拦截", Padding = new Thickness(10, 4, 10, 4), FontSize = 12 };
                removeBtn.Click += (_, _) =>
                {
                    allowlistWorking.RemoveAll(h => string.Equals(h, captured, StringComparison.OrdinalIgnoreCase));
                    RenderAllowlist();
                };
                Grid.SetColumn(removeBtn, 1);
                row.Children.Add(removeBtn);
                allowListStack.Children.Add(new Border
                {
                    Background = Brush("CardBackgroundFillColorDefaultBrush"),
                    BorderBrush = Brush("CardStrokeColorDefaultBrush"),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(6),
                    Padding = new Thickness(10, 6, 10, 6),
                    Child = row
                });
            }
        }
        addAllowBtn.Click += (_, _) =>
        {
            string? norm = AdBlockEngine.NormalizeHost(allowInput.Text);
            if (norm == null) return;
            if (!allowlistWorking.Any(h => string.Equals(h, norm, StringComparison.OrdinalIgnoreCase)))
                allowlistWorking.Add(norm);
            allowInput.Text = string.Empty;
            RenderAllowlist();
        };
        RenderAllowlist();

        var allowPanel = new StackPanel { Spacing = 8, Visibility = Visibility.Collapsed };
        allowPanel.Children.Add(new TextBlock
        {
            Text = "白名单中的网站将暂停所有网络与页面元素拦截，适合少数需要关闭屏蔽的网站。",
            Style = Style("StealthCaptionStyle"),
            TextWrapping = TextWrapping.Wrap
        });
        allowPanel.Children.Add(addRow);
        allowPanel.Children.Add(allowScroll);

        tabs.SelectionChanged += (_, _) =>
        {
            bool showRules = ReferenceEquals(tabs.SelectedItem, rulesTab);
            rulesPanel.Visibility = showRules ? Visibility.Visible : Visibility.Collapsed;
            allowPanel.Visibility = showRules ? Visibility.Collapsed : Visibility.Visible;
        };

        var root = new StackPanel { Spacing = 12, MinWidth = 520 };
        root.Children.Add(kpiGrid);
        root.Children.Add(tabs);
        root.Children.Add(rulesPanel);
        root.Children.Add(allowPanel);

        var dialog = new ContentDialog
        {
            XamlRoot = xamlRoot,
            Title = "广告拦截规则与统计",
            Content = root,
            PrimaryButtonText = "保存并应用",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary
        };
        dialog.Resources["ContentDialogMaxWidth"] = 620d;

        var result = await WorkspaceDialogs.ShowAsync(dialog);
        if (result == ContentDialogResult.Primary)
        {
            cfg.AdBlockCustomRules = rulesBox.Text ?? string.Empty;
            cfg.AdBlockAllowlistHosts = allowlistWorking;
            _ = SettingsService.Instance.QueuePreferences();
            AdBlockEngine.Instance.ReloadFromSettings();
            BrowserTabControl.RefreshAllTabsEnhancements();
        }
    }

    private static Border BuildStatCard(string title, string value, string sub, Func<string, Brush?> brush, Func<string, Style?> style) => new()
    {
        Background = brush("CardBackgroundFillColorDefaultBrush"),
        BorderBrush = brush("CardStrokeColorDefaultBrush"),
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(8),
        Padding = new Thickness(12, 9, 12, 9),
        Child = new StackPanel
        {
            Spacing = 2,
            Children =
            {
                new TextBlock { Text = title, Style = style("StealthCaptionStyle") },
                new TextBlock { Text = value, FontSize = 18, FontWeight = FontWeights.SemiBold },
                new TextBlock { Text = sub, Style = style("StealthCaptionStyle"), TextTrimming = TextTrimming.CharacterEllipsis }
            }
        }
    };
}

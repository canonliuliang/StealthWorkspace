using System;
using Microsoft.UI.Xaml;
using StealthWorkspace.Controls;
using StealthWorkspace.Services;
using StealthWorkspace.Services.BrowserAdBlock;

namespace StealthWorkspace.Pages;

public sealed partial class SettingsPage
{
    private void LoadWebEnhancementSettings()
    {
        if (SettingsAdBlockToggle == null) return;
        var cfg = SettingsService.Instance.Data;
        AdBlockEngine.Instance.FlushLifetimeStats();

        SettingsAdBlockToggle.IsOn = cfg.AdBlockEnabled && cfg.AdBlockLevel != "Off";
        SettingsAdBlockLevelCombo.SelectedIndex = cfg.AdBlockLevel == "Aggressive" ? 1 : 0;
        SettingsAdBlockLevelCombo.IsEnabled = SettingsAdBlockToggle.IsOn;
        SettingsAdBlockCosmeticCheck.IsChecked = cfg.AdBlockCosmeticEnabled;
        SettingsAdBlockCosmeticCheck.IsEnabled = SettingsAdBlockToggle.IsOn;
        SettingsAdBlockAnnoyanceCheck.IsChecked = cfg.AdBlockAnnoyancesEnabled;
        SettingsAdBlockAnnoyanceCheck.IsEnabled = SettingsAdBlockToggle.IsOn;
        SettingsAdBlockCleanUrlCheck.IsChecked = cfg.AdBlockCleanTrackingUrls;
        SettingsAdBlockCleanUrlCheck.IsEnabled = SettingsAdBlockToggle.IsOn;

        SettingsAdBlockStatsText.Text =
            $"内置 {AdBlockEngine.Instance.ActiveRuleCount:N0} 条活跃规则 · 累计拦截 {cfg.TotalAdsBlocked:N0} 次请求与 {cfg.TotalCosmeticHidden:N0} 个广告元素（约省 {CloudSyncDetailsDialog.FormatBytes(cfg.TotalBytesSavedEstimate)}）。";

        SettingsWebDarkModeCombo.SelectedIndex = cfg.WebDarkMode switch
        {
            "Always" => 1,
            "Off" => 2,
            _ => 0
        };
        SettingsWebDarkStyleCombo.SelectedIndex = cfg.WebDarkStyle == "Warm" ? 1 : 0;

        SettingsReaderThemeCombo.SelectedIndex = cfg.ReaderTheme switch
        {
            "Dark" => 1,
            "Dim" => 2,
            "Sepia" => 3,
            "Light" => 4,
            _ => 0
        };
        SettingsReaderFontCombo.SelectedIndex = cfg.ReaderFontFamily switch
        {
            "Serif" => 1,
            "Mono" => 2,
            _ => 0
        };
    }

    private void WebEnhancement_Changed(object sender, object e)
    {
        if (!_isLoaded || SettingsAdBlockToggle == null || SettingsAdBlockLevelCombo == null ||
            SettingsWebDarkModeCombo == null || SettingsWebDarkStyleCombo == null ||
            SettingsReaderThemeCombo == null || SettingsReaderFontCombo == null)
            return;
        var cfg = SettingsService.Instance.Data;

        bool abOn = SettingsAdBlockToggle.IsOn;
        cfg.AdBlockEnabled = abOn;
        cfg.AdBlockLevel = !abOn ? "Off" : (SettingsAdBlockLevelCombo.SelectedIndex == 1 ? "Aggressive" : "Standard");
        cfg.AdBlockCosmeticEnabled = SettingsAdBlockCosmeticCheck.IsChecked == true;
        cfg.AdBlockAnnoyancesEnabled = SettingsAdBlockAnnoyanceCheck.IsChecked == true;
        cfg.AdBlockCleanTrackingUrls = SettingsAdBlockCleanUrlCheck.IsChecked == true;

        SettingsAdBlockLevelCombo.IsEnabled = abOn;
        SettingsAdBlockCosmeticCheck.IsEnabled = abOn;
        SettingsAdBlockAnnoyanceCheck.IsEnabled = abOn;
        SettingsAdBlockCleanUrlCheck.IsEnabled = abOn;

        cfg.WebDarkMode = SettingsWebDarkModeCombo.SelectedIndex switch
        {
            1 => "Always",
            2 => "Off",
            _ => "FollowAppDark"
        };
        cfg.WebDarkStyle = SettingsWebDarkStyleCombo.SelectedIndex == 1 ? "Warm" : "Smart";

        cfg.ReaderTheme = SettingsReaderThemeCombo.SelectedIndex switch
        {
            1 => "Dark",
            2 => "Dim",
            3 => "Sepia",
            4 => "Light",
            _ => "Auto"
        };
        cfg.ReaderFontFamily = SettingsReaderFontCombo.SelectedIndex switch
        {
            1 => "Serif",
            2 => "Mono",
            _ => "Sans"
        };

        SavePreferences();
        AdBlockEngine.Instance.ReloadFromSettings();
        BrowserTabControl.RefreshAllTabsEnhancements();
    }

    private async void OpenAdBlockRules_Click(object sender, RoutedEventArgs e)
    {
        if (XamlRoot == null) return;
        await AdBlockRulesDialog.ShowAsync(XamlRoot);
        LoadWebEnhancementSettings();
    }
}

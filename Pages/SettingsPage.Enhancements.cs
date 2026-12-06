using System;
using StealthWorkspace.Controls;
using StealthWorkspace.Services;

namespace StealthWorkspace.Pages;

public sealed partial class SettingsPage
{
    private void LoadWebEnhancementSettings()
    {
        if (SettingsWebDarkModeCombo == null) return;
        var cfg = SettingsService.Instance.Data;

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
        if (!_isLoaded || SettingsWebDarkModeCombo == null || SettingsWebDarkStyleCombo == null ||
            SettingsReaderThemeCombo == null || SettingsReaderFontCombo == null)
            return;
        var cfg = SettingsService.Instance.Data;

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
        BrowserTabControl.RefreshAllTabsEnhancements();
    }
}

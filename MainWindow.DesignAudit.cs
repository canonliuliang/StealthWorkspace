using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using StealthWorkspace.Controls;
using StealthWorkspace.Models;
using StealthWorkspace.Pages;
using StealthWorkspace.Services;

namespace StealthWorkspace;

public sealed partial class MainWindow
{
    private async Task CheckDesignAsync()
    {
        if (!SmokeTest.UiSmoke || !AppPaths.HasDataRootOverride) throw new InvalidOperationException("Requires an isolated UI fixture.");
        void Check(bool value, string action)
        {
            if (!value) throw new InvalidOperationException(action);
            SmokeTest.Report("design: " + action);
        }
        async Task<T> PageAsync<T>() where T : Page
        {
            await WaitAboutAsync(() => NavFrame.Content is T { IsLoaded: true }, typeof(T).Name);
            NavFrame.UpdateLayout();
            return (T)NavFrame.Content;
        }
        async Task Capture(string file)
        {
            RootGrid.UpdateLayout();
            await Task.Delay(180);
            await UiCapture.SaveAsync(RootGrid, file + ".png");
        }

        var tabs = await PageAsync<BrowserPage>();
        var start = tabs.SmokeSelectedTab!;
        Check(start.FindName("StartSearch") is AutoSuggestBox { IsLoaded: true } && !start.HasBrowserControl, "blank search without starting WebView");
        Check(NavView.MenuItems.Count == 3, "three primary destinations");
        await Capture("新标签页");

        NavigateToVault();
        var vault = await PageAsync<VaultPage>();
        string source = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(SmokeTest.OutputPath!)!, "layout-fixture")).FullName;
        string[] files = ["页面摘录.txt", "周末清单.txt", "行程备忘.txt"];
        foreach (string file in files) await File.WriteAllTextAsync(Path.Combine(source, file), "fixture " + file);
        var imported = await vault.ImportFilesAsync(files.Select(file => Path.Combine(source, file)).ToArray());
        Check(imported.Imported == 3 && files.All(file => File.Exists(Path.Combine(source, file))), $"encrypted import retains originals ({imported.Imported} imported, {imported.Failed} failed)");
        var density = (ComboBox)vault.FindName("MediaSortDensity");
        var grid = (GridView)vault.FindName("MediaGridView");
        foreach (int view in new[] { 1, 2, 0 })
        {
            density.SelectedIndex = view;
            grid.UpdateLayout();
            Check(grid.Items.Count == 3 && grid.ItemsPanelRoot is ItemsWrapGrid { ItemHeight: > 0 }, "gallery density " + view);
        }
        grid.SelectedItems.Add(grid.Items[0]);
        grid.SelectedItems.Add(grid.Items[1]);
        Check(((FrameworkElement)vault.FindName("BatchActions")).Visibility == Visibility.Visible &&
            ((TextBlock)vault.FindName("SelectionCount")).Text.Contains("2"), "multi-selection exposes contextual actions");
        await Capture("加密媒体库");

        NavigateToPage(typeof(CleanerPage), null, "cleaner", force: true);
        var cleaner = await PageAsync<CleanerPage>();
        Check(((Button)cleaner.FindName("CleanBtn")).Content as string == "开始扫描", "first visit requires an explicit scan");
        await cleaner.VerifySyntheticCleanAsync();
        await Capture("清理痕迹");

        OpenBrowserSettings();
        var settings = await PageAsync<SettingsPage>();
        var rail = (ListBox)settings.FindName("CategoryRail");
        var compact = (ComboBox)settings.FindName("CategoryCompact");
        Check(rail.SelectedItem as string == "浏览" && compact.SelectedIndex == 1, "site shield opens browser settings");
        Check((rail.Visibility == Visibility.Visible) != (compact.Visibility == Visibility.Visible), "one category selector at this width");
        compact.SelectedItem = "媒体库";
        settings.UpdateLayout();
        Check(((ToggleSwitch)settings.FindName("EncryptDownloadsToggle")).ActualWidth > 0, "media library category available");
        ((TextBox)settings.FindName("SettingsSearch")).Text = "许可证";
        await WaitAboutAsync(() => ((TextBlock)settings.FindName("SettingsMatches")).Visibility == Visibility.Visible, "search response");
        Check(((Button)settings.FindName("SettingsAboutButton")).Visibility == Visibility.Visible, "settings search crosses categories");
        ((TextBox)settings.FindName("SettingsSearch")).Text = "";
        compact.SelectedItem = "外观";
        await Capture("分类设置");
        ((ComboBox)settings.FindName("CamouflageCombo")).SelectedIndex = 1;
        LockWorkspace();
        var locked = await PageAsync<LockPage>();
        Check(((FrameworkElement)locked.FindName("BrandHeader")).Visibility == Visibility.Collapsed &&
            ((FrameworkElement)locked.FindName("NeutralHeader")).Visibility == Visibility.Visible &&
            !AppTitleBar.Title.Contains("Stealth") && !VaultService.Instance.IsUnlocked, "camouflaged lock hides brand and revokes vault access");
        await Capture("中性锁屏");
    }
}

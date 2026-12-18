using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using StealthWorkspace.Controls;
using StealthWorkspace.Pages;
using StealthWorkspace.Services;
using Windows.ApplicationModel.DataTransfer;

namespace StealthWorkspace;

public sealed partial class MainWindow
{
    private static async Task CheckPackageAboutAsync(LockPage page)
    {
        MediaAcceptance.Invoke((Button)page.FindName("LockAboutButton"));
        AboutDialog? dialog = null;
        await WaitAboutAsync(() => (dialog = VisualTreeHelper.GetOpenPopupsForXamlRoot(page.XamlRoot)
            .Select(p => FindAboutPart<AboutDialog>(p.Child)).FirstOrDefault(d => d is { IsLoaded: true })) != null, "packaged About");
        var version = ((TextBlock)dialog!.FindName("VersionText")).Text;
        var status = ((TextBlock)dialog.FindName("PublicationStatus")).Text;
        if (version == AppInfo.DisplayVersion && status == AboutInfo.Status && !VaultService.Instance.IsUnlocked)
            SmokeTest.Report("startup-check: about=" + version);
        dialog.Hide();
    }

    private async Task CheckAboutAuditAsync()
    {
        var vault = VaultService.Instance;
        if (!SmokeTest.UiSmoke || !AppPaths.HasDataRootOverride || vault.HasVault || vault.IsUnlocked || vault.IsCorrupted)
            throw new InvalidOperationException("About UI audit needs a fresh isolated workspace.");
        await WaitAboutAsync(() => NavFrame.Content is LockPage { IsLoaded: true }, "initial lock page");
        var locked = (LockPage)NavFrame.Content;
        var lockVersion = (TextBlock)locked.FindName("BuildLabel");
        RequireAbout(lockVersion.Text.Contains(AppInfo.DisplayVersion, StringComparison.Ordinal), "version visible before unlock");
        await CheckBrandResourcesAsync(locked);
        await VerifyAboutDialogAsync(locked, "LockAboutButton");
        RequireAbout(_isLocked && !vault.HasVault && !vault.IsUnlocked && ReferenceEquals(NavFrame.Content, locked),
            "lock-page About left the workspace locked and empty");

        await vault.InitializeVaultAsync("Synthetic-About#2026");
        OnUnlocked();
        NavigateToPage(typeof(SettingsPage), null, null, force: true);
        await WaitAboutAsync(() => NavFrame.Content is SettingsPage { IsLoaded: true }, "isolated settings page");
        var settings = (SettingsPage)NavFrame.Content;
        var search = (TextBox)settings.FindName("SettingsSearch");
        search.Text = "许可证";
        var settingsButton = (Button)settings.FindName("SettingsAboutButton");
        RequireAbout(settingsButton.Visibility == Visibility.Visible &&
            ((TextBlock)settings.FindName("SettingsAboutVersion")).Text == AboutInfo.VersionSummary &&
            ((TextBlock)settings.FindName("SettingsMatches")).Text.Contains("1", StringComparison.Ordinal), "find About by copyright and version");
        await VerifyAboutDialogAsync(settings, "SettingsAboutButton");
        LockWorkspace();
        await WaitAboutAsync(() => _isLocked && !vault.IsUnlocked && NavFrame.Content is LockPage, "return to lock page");
        SmokeTest.Report("about audit complete");
    }

    private static async Task VerifyAboutDialogAsync(Page page, string entry)
    {
        var origin = (Button)page.FindName(entry);
        MediaAcceptance.Invoke(origin);
        AboutDialog? popup = null;
        AboutDialog? FindPopup() => VisualTreeHelper.GetOpenPopupsForXamlRoot(page.XamlRoot)
            .Select(p => FindAboutPart<AboutDialog>(p.Child)).FirstOrDefault(d => d != null);
        await WaitAboutAsync(() => (popup = FindPopup()) is { IsLoaded: true }, "native About dialog from " + entry);
        var dialog = popup!;
        T Part<T>(string name) where T : FrameworkElement => (T)dialog.FindName(name);
        if (entry == "LockAboutButton")
            await CheckAboutThemesAsync(dialog, (FrameworkElement)page.XamlRoot.Content, Part<ContentControl>("AboutBrand"));
        RequireAbout(Part<TextBlock>("VersionText").Text == AppInfo.DisplayVersion &&
            Part<TextBlock>("BuildTimeText").Text.Contains(AboutInfo.LocalTime(AppInfo.BuildTimeUtc), StringComparison.Ordinal) &&
            Part<TextBlock>("PublicationStatus").Text == AboutInfo.Status && Part<TextBlock>("LatestPublicText").Text.Contains(AboutInfo.LatestPublic),
            "displayed version, timestamp and release ledger");
        var date = Part<TextBlock>("PublishedDateText");
        RequireAbout(AppInfo.IsPublic ? date.Visibility == Visibility.Visible && AppInfo.PublishedAtUtc is { } published &&
            date.Text.Contains(AboutInfo.LocalTime(published)) : date.Visibility == Visibility.Collapsed && date.Text.Length == 0,
            "publication date follows actual status");
        Part<Expander>("ChangesSection").IsExpanded = true;
        RequireAbout(AboutInfo.Changes.Count > 0 && Part<StackPanel>("ChangeList").Children.OfType<TextBlock>()
            .Select(t => t.Text).SequenceEqual(AboutInfo.Changes.Select(n => "•  " + n)), "current changelog displayed");
        RequireAbout(AboutInfo.ChangesFor("## RC1.0.10\n- wrong\n## RC1.0.1 · title\n- correct\n## RC1.0.0\n- previous", "RC1.0.1")
            .SequenceEqual(["correct"]), "neighboring version numbers stay distinct");

        Part<Expander>("BuildSection").IsExpanded = true;
        DataPackage? payload = null;
        bool localOnly = false;
        dialog.WriteDiagnostics = (data, options) =>
        {
            payload = data;
            localOnly = !options.IsRoamable && !options.IsAllowedInHistory;
            return true;
        };
        MediaAcceptance.Invoke(Part<Button>("CopyDiagnosticsButton"));
        await WaitAboutAsync(() => payload != null, "diagnostic clipboard payload");
        string text = await payload!.GetView().GetTextAsync();
        RequireAbout(localOnly && text == AboutInfo.Diagnostics() && text.Contains(AppInfo.BuildId) &&
            (AppInfo.Commit == null || text.Contains(AppInfo.Commit)) && !text.Contains(AppContext.BaseDirectory, StringComparison.OrdinalIgnoreCase) &&
            !text.Contains("://", StringComparison.Ordinal) && Part<TextBlock>("CopyFeedback").Text.Contains("已复制"),
            "copy provides only local version and platform metadata");
        dialog.WriteDiagnostics = (_, _) => false;
        MediaAcceptance.Invoke(Part<Button>("CopyDiagnosticsButton"));
        await WaitAboutAsync(() => Part<TextBlock>("CopyFeedback").Text.Contains("重试"), "clipboard busy feedback");

        Part<Expander>("LegalSection").IsExpanded = true;
        var licenses = Part<ComboBox>("LicensePicker");
        await WaitAboutAsync(() => licenses.Items.Count > 0, "bundled legal notices");
        foreach (var (document, marker) in new[] { ("Stealth · GPL-3.0-only", "GNU GENERAL PUBLIC LICENSE"),
            ("Windows 组件链接许可", "WebView2") })
        {
            RequireAbout(licenses.Items.Contains(document), "document listed: " + document);
            licenses.SelectedItem = document;
            await WaitAboutAsync(() => Part<TextBox>("LicenseText").Text.Contains(marker, StringComparison.OrdinalIgnoreCase), "read " + document);
        }
        licenses.SelectedItem = "AngleSharp · MIT";
        await WaitAboutAsync(() => Part<TextBox>("LicenseText").Text.Contains("Copyright (c) 2013") &&
            Part<TextBox>("LicenseText").Text.Contains("THE SOFTWARE IS PROVIDED"), "offline AngleSharp license text");
        RequireAbout(Part<StackPanel>("DependencyLinks").Children.OfType<HyperlinkButton>().Count() >= 5 &&
            Part<HyperlinkButton>("WebsiteLink").NavigateUri.AbsoluteUri == AboutInfo.Website &&
            Part<HyperlinkButton>("RepositoryLink").NavigateUri.AbsoluteUri == AboutInfo.Repository &&
            Part<HyperlinkButton>("IssuesLink").NavigateUri.AbsoluteUri == AboutInfo.Issues, "project and component links");
        var close = FindAboutPart<Button>(dialog, "DismissAbout") ?? throw new InvalidOperationException("About dialog close button missing.");
        MediaAcceptance.Invoke(close);
        await WaitAboutAsync(() => FindPopup() == null, "dismiss to " + entry);
    }

    private static async Task CheckAboutThemesAsync(AboutDialog dialog, FrameworkElement host, ContentControl brand)
    {
        var original = host.RequestedTheme;
        const uint getIcon = 0x007F; // WM_GETICON / ICON_BIG
        nint systemIcon = NativeMethods.SendMessage(CurrentHandle, getIcon, 1, 0);
        bool contrast = new Windows.UI.ViewManagement.AccessibilitySettings().HighContrast;
        try
        {
            foreach (var theme in new[] { ElementTheme.Light, ElementTheme.Dark })
            {
                host.RequestedTheme = theme;
                await WaitAboutAsync(() => dialog.ActualTheme == theme, "live dialog theme " + theme);
                // Let the native popup finish compositing before checking exact, fully opaque pixels.
                await Task.Delay(420);
                byte[] pixels = await UiCapture.PixelsAsync(brand);
                int mint = 0, graphite = 0, lettering = 0;
                for (int i = 0; i < pixels.Length; i += 4)
                {
                    if (pixels[i + 3] != 255) continue;
                    if (pixels[i] == 0xCD && pixels[i + 1] == 0xE5 && pixels[i + 2] == 0x91) mint++;
                    if (pixels[i] == 0x22 && pixels[i + 1] == 0x26 && pixels[i + 2] == 0x15) graphite++;
                    if (theme == ElementTheme.Light
                        ? pixels[i] == 0x29 && pixels[i + 1] == 0x2C && pixels[i + 2] == 0x14
                        : pixels[i] == 0xF5 && pixels[i + 1] == 0xFB && pixels[i + 2] == 0xE4) lettering++;
                }
                if (!contrast)
                {
                    RequireAbout(Math.Min(mint, graphite) > pixels.Length / 80 && (mint > graphite) == (theme == ElementTheme.Dark),
                        "rendered internal brand colors " + theme);
                    RequireAbout(lettering > pixels.Length / 100 && Math.Abs(brand.ActualWidth * 3 - brand.ActualHeight * 10) < 1,
                        "rendered signature proportions and lettering ink " + theme);
                }
                RequireAbout(systemIcon != 0 && NativeMethods.SendMessage(CurrentHandle, getIcon, 1, 0) == systemIcon,
                    "native window icon stays fixed in " + theme);
                await UiCapture.SaveAsync(dialog, $"about-{theme}.png");
            }
            SmokeTest.Report($"about: viewport {host.ActualWidth:0} × {host.ActualHeight:0} DIP, rasterization scale {host.XamlRoot.RasterizationScale:0.##}");
        }
        finally { host.RequestedTheme = original; }
    }

    private static async Task CheckBrandResourcesAsync(LockPage page)
    {
        var resources = Application.Current.Resources;
        var brand = resources.MergedDictionaries.Single(d => d.Source?.AbsolutePath.EndsWith("/BrandResources.xaml") == true);
        var contrast = (ResourceDictionary)brand.ThemeDictionaries["HighContrast"];
        RequireAbout(contrast["WorkspaceMarkInkBrush"] is SolidColorBrush { Color.A: 0 } &&
            contrast["WorkspaceWordBrush"] is SolidColorBrush && contrast["StealthCanvasBrush"] is SolidColorBrush,
            "high contrast signature knockout and system brushes");
        var mark = (ContentControl)page.FindName("LockBrandPlate");
        // FontIcon also has an internal TextBlock. Inspect the actual heading instances.
        var labels = new[] { (TextBlock)page.FindName("LocalSetupHeading"), (TextBlock)page.FindName("CloudSetupHeading") };
        SmokeTest.Report($"about: heading {labels[0].FontFamily.Source} weight={labels[0].FontWeight.Weight} " +
            $"size={labels[0].FontSize} line={labels[0].LineHeight} scaling={labels[0].IsTextScaleFactorEnabled}");
        RequireAbout(labels.All(t => t.IsTextScaleFactorEnabled && t.FontFamily.Source.Contains("Noto Sans SC")
            && t.FontWeight.Weight == 600 && t.FontSize == 20 && t.LineHeight == 30), "native heading metrics and text scaling");
        double width = mark.ActualWidth;
        try
        {
            // Exercise the real narrow buttons at twice the nominal heading size.
            // Do not edit the host's accessibility preferences.
            foreach (var label in labels) label.FontSize = 40;
            page.UpdateLayout();
            await UiCapture.SaveAsync(page, "setup-enlarged-headings.png");
            RequireAbout(labels.All(t => t.ActualHeight >= 40 && !t.IsTextTrimmed) &&
                Math.Abs(width - mark.ActualWidth) < 1 && WorkspaceTypography.Available(600, 2) < 400,
                "enlarged headings reflow independently of the signature");
        }
        finally
        {
            foreach (var label in labels) label.ClearValue(TextBlock.FontSizeProperty);
            page.UpdateLayout();
        }
    }

    private static T? FindAboutPart<T>(DependencyObject? node, string? name = null) where T : FrameworkElement
    {
        if (node == null) return null;
        if (node is T wanted && (name == null || wanted.Name == name)) return wanted;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
            if (FindAboutPart<T>(VisualTreeHelper.GetChild(node, i), name) is { } found) return found;
        return null;
    }

    private static async Task WaitAboutAsync(Func<bool> ready, string description)
    {
        for (int i = 0; i < 200; i++) { if (ready()) return; await Task.Delay(50); }
        throw new TimeoutException("About UI audit: " + description);
    }

    private static void RequireAbout(bool condition, string description)
    {
        SmokeTest.Report("about: " + description + "=" + condition);
        if (!condition) throw new InvalidOperationException(description);
    }
}

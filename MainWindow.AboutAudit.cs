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
    private async Task CheckAboutAuditAsync()
    {
        var vault = VaultService.Instance;
        if (!SmokeTest.UiSmoke || !AppPaths.HasDataRootOverride || vault.HasVault || vault.IsUnlocked || vault.IsCorrupted)
            throw new InvalidOperationException("About UI audit needs a fresh isolated workspace.");
        await WaitAboutAsync(() => NavFrame.Content is LockPage { IsLoaded: true }, "initial lock page");
        var locked = (LockPage)NavFrame.Content;
        MediaAcceptance.Invoke((Button)locked.FindName("LockMenu"));
        await WaitAboutAsync(() => ((Button)locked.FindName("LockAboutButton")).IsLoaded, "lock options menu");
        await VerifyAboutDialogAsync(locked, "LockAboutButton");
        RequireAbout(_isLocked && !vault.HasVault && !vault.IsUnlocked && ReferenceEquals(NavFrame.Content, locked),
            "lock-page About left the workspace locked and empty");

        await vault.InitializeVaultAsync("Synthetic-About#2026");
        OnUnlocked();
        NavigateToPage(typeof(SettingsPage), null, null, force: true);
        await WaitAboutAsync(() => NavFrame.Content is SettingsPage { IsLoaded: true }, "isolated settings page");
        var settings = (SettingsPage)NavFrame.Content;
        var search = (TextBox)settings.FindName("SettingsSearch");
        await WaitAboutAsync(() => ((TextBlock)settings.FindName("SettingsAboutVersion")).Text == AboutInfo.VersionSummary, "settings loaded");
        search.Text = "许可证";
        await WaitAboutAsync(() => ((TextBlock)settings.FindName("SettingsMatches")).Visibility == Visibility.Visible, "search results");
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
        licenses.SelectedIndex = 0;
        await WaitAboutAsync(() => Part<TextBox>("LicenseText").Text.Contains("Copyright (c) 2013") &&
            Part<TextBox>("LicenseText").Text.Contains("THE SOFTWARE IS PROVIDED"), "offline AngleSharp license text");
        RequireAbout(Part<StackPanel>("DependencyLinks").Children.OfType<HyperlinkButton>().Count() >= 5 &&
            Part<HyperlinkButton>("WebsiteLink").NavigateUri.AbsoluteUri == AboutInfo.Website &&
            Part<HyperlinkButton>("RepositoryLink").NavigateUri.AbsoluteUri == AboutInfo.Repository &&
            Part<HyperlinkButton>("IssuesLink").NavigateUri.AbsoluteUri == AboutInfo.Issues, "project and component links");
        var close = FindAboutPart<Button>(dialog, "CloseButton") ?? throw new InvalidOperationException("About dialog close button missing.");
        MediaAcceptance.Invoke(close);
        await WaitAboutAsync(() => FindPopup() == null, "dismiss to " + entry);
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

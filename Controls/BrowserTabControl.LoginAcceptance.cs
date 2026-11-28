using System.Text.Json;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using StealthWorkspace.Services;

namespace StealthWorkspace.Controls;

public sealed partial class BrowserTabControl
{
    internal async Task VerifyLoginFixtureAsync(bool secondSite, string action, bool authenticated, bool hasStorage)
    {
        Uri page = LoginRetentionAcceptance.Page(secondSite, action);
        NavigateToText(page.AbsoluteUri);
        for (int i = 0; i < 300; i++)
        {
            await Task.Delay(60);
            if (!_documentReady || _hookedCore is not { } core || core.Source != page.AbsoluteUri) continue;
            // Only the randomly named loopback page can supply this attestation.
            string result = await core.ExecuteScriptAsync("document.documentElement.dataset.verdict || ''");
            string? value = JsonSerializer.Deserialize<string>(result);
            if (string.IsNullOrEmpty(value)) continue;
            string expected = string.Join("|", LoginRetentionAcceptance.RunId, authenticated ? "yes" : "no",
                hasStorage ? "yes" : "no", hasStorage ? "yes" : "no", "private");
            if (value != expected)
                throw new InvalidOperationException($"Synthetic site {(secondSite ? "B" : "A")} {action}: expected {expected}, got {value}.");
            string profile = BrowserProfileManager.ActiveSessionDirectory ?? throw new InvalidOperationException("Missing synthetic profile.");
            File.AppendAllLines(SmokeTest.OutputPath + ".profiles", [profile]);
            SmokeTest.Report($"login fixture: site {(secondSite ? "B" : "A")} {action}, signed in={authenticated}, localStorage and IndexedDB={hasStorage}, HttpOnly hidden");
            if (!BrowserSessionHistory.Items.Any(entry => entry.Url == page.AbsoluteUri))
                throw new InvalidOperationException("The synthetic visit was not recorded in this unlocked session.");
            return;
        }
        throw new TimeoutException("The loopback login page did not deliver its fixture result.");
    }

    internal async Task ForgetLoginFixtureSiteAsync()
    {
        if (_hookedCore is not { } core || !Uri.TryCreate(core.Source, UriKind.Absolute, out var page) ||
            page.Host != "127.0.0.1" || !page.AbsolutePath.StartsWith("/" + LoginRetentionAcceptance.RunId + "/", StringComparison.Ordinal))
            throw new InvalidOperationException("Only the first synthetic site may be cleared.");
        await ChooseAccountActionAsync(false, true, confirm: true);
        for (int i = 0; i < 160; i++)
        {
            await Task.Delay(50);
            if (!VisualTreeHelper.GetOpenPopupsForXamlRoot(XamlRoot).Any(p => FindFixtureButton(p.Child, "PrimaryButton") != null)
                && !(await core.CookieManager.GetCookiesAsync(page.GetLeftPart(UriPartial.Authority))).Any(c => c.Name == "fixture_session")
                && await core.ExecuteScriptAsync("localStorage.getItem('fixture_value') === null") == "true")
                return;
        }
        throw new InvalidOperationException("The confirmed site action did not remove the fixture cookie.");
    }

    internal async Task VerifyCookieOnlyActionsAsync()
    {
        foreach (bool allSites in new[] { false, true })
        {
            await VerifyLoginFixtureAsync(false, "read", true, true);
            await ChooseAccountActionAsync(allSites, false, confirm: false);
            await VerifyLoginFixtureAsync(false, "read", true, true);
            await VerifyLoginFixtureAsync(true, "read", true, true);
            await VerifyLoginFixtureAsync(false, "read", true, true);
            await ChooseAccountActionAsync(allSites, false, confirm: true);
            string expectedStatus = allSites ? "已清除所有网站的 Cookie，网页本地存储已保留" : "已清除本站 Cookie，网页本地存储已保留";
            for (int i = 0; i < 160 && _hubStatus != expectedStatus; i++) await Task.Delay(50);
            if (_hubStatus != expectedStatus) throw new InvalidOperationException("The cookie-only action did not confirm its result.");
            await VerifyLoginFixtureAsync(false, "read", false, true);
            await VerifyLoginFixtureAsync(true, "read", !allSites, true);
            SmokeTest.Report(allSites
                ? "login fixture: cancelled then confirmed removing all cookies; both sites signed out with their stored data intact"
                : "login fixture: cancelled then confirmed removing site A cookies; A signed out with stored data intact and B stayed signed in");
            if (allSites) await VerifyLoginFixtureAsync(true, "login", true, true);
            await VerifyLoginFixtureAsync(false, "login", true, true);
        }
    }

    internal async Task ClearLoginFixturesFromBlankTabAsync()
    {
        if (_hookedCore != null || BrowserProfileManager.ActiveSessionDirectory != null)
            throw new InvalidOperationException("The initial blank tab already acquired a browser profile.");
        await ChooseAccountActionAsync(true, true, confirm: false);
        if (_hookedCore != null || BrowserProfileManager.ActiveSessionDirectory != null)
            throw new InvalidOperationException("Cancelling acquires an unnecessary WebView2 profile.");
        await ChooseAccountActionAsync(true, true, confirm: true);
        for (int i = 0; i < 200; i++)
        {
            await Task.Delay(60);
            if (_hubStatus == "已清除所有网站的登录和离线数据")
            {
                SmokeTest.Report("login fixture: blank tab cancelled without creating an engine, then confirmed removal for all sites");
                return;
            }
        }
        throw new InvalidOperationException("Clearing all accounts from the initial blank tab did not complete.");
    }

    private async Task ChooseAccountActionAsync(bool allSites, bool full, bool confirm)
    {
        if (!PrivacyFlyout.IsOpen) MediaAcceptance.Invoke(SiteShieldBtn);
        await Task.Delay(200);
        PrivacySections.SelectedItem = CookiesSection;
        await Task.Delay(180);
        bool hasWebsite = _hookedCore is { } current && TryCreateWebUri(current.Source, out _);
        AccountScope.SelectedIndex = allSites ? 1 : 0;
        if (ThisAccountSite.IsEnabled != hasWebsite || !ClearAccountDataButton.IsEnabled)
            throw new InvalidOperationException("The selected account scope is unavailable.");
        MediaAcceptance.Invoke(ClearAccountDataButton);
        string name = confirm ? "PrimaryButton" : "CloseButton";
        for (int i = 0; i < 120; i++)
        {
            await Task.Delay(50);
            foreach (var popup in VisualTreeHelper.GetOpenPopupsForXamlRoot(XamlRoot))
                if (FindFixtureButton(popup.Child, name) is { } answer)
                {
                    if (full && FindAboutRadio(popup.Child) is { } storage) storage.IsChecked = true;
                    else if (full) throw new InvalidOperationException("Account and storage option missing.");
                    MediaAcceptance.Invoke(answer);
                    for (int j = 0; j < 100 && VisualTreeHelper.GetOpenPopupsForXamlRoot(XamlRoot).Any(p => FindFixtureButton(p.Child, name) != null); j++)
                        await Task.Delay(50);
                    if (PrivacyFlyout.IsOpen)
                    {
                        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                        void OnClosed(object? sender, object args) => closed.TrySetResult();
                        PrivacyFlyout.Closed += OnClosed;
                        try
                        {
                            MediaAcceptance.Invoke(ClosePrivacyButton);
                            await closed.Task.WaitAsync(TimeSpan.FromSeconds(3));
                        }
                        finally { PrivacyFlyout.Closed -= OnClosed; }
                    }
                    return;
                }
        }
        throw new InvalidOperationException("The native confirmation did not offer " + name + ".");
    }

    private static RadioButton? FindAboutRadio(Microsoft.UI.Xaml.DependencyObject node)
    {
        if (node is RadioButton { Name: "RemoveAccountStorage" } option) return option;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
            if (FindAboutRadio(VisualTreeHelper.GetChild(node, i)) is { } found) return found;
        return null;
    }

    internal static Button? FindFixtureButton(Microsoft.UI.Xaml.DependencyObject? node, string name)
    {
        if (node == null) return null;
        if (node is Button { IsEnabled: true } b && b.Name == name) return b;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
            if (FindFixtureButton(VisualTreeHelper.GetChild(node, i), name) is { } child) return child;
        return null;
    }
}

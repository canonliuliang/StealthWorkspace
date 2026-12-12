using Microsoft.UI.Xaml.Controls;
using StealthWorkspace.Services;

namespace StealthWorkspace.Controls;

public sealed partial class BrowserTabControl
{
    internal async Task CaptureShieldAccountsAsync()
    {
        await using var site = new BrowserHttpFixture();
        await NavigateAuditAsync(site.Address + "/page");
        MediaAcceptance.Invoke(SiteShieldBtn);
        try
        {
            for (int i = 0; i < 100 && PrivacyContent is not { IsLoaded: true }; i++) await Task.Delay(40);
            if (!PrivacyFlyout.IsOpen || PrivacyContent is not { IsLoaded: true }) throw new InvalidOperationException("The privacy menu did not open.");
            await CheckStableShieldAsync("open");
            PrivacySections.SelectedItem = CookiesSection;
            PrivacySections.SelectedItem = PermissionsSection;
            await CheckStableShieldAsync("return");
            PrivacySections.SelectedItem = CookiesSection;
            Button[] buttons = [SiteCookiesOnlyButton, AllCookiesOnlyButton, ForgetSiteButton, ClearAllAccountsBtn];
            for (int i = 0; i < 100 && !buttons.All(button => button.IsLoaded && button.IsEnabled && button.ActualHeight > 0); i++)
                await Task.Delay(40);
            PrivacyContent.UpdateLayout();
            foreach (var button in buttons)
            {
                var origin = button.TransformToVisual(PanelCookie).TransformPoint(default);
                if (!button.IsEnabled || origin.X < 0 || origin.Y < 0 || button.ActualHeight <= 0 ||
                    origin.X + button.ActualWidth > PanelCookie.ActualWidth + 1 ||
                    origin.Y + button.ActualHeight > PanelCookie.ActualHeight + 1)
                    throw new InvalidOperationException("Unavailable or clipped site account action: " + button.Name);
            }
            await UiMotion.ObserveTransitionAsync(PanelCookie).WaitAsync(TimeSpan.FromSeconds(4));
            if (PrivacyPanels.Children.Count(child => child.Visibility == Microsoft.UI.Xaml.Visibility.Visible) != 1)
                throw new InvalidOperationException("More than one privacy section is visible.");
            await UiCapture.SaveAsync(PrivacyContent, "site-account-panel-light.png");
            SmokeTest.Report("shield audit: all four site account actions visible and enabled on isolated loopback page.");
        }
        finally { PrivacyFlyout.Hide(); }
    }

    private async Task CheckStableShieldAsync(string entry)
    {
        var frames = new List<byte[]>();
        for (int i = 0; i < 8; i++)
        {
            await Task.Delay(120);
            frames.Add(await UiCapture.PixelsAsync(PermissionShield));
            if (i == 2) await UiCapture.SaveAsync(PermissionShield, $"permission-shield-{entry}.png");
        }
        await Task.Delay(650);
        var rest = await UiCapture.PixelsAsync(PermissionShield);
        int changedFrames = frames.Count(frame =>
        {
            if (frame.Length != rest.Length) throw new InvalidOperationException("Shield capture size changed.");
            int visible = 0;
            for (int p = 0; p < rest.Length; p += 4)
                if (rest[p + 3] > 200 && Math.Max(Math.Abs(frame[p] - rest[p]),
                    Math.Max(Math.Abs(frame[p + 1] - rest[p + 1]), Math.Abs(frame[p + 2] - rest[p + 2]))) > 30) visible++;
            return visible > rest.Length / 4 / 30;
        });
        SmokeTest.Report($"shield audit: {entry} changed frames={changedFrames}");
        if (changedFrames != 0 || !rest.Where((_, index) => index % 4 == 3).Any(alpha => alpha > 200))
            throw new InvalidOperationException("Permission shield disappeared or flashed.");
    }
}

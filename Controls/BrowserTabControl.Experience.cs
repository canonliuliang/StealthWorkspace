using Microsoft.UI.Xaml;
using Microsoft.Web.WebView2.Core;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using StealthWorkspace.Services;
using System.Diagnostics;

namespace StealthWorkspace.Controls;

public sealed partial class BrowserTabControl
{
    internal async Task CheckPrivacyExperienceAsync()
    {
        var cfg = SettingsService.Instance.Data;
        var original = (cfg.BlockCamera, cfg.BlockMicrophone, cfg.BlockGeolocation, cfg.BlockNotifications);
        EnsurePrivacyContent();
        PrivacyFlyout.ShowAt(SiteShieldBtn);
        foreach (var theme in new[] { ElementTheme.Light, ElementTheme.Dark })
        {
            PrivacyContent.RequestedTheme = theme;
            await Task.Delay(350);
            PrivacySections.SelectedItem = PermissionsSection;
            await Task.Delay(220);
            var toggles = new[] { CameraRequestToggle, MicRequestToggle, GeoRequestToggle, NotifyRequestToggle };
            bool aligned = toggles.All(toggle => Math.Abs(toggle.ActualWidth - 48) < 0.5 && !toggle.IsOn && toggle.TransformToVisual(PrivacyContent).TransformPoint(default).X + toggle.ActualWidth <= PrivacyContent.ActualWidth);
            if (!aligned) throw new InvalidOperationException("Privacy toggles clipped or not aligned");
            await UiCapture.SaveAsync(PrivacyContent, $"r10-privacy-{theme.ToString().ToLowerInvariant()}.png");
            PrivacySections.SelectedItem = StorageSection;
            await Task.Delay(180);
            PrivacySections.SelectedItem = HistorySection;
            PrivacySections.SelectedItem = CookiesSection;
            await Task.Delay(180);
            if (!AccountModeDescription.Text.Contains("登录") || string.IsNullOrWhiteSpace(DefaultProtectionText.Text))
                throw new InvalidOperationException("Missing login and history explanation in the privacy panel");
            await UiCapture.SaveAsync(PrivacyContent, $"privacy-login-{theme.ToString().ToLowerInvariant()}.png");
            PrivacySections.SelectedItem = PermissionsSection;
            await Task.WhenAll(PrivacyPanels.Children.Cast<FrameworkElement>().Select(UiMotion.ObserveTransitionAsync)).WaitAsync(TimeSpan.FromSeconds(5));
            if (PanelFirewall.Visibility != Visibility.Visible || PrivacyPanels.Children.Count(p => p.Visibility == Visibility.Visible) != 1)
                throw new InvalidOperationException("Rapid section changes left the wrong privacy panel visible");
            SmokeTest.Report("privacy experience: aligned controls and rapid panel changes in " + theme);
        }
        var site = _hookedCore?.Source;
        var controls = new[] { (CameraRequestToggle, CoreWebView2PermissionKind.Camera), (MicRequestToggle, CoreWebView2PermissionKind.Microphone),
            (GeoRequestToggle, CoreWebView2PermissionKind.Geolocation), (NotifyRequestToggle, CoreWebView2PermissionKind.Notifications) };
        PermissionScope.SelectedIndex = 1;
        foreach (var (toggle, kind) in controls)
        {
            bool blocked = BrowserTabPermissions.DefaultBlocked(kind, cfg);
            if (toggle.IsOn == blocked) throw new InvalidOperationException("Default permission switch is reversed.");
            toggle.IsOn = blocked;
            if (BrowserTabPermissions.DefaultBlocked(kind, cfg) == blocked) throw new InvalidOperationException("Permission switch did not update its default.");
            toggle.IsOn = !blocked;
        }
        if (_permissionPanelOrigin != null)
        {
            PermissionScope.SelectedIndex = 0;
            foreach (var (toggle, kind) in controls)
            {
                bool blocked = _tabPermissions.Blocks(kind, site, cfg);
                toggle.IsOn = blocked;
                if (_tabPermissions.Blocks(kind, site, cfg) == blocked || BrowserTabPermissions.DefaultBlocked(kind, cfg) != blocked)
                    throw new InvalidOperationException("Site permission changed the wrong scope.");
                toggle.IsOn = !blocked;
            }
        }
        SmokeTest.Report("privacy experience: opening a permission switch releases the matching request rule and closing restores it");
        PrivacyFlyout.Hide();
        PrivacyContent.RequestedTheme = ElementTheme.Default;
        if (original != (cfg.BlockCamera, cfg.BlockMicrophone, cfg.BlockGeolocation, cfg.BlockNotifications))
            throw new InvalidOperationException("Privacy policy changed while viewing panel");

        // A transient load indicator must never change the native controller's viewport.
        UpdateLayout();
        var originalVisibility = BrowserProgressBar.Visibility;
        double height = BrowserHost.ActualHeight;
        BrowserProgressBar.Visibility = originalVisibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
        UpdateLayout();
        bool stable = height > 0 && Math.Abs(BrowserHost.ActualHeight - height) < 0.01;
        BrowserProgressBar.Visibility = originalVisibility;
        if (!stable) throw new InvalidOperationException("Browser viewport resized when the load indicator changed");

        var dismiss = ((StackPanel)DownloadToast.Child).Children.OfType<Button>()
            .Single(button => AutomationProperties.GetName(button) == "关闭下载提示");
        var deadline = TimeSpan.FromSeconds(5);
        async Task ClickDismissAsync()
        {
            var clicked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnClick(object sender, RoutedEventArgs args) => clicked.TrySetResult();
            dismiss.Click += OnClick;
            try
            {
                MediaAcceptance.Invoke(dismiss);
                await clicked.Task.WaitAsync(deadline);
            }
            finally { dismiss.Click -= OnClick; }
        }

        ShowDownloadToast("\uE896", "正在下载", "测试文件");
        await ClickDismissAsync();
        var firstExit = UiMotion.ObserveTransitionAsync(DownloadToast);
        ShowDownloadToast("\uE73E", "下载完成", "测试文件");
        await firstExit.WaitAsync(deadline);
        if (DownloadToast.Visibility != Visibility.Visible || DownloadToastTitle.Text != "下载完成" || !DownloadToast.IsHitTestVisible)
            throw new InvalidOperationException("An interrupted dismissal hid the new download notification");
        await ClickDismissAsync();
        if (DownloadToast.Visibility == Visibility.Visible && DownloadToast.IsHitTestVisible)
            throw new InvalidOperationException("Dismissed notification still intercepts clicks");
        var finalExit = UiMotion.ObserveTransitionAsync(DownloadToast);
        bool waitedForCompositor = !finalExit.IsCompleted;
        var wait = Stopwatch.StartNew();
        await finalExit.WaitAsync(deadline);
        if (DownloadToast.Visibility != Visibility.Collapsed) throw new InvalidOperationException("Download notification did not close");
        SmokeTest.Report($"download notification: closed; compositor callback awaited={waitedForCompositor}; elapsed={wait.ElapsedMilliseconds} ms");
        SmokeTest.Report("browser motion: stable native viewport; notification dismiss/reopen/dismiss passed");
    }
}

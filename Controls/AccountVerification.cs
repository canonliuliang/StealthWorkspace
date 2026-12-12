using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;
using StealthWorkspace.Services;

namespace StealthWorkspace.Controls;

internal static class AccountVerification
{
    internal static async Task<string> VerifyAsync(Border host, Uri target, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            using var profile = new BrowserProfileManager.VerificationProfile();
            var environment = await profile.CreateEnvironmentAsync();
            ct.ThrowIfCancellationRequested();
            var view = new WebView2 { HorizontalAlignment = HorizontalAlignment.Stretch, Opacity = 0 };
            AutomationProperties.SetName(view, "安全验证");
            AutomationProperties.SetAutomationId(view, "AccountVerification");
            try
            {
                host.Child = view;
                host.Visibility = Visibility.Visible;
                var options = environment.CreateCoreWebView2ControllerOptions();
                options.IsInPrivateModeEnabled = true;
                await view.EnsureCoreWebView2Async(environment, options);
                ct.ThrowIfCancellationRequested();
                var core = view.CoreWebView2;
                core.Profile.PreferredColorScheme = host.ActualTheme == ElementTheme.Dark
                    ? CoreWebView2PreferredColorScheme.Dark : CoreWebView2PreferredColorScheme.Light;
                var settings = core.Settings;
                settings.AreDevToolsEnabled = false;
                settings.AreHostObjectsAllowed = false;
                settings.AreDefaultContextMenusEnabled = false;
                settings.AreDefaultScriptDialogsEnabled = false;
                settings.IsPasswordAutosaveEnabled = false;
                settings.IsGeneralAutofillEnabled = false;
                settings.IsStatusBarEnabled = false;
                settings.IsWebMessageEnabled = true;
                var result = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                void Fail() => result.TrySetResult("");
                core.NewWindowRequested += (_, args) => args.Handled = true;
                core.PermissionRequested += (_, args) => args.State = CoreWebView2PermissionState.Deny;
                core.DownloadStarting += (_, args) => args.Cancel = true;
                core.LaunchingExternalUriScheme += (_, args) => args.Cancel = true;
                void Starting(CoreWebView2 sender, CoreWebView2NavigationStartingEventArgs args)
                {
                    if (args.Uri == target.AbsoluteUri) return;
                    args.Cancel = true;
                    Fail();
                }
                void Interrupted(CoreWebView2 sender, CoreWebView2ProcessFailedEventArgs args) => Fail();
                void Completed(CoreWebView2 sender, CoreWebView2NavigationCompletedEventArgs args)
                {
                    if (!args.IsSuccess || args.HttpStatusCode != 200) Fail();
                    else if (!ct.IsCancellationRequested && !result.Task.IsCompleted) view.Opacity = 1;
                }
                void Received(CoreWebView2 sender, CoreWebView2WebMessageReceivedEventArgs args)
                {
                    if (args.Source != target.AbsoluteUri || sender.Source != target.AbsoluteUri) return;
                    try { result.TrySetResult(args.TryGetWebMessageAsString()); }
                    catch { Fail(); }
                }
                core.NavigationStarting += Starting;
                core.ProcessFailed += Interrupted;
                core.NavigationCompleted += Completed;
                core.WebMessageReceived += Received;
                try
                {
                    core.Navigate(target.AbsoluteUri);
                    return await result.Task.WaitAsync(TimeSpan.FromMinutes(2), ct);
                }
                finally
                {
                    core.NavigationStarting -= Starting;
                    core.ProcessFailed -= Interrupted;
                    core.NavigationCompleted -= Completed;
                    core.WebMessageReceived -= Received;
                }
            }
            finally
            {
                try { view.Close(); }
                finally
                {
                    host.Child = null;
                    host.Visibility = Visibility.Collapsed;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (TimeoutException) { throw new InvalidOperationException("安全验证已超时，请重试。"); }
        catch (Exception)
        {
            throw new InvalidOperationException("无法打开安全验证，请检查网络和 WebView2 后重试。");
        }
    }
}

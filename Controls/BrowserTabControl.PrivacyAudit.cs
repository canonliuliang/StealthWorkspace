using System.Text.Json;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.Web.WebView2.Core;
using StealthWorkspace.Services;

namespace StealthWorkspace.Controls;

public sealed partial class BrowserTabControl
{
    internal async Task CheckNetworkPrivacyBoundaryAsync()
    {
        await using var fixture = new BrowserHttpFixture();
        await NavigateAuditAsync(fixture.Address + "/page");
        var core = _hookedCore ?? throw new InvalidOperationException("Permission fixture has no browser");
        var policy = core.Settings;
        if (policy.IsWebMessageEnabled || policy.AreHostObjectsAllowed || policy.IsPasswordAutosaveEnabled ||
            policy.IsGeneralAutofillEnabled || policy.AreDevToolsEnabled)
            throw new InvalidOperationException("Browser privacy settings were not applied before navigation");
        SmokeTest.Report("privacy: host objects, web messages, password autosave, autofill and DevTools disabled in active core");
        foreach (var kind in new[] { CoreWebView2PermissionKind.FileReadWrite, CoreWebView2PermissionKind.MultipleAutomaticDownloads })
        {
            if (!_tabPermissions.Blocks(kind, core.Source, SettingsService.Instance.Data) ||
                await ConfirmFilePermissionAsync(core, kind, "https://other.example/"))
                throw new InvalidOperationException("A file permission escaped its one-time confirmation or origin");
            var decision = ConfirmFilePermissionAsync(core, kind, core.Source);
            Microsoft.UI.Xaml.Controls.Button? allow = null;
            for (int i = 0; i < 80 && allow == null && !decision.IsCompleted; i++)
            {
                await Task.Delay(25);
                allow = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetOpenPopupsForXamlRoot(XamlRoot)
                    .Select(popup => ImageExperienceAcceptance.FindConfirm(popup.Child, "允许本次请求")).FirstOrDefault(button => button != null);
            }
            if (allow == null || decision.IsCompleted) throw new InvalidOperationException("File permission did not wait for explicit consent");
            MediaAcceptance.Invoke(allow);
            if (!await decision) throw new InvalidOperationException("Current document did not receive its one-time permission");
        }
        SmokeTest.Report("privacy: same-origin file writes and multiple downloads waited for individual native confirmations; another origin was denied");
        await EvaluateAuditAsync("""
            (() => {
              window.geoResult = 'pending';
              navigator.geolocation.getCurrentPosition(
                () => { window.geoResult = 'allowed'; },
                e => { window.geoResult = e.code === 1 ? 'denied' : 'unavailable'; },
                { timeout: 5000 });
              window.iceCounts = { mdns: 0, literal: 0, other: 0 };
              window.iceDone = false;
              (async () => {
                const pc = new RTCPeerConnection({ iceServers: [] });
                const stop = () => { if (!window.iceDone) { window.iceDone = true; pc.close(); } };
                pc.onicecandidate = e => {
                  if (!e.candidate) { stop(); return; }
                  const address = e.candidate.address || '';
                  if (address.toLowerCase().endsWith('.local')) window.iceCounts.mdns++;
                  else if (address.includes(':') || /^\d+\.\d+\.\d+\.\d+$/.test(address)) window.iceCounts.literal++;
                  else window.iceCounts.other++;
                };
                pc.createDataChannel('local-test');
                await pc.setLocalDescription(await pc.createOffer());
                setTimeout(stop, 6000);
              })().catch(() => { window.iceDone = true; window.iceFailed = true; });
            })();
            """);
        for (int i = 0; i < 80; i++)
        {
            if (await EvaluateAuditAsync("window.iceDone && window.geoResult !== 'pending'") == "true") break;
            await Task.Delay(100);
        }
        if (await EvaluateAuditAsync("window.geoResult === 'denied'") != "true")
            throw new InvalidOperationException("Default geolocation request did not return permission denied");
        if (await EvaluateAuditAsync("window.iceDone && !window.iceFailed") != "true")
            throw new InvalidOperationException("Local WebRTC observation could not complete");
        // Only counts leave the fixture. No candidate address or location enters a report.
        using var counts = JsonDocument.Parse(await EvaluateAuditAsync("window.iceCounts"));
        int Count(string name) => counts.RootElement.GetProperty(name).GetInt32();
        SmokeTest.Report($"privacy: page geolocation denied; WebRTC without STUN/TURN, mDNS={Count("mdns")}, literal={Count("literal")}, other={Count("other")}");
        await using var other = new BrowserHttpFixture();
        var cfg = SettingsService.Instance.Data;
        bool previous = cfg.BlockGeolocation;
        try
        {
            cfg.BlockGeolocation = false;
            // Chromium can remember a denial for the embedding document. Start this
            // independent policy case on a fresh origin that has never asked for location.
            await using var parent = new BrowserHttpFixture();
            await NavigateAuditAsync(parent.Address + "/page");
            await VerifyEmbeddedGeoAsync(core, other.Address, expectBlocked: true);
            await VerifyFontAccessAsync(core, expectBlocked: true);
            EnsurePrivacyContent();
            PrivacyFlyout.ShowAt(SiteShieldBtn);
            try
            {
                for (int i = 0; i < 60 && !EmbeddedDevices.IsEnabled; i++) await Task.Delay(25);
                if (_permissionPanelOrigin != _tabPermissions.Origin || PermissionScope.SelectedIndex != 0)
                    throw new InvalidOperationException("Privacy shield did not open on this site.");
                foreach (var option in new[] { EmbeddedDevices, LocalFontAccess })
                {
                    if (option.IsChecked != false || !option.IsEnabled) throw new InvalidOperationException("Unexpected initial site exception.");
                    var peer = new CheckBoxAutomationPeer(option);
                    ((IToggleProvider)peer.GetPattern(PatternInterface.Toggle)).Toggle();
                }
                if (!_tabPermissions.EmbeddedDevicesAllowed || _tabPermissions.Blocks(CoreWebView2PermissionKind.LocalFonts, core.Source, cfg))
                    throw new InvalidOperationException("Shield options did not update native permission policy.");
            }
            finally { PrivacyFlyout.Hide(); }
            await NavigateAuditAsync(parent.Address + "/page?exception");
            await VerifyEmbeddedGeoAsync(core, other.Address, expectBlocked: false);
            await VerifyFontAccessAsync(core, expectBlocked: false);
            if (_tabPermissions.Blocks(CoreWebView2PermissionKind.LocalFonts, core.Source, cfg) ||
                !_tabPermissions.Blocks(CoreWebView2PermissionKind.LocalFonts, other.Address, cfg)) throw new InvalidOperationException("Font exception leaked to another origin.");
            await NavigateAuditAsync(other.Address + "/page");
            if (_tabPermissions.EmbeddedDevicesAllowed || !_tabPermissions.Blocks(CoreWebView2PermissionKind.LocalFonts, core.Source, cfg))
                throw new InvalidOperationException("Device exceptions survived a cross-origin navigation.");
            await VerifyEmbeddedGeoAsync(core, parent.Address, expectBlocked: true);
            await VerifyFontAccessAsync(core, expectBlocked: true);
            SmokeTest.Report("privacy: independent-origin frame denied geolocation with permissive global setting; font and embedded exceptions reset on navigation");
            var exposure = await EvaluateAuditAsync("""
                ({timezone:!!Intl.DateTimeFormat().resolvedOptions().timeZone, language:!!navigator.language, ua:!!navigator.userAgent,
                  hints:!!navigator.userAgentData, cores:!!navigator.hardwareConcurrency, memory:!!navigator.deviceMemory,
                  gpu:'gpu' in navigator, canvas:typeof HTMLCanvasElement.prototype.toDataURL==='function',
                  audio:typeof AudioContext==='function', screen:screen.width>0, devices:!!navigator.mediaDevices})
                """);
            SmokeTest.Report("privacy: page capability presence (boolean only) " + exposure);
        }
        finally { cfg.BlockGeolocation = previous; }
    }

    private async Task VerifyFontAccessAsync(CoreWebView2 core, bool expectBlocked)
    {
        if (!new Uri(core.Source).IsLoopback) throw new InvalidOperationException();
        if (await EvaluateAuditAsync("typeof queryLocalFonts === 'function'") != "true")
        {
            SmokeTest.Report("privacy: Local Font Access API unavailable in this runtime");
            return;
        }
        int deniedBefore = _blockedCounter;
        bool routed = false;
        void ObservePrompt(CoreWebView2 sender, CoreWebView2PermissionRequestedEventArgs request)
        {
            if (request.PermissionKind != CoreWebView2PermissionKind.LocalFonts) return;
            routed = !request.Handled && request.State == CoreWebView2PermissionState.Default;
            request.State = CoreWebView2PermissionState.Deny;
            request.Handled = true;
            request.SavesInProfile = false;
        }
        core.PermissionRequested += ObservePrompt;
        try
        {
            // Filter to one standard Windows face. No name or count enters the audit.
            const string expression = "queryLocalFonts({postscriptNames:['SegoeUI']}).then(f=>f.length?'visible':'empty', e=>e.name)";
            var response = await core.CallDevToolsProtocolMethodAsync("Runtime.evaluate", JsonSerializer.Serialize(new
                { expression, userGesture = true, awaitPromise = true, returnByValue = true })).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            using var observation = JsonDocument.Parse(response);
            string? result = observation.RootElement.GetProperty("result").GetProperty("value").GetString();
            int nativeBlocks = _blockedCounter - deniedBefore;
            SmokeTest.Report($"privacy: top-level local fonts expectedBlock={expectBlocked}, nativeBlocks={nativeBlocks}, routedToPrompt={routed}, page={result}");
            if (result is not ("empty" or "NotAllowedError") || nativeBlocks != (expectBlocked ? 1 : 0) || routed == expectBlocked)
                throw new InvalidOperationException("Local Font Access request did not follow the current site's native policy.");
        }
        finally { core.PermissionRequested -= ObservePrompt; }
    }

    private async Task VerifyEmbeddedGeoAsync(CoreWebView2 core, string frameOrigin, bool expectBlocked)
    {
        if (!new Uri(frameOrigin).IsLoopback || !new Uri(core.Source).IsLoopback) throw new InvalidOperationException();
        int deniedBefore = _blockedCounter;
        bool reachedBrowserPrompt = false;
        void ObservePrompt(CoreWebView2 sender, CoreWebView2PermissionRequestedEventArgs request)
        {
            if (request.PermissionKind != CoreWebView2PermissionKind.Geolocation) return;
            reachedBrowserPrompt = !request.Handled && request.State == CoreWebView2PermissionState.Default;
            // This isolated test elects to decline at the system-prompt boundary. No real coordinates are requested.
            request.SavesInProfile = false;
            request.Handled = true;
            request.State = CoreWebView2PermissionState.Deny;
        }
        core.PermissionRequested += ObservePrompt;
        try
        {
            await EvaluateAuditAsync($$"""
                (() => {const f=document.createElement('iframe'); f.allow='geolocation'; f.src='{{frameOrigin}}/device-frame';
                Object.assign(f.style,{position:'fixed',left:'0',top:'0',width:'200px',height:'80px',border:'0',zIndex:1000});
                window.addEventListener('message',e=>{if(e.origin==='{{frameOrigin}}' && e.source===f.contentWindow) window.frameResult=e.data;});
                document.body.append(f);})()
                """);
            for (int i = 0; i < 60 && await EvaluateAuditAsync("!!window.frameResult") != "true"; i++) await Task.Delay(50);
            if (await EvaluateAuditAsync("window.frameResult") != "\"ready\"")
                throw new InvalidOperationException("Embedded permission fixture did not reach a delegated, secure frame.");
            foreach (var type in new[] { "mousePressed", "mouseReleased" })
                await core.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent", JsonSerializer.Serialize(new { type, x = 50, y = 30,
                    button = "left", buttons = type == "mousePressed" ? 1 : 0, clickCount = 1 }));
            for (int i = 0; i < 80 && await EvaluateAuditAsync("window.frameResult==='geo-1'") != "true"; i++) await Task.Delay(80);
            int nativeBlocks = _blockedCounter - deniedBefore;
            string result = await EvaluateAuditAsync("window.frameResult");
            SmokeTest.Report($"privacy: cross-origin device expectedBlock={expectBlocked}, nativeBlocks={nativeBlocks}, routedToPrompt={reachedBrowserPrompt}, page={result}");
            if (result != "\"geo-1\"" || nativeBlocks != (expectBlocked ? 1 : 0) || reachedBrowserPrompt == expectBlocked)
                throw new InvalidOperationException("Embedded device permission did not follow the current site's native policy.");
        }
        finally { core.PermissionRequested -= ObservePrompt; }
    }
}

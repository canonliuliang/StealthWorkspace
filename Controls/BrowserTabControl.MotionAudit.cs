using System.Diagnostics;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using StealthWorkspace.Services;

namespace StealthWorkspace.Controls;

public sealed partial class BrowserTabControl
{
    internal async Task CheckWorkspaceMotionAsync()
    {
        if (!SmokeTest.UiSmoke || !AppPaths.HasDataRootOverride)
            throw new InvalidOperationException("Motion audit requires a clean test workspace.");
        await using var fixture = new BrowserHttpFixture();
        await NavigateAuditAsync(fixture.Address + BrowserHttpFixture.ResourcePath + "gallery");
        await WaitForResourceAuditAsync(() => CanPickPageResources, "active motion fixture");
        UpdateLayout();
        double viewportHeight = BrowserHost.ActualHeight;
        ShowFallbackFindBar();
        UpdateLayout();
        ShowZoomPanel();
        UpdateLayout();
        var findBounds = FindBar.TransformToVisual(this).TransformBounds(new(0, 0, FindBar.ActualWidth, FindBar.ActualHeight));
        var zoomBounds = ZoomPanel.TransformToVisual(this).TransformBounds(new(0, 0, ZoomPanel.ActualWidth, ZoomPanel.ActualHeight));
        if (zoomBounds.Top < findBounds.Bottom || Math.Abs(viewportHeight - BrowserHost.ActualHeight) > 1)
            throw new InvalidOperationException("Find and zoom overlap or changed the web viewport.");
        await Task.WhenAll(UiMotion.ObserveTransitionAsync(FindBar), UiMotion.ObserveTransitionAsync(ZoomPanel)).WaitAsync(TimeSpan.FromSeconds(4));
        if (Environment.GetEnvironmentVariable("STEALTH_TEST_CAPTURE_MOTION_WINDOW") == "1")
            await UiCapture.CaptureFixtureWindowAsync("motion-window", CurrentUrl, fixture.Address + BrowserHttpFixture.ResourcePath + "gallery");
        CloseFindBar();
        HideZoomPanel();

        MediaAcceptance.Invoke(ResourceButton);
        await WaitForResourceAuditAsync(() => _resourcePane?.FindName("ResourceGrid") is GridView { Items.Count: > 0 }, "resource pane loaded");
        await UiMotion.ObserveTransitionAsync(ResourcePaneHost).WaitAsync(TimeSpan.FromSeconds(3));
        await UiCapture.SaveAsync(_resourcePane!, "motion-resource-pane.png");
        int dockRow = Grid.GetRow(ResourcePaneHost);
        var first = _resourcePane!;
        MediaAcceptance.Invoke((Button)first.FindName("CloseButton"));
        await WaitForResourceAuditAsync(() => _resourcePane == null, "close command delivered");
        if (ResourcePaneHost.Visibility == Visibility.Visible && ResourcePaneHost.IsHitTestVisible)
            throw new InvalidOperationException("Dismissed resource pane can intercept input.");
        OpenResourcePane();
        await UiMotion.ObserveTransitionAsync(ResourcePaneHost).WaitAsync(TimeSpan.FromSeconds(3));
        if (_resourcePane == null || ReferenceEquals(_resourcePane, first) || !ReferenceEquals(ResourcePaneHost.Child, _resourcePane) ||
            !ResourcePaneHost.IsHitTestVisible || ResourcePaneHost.Visibility != Visibility.Visible)
            throw new InvalidOperationException("Quickly reopened resource pane lost or intercepted input.");
        CloseResourcePane(restoreFocus: true);
        InvalidateResourceDocument();
        if (ResourcePaneHost.Visibility != Visibility.Collapsed || ResourcePaneHost.Child != null)
            throw new InvalidOperationException("Document change retained outgoing page resources.");
        SmokeTest.Report($"motion pane: native close/reopen, immediate document invalidation, dock row={dockRow}");

        UiMotion.SetOverlayVisible(ZoomPanel, true, MotionCue.FromAbove);
        var once = UiMotion.ObserveTransitionAsync(ZoomPanel);
        for (int i = 0; i < 32; i++) UiMotion.Reveal(ZoomPanel, MotionCue.FromAbove);
        if (!ReferenceEquals(once, UiMotion.ObserveTransitionAsync(ZoomPanel)))
            throw new InvalidOperationException("Identical feedback restarted the active animation.");
        UiMotion.SetOverlayVisible(ZoomPanel, false, MotionCue.FromAbove);
        UiMotion.CompleteTransitions();
        if (ZoomPanel.Visibility != Visibility.Collapsed || !ZoomPanel.IsHitTestVisible ||
            !UiMotion.ObserveTransitionAsync(ZoomPanel).IsCompleted || ElementCompositionPreview.GetElementVisual(ZoomPanel).Opacity < .99f)
            throw new InvalidOperationException("Settled overlay retained input or opacity state.");
        SmokeTest.Report($"motion interruption: 32 repeated reveals coalesced; instant dismissal restored hit testing; custom={UiMotion.AnimationsEnabled}");

        // Reverse in flight and allow old batch completions to run before checking
        // that the newest request still owns visibility and input.
        for (int i = 0; i < 6; i++)
        {
            UiMotion.SetOverlayVisible(ZoomPanel, true, MotionCue.FromAbove);
            await Task.Delay(38);
            UiMotion.SetOverlayVisible(ZoomPanel, false, MotionCue.FromAbove);
            if (ZoomPanel.Visibility == Visibility.Visible && ZoomPanel.IsHitTestVisible)
                throw new InvalidOperationException("Outgoing zoom feedback intercepted input.");
            await Task.Delay(25);
        }
        UiMotion.SetOverlayVisible(ZoomPanel, true, MotionCue.FromAbove);
        await UiMotion.ObserveTransitionAsync(ZoomPanel).WaitAsync(TimeSpan.FromSeconds(3));
        var zoomVisual = ElementCompositionPreview.GetElementVisual(ZoomPanel);
        if (ZoomPanel.Visibility != Visibility.Visible || !ZoomPanel.IsHitTestVisible ||
            zoomVisual.Opacity < .99f || (zoomVisual.Properties.TryGetVector3("Translation", out var offset)
                == Microsoft.UI.Composition.CompositionGetValueStatus.Succeeded && offset.Length() > .01f))
            throw new InvalidOperationException("Interrupted zoom feedback did not settle at its visible position.");
        UiMotion.SetVisible(ZoomPanel, false);
        SmokeTest.Report("motion reversal: 6 interrupted exits, final opacity, position and input OK");

        var hostTicks = new List<double>();
        var watch = Stopwatch.StartNew();
        double previousTick = 0;
        void Rendering(object? sender, object args)
        {
            double now = watch.Elapsed.TotalMilliseconds;
            if (previousTick > 0) hostTicks.Add(now - previousTick);
            previousTick = now;
        }
        // Both probes are bounded to the diagnostic; no frame callback remains in the app.
        CompositionTarget.Rendering += Rendering;
        string pageSample;
        try
        {
            var renderer = _hookedCore!.CallDevToolsProtocolMethodAsync("Runtime.evaluate", JsonSerializer.Serialize(new
            {
                expression = """
                (async () => {
                    const intervals = []; let first, previous;
                    while (intervals.length < 120) {
                        const now = await new Promise(requestAnimationFrame);
                        first ??= now;
                        if (previous !== undefined) intervals.push(now - previous);
                        previous = now;
                        if (now - first > 2300) break;
                    }
                    intervals.sort((a,b) => a-b);
                    return { frames: intervals.length, p50: intervals[Math.floor(intervals.length * .5)],
                        p95: intervals[Math.floor(intervals.length * .95)], over33: intervals.filter(i => i > 33.5).length,
                        visibility: document.visibilityState, scale: devicePixelRatio };
                })()
                """, awaitPromise = true, returnByValue = true
            })).AsTask().WaitAsync(TimeSpan.FromSeconds(12));
            for (int i = 0; i < 16; i++)
            {
                ShowDownloadToast("\uE896", "正在下载", "隔离测试文件");
                ShowZoomPanel();
                await Task.Delay(64);
                UiMotion.SetOverlayVisible(DownloadToast, false, MotionCue.FromBelow);
                HideZoomPanel(animate: true);
                await Task.Delay(65);
            }
            using var json = JsonDocument.Parse(await renderer);
            var result = json.RootElement.GetProperty("result").GetProperty("value");
            if (result.GetProperty("frames").GetInt32() < 10 || result.GetProperty("visibility").GetString() != "visible")
                throw new InvalidOperationException("Insufficient visible renderer samples.");
            pageSample = result.GetRawText();
        }
        finally { CompositionTarget.Rendering -= Rendering; }
        if (hostTicks.Count < 10) throw new InvalidOperationException("Insufficient host rendering samples.");
        hostTicks.Sort();
        SmokeTest.Report($"motion pacing: XAML callbacks={hostTicks.Count} p50={hostTicks[hostTicks.Count / 2]:F2}ms p95={hostTicks[(int)(hostTicks.Count * .95)]:F2}ms over33={hostTicks.Count(n => n > 33.5)}; WebView2 rAF={pageSample}");
        await Task.WhenAll(UiMotion.ObserveTransitionAsync(ZoomPanel), UiMotion.ObserveTransitionAsync(DownloadToast)).WaitAsync(TimeSpan.FromSeconds(3));
        if (ZoomPanel.Visibility != Visibility.Collapsed || DownloadToast.Visibility != Visibility.Collapsed)
            throw new InvalidOperationException("Repeated overlay commands ended on the wrong state.");
        await CheckReaderMotionPreferenceAsync();
    }

    private async Task CheckReaderMotionPreferenceAsync()
    {
        var core = _hookedCore ?? throw new InvalidOperationException("Missing test renderer.");
        await core.CallDevToolsProtocolMethodAsync("Emulation.setEmulatedMedia",
            """{"features":[{"name":"prefers-reduced-motion","value":"no-preference"}]}""");
        try
        {
            if (await OpenPageImagesAsync() != "opened") throw new InvalidOperationException("Fixture reader did not open.");
            // Hold a finite test animation inside the reader. A live media-query
            // change must settle it even if the initial entrance already finished.
            await EvaluateReaderAuditAsync("""
                (() => {
                    const node = globalThis.__stealthReaderShadow.host;
                    const animation = node.animate([{opacity:.97},{opacity:1}], 30000);
                    animation.pause();
                    globalThis.probePreferenceChange = animation;
                })()
                """);
            await core.CallDevToolsProtocolMethodAsync("Emulation.setEmulatedMedia",
                """{"features":[{"name":"prefers-reduced-motion","value":"reduce"}]}""");
            string settled = await EvaluateReaderAuditAsync("""
                (async () => {
                    const animation = globalThis.probePreferenceChange;
                    const done = await Promise.race([animation.finished.then(() => true), new Promise(r => setTimeout(() => r(false), 2500))]);
                    animation.cancel(); delete globalThis.probePreferenceChange;
                    const root = document.getElementById('stealth-image-viewer-7b54c4');
                    root.dispatchEvent(new KeyboardEvent('keydown', {key:'Escape',bubbles:true}));
                    return done && !document.getElementById('stealth-image-viewer-7b54c4');
                })()
                """);
            if (settled != "true") throw new InvalidOperationException("Reader did not settle or close synchronously under reduced motion.");
            SmokeTest.Report("motion reader: live reduced-motion change settled an in-flight Web Animation; Escape closed immediately");
        }
        finally { await core.CallDevToolsProtocolMethodAsync("Emulation.setEmulatedMedia", """{"features":[]}"""); }
    }
}

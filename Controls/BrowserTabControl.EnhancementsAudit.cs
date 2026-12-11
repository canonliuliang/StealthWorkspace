using System;
using System.IO;
using System.Threading.Tasks;
using StealthWorkspace.Services;

namespace StealthWorkspace.Controls;

public sealed partial class BrowserTabControl
{
    /// <summary>
    /// End-to-end live WebView2 verification of Smart Force Dark Mode and Immersive Reader Mode.
    /// Captures real rendered screenshots so visual quality can be inspected directly.
    /// </summary>
    internal async Task RunEnhancementsAuditAsync()
    {
        if (!AppPaths.HasDataRootOverride)
            throw new InvalidOperationException("Enhancements audit requires an isolated data root.");

        await using var fixture = new BrowserHttpFixture();
        var cfg = SettingsService.Instance.Data;
        string prevDark = cfg.WebDarkMode;

        try
        {
            cfg.WebDarkMode = "FollowAppDark";

            // 1. Navigate to article page -> verify Smart Force Dark Mode + Reader Mode detection!
            await NavigateAuditAsync(fixture.Address + "/article-ad-heavy");
            await Task.Delay(550);

            string darkCheck = await EvaluateAuditAsync("""
                ({
                  attr: document.documentElement.getAttribute('data-stealth-dark'),
                  inlineCssEmpty: document.documentElement.style.cssText === '',
                  htmlFilterHasInvert: getComputedStyle(document.documentElement).filter.includes('invert')
                })
                """);
            SmokeTest.Report("enhancements: ForceDark light-article check = " + darkCheck);
            if (_webDarkRuntimeState != "on" || !darkCheck.Contains("\"attr\":\"on\"") ||
                !darkCheck.Contains("\"inlineCssEmpty\":true") || !darkCheck.Contains("\"htmlFilterHasInvert\":true"))
                throw new InvalidOperationException("ForceDark did not activate cleanly on light article: " + darkCheck);

            await SaveWebPreviewAsync("webview-dark-article.png");

            // Capture Web Dark Mode Flyout
            WebDarkFlyout.ShowAt(WebDarkBtn);
            await Task.Delay(350);
            if (WebDarkFlyoutContent != null)
                await UiCapture.SaveAsync(WebDarkFlyoutContent, "enhancements-webdark-flyout.png");
            WebDarkFlyout.Hide();
            await Task.Delay(250);

            // 2. Verify Immersive Reader Mode (Auto-detected -> Enter Dark -> Lightbox + Sepia -> Exit cleanly!)
            if (!_readerArticleDetected)
                throw new InvalidOperationException("Reader Mode failed to auto-detect long-form CJK article");

            bool entered = await ToggleReaderModeAsync();
            if (!entered || !_readerModeActive)
                throw new InvalidOperationException("Failed to enter Reader Mode");
            await Task.Delay(350);

            if (await EvaluateAuditAsync("typeof globalThis.__stealthReader === 'undefined' && document.getElementById('stealth-reader-overlay-9a3f1e')?.shadowRoot === null") != "true")
                throw new InvalidOperationException("Reader controls or settings state exposed to the page world");
            int readerContext = await IsolatedContextAsync(_hookedCore!, ArticleReaderWorld);
            string readerCheck = await EvaluateWorldAsync(_hookedCore!, readerContext, """
                (() => {
                  const host = document.getElementById('stealth-reader-overlay-9a3f1e');
                  const sr = globalThis.__stealthReader.shadowRoot;
                  if (!host || !sr || sr.host !== host) return { mounted: false };
                  const title = sr.getElementById('sr-title')?.textContent || '';
                  const img = sr.querySelector('#sr-body img');
                  const tocLinks = sr.querySelectorAll('.sr-toc-link').length;
                  const htmlFilterPaused = getComputedStyle(document.documentElement).filter === 'none';
                  const tocBtn = sr.getElementById('sr-toc-btn');
                  if (tocBtn) tocBtn.click();
                  return {
                    mounted: true,
                    titleOk: title.includes('零知识加密浏览架构'),
                    lazyImageResolved: !!img && (img.getAttribute('src') || '').includes('/image-wide'),
                    tocLinks,
                    htmlFilterPaused
                  };
                })()
                """);
            SmokeTest.Report("enhancements: ReaderMode check = " + readerCheck);
            if (!readerCheck.Contains("\"mounted\":true") || !readerCheck.Contains("\"titleOk\":true") ||
                !readerCheck.Contains("\"lazyImageResolved\":true") || !readerCheck.Contains("\"htmlFilterPaused\":true"))
                throw new InvalidOperationException("Reader Mode verification failed: " + readerCheck);

            await Task.Delay(250);
            await SaveWebPreviewAsync("webview-reader-dark.png");

            string readerInteract = await EvaluateWorldAsync(_hookedCore!, readerContext, """
                (() => {
                  const sr = globalThis.__stealthReader.shadowRoot;
                  sr?.querySelector('[data-theme="Sepia"]')?.click();
                  sr?.querySelector('[data-font="Serif"]')?.click();
                  const img = sr?.querySelector('#sr-body img');
                  img?.click();
                  const lightboxOpened = sr?.getElementById('sr-lightbox')?.classList.contains('open') === true;
                  document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true, cancelable: true }));
                  const lightboxClosed = sr?.getElementById('sr-lightbox')?.classList.contains('open') === false;
                  const readerStayedOpen = !!document.getElementById('stealth-reader-overlay-9a3f1e');
                  const pctText = sr?.getElementById('sr-pct')?.textContent || '';
                  return { lightboxOpened, lightboxClosed, readerStayedOpen, hasRemainingTime: pctText.includes('约剩') };
                })()
                """);
            SmokeTest.Report("enhancements: ReaderMode lightbox & remaining-time check = " + readerInteract);
            if (!readerInteract.Contains("\"lightboxOpened\":true") || !readerInteract.Contains("\"lightboxClosed\":true") ||
                !readerInteract.Contains("\"readerStayedOpen\":true") || !readerInteract.Contains("\"hasRemainingTime\":true"))
                throw new InvalidOperationException("Reader Mode interactive polish check failed: " + readerInteract);

            await Task.Delay(250);
            await SaveWebPreviewAsync("webview-reader-sepia.png");

            bool stillActive = await ToggleReaderModeAsync();
            if (stillActive || _readerModeActive)
                throw new InvalidOperationException("Reader Mode did not exit cleanly");
            await Task.Delay(200);
            if (cfg.ReaderTheme != "Sepia" || cfg.ReaderFontFamily != "Serif")
                throw new InvalidOperationException($"Reader typography settings did not persist: theme={cfg.ReaderTheme}, font={cfg.ReaderFontFamily}");

            // 3. Verify Smart Force Dark Mode auto-skips Native Dark Web Apps!
            await NavigateAuditAsync(fixture.Address + "/native-dark-app");
            await Task.Delay(450);
            string nativeDarkCheck = await EvaluateAuditAsync("({ attr: document.documentElement.getAttribute('data-stealth-dark'), filter: getComputedStyle(document.documentElement).filter })");
            SmokeTest.Report("enhancements: NativeDark auto-skip check = " + nativeDarkCheck);
            if (_webDarkRuntimeState != "native-dark" || !nativeDarkCheck.Contains("\"attr\":\"native-dark\"") || !nativeDarkCheck.Contains("\"filter\":\"none\""))
                throw new InvalidOperationException("Force Dark Mode incorrectly inverted a native dark web app: " + nativeDarkCheck);

            // 4. Verify Media Counter-Inversion & No Double-Inversion on Light Photo Page!
            await NavigateAuditAsync(fixture.Address + "/light-photo-page");
            await Task.Delay(500);
            string photoCheck = await EvaluateAuditAsync("""
                ({
                  state: document.documentElement.getAttribute('data-stealth-dark'),
                  plainImgFilter: getComputedStyle(document.getElementById('plain-img')).filter,
                  pictureWrapFilter: getComputedStyle(document.getElementById('pic-wrap')).filter,
                  nestedImgFilter: getComputedStyle(document.getElementById('nested-img')).filter,
                  bgCardTagged: document.getElementById('bg-photo-card').getAttribute('data-stealth-bgimg') === '1',
                  bgCardFilter: getComputedStyle(document.getElementById('bg-photo-card')).filter,
                  bgChildImgFilter: getComputedStyle(document.getElementById('bg-child-img')).filter,
                  canvasFilter: getComputedStyle(document.getElementById('sample-canvas')).filter
                })
                """);
            SmokeTest.Report("enhancements: LightPhoto media check = " + photoCheck);
            if (!photoCheck.Contains("\"state\":\"on\"") ||
                !photoCheck.Contains("\"plainImgFilter\":\"invert(1) hue-rotate(180deg)\"") ||
                !photoCheck.Contains("\"pictureWrapFilter\":\"none\"") ||
                !photoCheck.Contains("\"nestedImgFilter\":\"invert(1) hue-rotate(180deg)\"") ||
                !photoCheck.Contains("\"bgCardTagged\":true") ||
                !photoCheck.Contains("\"bgCardFilter\":\"invert(1) hue-rotate(180deg)\"") ||
                !photoCheck.Contains("\"bgChildImgFilter\":\"none\"") ||
                !photoCheck.Contains("\"canvasFilter\":\"invert(1) hue-rotate(180deg)\""))
                throw new InvalidOperationException("Force Dark Mode media preservation check failed: " + photoCheck);

            await SaveWebPreviewAsync("webview-light-photo-dark.png");
            SmokeTest.Report("enhancements audit complete");
        }
        finally
        {
            cfg.WebDarkMode = prevDark;
            cfg.ReaderTheme = "Auto";
            cfg.ReaderFontFamily = "Sans";
        }
    }

    private async Task SaveWebPreviewAsync(string fileName)
    {
        if (_hookedCore is not { } core) return;
        string? report = SelfTest.GetUiSmokeOutputPath(Environment.GetCommandLineArgs());
        string dir = !string.IsNullOrEmpty(report) ? (Path.GetDirectoryName(report) ?? AppPaths.DataRoot) : AppPaths.DataRoot;
        string path = Path.Combine(dir, fileName);
        using var fs = new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.None);
        using var ras = fs.AsRandomAccessStream();
        await core.CapturePreviewAsync(Microsoft.Web.WebView2.Core.CoreWebView2CapturePreviewImageFormat.Png, ras);
        SmokeTest.Report("webview preview: " + fileName);
    }
}

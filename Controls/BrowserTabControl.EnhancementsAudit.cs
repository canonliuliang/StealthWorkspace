using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using StealthWorkspace.Services;
using StealthWorkspace.Services.BrowserDarkMode;

namespace StealthWorkspace.Controls;

public sealed partial class BrowserTabControl
{
    /// <summary>
    /// End-to-end live WebView2 verification of Epic Ad Blocker, Smart Force Dark Mode, and Immersive Reader Mode.
    /// Captures real rendered screenshots so visual quality can be inspected directly.
    /// </summary>
    internal async Task RunEnhancementsAuditAsync()
    {
        if (!AppPaths.HasDataRootOverride)
            throw new InvalidOperationException("Enhancements audit requires an isolated data root.");

        await using var fixture = new BrowserHttpFixture();
        var cfg = SettingsService.Instance.Data;
        bool prevAb = cfg.AdBlockEnabled;
        string prevLevel = cfg.AdBlockLevel;
        string prevDark = cfg.WebDarkMode;
        string prevCustomRules = cfg.AdBlockCustomRules;
        bool prevLoopback = _adBlockAuditAllowLoopback;

        try
        {
            cfg.AdBlockEnabled = true;
            cfg.AdBlockLevel = "Standard";
            cfg.AdBlockCosmeticEnabled = true;
            cfg.AdBlockAnnoyancesEnabled = true;
            cfg.AdBlockCleanTrackingUrls = true;
            cfg.WebDarkMode = "FollowAppDark";
            Services.BrowserAdBlock.AdBlockEngine.Instance.ReloadFromSettings();
            _adBlockAuditAllowLoopback = true;

            // 1. Navigate with dirty tracking params -> verify automatic tracking URL cleaning!
            string dirtyUrl = fixture.Address + "/article-ad-heavy?utm_source=weibo&fbclid=abc123&spm=1.2.3&keep=yes";
            await NavigateAuditAsync(dirtyUrl);
            for (int i = 0; i < 40 && !CurrentUrl.Contains("keep=yes", StringComparison.Ordinal); i++) await Task.Delay(50);
            if (CurrentUrl.Contains("utm_source", StringComparison.OrdinalIgnoreCase) ||
                CurrentUrl.Contains("fbclid", StringComparison.OrdinalIgnoreCase) ||
                !CurrentUrl.Contains("keep=yes", StringComparison.Ordinal))
            {
                throw new InvalidOperationException("Tracking URL cleaner failed on navigation: " + CurrentUrl);
            }
            SmokeTest.Report("enhancements: tracking URL params stripped automatically -> " + CurrentUrl);

            // Wait for late dynamic ad & cosmetic sweeper + dark mode + reader probe
            await Task.Delay(700);

            // 2. Verify Network AdBlock intercepted ad script, banner image, ad iframe & tracking pixel!
            int realAdScriptHits = fixture.CountRequests("/pagead/js/adsbygoogle.js");
            int realAdBannerHits = fixture.CountRequests("/ads/banner.png");
            int realAdFrameHits = fixture.CountRequests("/ad_iframe");
            int realPixelHits = fixture.CountRequests("/tracking/pixel");
            if (realAdScriptHits != 0 || realAdBannerHits != 0 || realAdFrameHits != 0 || realPixelHits != 0)
            {
                throw new InvalidOperationException($"Ad network requests leaked to server: script={realAdScriptHits}, banner={realAdBannerHits}, iframe={realAdFrameHits}, pixel={realPixelHits}");
            }
            if (_adBlockStats.NetworkBlocked < 4)
            {
                throw new InvalidOperationException($"Expected >= 4 blocked network requests, got {_adBlockStats.NetworkBlocked}");
            }
            SmokeTest.Report($"enhancements: AdBlock blocked {_adBlockStats.NetworkBlocked} network requests with 0 server leaks");

            // 3. Verify Anti-Adblock Surrogates, Cosmetic Hiding, Cookie Overlay removal & scroll-lock recovery!
            string abCheck = await EvaluateAuditAsync("""
                ({
                  surrogateOk: window.canRunAds === true && window.isAdBlockActive === false && typeof window.adsbygoogle?.push === 'function',
                  topBannerHidden: getComputedStyle(document.getElementById('top-ad-banner')).display === 'none',
                  adsenseHidden: getComputedStyle(document.querySelector('ins.adsbygoogle')).display === 'none',
                  gptHidden: getComputedStyle(document.getElementById('div-gpt-ad-1')).display === 'none',
                  adIframeCollapsed: getComputedStyle(document.getElementById('ad-frame-1')).display === 'none',
                  lateAdHidden: !!document.getElementById('late-dynamic-ad') && getComputedStyle(document.getElementById('late-dynamic-ad')).display === 'none',
                  cookieHidden: getComputedStyle(document.getElementById('onetrust-banner-sdk')).display === 'none',
                  scrollUnlocked: getComputedStyle(document.body).overflow !== 'hidden'
                })
                """);
            SmokeTest.Report("enhancements: AdBlock DOM check = " + abCheck);
            using (var doc = System.Text.Json.JsonDocument.Parse(abCheck))
            {
                foreach (var prop in doc.RootElement.EnumerateObject())
                {
                    if (!prop.Value.GetBoolean())
                        throw new InvalidOperationException($"AdBlock DOM check failed: {prop.Name}=false ({abCheck})");
                }
            }

            // 4. Verify Smart Force Dark Mode activated on the light article page & preserved documentElement.style.cssText!
            string darkCheck = await EvaluateAuditAsync("""
                ({
                  attr: document.documentElement.getAttribute('data-stealth-dark'),
                  inlineCssEmpty: document.documentElement.style.cssText === '',
                  htmlFilterHasInvert: getComputedStyle(document.documentElement).filter.includes('invert')
                })
                """);
            SmokeTest.Report("enhancements: ForceDark light-article check = " + darkCheck);
            if (_webDarkRuntimeState != "on" || !darkCheck.Contains("\"attr\":\"on\"") || !darkCheck.Contains("\"inlineCssEmpty\":true") || !darkCheck.Contains("\"htmlFilterHasInvert\":true"))
                throw new InvalidOperationException("ForceDark did not activate cleanly on light article: " + darkCheck);

            await UiCapture.SaveAsync(this, "enhancements-adblock-dark.png");
            await SaveWebPreviewAsync("webview-adblock-dark.png");

            // Capture Privacy Shield Flyout showing live AdBlock card + aligned permissions
            EnsurePrivacyContent();
            PrivacyFlyout.ShowAt(SiteShieldBtn);
            await Task.Delay(350);
            await UiCapture.SaveAsync(PrivacyContent, "enhancements-shield-adblock.png");
            PrivacyFlyout.Hide();
            await Task.Delay(250);

            // Capture Web Dark Mode Flyout
            WebDarkFlyout.ShowAt(WebDarkBtn);
            await Task.Delay(350);
            if (WebDarkFlyoutContent != null)
                await UiCapture.SaveAsync(WebDarkFlyoutContent, "enhancements-webdark-flyout.png");
            WebDarkFlyout.Hide();
            await Task.Delay(250);

            // 5. Verify Immersive Reader Mode (Auto-detected -> Enter Dark -> Switch Sepia -> Exit cleanly!)
            if (!_readerArticleDetected)
                throw new InvalidOperationException("Reader Mode failed to auto-detect long-form CJK article");

            bool entered = await ToggleReaderModeAsync();
            if (!entered || !_readerModeActive)
                throw new InvalidOperationException("Failed to enter Reader Mode");
            await Task.Delay(350);

            string readerCheck = await EvaluateAuditAsync("""
                (() => {
                  const host = document.getElementById('stealth-reader-overlay-9a3f1e');
                  if (!host || !host.shadowRoot) return { mounted: false };
                  const sr = host.shadowRoot;
                  const title = sr.getElementById('sr-title')?.textContent || '';
                  const img = sr.querySelector('#sr-body img');
                  const tocLinks = sr.querySelectorAll('.sr-toc-link').length;
                  const htmlFilterPaused = getComputedStyle(document.documentElement).filter === 'none';
                  // Open TOC for screenshot!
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
            {
                throw new InvalidOperationException("Reader Mode verification failed: " + readerCheck);
            }
            await Task.Delay(250);
            await SaveWebPreviewAsync("webview-reader-dark.png");

            // Switch Reader Mode to Sepia + Serif live + verify Image Lightbox (Esc closes lightbox without exiting Reader!) + Copy button
            string readerInteract = await EvaluateAuditAsync("""
                (() => {
                  const sr = document.getElementById('stealth-reader-overlay-9a3f1e')?.shadowRoot;
                  sr?.querySelector('[data-theme="Sepia"]')?.click();
                  sr?.querySelector('[data-font="Serif"]')?.click();
                  const img = sr?.querySelector('#sr-body img');
                  img?.click();
                  const lightboxOpened = sr?.getElementById('sr-lightbox')?.classList.contains('open') === true;
                  document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true, cancelable: true }));
                  const lightboxClosed = sr?.getElementById('sr-lightbox')?.classList.contains('open') === false;
                  const readerStayedOpen = !!document.getElementById('stealth-reader-overlay-9a3f1e');
                  sr?.getElementById('sr-copy-btn')?.click();
                  const pctText = sr?.getElementById('sr-pct')?.textContent || '';
                  return { lightboxOpened, lightboxClosed, readerStayedOpen, hasRemainingTime: pctText.includes('约剩') };
                })()
                """);
            SmokeTest.Report("enhancements: ReaderMode lightbox & remaining-time check = " + readerInteract);
            if (!readerInteract.Contains("\"lightboxOpened\":true") || !readerInteract.Contains("\"lightboxClosed\":true") ||
                !readerInteract.Contains("\"readerStayedOpen\":true") || !readerInteract.Contains("\"hasRemainingTime\":true"))
            {
                throw new InvalidOperationException("Reader Mode interactive polish check failed: " + readerInteract);
            }
            await Task.Delay(250);
            await SaveWebPreviewAsync("webview-reader-sepia.png");

            // Exit Reader Mode and verify settings persisted + Force Dark resumed
            bool stillActive = await ToggleReaderModeAsync();
            if (stillActive || _readerModeActive)
                throw new InvalidOperationException("Reader Mode did not exit cleanly");
            await Task.Delay(200);
            if (cfg.ReaderTheme != "Sepia" || cfg.ReaderFontFamily != "Serif")
                throw new InvalidOperationException($"Reader typography settings did not persist: theme={cfg.ReaderTheme}, font={cfg.ReaderFontFamily}");

            // 5b. Verify Interactive Element Picker (Zapper) end-to-end without IsWebMessageEnabled!
            await StartElementPickerAsync();
            await Task.Delay(150);
            string pickerSim = await EvaluateAuditAsync("""
                (() => {
                  const el = document.querySelector('aside.sidebar');
                  if (!el) return { found: false };
                  const r = el.getBoundingClientRect();
                  const cx = r.left + Math.min(20, r.width / 2);
                  const cy = r.top + Math.min(20, r.height / 2);
                  document.dispatchEvent(new MouseEvent('mousemove', { clientX: cx, clientY: cy, bubbles: true }));
                  el.dispatchEvent(new MouseEvent('click', { clientX: cx, clientY: cy, bubbles: true, cancelable: true }));
                  return { found: true, hiddenNow: getComputedStyle(el).display === 'none', state: globalThis.__stealthPickerState, rule: globalThis.__stealthPickedRule };
                })()
                """);
            await Task.Delay(350); // let 160ms poll timer save the picked rule
            bool rulePersisted = (cfg.AdBlockCustomRules ?? string.Empty).Contains("127.0.0.1##", StringComparison.OrdinalIgnoreCase);
            SmokeTest.Report($"enhancements: Element Picker check = {pickerSim}, rulePersisted={rulePersisted}");
            if (!pickerSim.Contains("\"hiddenNow\":true") || !pickerSim.Contains("\"state\":\"picked\"") || !rulePersisted)
            {
                throw new InvalidOperationException($"Element Picker end-to-end check failed: {pickerSim}, rulePersisted={rulePersisted}");
            }

            // 6. Verify Smart Force Dark Mode auto-skips Native Dark Web Apps!
            await NavigateAuditAsync(fixture.Address + "/native-dark-app");
            await Task.Delay(450);
            string nativeDarkCheck = await EvaluateAuditAsync("({ attr: document.documentElement.getAttribute('data-stealth-dark'), filter: getComputedStyle(document.documentElement).filter })");
            SmokeTest.Report("enhancements: NativeDark auto-skip check = " + nativeDarkCheck);
            if (_webDarkRuntimeState != "native-dark" || !nativeDarkCheck.Contains("\"attr\":\"native-dark\"") || !nativeDarkCheck.Contains("\"filter\":\"none\""))
                throw new InvalidOperationException("Force Dark Mode incorrectly inverted a native dark web app: " + nativeDarkCheck);
            await SaveWebPreviewAsync("webview-native-dark.png");

            // 7. Verify Media Counter-Inversion & No Double-Inversion on Light Photo Page!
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
            {
                throw new InvalidOperationException("Force Dark Mode media preservation check failed: " + photoCheck);
            }
            await SaveWebPreviewAsync("webview-light-photo-dark.png");

            SmokeTest.Report("enhancements audit complete");
        }
        finally
        {
            _adBlockAuditAllowLoopback = prevLoopback;
            cfg.AdBlockEnabled = prevAb;
            cfg.AdBlockLevel = prevLevel;
            cfg.WebDarkMode = prevDark;
            cfg.AdBlockCustomRules = prevCustomRules;
            cfg.ReaderTheme = "Auto";
            cfg.ReaderFontFamily = "Sans";
            Services.BrowserAdBlock.AdBlockEngine.Instance.ReloadFromSettings();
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

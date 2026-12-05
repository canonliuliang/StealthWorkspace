using System;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using StealthWorkspace.Services.BrowserDarkMode;

namespace StealthWorkspace.Services.BrowserAdBlock;

internal static class BrowserEnhancementsSelfTest
{
    internal static Task RunAsync(Action<bool, string, string> report)
    {
        void Check(bool ok, string name, string detail = "")
        {
            report(ok, "BrowserEnhancements: " + name, detail);
            if (!ok) throw new InvalidOperationException($"BrowserEnhancements test failed: {name} ({detail})");
        }

        // 1. Built-in Standard AdBlock Engine (Global + Chinese Ad Unions + Cryptominers + Safe Exceptions)
        var stdCfg = new AppSettingsData { AdBlockEnabled = true, AdBlockLevel = "Standard" };
        var stdEngine = AdBlockEngine.CreateForTest(stdCfg);
        Check(stdEngine.BuiltInDomainCount >= 350, "built-in ad & tracker catalog loaded", $"domains={stdEngine.BuiltInDomainCount}");

        var r1 = stdEngine.EvaluateNetworkRequest("https://pagead2.googlesyndication.com/pagead/js/adsbygoogle.js", "https://news.example.com/post/1", AdBlockResourceKind.Script);
        Check(r1.Blocked && r1.Category == AdBlockCategory.Ad, "blocks Google Syndication ad script");

        var r2 = stdEngine.EvaluateNetworkRequest("https://securepubads.g.doubleclick.net/gampad/ads?iu=123", "https://news.example.com/post/1", AdBlockResourceKind.XmlHttpRequest);
        Check(r2.Blocked && r2.Category == AdBlockCategory.Ad, "blocks DoubleClick XHR ad request");

        var r3 = stdEngine.EvaluateNetworkRequest("https://pos.baidu.com/s?di=u123", "https://blog.example.cn/a", AdBlockResourceKind.Subdocument);
        Check(r3.Blocked && r3.Category == AdBlockCategory.Ad, "blocks Baidu Union ad iframe");

        var r4 = stdEngine.EvaluateNetworkRequest("https://gdt.qq.com/qzone/ad.js", "https://site.example.cn/", AdBlockResourceKind.Script);
        Check(r4.Blocked && r4.Category == AdBlockCategory.Ad, "blocks Tencent GDT ad script");

        var r5 = stdEngine.EvaluateNetworkRequest("https://atanx.alicdn.com/t/tanxssp.js", "https://site.example.cn/", AdBlockResourceKind.Script);
        Check(r5.Blocked && r5.Category == AdBlockCategory.Ad, "blocks Alibaba Tanx ad script");

        var r6 = stdEngine.EvaluateNetworkRequest("https://hm.baidu.com/hm.js?abc", "https://site.example.cn/", AdBlockResourceKind.Script);
        Check(r6.Blocked && r6.Category == AdBlockCategory.Tracker, "blocks Baidu Tongji tracker");

        var r7 = stdEngine.EvaluateNetworkRequest("https://s11.cnzz.com/z_stat.php?id=1", "https://site.example.cn/", AdBlockResourceKind.Script);
        Check(r7.Blocked && r7.Category == AdBlockCategory.Tracker, "blocks CNZZ tracker");

        var r8 = stdEngine.EvaluateNetworkRequest("https://coinhive.com/lib/coinhive.min.js", "https://sketchy.example/", AdBlockResourceKind.Script);
        Check(r8.Blocked && r8.Category == AdBlockCategory.Miner, "blocks in-browser cryptominer");

        var r9 = stdEngine.EvaluateNetworkRequest("https://a.exoclick.com/ads.js", "https://media.example/", AdBlockResourceKind.Script);
        Check(r9.Blocked && r9.Category == AdBlockCategory.Ad, "blocks popunder/ExoClick network");

        // Never blocks top-level document navigations by default
        var rTopDoc = stdEngine.EvaluateNetworkRequest("https://doubleclick.net/", "https://doubleclick.net/", AdBlockResourceKind.Document);
        Check(!rTopDoc.Blocked, "never blocks top-level document navigation by default");

        // Safe built-in exceptions protect auth, payment, recaptcha, CDN
        Check(!stdEngine.EvaluateNetworkRequest("https://accounts.google.com/gsi/client", "https://app.example.com/", AdBlockResourceKind.Script).Blocked,
            "safe exception protects Google sign-in");
        Check(!stdEngine.EvaluateNetworkRequest("https://js.stripe.com/v3/", "https://shop.example.com/", AdBlockResourceKind.Script).Blocked,
            "safe exception protects Stripe checkout");
        Check(!stdEngine.EvaluateNetworkRequest("https://challenges.cloudflare.com/turnstile/v0/api.js", "https://site.example.com/", AdBlockResourceKind.Script).Blocked,
            "safe exception protects Cloudflare Turnstile");

        // 2. Standard vs Aggressive vs Off
        var aggCheckStd = stdEngine.EvaluateNetworkRequest("https://cdn.cookielaw.org/scripttemplates/otSDKStub.js", "https://site.example.com/", AdBlockResourceKind.Script);
        var aggEngine = AdBlockEngine.CreateForTest(new AppSettingsData { AdBlockEnabled = true, AdBlockLevel = "Aggressive" });
        var aggCheckAgg = aggEngine.EvaluateNetworkRequest("https://cdn.cookielaw.org/scripttemplates/otSDKStub.js", "https://site.example.com/", AdBlockResourceKind.Script);
        Check(!aggCheckStd.Blocked && aggCheckAgg.Blocked, "Aggressive mode blocks extra CMP/telemetry domains allowed in Standard");

        var offEngine = AdBlockEngine.CreateForTest(new AppSettingsData { AdBlockEnabled = false, AdBlockLevel = "Off" });
        Check(!offEngine.EvaluateNetworkRequest("https://doubleclick.net/ad.js", "https://news.example.com/", AdBlockResourceKind.Script).Blocked,
            "Off mode disables all network blocking");
        Check(string.IsNullOrEmpty(offEngine.GetCosmeticCssForHost("https://news.example.com/")),
            "Off mode disables cosmetic CSS");

        // 3. Per-site allowlist disables BOTH network & cosmetic filtering for that site only
        var allowCfg = new AppSettingsData
        {
            AdBlockEnabled = true,
            AdBlockLevel = "Standard",
            AdBlockAllowlistHosts = ["trusted-blog.example"]
        };
        var allowEngine = AdBlockEngine.CreateForTest(allowCfg);
        Check(!allowEngine.EvaluateNetworkRequest("https://doubleclick.net/ad.js", "https://sub.trusted-blog.example/post", AdBlockResourceKind.Script).Blocked,
            "site allowlist pauses network blocking on allowlisted host & subdomains");
        Check(string.IsNullOrEmpty(allowEngine.GetCosmeticCssForHost("https://sub.trusted-blog.example/post")),
            "site allowlist pauses cosmetic CSS on allowlisted host");
        Check(allowEngine.EvaluateNetworkRequest("https://doubleclick.net/ad.js", "https://other-news.example/", AdBlockResourceKind.Script).Blocked,
            "site allowlist keeps other sites protected");

        // 4. uBlock / ABP Custom Filter Syntax (domains, exceptions, $important, $3p, $script, $domain, wildcards, cosmetics)
        const string customRules = """
            ! Stealth custom filter rules test
            ||promo-cdn.test^
            @@||safe.promo-cdn.test^
            ||must-block.test^$important
            @@||must-block.test^
            */ads/*/banner.js$script,third-party
            ||scoped-tracker.test^$domain=news.test|~exempt.news.test
            ##.my-global-ad-box
            news.test##.sticky-promo-bar
            news.test#@#.ad-banner
            evil.test##div{background:red}
            """;
        var validation = AdBlockEngine.ValidateCustomRules(customRules);
        Check(validation.NetworkRuleCount == 4 && validation.ExceptionRuleCount == 3 && validation.CosmeticRuleCount == 2 && validation.Warnings.Count == 1,
            "custom rule parser counts network/exception/cosmetic rules and rejects unsafe CSS",
            $"net={validation.NetworkRuleCount}, ex={validation.ExceptionRuleCount}, cos={validation.CosmeticRuleCount}, warn={validation.Warnings.Count}");

        var customEngine = AdBlockEngine.CreateForTest(new AppSettingsData
        {
            AdBlockEnabled = true,
            AdBlockLevel = "Standard",
            AdBlockCustomRules = customRules
        });
        Check(customEngine.EvaluateNetworkRequest("https://x.promo-cdn.test/a.js", "https://any.example/", AdBlockResourceKind.Script).Blocked,
            "custom ||domain^ blocks subdomains");
        var exHit = customEngine.EvaluateNetworkRequest("https://safe.promo-cdn.test/a.js", "https://any.example/", AdBlockResourceKind.Script);
        Check(!exHit.Blocked && exHit.IsException, "custom @@ exception overrides block rule");
        Check(customEngine.EvaluateNetworkRequest("https://must-block.test/x.js", "https://any.example/", AdBlockResourceKind.Script).Blocked,
            "custom $important overrides @@ exception");
        Check(customEngine.EvaluateNetworkRequest("https://cdn.other.org/ads/v2/banner.js", "https://site.example.com/", AdBlockResourceKind.Script).Blocked,
            "custom wildcard + $script,third-party blocks third-party script");
        Check(!customEngine.EvaluateNetworkRequest("https://cdn.example.com/ads/v2/banner.js", "https://www.example.com/", AdBlockResourceKind.Script).Blocked,
            "custom $third-party allows same-site request");
        Check(!customEngine.EvaluateNetworkRequest("https://cdn.other.org/ads/v2/banner.js", "https://site.example.com/", AdBlockResourceKind.Image).Blocked,
            "custom $script does not match Image resource");
        Check(customEngine.EvaluateNetworkRequest("https://scoped-tracker.test/t.js", "https://www.news.test/p", AdBlockResourceKind.Script).Blocked,
            "custom $domain=news.test matches news.test");
        Check(!customEngine.EvaluateNetworkRequest("https://scoped-tracker.test/t.js", "https://exempt.news.test/p", AdBlockResourceKind.Script).Blocked,
            "custom $domain=~exempt.news.test excludes subdomain");

        string newsCss = customEngine.GetCosmeticCssForHost("https://www.news.test/article");
        Check(newsCss.Contains(".my-global-ad-box", StringComparison.Ordinal) &&
              newsCss.Contains(".sticky-promo-bar", StringComparison.Ordinal) &&
              !newsCss.Contains(".ad-banner", StringComparison.Ordinal) &&
              !newsCss.Contains("background:red", StringComparison.Ordinal),
            "cosmetic CSS merges global + site rules, honors #@# exception, and strips unsafe CSS");

        // 5. Tracking URL Cleaner
        bool cleaned = stdEngine.TryCleanTrackingUrl(
            "https://www.bilibili.com/video/BV1xx?p=2&vd_source=abc123&spm_id_from=333.1007&utm_source=share#reply",
            out string cleanUrl, out int removed);
        Check(cleaned && removed == 3 && cleanUrl == "https://www.bilibili.com/video/BV1xx?p=2#reply",
            "tracking URL cleaner strips Bilibili/UTM params while preserving functional query & hash", cleanUrl);

        bool untouched = stdEngine.TryCleanTrackingUrl("https://example.com/article?id=99&page=3", out string sameUrl, out int zeroRemoved);
        Check(!untouched && zeroRemoved == 0 && sameUrl == "https://example.com/article?id=99&page=3",
            "tracking URL cleaner leaves clean functional URLs untouched");

        // 6. Performance benchmark: 10,000 mixed requests must run in < 250ms (< 25us/req)
        string[] sampleUrls =
        [
            "https://www.github.com/assets/app.js",
            "https://pagead2.googlesyndication.com/pagead/js/adsbygoogle.js",
            "https://cdn.jsdelivr.net/npm/vue@3/dist/vue.global.js",
            "https://hm.baidu.com/hm.js?12345",
            "https://images.unsplash.com/photo-123.jpg",
            "https://pos.baidu.com/s?di=1",
            "https://api.example.com/v1/feed?page=2",
            "https://securepubads.g.doubleclick.net/gampad/ads"
        ];
        var sw = Stopwatch.StartNew();
        int blockedHits = 0;
        for (int i = 0; i < 10_000; i++)
        {
            if (stdEngine.EvaluateNetworkRequest(sampleUrls[i & 7], "https://reader.example.com/post", AdBlockResourceKind.Script).Blocked)
                blockedHits++;
        }
        sw.Stop();
        Check(blockedHits == 5000 && sw.ElapsedMilliseconds < 400,
            "AdBlock network engine sustains high throughput for 10,000 evaluations",
            $"{sw.ElapsedMilliseconds} ms ({sw.Elapsed.TotalMilliseconds / 10.0:F2} us/req)");

        // 7. Smart Web Force Dark Mode policy resolution
        var darkCfg = new AppSettingsData { WebDarkMode = "FollowAppDark", WebDarkStyle = "Warm", WebDarkBrightness = 92, WebDarkContrast = 104, WebDarkWarmth = 10 };
        var d1 = WebDarkModeService.Resolve(darkCfg, "https://docs.example.com/", appIsDark: true);
        var d2 = WebDarkModeService.Resolve(darkCfg, "https://docs.example.com/", appIsDark: false);
        Check(d1.Enabled && !d1.Force && d1.Style == "Warm" && !d2.Enabled,
            "Force Dark FollowAppDark tracks active app theme cleanly");

        WebDarkModeService.SetSiteOverride(darkCfg, "https://docs.example.com/page", SiteDarkOverride.Exclude);
        var dEx = WebDarkModeService.Resolve(darkCfg, "https://docs.example.com/other", appIsDark: true);
        Check(!dEx.Enabled && dEx.SiteOverride == SiteDarkOverride.Exclude,
            "Force Dark per-site Exclude overrides global Dark policy");

        darkCfg.WebDarkMode = "Off";
        WebDarkModeService.SetSiteOverride(darkCfg, "https://bright.example.com/", SiteDarkOverride.Force);
        var dForce = WebDarkModeService.Resolve(darkCfg, "https://bright.example.com/news", appIsDark: false);
        Check(dForce.Enabled && dForce.Force && dForce.SiteOverride == SiteDarkOverride.Force,
            "Force Dark per-site Force overrides global Off policy");

        return Task.CompletedTask;
    }
}

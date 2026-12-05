using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;

namespace StealthWorkspace.Services.BrowserAdBlock;

/// <summary>
/// High-performance, thread-safe multi-layer Ad & Tracker Blocker engine.
/// Supports O(labels) domain suffix matching, EasyList/uBlock network & cosmetic filter syntax,
/// exception precedence, per-site allowlisting, tracking URL parameter cleaning, and lifetime telemetry.
/// </summary>
public sealed class AdBlockEngine
{
    private static readonly Lazy<AdBlockEngine> Shared = new(() => new AdBlockEngine());
    public static AdBlockEngine Instance => Shared.Value;

    private sealed class CompiledRuleSet
    {
        public required AdBlockLevel Level { get; init; }
        public required bool CosmeticEnabled { get; init; }
        public required bool AnnoyancesEnabled { get; init; }
        public required bool CleanTrackingUrls { get; init; }
        public required HashSet<string> AllowlistHosts { get; init; }
        public required Dictionary<string, AdBlockCategory> DomainRules { get; init; }
        public required HashSet<string> SafeExceptions { get; init; }
        public required List<AdBlockNetworkRule> NetworkExceptions { get; init; }
        public required List<AdBlockNetworkRule> NetworkBlocks { get; init; }
        public required List<AdBlockCosmeticRule> CosmeticRules { get; init; }
        public required List<AdBlockCosmeticRule> CosmeticExceptions { get; init; }
        public required string BaseGlobalCosmeticCss { get; init; }
    }

    private volatile CompiledRuleSet _rules;
    private long _pendingAds;
    private long _pendingTrackers;
    private long _pendingCosmetic;
    private long _pendingBytes;
    private long _lastFlushTick;

    public event Action? RulesReloaded;

    internal AdBlockEngine()
    {
        _rules = Compile(new AppSettingsData());
        try
        {
            _rules = Compile(SettingsService.Instance.Data);
            SettingsService.Instance.SettingsChanged += ReloadFromSettings;
        }
        catch
        {
            // Isolated unit tests may construct AdBlockEngine directly without SettingsService.
        }
    }

    internal static AdBlockEngine CreateForTest(AppSettingsData settings)
    {
        var engine = new AdBlockEngine(settings);
        return engine;
    }

    private AdBlockEngine(AppSettingsData settings)
    {
        _rules = Compile(settings);
    }

    public int BuiltInDomainCount =>
        AdBlockRuleCatalog.AdDomains.Length +
        AdBlockRuleCatalog.CoreTrackerDomains.Length +
        AdBlockRuleCatalog.CryptominerDomains.Length +
        AdBlockRuleCatalog.AggressiveExtraDomains.Length;

    public int ActiveRuleCount
    {
        get
        {
            var r = _rules;
            return r.DomainRules.Count + r.NetworkBlocks.Count + r.CosmeticRules.Count +
                   AdBlockRuleCatalog.GlobalAdCosmeticSelectors.Length +
                   (r.AnnoyancesEnabled ? AdBlockRuleCatalog.AnnoyanceCosmeticSelectors.Length : 0);
        }
    }

    public AdBlockLevel CurrentLevel => _rules.Level;
    public bool IsCosmeticEnabled => _rules.Level != AdBlockLevel.Off && _rules.CosmeticEnabled;
    public bool IsAnnoyancesEnabled => _rules.Level != AdBlockLevel.Off && _rules.AnnoyancesEnabled;
    public bool IsCleanTrackingUrlsEnabled => _rules.Level != AdBlockLevel.Off && _rules.CleanTrackingUrls;

    public void ReloadFromSettings()
    {
        try
        {
            _rules = Compile(SettingsService.Instance.Data);
            RulesReloaded?.Invoke();
        }
        catch (Exception ex)
        {
            AppLog.Warn("AdBlockEngine reload failed: " + ex.GetType().Name);
        }
    }

    public void ReloadFrom(AppSettingsData settings)
    {
        _rules = Compile(settings);
        RulesReloaded?.Invoke();
    }

    public bool IsHostAllowlisted(string? pageHost)
    {
        string? normalized = NormalizeHost(pageHost);
        if (normalized == null) return false;
        var allow = _rules.AllowlistHosts;
        return MatchesDomainSet(normalized, allow);
    }

    public bool IsActiveForPage(string? pageUrl)
    {
        var r = _rules;
        if (r.Level == AdBlockLevel.Off) return false;
        string? host = ExtractHost(pageUrl);
        if (host != null && MatchesDomainSet(host, r.AllowlistHosts)) return false;
        return true;
    }

    /// <summary>
    /// Evaluates an outgoing network request in microseconds.
    /// Never blocks top-level document navigations to protect normal browsing.
    /// </summary>
    public AdBlockMatchResult EvaluateNetworkRequest(
        string? requestUrl,
        string? pageUrl,
        AdBlockResourceKind resourceKind,
        bool allowLoopbackPatterns = false)
    {
        var r = _rules;
        if (r.Level == AdBlockLevel.Off) return AdBlockMatchResult.Allowed;
        if (string.IsNullOrWhiteSpace(requestUrl)) return AdBlockMatchResult.Allowed;
        if (!Uri.TryCreate(requestUrl, UriKind.Absolute, out var reqUri)) return AdBlockMatchResult.Allowed;
        if (reqUri.Scheme is not ("http" or "https" or "ws" or "wss")) return AdBlockMatchResult.Allowed;

        string reqHost = reqUri.IdnHost.ToLowerInvariant();
        if (reqHost.Length == 0) return AdBlockMatchResult.Allowed;

        string? pageHost = ExtractHost(pageUrl);
        if (pageHost != null && MatchesDomainSet(pageHost, r.AllowlistHosts))
            return AdBlockMatchResult.Allowed;

        // Top-level document navigations are never blocked unless matched by a custom $important rule.
        bool isTopDocument = resourceKind == AdBlockResourceKind.Document;
        bool isLoopback = reqUri.IsLoopback;
        bool isThirdParty = pageHost != null && !IsSameSite(reqHost, pageHost);
        string lowerUrl = requestUrl.ToLowerInvariant();
        string lowerPathAndQuery = reqUri.PathAndQuery.ToLowerInvariant();

        // 1. Check custom exception rules (@@...) first (unless overridden by an $important block rule later).
        AdBlockNetworkRule? matchedException = null;
        foreach (var exRule in r.NetworkExceptions)
        {
            if (MatchesNetworkRule(exRule, reqHost, lowerUrl, lowerPathAndQuery, pageHost, isThirdParty, resourceKind))
            {
                matchedException = exRule;
                break;
            }
        }

        // 2. Check custom $important block rules (override exceptions).
        foreach (var blockRule in r.NetworkBlocks)
        {
            if (!blockRule.IsImportant) continue;
            if (MatchesNetworkRule(blockRule, reqHost, lowerUrl, lowerPathAndQuery, pageHost, isThirdParty, resourceKind))
            {
                return new AdBlockMatchResult(true, blockRule.Category, blockRule.Raw, EstimateSavedBytes(resourceKind));
            }
        }

        if (matchedException != null)
            return new AdBlockMatchResult(false, AdBlockCategory.None, matchedException.Raw, 0, IsException: true);

        if (isTopDocument)
            return AdBlockMatchResult.Allowed;

        // 3. Built-in safe exception hosts (login, payment, recaptcha, github, etc.) unless Aggressive targets analytics.
        if (MatchesDomainSet(reqHost, r.SafeExceptions))
        {
            // Still allow custom user non-important rules to block if explicitly listed by user.
            foreach (var customRule in r.NetworkBlocks)
            {
                if (customRule.Category != AdBlockCategory.Custom) continue;
                if (MatchesNetworkRule(customRule, reqHost, lowerUrl, lowerPathAndQuery, pageHost, isThirdParty, resourceKind))
                    return new AdBlockMatchResult(true, AdBlockCategory.Custom, customRule.Raw, EstimateSavedBytes(resourceKind));
            }
            return AdBlockMatchResult.Allowed;
        }

        // 4. O(labels) domain suffix lookup across curated Ad / Tracker / Cryptominer catalog.
        if (!isLoopback && TryMatchDomainDictionary(reqHost, r.DomainRules, out var matchedDomain, out var category))
        {
            // Protect same-site first-party scripts/assets on portals (e.g. browsing baidu.com won't break baidu.com itself
            // unless it's specifically an ad subdomain like pos.baidu.com or hm.baidu.com).
            if (category == AdBlockCategory.Tracker && r.Level == AdBlockLevel.Standard && !isThirdParty && reqHost == pageHost)
            {
                // Keep exact same-host requests in Standard mode unless they match a dedicated ad/tracker subdomain.
            }
            else
            {
                return new AdBlockMatchResult(true, category, "||" + matchedDomain + "^", EstimateSavedBytes(resourceKind));
            }
        }

        // 5. Compiled pattern & custom network rules.
        foreach (var rule in r.NetworkBlocks)
        {
            if (isLoopback && !allowLoopbackPatterns && rule.Category != AdBlockCategory.Custom)
                continue;
            if (MatchesNetworkRule(rule, reqHost, lowerUrl, lowerPathAndQuery, pageHost, isThirdParty, resourceKind))
                return new AdBlockMatchResult(true, rule.Category, rule.Raw, EstimateSavedBytes(resourceKind));
        }

        return AdBlockMatchResult.Allowed;
    }

    /// <summary>
    /// Builds the combined CSS stylesheet for cosmetic ad & annoyance hiding on a given page host.
    /// </summary>
    public string GetCosmeticCssForHost(string? pageUrl)
    {
        var r = _rules;
        if (r.Level == AdBlockLevel.Off || !r.CosmeticEnabled) return string.Empty;
        string? host = ExtractHost(pageUrl);
        if (host != null && MatchesDomainSet(host, r.AllowlistHosts)) return string.Empty;

        HashSet<string>? excludedSelectors = null;
        if (host != null && r.CosmeticExceptions.Count > 0)
        {
            foreach (var ex in r.CosmeticExceptions)
            {
                if (DomainRuleApplies(ex.IncludeDomains, ex.ExcludeDomains, host))
                {
                    excludedSelectors ??= new HashSet<string>(StringComparer.Ordinal);
                    excludedSelectors.Add(ex.Selector);
                }
            }
        }

        var extraSelectors = new List<string>();
        foreach (var rule in r.CosmeticRules)
        {
            if (excludedSelectors != null && excludedSelectors.Contains(rule.Selector)) continue;
            if (rule.IncludeDomains == null && rule.ExcludeDomains == null)
            {
                extraSelectors.Add(rule.Selector);
            }
            else if (host != null && DomainRuleApplies(rule.IncludeDomains, rule.ExcludeDomains, host))
            {
                extraSelectors.Add(rule.Selector);
            }
        }

        if (excludedSelectors == null && extraSelectors.Count == 0)
            return r.BaseGlobalCosmeticCss;

        var sb = new StringBuilder(r.BaseGlobalCosmeticCss.Length + extraSelectors.Count * 40);
        if (excludedSelectors == null)
        {
            sb.Append(r.BaseGlobalCosmeticCss);
        }
        else
        {
            var filteredGlobal = new List<string>();
            foreach (string sel in AdBlockRuleCatalog.GlobalAdCosmeticSelectors)
                if (!excludedSelectors.Contains(sel)) filteredGlobal.Add(sel);
            if (r.AnnoyancesEnabled)
            {
                foreach (string sel in AdBlockRuleCatalog.AnnoyanceCosmeticSelectors)
                    if (!excludedSelectors.Contains(sel)) filteredGlobal.Add(sel);
            }
            AppendHideCss(sb, filteredGlobal);
        }

        if (extraSelectors.Count > 0)
            AppendHideCss(sb, extraSelectors);

        return sb.ToString();
    }

    /// <summary>
    /// Strips verified tracking query parameters (utm_*, fbclid, gclid, spm, vd_source, etc.)
    /// from an HTTP/HTTPS navigation URL while leaving auth/private/functional params untouched.
    /// </summary>
    public bool TryCleanTrackingUrl(string? rawUrl, out string cleanedUrl, out int removedCount)
    {
        cleanedUrl = rawUrl ?? string.Empty;
        removedCount = 0;
        var r = _rules;
        if (r.Level == AdBlockLevel.Off || !r.CleanTrackingUrls) return false;
        return CleanTrackingUrlCore(rawUrl, out cleanedUrl, out removedCount);
    }

    internal static bool CleanTrackingUrlCore(string? rawUrl, out string cleanedUrl, out int removedCount)
    {
        cleanedUrl = rawUrl ?? string.Empty;
        removedCount = 0;
        if (string.IsNullOrWhiteSpace(rawUrl)) return false;
        if (!Uri.TryCreate(rawUrl, UriKind.Absolute, out var uri)) return false;
        if (uri.Scheme is not ("http" or "https")) return false;
        if (uri.UserInfo.Length != 0) return false;

        int hash = rawUrl.IndexOf('#');
        int queryEnd = hash < 0 ? rawUrl.Length : hash;
        int question = rawUrl.IndexOf('?', 0, queryEnd);
        if (question < 0) return false;

        string query = rawUrl[(question + 1)..queryEnd];
        if (query.Length == 0) return false;

        string[] fields = query.Split('&');
        var kept = new List<string>(fields.Length);
        foreach (string field in fields)
        {
            if (field.Contains(';'))
            {
                kept.Add(field);
                continue;
            }
            int eq = field.IndexOf('=');
            string key = eq < 0 ? field : field[..eq];
            string decodedKey;
            try { decodedKey = Uri.UnescapeDataString(key); }
            catch { decodedKey = key; }

            if (AdBlockRuleCatalog.TrackingQueryParams.Contains(decodedKey))
                removedCount++;
            else
                kept.Add(field);
        }

        if (removedCount == 0) return false;
        cleanedUrl = rawUrl[..question] + (kept.Count == 0 ? string.Empty : "?" + string.Join('&', kept)) + rawUrl[queryEnd..];
        return true;
    }

    public void RecordLifetimeBlock(AdBlockCategory category, long estimatedBytes, int cosmeticDelta = 0)
    {
        if (cosmeticDelta > 0)
        {
            Interlocked.Add(ref _pendingCosmetic, cosmeticDelta);
        }
        else
        {
            Interlocked.Increment(ref _pendingAds);
            if (category == AdBlockCategory.Tracker)
                Interlocked.Increment(ref _pendingTrackers);
            if (estimatedBytes > 0)
                Interlocked.Add(ref _pendingBytes, estimatedBytes);
        }

        long now = Environment.TickCount64;
        long prev = Volatile.Read(ref _lastFlushTick);
        if (now - prev < 5000) return;
        if (Interlocked.CompareExchange(ref _lastFlushTick, now, prev) != prev) return;
        FlushLifetimeStats();
    }

    public void FlushLifetimeStats()
    {
        long ads = Interlocked.Exchange(ref _pendingAds, 0);
        long trackers = Interlocked.Exchange(ref _pendingTrackers, 0);
        long cosmetic = Interlocked.Exchange(ref _pendingCosmetic, 0);
        long bytes = Interlocked.Exchange(ref _pendingBytes, 0);
        if (ads == 0 && trackers == 0 && cosmetic == 0 && bytes == 0) return;

        try
        {
            if (VaultService.Instance.IsDecoyMode) return;
            var cfg = SettingsService.Instance.Data;
            cfg.TotalAdsBlocked += ads;
            cfg.TotalTrackersBlocked += trackers;
            cfg.TotalCosmeticHidden += cosmetic;
            cfg.TotalBytesSavedEstimate += bytes;
            _ = SettingsService.Instance.QueuePreferences();
        }
        catch
        {
            // Ignore in headless tests.
        }
    }

    /// <summary>
    /// Appends a site-specific cosmetic rule (from Element Zapper) and hot-reloads immediately.
    /// </summary>
    public bool AddCustomRule(string ruleLine)
    {
        if (string.IsNullOrWhiteSpace(ruleLine)) return false;
        string trimmed = ruleLine.Trim();
        var cfg = SettingsService.Instance.Data;
        var lines = (cfg.AdBlockCustomRules ?? string.Empty)
            .Split(["\r\n", "\n"], StringSplitOptions.None)
            .Select(l => l.Trim())
            .Where(l => l.Length > 0)
            .ToList();
        if (lines.Any(l => string.Equals(l, trimmed, StringComparison.Ordinal)))
            return true;
        lines.Add(trimmed);
        cfg.AdBlockCustomRules = string.Join(Environment.NewLine, lines);
        _ = SettingsService.Instance.QueuePreferences();
        ReloadFromSettings();
        return true;
    }

    public static AdBlockValidationReport ValidateCustomRules(string? rawText)
    {
        var net = new List<AdBlockNetworkRule>();
        var ex = new List<AdBlockNetworkRule>();
        var cos = new List<AdBlockCosmeticRule>();
        var cosEx = new List<AdBlockCosmeticRule>();
        var warnings = new List<string>();
        ParseRuleText(rawText, AdBlockCategory.Custom, net, ex, cos, cosEx, warnings);
        return new AdBlockValidationReport(net.Count, ex.Count + cosEx.Count, cos.Count, warnings);
    }

    public static AdBlockLevel ParseLevel(string? level, bool enabled)
    {
        if (!enabled) return AdBlockLevel.Off;
        return level?.Trim() switch
        {
            "Off" => AdBlockLevel.Off,
            "Aggressive" => AdBlockLevel.Aggressive,
            _ => AdBlockLevel.Standard
        };
    }

    public static string? NormalizeHost(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        string value = raw.Trim().ToLowerInvariant();
        if (Uri.TryCreate(value, UriKind.Absolute, out var uri) && !string.IsNullOrWhiteSpace(uri.IdnHost))
            return uri.IdnHost.ToLowerInvariant();
        if (value.StartsWith("www.", StringComparison.Ordinal) && value.Length > 4)
            value = value[4..];
        value = value.Trim('.');
        return value.Length > 0 && !value.Contains('/') && !value.Contains(' ') ? value : null;
    }

    internal static string? ExtractHost(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return null;
        string host = uri.IdnHost.ToLowerInvariant();
        return host.Length > 0 ? host : null;
    }

    private static CompiledRuleSet Compile(AppSettingsData settings)
    {
        AdBlockLevel level = ParseLevel(settings.AdBlockLevel, settings.AdBlockEnabled);
        var domainRules = new Dictionary<string, AdBlockCategory>(StringComparer.OrdinalIgnoreCase);

        if (level != AdBlockLevel.Off)
        {
            foreach (string d in AdBlockRuleCatalog.AdDomains)
                domainRules[d] = AdBlockCategory.Ad;
            foreach (string d in AdBlockRuleCatalog.CryptominerDomains)
                domainRules[d] = AdBlockCategory.Miner;
            foreach (string d in AdBlockRuleCatalog.CoreTrackerDomains)
                domainRules.TryAdd(d, AdBlockCategory.Tracker);
            if (level == AdBlockLevel.Aggressive)
            {
                foreach (string d in AdBlockRuleCatalog.AggressiveExtraDomains)
                    domainRules.TryAdd(d, AdBlockCategory.Tracker);
            }
        }

        var safeExceptions = new HashSet<string>(AdBlockRuleCatalog.SafeBuiltInExceptions, StringComparer.OrdinalIgnoreCase);
        var allowlist = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (settings.AdBlockAllowlistHosts != null)
        {
            foreach (string h in settings.AdBlockAllowlistHosts)
            {
                string? norm = NormalizeHost(h);
                if (norm != null) allowlist.Add(norm);
            }
        }

        var networkBlocks = new List<AdBlockNetworkRule>();
        var networkExceptions = new List<AdBlockNetworkRule>();
        var cosmeticRules = new List<AdBlockCosmeticRule>();
        var cosmeticExceptions = new List<AdBlockCosmeticRule>();
        var warnings = new List<string>();

        if (level != AdBlockLevel.Off)
        {
            // Built-in pattern rules
            ParseRuleText(string.Join('\n', AdBlockRuleCatalog.BuiltInPatternRules), AdBlockCategory.Ad,
                networkBlocks, networkExceptions, cosmeticRules, cosmeticExceptions, null);

            // Built-in site-specific cosmetic rules
            foreach (var (domain, selector) in AdBlockRuleCatalog.SiteSpecificCosmeticRules)
            {
                cosmeticRules.Add(new AdBlockCosmeticRule
                {
                    Raw = $"{domain}##{selector}",
                    Selector = selector,
                    IncludeDomains = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { domain }
                });
            }

            // User custom rules (uBlock / ABP syntax)
            ParseRuleText(settings.AdBlockCustomRules, AdBlockCategory.Custom,
                networkBlocks, networkExceptions, cosmeticRules, cosmeticExceptions, warnings);
        }

        var globalCss = new StringBuilder(4096);
        if (level != AdBlockLevel.Off && settings.AdBlockCosmeticEnabled)
        {
            AppendHideCss(globalCss, AdBlockRuleCatalog.GlobalAdCosmeticSelectors);
            if (settings.AdBlockAnnoyancesEnabled)
                AppendHideCss(globalCss, AdBlockRuleCatalog.AnnoyanceCosmeticSelectors);
        }

        return new CompiledRuleSet
        {
            Level = level,
            CosmeticEnabled = settings.AdBlockCosmeticEnabled,
            AnnoyancesEnabled = settings.AdBlockAnnoyancesEnabled,
            CleanTrackingUrls = settings.AdBlockCleanTrackingUrls,
            AllowlistHosts = allowlist,
            DomainRules = domainRules,
            SafeExceptions = safeExceptions,
            NetworkExceptions = networkExceptions,
            NetworkBlocks = networkBlocks,
            CosmeticRules = cosmeticRules,
            CosmeticExceptions = cosmeticExceptions,
            BaseGlobalCosmeticCss = globalCss.ToString()
        };
    }

    private static void AppendHideCss(StringBuilder sb, IReadOnlyList<string> selectors)
    {
        // Chunk selectors in groups of 24 so a single invalid custom selector never voids the whole rule block.
        const int batchSize = 24;
        for (int i = 0; i < selectors.Count; i += batchSize)
        {
            int end = Math.Min(selectors.Count, i + batchSize);
            for (int j = i; j < end; j++)
            {
                if (j > i) sb.Append(',');
                sb.Append(selectors[j]);
            }
            sb.Append("{display:none!important;visibility:hidden!important;height:0!important;min-height:0!important;pointer-events:none!important;}\n");
        }
    }

    private static void ParseRuleText(
        string? rawText,
        AdBlockCategory defaultCategory,
        List<AdBlockNetworkRule> blocks,
        List<AdBlockNetworkRule> exceptions,
        List<AdBlockCosmeticRule> cosmetics,
        List<AdBlockCosmeticRule> cosmeticExceptions,
        List<string>? warnings)
    {
        if (string.IsNullOrWhiteSpace(rawText)) return;
        string[] lines = rawText.Split(["\r\n", "\n"], StringSplitOptions.None);
        for (int lineIndex = 0; lineIndex < lines.Length; lineIndex++)
        {
            string line = lines[lineIndex].Trim();
            if (line.Length == 0 || line.StartsWith('!') || line.StartsWith('#') && !line.StartsWith("##", StringComparison.Ordinal) && !line.StartsWith("#@#", StringComparison.Ordinal))
                continue;
            if (line.StartsWith('[')) continue; // [Adblock Plus 2.0] header

            // Cosmetic exception rule: domain#@#selector or #@#selector
            int cosExIdx = line.IndexOf("#@#", StringComparison.Ordinal);
            if (cosExIdx >= 0)
            {
                string selector = line[(cosExIdx + 3)..].Trim();
                if (!IsSafeCssSelector(selector))
                {
                    warnings?.Add($"第 {lineIndex + 1} 行：无效或不安全的 CSS 选择器。");
                    continue;
                }
                ParseDomainList(line[..cosExIdx], out var inc, out var exc);
                cosmeticExceptions.Add(new AdBlockCosmeticRule { Raw = line, Selector = selector, IsException = true, IncludeDomains = inc, ExcludeDomains = exc });
                continue;
            }

            // Cosmetic hide rule: domain##selector or ##selector
            int cosIdx = line.IndexOf("##", StringComparison.Ordinal);
            if (cosIdx >= 0)
            {
                string selector = line[(cosIdx + 2)..].Trim();
                if (!IsSafeCssSelector(selector))
                {
                    warnings?.Add($"第 {lineIndex + 1} 行：无效或不安全的 CSS 选择器。");
                    continue;
                }
                ParseDomainList(line[..cosIdx], out var inc, out var exc);
                cosmetics.Add(new AdBlockCosmeticRule { Raw = line, Selector = selector, IsException = false, IncludeDomains = inc, ExcludeDomains = exc });
                continue;
            }

            // Network rule
            bool isException = false;
            string body = line;
            if (body.StartsWith("@@", StringComparison.Ordinal))
            {
                isException = true;
                body = body[2..];
            }

            string pattern = body;
            string? optionStr = null;
            int dollarIdx = body.LastIndexOf('$');
            if (dollarIdx > 0)
            {
                pattern = body[..dollarIdx];
                optionStr = body[(dollarIdx + 1)..];
            }

            if (string.IsNullOrWhiteSpace(pattern))
            {
                warnings?.Add($"第 {lineIndex + 1} 行：规则缺少匹配模式。");
                continue;
            }

            bool thirdPartyOnly = false, firstPartyOnly = false, important = false;
            AdBlockResourceKind types = AdBlockResourceKind.None;
            HashSet<string>? includeDomains = null;
            HashSet<string>? excludeDomains = null;

            if (!string.IsNullOrWhiteSpace(optionStr))
            {
                foreach (string rawOpt in optionStr.Split(',', StringSplitOptions.RemoveEmptyEntries))
                {
                    string opt = rawOpt.Trim().ToLowerInvariant();
                    switch (opt)
                    {
                        case "third-party" or "3p": thirdPartyOnly = true; break;
                        case "~third-party" or "first-party" or "1p": firstPartyOnly = true; break;
                        case "important": important = true; break;
                        case "script": types |= AdBlockResourceKind.Script; break;
                        case "image": types |= AdBlockResourceKind.Image; break;
                        case "stylesheet" or "css": types |= AdBlockResourceKind.Stylesheet; break;
                        case "subdocument" or "frame": types |= AdBlockResourceKind.Subdocument; break;
                        case "xmlhttprequest" or "xhr" or "fetch": types |= AdBlockResourceKind.XmlHttpRequest; break;
                        case "font": types |= AdBlockResourceKind.Font; break;
                        case "media": types |= AdBlockResourceKind.Media; break;
                        case "ping" or "beacon": types |= AdBlockResourceKind.Ping; break;
                        case "websocket": types |= AdBlockResourceKind.WebSocket; break;
                        case "other": types |= AdBlockResourceKind.Other; break;
                        case "document" or "doc": types |= AdBlockResourceKind.Document; break;
                        default:
                            if (opt.StartsWith("domain=", StringComparison.Ordinal))
                                ParseDomainList(opt[7..], out includeDomains, out excludeDomains, '|');
                            break;
                    }
                }
            }
            if (types == AdBlockResourceKind.None) types = AdBlockResourceKind.All;

            string? domainAnchor = null;
            string? substringPattern = null;
            string[]? wildcardTokens = null;

            string lowerPattern = pattern.ToLowerInvariant();
            if (lowerPattern.StartsWith("||", StringComparison.Ordinal))
            {
                string rest = lowerPattern[2..];
                int sep = rest.IndexOfAny(['^', '/', '*', '?']);
                if (sep < 0)
                {
                    domainAnchor = rest.TrimEnd('.');
                }
                else if (rest[sep] == '^' && sep == rest.Length - 1)
                {
                    domainAnchor = rest[..sep].TrimEnd('.');
                }
                else
                {
                    domainAnchor = rest[..sep].TrimEnd('.');
                    string remainder = rest[sep..].Replace("^", string.Empty);
                    if (remainder.Contains('*'))
                        wildcardTokens = remainder.Split('*', StringSplitOptions.RemoveEmptyEntries);
                    else if (remainder.Length > 0)
                        substringPattern = remainder;
                }
            }
            else
            {
                string cleaned = lowerPattern.Replace("^", string.Empty);
                if (cleaned.Contains('*'))
                    wildcardTokens = cleaned.Split('*', StringSplitOptions.RemoveEmptyEntries);
                else
                    substringPattern = cleaned;
            }

            if (string.IsNullOrEmpty(domainAnchor) && string.IsNullOrEmpty(substringPattern) && (wildcardTokens == null || wildcardTokens.Length == 0))
            {
                warnings?.Add($"第 {lineIndex + 1} 行：无法解析的规则。");
                continue;
            }

            var rule = new AdBlockNetworkRule
            {
                Raw = line,
                IsException = isException,
                IsImportant = important,
                Category = defaultCategory,
                DomainAnchor = string.IsNullOrEmpty(domainAnchor) ? null : domainAnchor,
                SubstringPattern = string.IsNullOrEmpty(substringPattern) ? null : substringPattern,
                WildcardTokens = wildcardTokens,
                ThirdPartyOnly = thirdPartyOnly,
                FirstPartyOnly = firstPartyOnly,
                ResourceTypes = types,
                IncludeDomains = includeDomains,
                ExcludeDomains = excludeDomains
            };

            if (isException) exceptions.Add(rule);
            else blocks.Add(rule);
        }
    }

    private static bool IsSafeCssSelector(string selector)
    {
        if (string.IsNullOrWhiteSpace(selector) || selector.Length > 512) return false;
        // Reject braces/semicolons so a custom selector can never break out of the CSS rule block.
        return !selector.Contains('{') && !selector.Contains('}') && !selector.Contains(';') && !selector.Contains("</style", StringComparison.OrdinalIgnoreCase);
    }

    private static void ParseDomainList(string raw, out HashSet<string>? include, out HashSet<string>? exclude, char separator = ',')
    {
        include = null;
        exclude = null;
        if (string.IsNullOrWhiteSpace(raw)) return;
        foreach (string item in raw.Split(separator, StringSplitOptions.RemoveEmptyEntries))
        {
            string token = item.Trim().ToLowerInvariant();
            if (token.Length == 0) continue;
            if (token.StartsWith('~'))
            {
                string d = token[1..].Trim('.');
                if (d.Length > 0) (exclude ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase)).Add(d);
            }
            else
            {
                string d = token.Trim('.');
                if (d.Length > 0) (include ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase)).Add(d);
            }
        }
    }

    private static bool MatchesNetworkRule(
        AdBlockNetworkRule rule,
        string reqHost,
        string lowerUrl,
        string lowerPathAndQuery,
        string? pageHost,
        bool isThirdParty,
        AdBlockResourceKind kind)
    {
        if ((rule.ResourceTypes & kind) == 0) return false;
        if (rule.ThirdPartyOnly && !isThirdParty) return false;
        if (rule.FirstPartyOnly && isThirdParty) return false;
        if ((rule.IncludeDomains != null || rule.ExcludeDomains != null) &&
            (pageHost == null || !DomainRuleApplies(rule.IncludeDomains, rule.ExcludeDomains, pageHost)))
            return false;

        if (rule.DomainAnchor != null && !HostMatchesSuffix(reqHost, rule.DomainAnchor))
            return false;

        if (rule.SubstringPattern != null)
        {
            string hay = rule.SubstringPattern.StartsWith('/') ? lowerPathAndQuery : lowerUrl;
            if (!hay.Contains(rule.SubstringPattern, StringComparison.Ordinal))
                return false;
        }

        if (rule.WildcardTokens != null)
        {
            int pos = 0;
            foreach (string token in rule.WildcardTokens)
            {
                int found = lowerUrl.IndexOf(token, pos, StringComparison.Ordinal);
                if (found < 0) return false;
                pos = found + token.Length;
            }
        }

        return true;
    }

    private static bool DomainRuleApplies(HashSet<string>? include, HashSet<string>? exclude, string pageHost)
    {
        if (exclude != null && MatchesDomainSet(pageHost, exclude)) return false;
        if (include != null && include.Count > 0) return MatchesDomainSet(pageHost, include);
        return true;
    }

    private static bool HostMatchesSuffix(string host, string domain)
    {
        if (string.Equals(host, domain, StringComparison.OrdinalIgnoreCase)) return true;
        return host.Length > domain.Length + 1 &&
               host.EndsWith(domain, StringComparison.OrdinalIgnoreCase) &&
               host[host.Length - domain.Length - 1] == '.';
    }

    private static bool MatchesDomainSet(string host, HashSet<string> domains)
    {
        if (domains.Count == 0) return false;
        if (domains.Contains(host)) return true;
        int dot = host.IndexOf('.');
        while (dot >= 0 && dot + 1 < host.Length)
        {
            string suffix = host[(dot + 1)..];
            if (domains.Contains(suffix)) return true;
            dot = host.IndexOf('.', dot + 1);
        }
        return false;
    }

    private static bool TryMatchDomainDictionary(
        string host,
        Dictionary<string, AdBlockCategory> map,
        out string matchedDomain,
        out AdBlockCategory category)
    {
        if (map.TryGetValue(host, out category))
        {
            matchedDomain = host;
            return true;
        }
        int dot = host.IndexOf('.');
        while (dot >= 0 && dot + 1 < host.Length)
        {
            string suffix = host[(dot + 1)..];
            if (map.TryGetValue(suffix, out category))
            {
                matchedDomain = suffix;
                return true;
            }
            dot = host.IndexOf('.', dot + 1);
        }
        matchedDomain = string.Empty;
        category = AdBlockCategory.None;
        return false;
    }

    internal static bool IsSameSite(string hostA, string hostB)
    {
        if (string.Equals(hostA, hostB, StringComparison.OrdinalIgnoreCase)) return true;
        string regA = GetRegistrableDomain(hostA);
        string regB = GetRegistrableDomain(hostB);
        return string.Equals(regA, regB, StringComparison.OrdinalIgnoreCase);
    }

    private static string GetRegistrableDomain(string host)
    {
        string[] parts = host.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length <= 2) return host;
        string lastTwo = parts[^2] + "." + parts[^1];
        if (lastTwo is "com.cn" or "net.cn" or "org.cn" or "gov.cn" or "edu.cn" or "co.uk" or "co.jp" or "com.hk" or "com.tw" or "com.au" or "co.kr")
            return parts.Length >= 3 ? parts[^3] + "." + lastTwo : host;
        return lastTwo;
    }

    private static long EstimateSavedBytes(AdBlockResourceKind kind) => kind switch
    {
        AdBlockResourceKind.Script => 48 * 1024,
        AdBlockResourceKind.Subdocument => 96 * 1024,
        AdBlockResourceKind.Image => 36 * 1024,
        AdBlockResourceKind.Media => 256 * 1024,
        AdBlockResourceKind.Stylesheet => 18 * 1024,
        AdBlockResourceKind.XmlHttpRequest => 8 * 1024,
        AdBlockResourceKind.Ping => 2 * 1024,
        _ => 12 * 1024
    };
}

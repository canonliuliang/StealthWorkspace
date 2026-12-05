using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.Web.WebView2.Core;
using StealthWorkspace.Services;
using StealthWorkspace.Services.BrowserAdBlock;
using StealthWorkspace.Services.BrowserDarkMode;

namespace StealthWorkspace.Controls;

/// <summary>
/// Integrates Stealth's Epic Multi-Layer Ad Blocker, Smart Force Dark Mode, and Immersive Reader Mode
/// into each browser tab while strictly preserving IsWebMessageEnabled = false and all audit invariants.
/// </summary>
public sealed partial class BrowserTabControl
{
    private static readonly Lazy<string> AdBlockRuntimeScript = new(() => ReadEmbeddedScript("StealthWorkspace.Assets.BrowserAdBlock.js"));
    private static readonly Lazy<string> ForceDarkRuntimeScript = new(() => ReadEmbeddedScript("StealthWorkspace.Assets.BrowserForceDark.js"));
    private static readonly Lazy<string> ReaderRuntimeScript = new(() => ReadEmbeddedScript("StealthWorkspace.Assets.BrowserReaderMode.js"));

    // 43-byte valid 1x1 transparent GIF for blocked ad images (zero broken image icon).
    private static readonly byte[] TransparentGif1x1 = Convert.FromBase64String("R0lGODlhAQABAIAAAAAAAP///yH5BAEAAAAALAAAAAABAAEAAAIBRAA7");
    private static readonly byte[] EmptyScriptBytes = Encoding.UTF8.GetBytes("/* blocked by Stealth */");
    private static readonly byte[] EmptyCssBytes = Encoding.UTF8.GetBytes("/* blocked */");
    private static readonly byte[] EmptyFrameBytes = Encoding.UTF8.GetBytes("<!doctype html><html><head><style>html,body{margin:0;background:transparent;}</style></head><body></body></html>");

    private readonly AdBlockTabStats _adBlockStats = new();
    private Windows.Foundation.TypedEventHandler<CoreWebView2, CoreWebView2WebResourceRequestedEventArgs>? _adBlockResourceHandler;
    private bool _adBlockAuditAllowLoopback;
    private bool _enhancementsScriptsRegistered;
    private bool _readerModeActive;
    private bool _readerArticleDetected;
    private string _webDarkRuntimeState = "off"; // "off" | "on" | "native-dark"
    private string? _lastTrackingCleanedUrl;
    private bool _updatingWebDarkUi;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _pickerPollTimer;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _cosmeticCountTimer;
    private int _lastReportedCosmeticCount;
    private bool _adBlockReloadHintPending;

    internal AdBlockTabStats AuditAdBlockStats => _adBlockStats;
    internal bool AuditReaderModeActive => _readerModeActive;
    internal bool AuditReaderArticleDetected => _readerArticleDetected;
    internal string AuditWebDarkState => _webDarkRuntimeState;

    private static string ReadEmbeddedScript(string resourceName)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"Missing embedded script: {resourceName}");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    internal static void RefreshAllTabsEnhancements()
    {
        foreach (var tab in SnapshotLiveTabs())
        {
            if (tab._isDisposed) continue;
            tab.DispatcherQueue?.TryEnqueue(() =>
            {
                if (tab._isDisposed) return;
                tab.RefreshAdBlockShieldUi();
                tab.RefreshWebDarkToolbarIcon();
                if (tab._hookedCore is { } core && tab._documentReady)
                {
                    _ = tab.ApplyAdBlockCosmeticToPageAsync(core);
                    _ = tab.ApplyWebDarkToPageAsync(core);
                }
            });
        }
    }

    private void AttachWebEnhancements(CoreWebView2 core)
    {
        try
        {
            core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
            _adBlockResourceHandler = (sender, args) => CoreWebView2_WebResourceRequested(core, args);
            core.WebResourceRequested += _adBlockResourceHandler;
            if (!_enhancementsScriptsRegistered)
            {
                _enhancementsScriptsRegistered = true;
                _ = RegisterEarlyEnhancementScriptsAsync(core);
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn("AttachWebEnhancements failed: " + ex.GetType().Name);
        }
    }

    private void DetachWebEnhancements(CoreWebView2 core)
    {
        StopElementPickerTimer();
        StopCosmeticCountTimer();
        _enhancementsScriptsRegistered = false;
        _readerModeActive = false;
        _readerArticleDetected = false;
        _webDarkRuntimeState = "off";
        try
        {
            if (_adBlockResourceHandler != null)
            {
                core.WebResourceRequested -= _adBlockResourceHandler;
                _adBlockResourceHandler = null;
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn("DetachWebEnhancements failed: " + ex.GetType().Name);
        }
    }

    private async Task RegisterEarlyEnhancementScriptsAsync(CoreWebView2 core)
    {
        try
        {
            if (_isDisposed || !ReferenceEquals(core, _hookedCore)) return;
            await core.AddScriptToExecuteOnDocumentCreatedAsync(AdBlockRuntimeScript.Value);
            if (_isDisposed || !ReferenceEquals(core, _hookedCore)) return;
            await core.AddScriptToExecuteOnDocumentCreatedAsync(ForceDarkRuntimeScript.Value);
        }
        catch (Exception ex)
        {
            AppLog.Warn("RegisterEarlyEnhancementScripts failed: " + ex.GetType().Name);
        }
    }

    private void CoreWebView2_WebResourceRequested(CoreWebView2 core, CoreWebView2WebResourceRequestedEventArgs args)
    {
        if (_isDisposed || !ReferenceEquals(core, _hookedCore)) return;
        try
        {
            string? reqUrl = args.Request?.Uri;
            if (string.IsNullOrEmpty(reqUrl)) return;

            AdBlockResourceKind kind = MapResourceContext(args);
            string? pageUrl = core.Source;
            if (string.IsNullOrEmpty(pageUrl) || IsBlankDocumentUrl(pageUrl))
                pageUrl = _lastRequestedUrl;

            AdBlockMatchResult match = AdBlockEngine.Instance.EvaluateNetworkRequest(
                reqUrl,
                pageUrl,
                kind,
                allowLoopbackPatterns: _adBlockAuditAllowLoopback);

            if (!match.Blocked) return;

            args.Response = CreateSurrogateResponse(core.Environment, kind);

            string blockedHost = AdBlockEngine.ExtractHost(reqUrl) ?? "unknown";
            _adBlockStats.RecordNetworkBlock(blockedHost, match.Category, match.EstimatedBytesSaved);
            AdBlockEngine.Instance.RecordLifetimeBlock(match.Category, match.EstimatedBytesSaved);
            UpdateShieldBadgeCount();
        }
        catch (Exception ex)
        {
            AppLog.Warn("WebResourceRequested adblock error: " + ex.GetType().Name);
        }
    }

    private static CoreWebView2WebResourceResponse CreateSurrogateResponse(CoreWebView2Environment env, AdBlockResourceKind kind)
    {
        return kind switch
        {
            AdBlockResourceKind.Script => env.CreateWebResourceResponse(
                new MemoryStream(EmptyScriptBytes, writable: false).AsRandomAccessStream(),
                200, "OK", "Content-Type: application/javascript; charset=utf-8\r\nCache-Control: no-store"),
            AdBlockResourceKind.Stylesheet => env.CreateWebResourceResponse(
                new MemoryStream(EmptyCssBytes, writable: false).AsRandomAccessStream(),
                200, "OK", "Content-Type: text/css; charset=utf-8\r\nCache-Control: no-store"),
            AdBlockResourceKind.Subdocument => env.CreateWebResourceResponse(
                new MemoryStream(EmptyFrameBytes, writable: false).AsRandomAccessStream(),
                200, "OK", "Content-Type: text/html; charset=utf-8\r\nCache-Control: no-store"),
            AdBlockResourceKind.Image => env.CreateWebResourceResponse(
                new MemoryStream(TransparentGif1x1, writable: false).AsRandomAccessStream(),
                200, "OK", "Content-Type: image/gif\r\nCache-Control: no-store"),
            _ => env.CreateWebResourceResponse(null, 204, "No Content", "Cache-Control: no-store")
        };
    }

    private AdBlockResourceKind MapResourceContext(CoreWebView2WebResourceRequestedEventArgs args)
    {
        if (args.ResourceContext == CoreWebView2WebResourceContext.Document)
        {
            try
            {
                if (args.Request.Headers.Contains("Sec-Fetch-Dest"))
                {
                    string dest = args.Request.Headers.GetHeader("Sec-Fetch-Dest");
                    if (string.Equals(dest, "iframe", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(dest, "frame", StringComparison.OrdinalIgnoreCase))
                    {
                        return AdBlockResourceKind.Subdocument;
                    }
                    if (string.Equals(dest, "document", StringComparison.OrdinalIgnoreCase))
                    {
                        return AdBlockResourceKind.Document;
                    }
                }
            }
            catch { }

            // On HTTP origins Chromium may omit Sec-Fetch-Dest. Top-level navigations always fire
            // NavigationStarting first and update _lastRequestedUrl; iframe subdocuments do not.
            string? reqUrl = args.Request?.Uri;
            if (!string.IsNullOrEmpty(reqUrl) &&
                !string.IsNullOrEmpty(_lastRequestedUrl) &&
                !string.Equals(reqUrl, _lastRequestedUrl, StringComparison.OrdinalIgnoreCase))
            {
                return AdBlockResourceKind.Subdocument;
            }
            return AdBlockResourceKind.Document;
        }
        return args.ResourceContext switch
        {
            CoreWebView2WebResourceContext.Stylesheet => AdBlockResourceKind.Stylesheet,
            CoreWebView2WebResourceContext.Image => AdBlockResourceKind.Image,
            CoreWebView2WebResourceContext.Media => AdBlockResourceKind.Media,
            CoreWebView2WebResourceContext.Font => AdBlockResourceKind.Font,
            CoreWebView2WebResourceContext.Script => AdBlockResourceKind.Script,
            CoreWebView2WebResourceContext.XmlHttpRequest => AdBlockResourceKind.XmlHttpRequest,
            CoreWebView2WebResourceContext.Fetch => AdBlockResourceKind.XmlHttpRequest,
            CoreWebView2WebResourceContext.Ping => AdBlockResourceKind.Ping,
            CoreWebView2WebResourceContext.Websocket => AdBlockResourceKind.WebSocket,
            _ => AdBlockResourceKind.Other
        };
    }

    private void UpdateShieldBadgeCount()
    {
        if (_isDisposed || _retainedForDownloads) return;
        int total = _blockedCounter + _adBlockStats.TotalBlocked;
        if (total > 0)
        {
            UiMotion.SetVisible(ShieldBlockedBadge, true, MotionCue.Fade);
            ShieldBlockedCountText.Text = total > 999 ? "999+" : total.ToString(CultureInfo.InvariantCulture);
        }
        else
        {
            UiMotion.SetVisible(ShieldBlockedBadge, false, MotionCue.Fade);
        }
    }

    private bool TryInterceptTrackingNavigation(CoreWebView2NavigationStartingEventArgs args)
    {
        if (string.IsNullOrWhiteSpace(args.Uri)) return false;
        if (string.Equals(args.Uri, _lastTrackingCleanedUrl, StringComparison.Ordinal))
            return false;
        if (!AdBlockEngine.Instance.TryCleanTrackingUrl(args.Uri, out string cleaned, out int removed) || removed <= 0)
            return false;
        if (string.Equals(cleaned, args.Uri, StringComparison.Ordinal))
            return false;

        _lastTrackingCleanedUrl = cleaned;
        args.Cancel = true;
        DispatcherQueue?.TryEnqueue(() =>
        {
            if (!_isDisposed && TryCreateWebUri(cleaned, out Uri? cleanUri) && cleanUri != null)
            {
                NavigateTo(cleanUri);
                SetHubStatus($"已自动移除网址中的 {removed} 个跟踪参数");
            }
        });
        return true;
    }

    private void OnEnhancementNavigationStarting()
    {
        StopElementPickerTimer();
        StopCosmeticCountTimer();
        _adBlockStats.Reset();
        _lastReportedCosmeticCount = 0;
        _adBlockReloadHintPending = false;
        _readerModeActive = false;
        _readerArticleDetected = false;
        _webDarkRuntimeState = "off";
        UpdateShieldBadgeCount();
        RefreshEnhancementToolbarButtons();
    }

    private void OnEnhancementDocumentReady(CoreWebView2 core)
    {
        if (_isDisposed || !ReferenceEquals(core, _hookedCore) || IsBlankDocumentUrl(core.Source)) return;
        RefreshEnhancementToolbarButtons();
        _ = ApplyAdBlockCosmeticToPageAsync(core);
        _ = ApplyWebDarkToPageAsync(core);
        _ = ProbeReaderAvailabilityAsync(core);
        StartCosmeticCountTimer();
    }

    private async Task ApplyAdBlockCosmeticToPageAsync(CoreWebView2 core)
    {
        try
        {
            if (_isDisposed || !ReferenceEquals(core, _hookedCore) || IsBlankDocumentUrl(core.Source)) return;
            var engine = AdBlockEngine.Instance;
            bool active = engine.IsActiveForPage(core.Source);
            string css = active ? engine.GetCosmeticCssForHost(core.Source) : string.Empty;
            var payload = new
            {
                enabled = active,
                annoyances = active && engine.IsAnnoyancesEnabled,
                aggressive = active && engine.CurrentLevel == AdBlockLevel.Aggressive,
                css
            };
            string json = JsonSerializer.Serialize(payload);
            // Ensure runtime exists even if page loaded before AddScript registered
            string script = $"(function(){{ if(!globalThis.__stealthAdBlock){{{AdBlockRuntimeScript.Value}}} return globalThis.__stealthAdBlock?.configure({json}) ?? 0; }})()";
            string result = await core.ExecuteScriptAsync(script);
            if (_isDisposed || !ReferenceEquals(core, _hookedCore)) return;
            if (int.TryParse(result, out int hidden) && hidden > 0)
            {
                UpdateCosmeticCount(hidden);
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn("ApplyAdBlockCosmeticToPage failed: " + ex.GetType().Name);
        }
    }

    private void UpdateCosmeticCount(int hidden)
    {
        if (hidden <= _lastReportedCosmeticCount) return;
        int delta = hidden - _lastReportedCosmeticCount;
        _lastReportedCosmeticCount = hidden;
        _adBlockStats.SetCosmeticHidden(hidden);
        AdBlockEngine.Instance.RecordLifetimeBlock(AdBlockCategory.Ad, 0, cosmeticDelta: delta);
        UpdateShieldBadgeCount();
    }

    private void StartCosmeticCountTimer()
    {
        StopCosmeticCountTimer();
        if (!AdBlockEngine.Instance.IsCosmeticEnabled) return;
        _cosmeticCountTimer = DispatcherQueue.CreateTimer();
        _cosmeticCountTimer.Interval = TimeSpan.FromMilliseconds(900);
        _cosmeticCountTimer.IsRepeating = false;
        _cosmeticCountTimer.Tick += async (_, _) =>
        {
            if (_isDisposed || _hookedCore is not { } core || !_documentReady) return;
            try
            {
                string raw = await core.ExecuteScriptAsync("globalThis.__stealthAdBlock ? globalThis.__stealthAdBlock.getHiddenCount() : 0");
                if (int.TryParse(raw, out int count) && count > 0) UpdateCosmeticCount(count);
            }
            catch { }
        };
        _cosmeticCountTimer.Start();
    }

    private void StopCosmeticCountTimer()
    {
        if (_cosmeticCountTimer != null)
        {
            _cosmeticCountTimer.Stop();
            _cosmeticCountTimer = null;
        }
    }

    // --- Interactive Element Picker (Zapper) ---
    internal async Task StartElementPickerAsync()
    {
        if (_isDisposed || _hookedCore is not { } core || !_documentReady || IsBlankDocumentUrl(core.Source)) return;
        if (PrivacyFlyout.IsOpen) PrivacyFlyout.Hide();
        if (MoreActionsFlyout.IsOpen) MoreActionsFlyout.Hide();
        if (_readerModeActive) await ToggleReaderModeAsync();

        try
        {
            string script = $"(function(){{ if(!globalThis.__stealthAdBlock){{{AdBlockRuntimeScript.Value}}} return globalThis.__stealthAdBlock.startPicker(); }})()";
            string res = await core.ExecuteScriptAsync(script);
            if (res != "true") return;
            StartElementPickerTimer(core);
        }
        catch (Exception ex)
        {
            AppLog.Warn("StartElementPicker failed: " + ex.GetType().Name);
        }
    }

    private void StartElementPickerTimer(CoreWebView2 core)
    {
        StopElementPickerTimer();
        _pickerPollTimer = DispatcherQueue.CreateTimer();
        _pickerPollTimer.Interval = TimeSpan.FromMilliseconds(160);
        _pickerPollTimer.IsRepeating = true;
        _pickerPollTimer.Tick += async (_, _) =>
        {
            if (_isDisposed || !ReferenceEquals(core, _hookedCore))
            {
                StopElementPickerTimer();
                return;
            }
            try
            {
                string raw = await core.ExecuteScriptAsync("globalThis.__stealthAdBlock ? globalThis.__stealthAdBlock.pollPicker() : {state:'idle',rule:''}");
                using var doc = JsonDocument.Parse(raw);
                string state = doc.RootElement.TryGetProperty("state", out var sProp) ? sProp.GetString() ?? "idle" : "idle";
                if (state == "active") return;
                StopElementPickerTimer();
                if (state == "picked")
                {
                    string rule = doc.RootElement.TryGetProperty("rule", out var rProp) ? rProp.GetString() ?? string.Empty : string.Empty;
                    if (!string.IsNullOrWhiteSpace(rule))
                    {
                        AdBlockEngine.Instance.AddCustomRule(rule);
                        UpdateCosmeticCount(_lastReportedCosmeticCount + 1);
                        ShowDownloadToast("\uE73E", "已永久屏蔽所选元素", $"已保存规则：{rule}");
                        _ = ApplyAdBlockCosmeticToPageAsync(core);
                    }
                }
            }
            catch
            {
                StopElementPickerTimer();
            }
        };
        _pickerPollTimer.Start();
    }

    private void StopElementPickerTimer()
    {
        if (_pickerPollTimer != null)
        {
            _pickerPollTimer.Stop();
            _pickerPollTimer = null;
        }
    }

    // --- Smart Force Dark Mode ---
    private bool IsAppDarkThemeActive() =>
        ActualTheme == ElementTheme.Dark ||
        string.Equals(SettingsService.Instance.Data.AppTheme, "Dark", StringComparison.OrdinalIgnoreCase);

    internal async Task ApplyWebDarkToPageAsync(CoreWebView2 core)
    {
        try
        {
            if (_isDisposed || !ReferenceEquals(core, _hookedCore) || IsBlankDocumentUrl(core.Source)) return;
            var resolved = WebDarkModeService.Resolve(SettingsService.Instance.Data, core.Source, IsAppDarkThemeActive());
            var payload = new
            {
                enabled = resolved.Enabled,
                force = resolved.Force,
                style = resolved.Style,
                brightness = resolved.Brightness,
                contrast = resolved.Contrast,
                warmth = resolved.Warmth
            };
            string json = JsonSerializer.Serialize(payload);
            string script = $"(function(){{ if(!globalThis.__stealthForceDark){{{ForceDarkRuntimeScript.Value}}} return globalThis.__stealthForceDark.configure({json}); }})()";
            string raw = await core.ExecuteScriptAsync(script);
            if (_isDisposed || !ReferenceEquals(core, _hookedCore)) return;
            using var doc = JsonDocument.Parse(raw);
            _webDarkRuntimeState = doc.RootElement.TryGetProperty("state", out var st) ? st.GetString() ?? "off" : "off";
            RefreshWebDarkToolbarIcon();
        }
        catch (Exception ex)
        {
            AppLog.Warn("ApplyWebDarkToPage failed: " + ex.GetType().Name);
        }
    }

    internal async Task ToggleSiteForceDarkShortcutAsync()
    {
        if (_isDisposed || _hookedCore is not { } core || !_documentReady || IsBlankDocumentUrl(core.Source)) return;
        var cfg = SettingsService.Instance.Data;
        var current = WebDarkModeService.Resolve(cfg, core.Source, IsAppDarkThemeActive());
        SiteDarkOverride next = current.Enabled ? SiteDarkOverride.Exclude : SiteDarkOverride.Force;
        WebDarkModeService.SetSiteOverride(cfg, core.Source, next);
        _ = SettingsService.Instance.QueuePreferences();
        await ApplyWebDarkToPageAsync(core);
        string msg = next == SiteDarkOverride.Force ? "已为此站点开启强力暗色适配" : "已为此站点暂停暗色适配（保持原色）";
        SetHubStatus(msg);
    }

    // --- Immersive Reader Mode ---
    private async Task ProbeReaderAvailabilityAsync(CoreWebView2 core)
    {
        try
        {
            if (_isDisposed || !ReferenceEquals(core, _hookedCore) || IsBlankDocumentUrl(core.Source)) return;
            string script = $"(function(){{ if(!globalThis.__stealthReader){{{ReaderRuntimeScript.Value}}} return globalThis.__stealthReader.probe(); }})()";
            string raw = await core.ExecuteScriptAsync(script);
            if (_isDisposed || !ReferenceEquals(core, _hookedCore)) return;
            using var doc = JsonDocument.Parse(raw);
            _readerArticleDetected = doc.RootElement.TryGetProperty("readable", out var rProp) && rProp.GetBoolean();
            _readerModeActive = doc.RootElement.TryGetProperty("active", out var aProp) && aProp.GetBoolean();
            RefreshEnhancementToolbarButtons();
        }
        catch { }
    }

    internal async Task<bool> ToggleReaderModeAsync()
    {
        if (_isDisposed || _hookedCore is not { } core || !_documentReady || IsBlankDocumentUrl(core.Source))
            return false;

        try
        {
            // Check actual active state inside page (user might have pressed Esc inside Shadow DOM)
            string check = await core.ExecuteScriptAsync("globalThis.__stealthReader ? globalThis.__stealthReader.isActive() : false");
            bool currentlyOpen = check == "true";

            if (currentlyOpen)
            {
                string rawExit = await core.ExecuteScriptAsync("globalThis.__stealthReader.exit()");
                TryPersistReaderSettingsFromJson(rawExit);
                _readerModeActive = false;
                RefreshEnhancementToolbarButtons();
                return false;
            }

            var cfg = SettingsService.Instance.Data;
            var opts = new
            {
                theme = cfg.ReaderTheme,
                appDark = IsAppDarkThemeActive(),
                fontFamily = cfg.ReaderFontFamily,
                fontSize = cfg.ReaderFontSize,
                lineHeight = cfg.ReaderLineHeight,
                maxWidth = cfg.ReaderMaxWidth
            };
            string optsJson = JsonSerializer.Serialize(opts);
            string script = $"(function(){{ if(!globalThis.__stealthReader){{{ReaderRuntimeScript.Value}}} return globalThis.__stealthReader.enter({optsJson}); }})()";
            string raw = await core.ExecuteScriptAsync(script);
            using var doc = JsonDocument.Parse(raw);
            bool ok = doc.RootElement.TryGetProperty("ok", out var okProp) && okProp.GetBoolean();
            if (!ok)
            {
                string reason = doc.RootElement.TryGetProperty("reason", out var rProp) ? rProp.GetString() ?? "当前页面无法提取正文。" : "当前页面无法提取正文。";
                ShowDownloadToast("\uE736", "无法进入阅读模式", reason);
                _readerModeActive = false;
                RefreshEnhancementToolbarButtons();
                return false;
            }
            _readerModeActive = true;
            RefreshEnhancementToolbarButtons();
            return true;
        }
        catch (Exception ex)
        {
            AppLog.Warn("ToggleReaderMode failed: " + ex.GetType().Name);
            return false;
        }
    }

    private static void TryPersistReaderSettingsFromJson(string? rawJson)
    {
        if (string.IsNullOrWhiteSpace(rawJson)) return;
        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            if (!doc.RootElement.TryGetProperty("settings", out var s) || s.ValueKind != JsonValueKind.Object) return;
            var cfg = SettingsService.Instance.Data;
            if (s.TryGetProperty("theme", out var th) && th.GetString() is { } tStr) cfg.ReaderTheme = tStr;
            if (s.TryGetProperty("fontFamily", out var ff) && ff.GetString() is { } fStr) cfg.ReaderFontFamily = fStr;
            if (s.TryGetProperty("fontSize", out var fs) && fs.TryGetInt32(out int size)) cfg.ReaderFontSize = Math.Clamp(size, 14, 28);
            if (s.TryGetProperty("lineHeight", out var lh) && lh.TryGetDouble(out double lineH)) cfg.ReaderLineHeight = Math.Clamp(lineH, 1.4, 2.2);
            if (s.TryGetProperty("maxWidth", out var mw) && mw.TryGetInt32(out int maxW)) cfg.ReaderMaxWidth = Math.Clamp(maxW, 580, 980);
            _ = SettingsService.Instance.QueuePreferences();
        }
        catch { }
    }

    // --- Toolbar & Flyout UI Sync ---
    private void RefreshEnhancementToolbarButtons()
    {
        if (_isDisposed) return;
        bool webPage = StartSurface.Visibility != Visibility.Visible && _documentReady && _hookedCore != null && !IsBlankDocumentUrl(_hookedCore.Source);

        if (ReaderModeBtn != null)
        {
            ReaderModeBtn.Visibility = webPage ? Visibility.Visible : Visibility.Collapsed;
            bool highlight = _readerModeActive || _readerArticleDetected;
            ReaderModeIcon.Foreground = ResolveAccentOrPrimaryBrush(highlight);
            ToolTipService.SetToolTip(ReaderModeBtn, _readerModeActive ? "退出阅读模式 (F9 / Esc)" : (_readerArticleDetected ? "进入阅读模式 · 已识别正文 (F9)" : "阅读模式 (F9)"));
        }

        if (WebDarkBtn != null)
        {
            WebDarkBtn.Visibility = webPage ? Visibility.Visible : Visibility.Collapsed;
            RefreshWebDarkToolbarIcon();
        }
    }

    private void RefreshWebDarkToolbarIcon()
    {
        if (_isDisposed || WebDarkIcon == null) return;
        bool lit = _webDarkRuntimeState == "on";
        WebDarkIcon.Foreground = ResolveAccentOrPrimaryBrush(lit);
        string tip = _webDarkRuntimeState switch
        {
            "on" => "网页暗色适配：已生效 (Ctrl+Shift+D)",
            "native-dark" => "网页暗色适配：网页原生深色 (Ctrl+Shift+D)",
            _ => "网页暗色适配 (Ctrl+Shift+D)"
        };
        ToolTipService.SetToolTip(WebDarkBtn, tip);
    }

    private Brush? ResolveAccentOrPrimaryBrush(bool accent)
    {
        bool isDark = ActualTheme == ElementTheme.Dark;
        return CloudSyncDetailsDialog.ResolveThemeBrush(isDark, accent ? "StealthBrandBrush" : "TextFillColorSecondaryBrush");
    }

    private async void ReaderModeBtn_Click(object sender, RoutedEventArgs e)
    {
        if (MoreActionsFlyout.IsOpen) MoreActionsFlyout.Hide();
        await ToggleReaderModeAsync();
    }

    private async void MenuWebDark_Click(object sender, RoutedEventArgs e)
    {
        if (MoreActionsFlyout.IsOpen) MoreActionsFlyout.Hide();
        await ToggleSiteForceDarkShortcutAsync();
    }

    private async void MenuElementPicker_Click(object sender, RoutedEventArgs e) => await StartElementPickerAsync();

    // --- Web Dark Mode Flyout Handlers ---
    private void WebDarkFlyout_Opening(object? sender, object e)
    {
        if (_isDisposed) return;
        CancelInitialAddressFocus();
        if (WebDarkFlyoutContent == null)
        {
            _updatingWebDarkUi = true;
            try { FindName(nameof(WebDarkFlyoutContent)); }
            finally { _updatingWebDarkUi = false; }
        }
        SyncWebDarkFlyoutUi();
    }

    private void SyncWebDarkFlyoutUi()
    {
        if (WebDarkFlyoutContent == null) return;
        _updatingWebDarkUi = true;
        try
        {
            var cfg = SettingsService.Instance.Data;
            string currentUrl = GetCurrentDocumentUrl();
            var resolved = WebDarkModeService.Resolve(cfg, currentUrl, IsAppDarkThemeActive());

            WebDarkStatusBadgeText.Text = _webDarkRuntimeState switch
            {
                "on" => "暗色已生效",
                "native-dark" => "原生暗色网页",
                _ => "未启用"
            };
            WebDarkGlobalPolicyCombo.SelectedIndex = WebDarkModeService.ParsePolicy(cfg.WebDarkMode) switch
            {
                WebDarkModePolicy.Always => 1,
                WebDarkModePolicy.Off => 2,
                _ => 0
            };
            WebDarkSiteScopeCombo.SelectedIndex = resolved.SiteOverride switch
            {
                SiteDarkOverride.Force => 1,
                SiteDarkOverride.Exclude => 2,
                _ => 0
            };
            WebDarkStyleCombo.SelectedIndex = cfg.WebDarkStyle == "Warm" ? 1 : 0;
            WebDarkBrightnessSlider.Value = cfg.WebDarkBrightness;
            WebDarkContrastSlider.Value = cfg.WebDarkContrast;
            WebDarkWarmthSlider.Value = cfg.WebDarkWarmth;
            WebDarkBrightnessVal.Text = $"{cfg.WebDarkBrightness}%";
            WebDarkContrastVal.Text = $"{cfg.WebDarkContrast}%";
            WebDarkWarmthVal.Text = $"{cfg.WebDarkWarmth}%";
        }
        finally
        {
            _updatingWebDarkUi = false;
        }
    }

    private async void WebDarkOption_Changed(object sender, object e)
    {
        if (_updatingWebDarkUi || _isDisposed || WebDarkFlyoutContent == null ||
            WebDarkGlobalPolicyCombo == null || WebDarkSiteScopeCombo == null ||
            WebDarkStyleCombo == null || WebDarkBrightnessSlider == null ||
            WebDarkContrastSlider == null || WebDarkWarmthSlider == null ||
            WebDarkBrightnessVal == null || WebDarkContrastVal == null || WebDarkWarmthVal == null)
            return;
        var cfg = SettingsService.Instance.Data;
        cfg.WebDarkMode = WebDarkGlobalPolicyCombo.SelectedIndex switch
        {
            1 => "Always",
            2 => "Off",
            _ => "FollowAppDark"
        };
        SiteDarkOverride siteOv = WebDarkSiteScopeCombo.SelectedIndex switch
        {
            1 => SiteDarkOverride.Force,
            2 => SiteDarkOverride.Exclude,
            _ => SiteDarkOverride.Auto
        };
        WebDarkModeService.SetSiteOverride(cfg, GetCurrentDocumentUrl(), siteOv);
        cfg.WebDarkStyle = WebDarkStyleCombo.SelectedIndex == 1 ? "Warm" : "Smart";
        cfg.WebDarkBrightness = (int)Math.Round(WebDarkBrightnessSlider.Value);
        cfg.WebDarkContrast = (int)Math.Round(WebDarkContrastSlider.Value);
        cfg.WebDarkWarmth = (int)Math.Round(WebDarkWarmthSlider.Value);

        WebDarkBrightnessVal.Text = $"{cfg.WebDarkBrightness}%";
        WebDarkContrastVal.Text = $"{cfg.WebDarkContrast}%";
        WebDarkWarmthVal.Text = $"{cfg.WebDarkWarmth}%";

        _ = SettingsService.Instance.QueuePreferences();
        if (_hookedCore is { } core && _documentReady)
        {
            await ApplyWebDarkToPageAsync(core);
            SyncWebDarkFlyoutUi();
        }
        RefreshAllTabsEnhancements();
    }

    private async void WebDarkReset_Click(object sender, RoutedEventArgs e)
    {
        var cfg = SettingsService.Instance.Data;
        cfg.WebDarkBrightness = 96;
        cfg.WebDarkContrast = 100;
        cfg.WebDarkWarmth = 0;
        cfg.WebDarkStyle = "Smart";
        _ = SettingsService.Instance.QueuePreferences();
        SyncWebDarkFlyoutUi();
        if (_hookedCore is { } core && _documentReady)
            await ApplyWebDarkToPageAsync(core);
        RefreshAllTabsEnhancements();
    }

    // --- Privacy Shield Flyout: Epic Ad Blocker Card Sync & Handlers ---
    private void RefreshAdBlockShieldUi()
    {
        if (_isDisposed || AdBlockHubCard == null) return;
        _isUpdatingToggles = true;
        try
        {
            var cfg = SettingsService.Instance.Data;
            var engine = AdBlockEngine.Instance;
            string currentUrl = GetCurrentDocumentUrl();
            string? host = AdBlockEngine.ExtractHost(currentUrl);
            bool hasSite = host != null;
            bool allowlisted = hasSite && engine.IsHostAllowlisted(host);
            bool globalOn = engine.CurrentLevel != AdBlockLevel.Off;

            SiteAdBlockToggle.IsEnabled = globalOn && hasSite;
            SiteAdBlockToggle.IsOn = globalOn && !allowlisted;

            int tabTotal = _adBlockStats.TotalBlocked;
            AdBlockHubBadgeText.Text = !globalOn ? "已关闭" : (allowlisted ? "本站已暂停" : $"已拦截 {tabTotal}");
            AdBlockHubSummaryText.Text = !globalOn
                ? "全局广告拦截已关闭，可在下方重新开启。"
                : allowlisted
                    ? $"已暂停对 {host} 的广告与元素拦截。"
                    : $"网络 {_adBlockStats.NetworkBlocked} · 元素 {_adBlockStats.CosmeticHidden} · 省 {CloudSyncDetailsDialog.FormatBytes(_adBlockStats.EstimatedBytesSaved)}";

            AdBlockLevelCombo.SelectedIndex = engine.CurrentLevel switch
            {
                AdBlockLevel.Aggressive => 1,
                AdBlockLevel.Off => 2,
                _ => 0
            };

            AdBlockPickerBtn.IsEnabled = hasSite && _documentReady && globalOn && !allowlisted;
            if (AdBlockReloadHintBar != null)
                AdBlockReloadHintBar.Visibility = _adBlockReloadHintPending && hasSite && _documentReady ? Visibility.Visible : Visibility.Collapsed;

            // Populate blocked domain breakdown
            AdBlockBlockedDomainsList.Children.Clear();
            var domains = _adBlockStats.GetTopBlockedDomains(10);
            if (domains.Count == 0)
            {
                AdBlockBlockedDomainsList.Children.Add(new TextBlock
                {
                    Text = "本页暂未拦截到广告或追踪请求。",
                    FontSize = 11.5,
                    Foreground = CloudSyncDetailsDialog.ResolveThemeBrush(ActualTheme == ElementTheme.Dark, "TextFillColorSecondaryBrush")
                });
            }
            else
            {
                foreach (var (dHost, count) in domains)
                {
                    var row = new Grid { ColumnSpacing = 8 };
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                    row.Children.Add(new TextBlock { Text = dHost, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis });
                    var cText = new TextBlock { Text = $"{count} 次", FontSize = 11.5, Foreground = CloudSyncDetailsDialog.ResolveThemeBrush(ActualTheme == ElementTheme.Dark, "StealthBrandBrush") };
                    Grid.SetColumn(cText, 1);
                    row.Children.Add(cText);
                    AdBlockBlockedDomainsList.Children.Add(row);
                }
            }
        }
        finally
        {
            _isUpdatingToggles = false;
        }
    }

    private void SiteAdBlockToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_isUpdatingToggles || _isDisposed) return;
        string? host = AdBlockEngine.ExtractHost(GetCurrentDocumentUrl());
        string? norm = AdBlockEngine.NormalizeHost(host);
        if (norm == null) return;

        var cfg = SettingsService.Instance.Data;
        cfg.AdBlockAllowlistHosts ??= [];
        if (SiteAdBlockToggle.IsOn)
            cfg.AdBlockAllowlistHosts.RemoveAll(h => string.Equals(h, norm, StringComparison.OrdinalIgnoreCase));
        else if (!cfg.AdBlockAllowlistHosts.Any(h => string.Equals(h, norm, StringComparison.OrdinalIgnoreCase)))
            cfg.AdBlockAllowlistHosts.Add(norm);

        _ = SettingsService.Instance.QueuePreferences();
        AdBlockEngine.Instance.ReloadFromSettings();
        _adBlockReloadHintPending = true;
        RefreshAdBlockShieldUi();
        if (_hookedCore is { } core && _documentReady)
            _ = ApplyAdBlockCosmeticToPageAsync(core);
    }

    private void AdBlockLevelCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isUpdatingToggles || _isDisposed || AdBlockLevelCombo == null) return;
        var cfg = SettingsService.Instance.Data;
        switch (AdBlockLevelCombo.SelectedIndex)
        {
            case 1:
                cfg.AdBlockEnabled = true;
                cfg.AdBlockLevel = "Aggressive";
                break;
            case 2:
                cfg.AdBlockEnabled = false;
                cfg.AdBlockLevel = "Off";
                break;
            default:
                cfg.AdBlockEnabled = true;
                cfg.AdBlockLevel = "Standard";
                break;
        }
        _ = SettingsService.Instance.QueuePreferences();
        AdBlockEngine.Instance.ReloadFromSettings();
        _adBlockReloadHintPending = true;
        RefreshAllTabsEnhancements();
    }

    private void AdBlockReloadSite_Click(object sender, RoutedEventArgs e)
    {
        _adBlockReloadHintPending = false;
        if (AdBlockReloadHintBar != null) AdBlockReloadHintBar.Visibility = Visibility.Collapsed;
        if (PrivacyFlyout.IsOpen) PrivacyFlyout.Hide();
        if (_hookedCore is { } core && _documentReady)
            core.Reload();
    }

    private async void AdBlockPickerBtn_Click(object sender, RoutedEventArgs e) => await StartElementPickerAsync();

    private async void AdBlockRulesBtn_Click(object sender, RoutedEventArgs e)
    {
        if (XamlRoot == null) return;
        if (PrivacyFlyout.IsOpen) PrivacyFlyout.Hide();
        await AdBlockRulesDialog.ShowAsync(XamlRoot);
    }
}

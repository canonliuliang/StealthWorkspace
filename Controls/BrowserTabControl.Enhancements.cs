using System;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.Web.WebView2.Core;
using StealthWorkspace.Services;
using StealthWorkspace.Services.BrowserDarkMode;

namespace StealthWorkspace.Controls;

/// <summary>
/// Integrates Smart Force Dark Mode and Immersive Reader Mode into each browser tab
/// with zero subresource interception overhead and lazy background-tab updates.
/// </summary>
public sealed partial class BrowserTabControl
{
    private static readonly Lazy<string> ForceDarkRuntimeScript = new(() => ReadEmbeddedScript("StealthWorkspace.Assets.BrowserForceDark.js"));
    private static readonly Lazy<string> ReaderRuntimeScript = new(() => ReadEmbeddedScript("StealthWorkspace.Assets.BrowserReaderMode.js"));

    private bool _enhancementsScriptsRegistered;
    private bool _readerModeActive;
    private bool _readerArticleDetected;
    private string _webDarkRuntimeState = "off"; // "off" | "on" | "native-dark"
    private bool _updatingWebDarkUi;
    private bool _enhancementsDirty;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _readerProbeTimer;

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
                tab.RefreshWebDarkToolbarIcon();
                if (tab._hookedCore is { } core && tab._documentReady)
                {
                    // Avoid waking or executing JS in hidden/suspended background tabs; apply lazily when selected.
                    if (!tab._isSelected)
                    {
                        tab._enhancementsDirty = true;
                        return;
                    }
                    tab._enhancementsDirty = false;
                    _ = tab.ApplyWebDarkToPageAsync(core);
                }
            });
        }
    }

    internal void FlushDeferredEnhancementsIfDirty()
    {
        if (_isDisposed || !_enhancementsDirty) return;
        _enhancementsDirty = false;
        if (_hookedCore is { } core && _documentReady)
            _ = ApplyWebDarkToPageAsync(core);
    }

    private void AttachWebEnhancements(CoreWebView2 core)
    {
        try
        {
            if (!_enhancementsScriptsRegistered)
            {
                _enhancementsScriptsRegistered = true;
                // Only pre-register Force Dark early script when dark mode is potentially active.
                var cfg = SettingsService.Instance.Data;
                if (WebDarkModeService.ParsePolicy(cfg.WebDarkMode) != WebDarkModePolicy.Off ||
                    (cfg.WebDarkForcedHosts?.Count ?? 0) > 0)
                {
                    _ = RegisterEarlyEnhancementScriptsAsync(core);
                }
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn("AttachWebEnhancements failed: " + ex.GetType().Name);
        }
    }

    private void DetachWebEnhancements(CoreWebView2 core)
    {
        StopReaderProbeTimer();
        _enhancementsScriptsRegistered = false;
        _readerModeActive = false;
        _readerArticleDetected = false;
        _webDarkRuntimeState = "off";
        _enhancementsDirty = false;
    }

    private async Task RegisterEarlyEnhancementScriptsAsync(CoreWebView2 core)
    {
        try
        {
            if (_isDisposed || !ReferenceEquals(core, _hookedCore)) return;
            await core.AddScriptToExecuteOnDocumentCreatedAsync(ForceDarkRuntimeScript.Value);
        }
        catch (Exception ex)
        {
            AppLog.Warn("RegisterEarlyEnhancementScripts failed: " + ex.GetType().Name);
        }
    }

    private void UpdateShieldBadgeCount()
    {
        if (_isDisposed || _retainedForDownloads) return;
        if (_blockedCounter > 0)
        {
            UiMotion.SetVisible(ShieldBlockedBadge, true, MotionCue.Fade);
            ShieldBlockedCountText.Text = _blockedCounter > 999 ? "999+" : _blockedCounter.ToString(CultureInfo.InvariantCulture);
        }
        else
        {
            UiMotion.SetVisible(ShieldBlockedBadge, false, MotionCue.Fade);
        }
    }

    private void OnEnhancementNavigationStarting()
    {
        StopReaderProbeTimer();
        _readerModeActive = false;
        _readerArticleDetected = false;
        _webDarkRuntimeState = "off";
        _enhancementsDirty = false;
        RefreshEnhancementToolbarButtons();
    }

    private void OnEnhancementDocumentReady(CoreWebView2 core)
    {
        if (_isDisposed || !ReferenceEquals(core, _hookedCore) || IsBlankDocumentUrl(core.Source)) return;
        RefreshEnhancementToolbarButtons();
        _ = ApplyWebDarkToPageAsync(core);
        ScheduleReaderAvailabilityProbe(core);
    }

    private void ScheduleReaderAvailabilityProbe(CoreWebView2 core)
    {
        StopReaderProbeTimer();
        // Defer non-critical article readability probe slightly so initial paint and input stay 100% responsive.
        _readerProbeTimer = DispatcherQueue.CreateTimer();
        _readerProbeTimer.Interval = TimeSpan.FromMilliseconds(180);
        _readerProbeTimer.IsRepeating = false;
        _readerProbeTimer.Tick += (_, _) =>
        {
            StopReaderProbeTimer();
            if (!_isDisposed && ReferenceEquals(core, _hookedCore) && _documentReady)
                _ = ProbeReaderAvailabilityAsync(core);
        };
        _readerProbeTimer.Start();
    }

    private void StopReaderProbeTimer()
    {
        if (_readerProbeTimer != null)
        {
            _readerProbeTimer.Stop();
            _readerProbeTimer = null;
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

            // Fast path: if Force Dark is off and never activated on this document, skip JS injection completely.
            if (!resolved.Enabled && _webDarkRuntimeState == "off")
            {
                RefreshWebDarkToolbarIcon();
                return;
            }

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
    private const string ArticleReaderWorld = "StealthWorkspace.ArticleReader";

    private bool IsCurrentReaderDocument(CoreWebView2 core, ulong documentId) =>
        CanAccessDownloads && _documentReady && ReferenceEquals(core, _hookedCore) && documentId == _imageDocumentId;

    private async Task ProbeReaderAvailabilityAsync(CoreWebView2 core)
    {
        try
        {
            if (_isDisposed || !ReferenceEquals(core, _hookedCore) || IsBlankDocumentUrl(core.Source)) return;
            ulong document = _imageDocumentId;
            int context = await IsolatedContextAsync(core, ArticleReaderWorld);
            if (!IsCurrentReaderDocument(core, document)) return;
            string script = $"(function(){{ if(!globalThis.__stealthReader){{{ReaderRuntimeScript.Value}}} return globalThis.__stealthReader.probe(); }})()";
            string raw = await EvaluateWorldAsync(core, context, script);
            if (!IsCurrentReaderDocument(core, document)) return;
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
            ulong document = _imageDocumentId;
            int context = await IsolatedContextAsync(core, ArticleReaderWorld);
            bool Current() => IsCurrentReaderDocument(core, document) && IsForegroundTab;
            if (!Current()) return false;
            string check = await EvaluateWorldAsync(core, context, "globalThis.__stealthReader?.isActive() ?? false");
            if (!Current()) return false;
            bool currentlyOpen = check == "true";

            if (currentlyOpen)
            {
                string rawExit = await EvaluateWorldAsync(core, context, "globalThis.__stealthReader.exit()");
                if (!Current()) return false;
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
            string raw = await EvaluateWorldAsync(core, context, script);
            if (!Current()) return false;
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
        if (string.IsNullOrWhiteSpace(rawJson) || rawJson.Length > 1024) return;
        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            if (!doc.RootElement.TryGetProperty("settings", out var s) || s.ValueKind != JsonValueKind.Object) return;
            var cfg = SettingsService.Instance.Data;
            if (s.TryGetProperty("theme", out var th) && th.GetString() is "Auto" or "Dark" or "Light" or "Sepia" or "Dim")
                cfg.ReaderTheme = th.GetString()!;
            if (s.TryGetProperty("fontFamily", out var ff) && ff.GetString() is "Sans" or "Serif" or "Mono")
                cfg.ReaderFontFamily = ff.GetString()!;
            if (s.TryGetProperty("fontSize", out var fs) && fs.TryGetInt32(out int size)) cfg.ReaderFontSize = Math.Clamp(size, 14, 28);
            if (s.TryGetProperty("lineHeight", out var lh) && lh.TryGetDouble(out double lineH) && double.IsFinite(lineH)) cfg.ReaderLineHeight = Math.Clamp(lineH, 1.4, 2.2);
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
}

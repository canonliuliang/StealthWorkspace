using System;
using System.Linq;

namespace StealthWorkspace.Services.BrowserDarkMode;

public enum WebDarkModePolicy
{
    Off = 0,
    FollowAppDark = 1,
    Always = 2
}

public enum SiteDarkOverride
{
    Auto = 0,
    Force = 1,
    Exclude = 2
}

public sealed record WebDarkEffectiveConfig(
    bool Enabled,
    bool Force,
    string Style,
    int Brightness,
    int Contrast,
    int Warmth,
    SiteDarkOverride SiteOverride);

/// <summary>
/// Resolves global + per-site Web Force Dark Mode policy cleanly and deterministically.
/// </summary>
public static class WebDarkModeService
{
    public static string? ExtractHost(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)) return null;
        if (uri.Scheme is not ("http" or "https")) return null;
        return string.IsNullOrWhiteSpace(uri.Host) ? null : uri.Host;
    }

    public static string? NormalizeHost(string? host)
    {
        if (string.IsNullOrWhiteSpace(host)) return null;
        string h = host.Trim().TrimEnd('.').ToLowerInvariant();
        if (h.StartsWith("www.", StringComparison.Ordinal) && h.Length > 4)
            h = h[4..];
        return h.Length > 0 ? h : null;
    }

    public static WebDarkModePolicy ParsePolicy(string? mode) => mode?.Trim() switch
    {
        "Off" => WebDarkModePolicy.Off,
        "Always" => WebDarkModePolicy.Always,
        _ => WebDarkModePolicy.FollowAppDark
    };

    public static SiteDarkOverride GetSiteOverride(AppSettingsData settings, string? pageUrl)
    {
        string? host = ExtractHost(pageUrl);
        if (host == null) return SiteDarkOverride.Auto;
        string? norm = NormalizeHost(host);
        if (norm == null) return SiteDarkOverride.Auto;

        if (settings.WebDarkExcludedHosts != null &&
            settings.WebDarkExcludedHosts.Any(h => string.Equals(h, norm, StringComparison.OrdinalIgnoreCase)))
            return SiteDarkOverride.Exclude;
        if (settings.WebDarkForcedHosts != null &&
            settings.WebDarkForcedHosts.Any(h => string.Equals(h, norm, StringComparison.OrdinalIgnoreCase)))
            return SiteDarkOverride.Force;
        return SiteDarkOverride.Auto;
    }

    public static void SetSiteOverride(AppSettingsData settings, string? pageUrl, SiteDarkOverride siteOverride)
    {
        string? host = ExtractHost(pageUrl);
        string? norm = NormalizeHost(host);
        if (norm == null) return;

        settings.WebDarkExcludedHosts ??= [];
        settings.WebDarkForcedHosts ??= [];
        settings.WebDarkExcludedHosts.RemoveAll(h => string.Equals(h, norm, StringComparison.OrdinalIgnoreCase));
        settings.WebDarkForcedHosts.RemoveAll(h => string.Equals(h, norm, StringComparison.OrdinalIgnoreCase));

        if (siteOverride == SiteDarkOverride.Exclude)
            settings.WebDarkExcludedHosts.Add(norm);
        else if (siteOverride == SiteDarkOverride.Force)
            settings.WebDarkForcedHosts.Add(norm);
    }

    public static WebDarkEffectiveConfig Resolve(AppSettingsData settings, string? pageUrl, bool appIsDark)
    {
        SiteDarkOverride siteOverride = GetSiteOverride(settings, pageUrl);
        WebDarkModePolicy policy = ParsePolicy(settings.WebDarkMode);

        bool enabled;
        bool force = false;
        if (siteOverride == SiteDarkOverride.Exclude)
        {
            enabled = false;
        }
        else if (siteOverride == SiteDarkOverride.Force)
        {
            enabled = true;
            force = true;
        }
        else
        {
            enabled = policy switch
            {
                WebDarkModePolicy.Always => true,
                WebDarkModePolicy.FollowAppDark => appIsDark,
                _ => false
            };
        }

        return new WebDarkEffectiveConfig(
            Enabled: enabled,
            Force: force,
            Style: settings.WebDarkStyle == "Warm" ? "Warm" : "Smart",
            Brightness: Math.Clamp(settings.WebDarkBrightness, 70, 115),
            Contrast: Math.Clamp(settings.WebDarkContrast, 80, 125),
            Warmth: Math.Clamp(settings.WebDarkWarmth, 0, 40),
            SiteOverride: siteOverride);
    }
}

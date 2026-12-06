using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading.Tasks;
using StealthWorkspace.Pages;
using StealthWorkspace.Services.BrowserDarkMode;

namespace StealthWorkspace.Services;

internal static class VaultSlideshowAndPerfSelfTest
{
    internal static Task RunAsync(string testRoot, Action<bool, string, string> report)
    {
        // 1. Web Force Dark Mode policy resolution
        var cfg = new AppSettingsData { WebDarkMode = "FollowAppDark", WebDarkStyle = "Smart" };
        var r1 = WebDarkModeService.Resolve(cfg, "https://example.com/article", appIsDark: true);
        var r2 = WebDarkModeService.Resolve(cfg, "https://example.com/article", appIsDark: false);
        report(r1.Enabled && !r1.Force && !r2.Enabled, "WebDarkMode: FollowAppDark tracks app theme cleanly", "");

        WebDarkModeService.SetSiteOverride(cfg, "https://www.example.com/page", SiteDarkOverride.Exclude);
        var r3 = WebDarkModeService.Resolve(cfg, "https://example.com/other", appIsDark: true);
        report(!r3.Enabled && r3.SiteOverride == SiteDarkOverride.Exclude, "WebDarkMode: per-site Exclude overrides global Dark policy", "");

        cfg.WebDarkMode = "Off";
        WebDarkModeService.SetSiteOverride(cfg, "https://docs.example.org/guide", SiteDarkOverride.Force);
        var r4 = WebDarkModeService.Resolve(cfg, "https://docs.example.org/api", appIsDark: false);
        report(r4.Enabled && r4.Force && r4.SiteOverride == SiteDarkOverride.Force, "WebDarkMode: per-site Force overrides global Off policy", "");

        // 2. Slideshow Fisher-Yates shuffle completeness
        var deck = Enumerable.Range(0, 64).ToList();
        PlayerPage.FisherYatesShuffle(deck);
        bool validPerm = deck.Count == 64 && deck.Distinct().Count() == 64 && deck.Min() == 0 && deck.Max() == 63;
        report(validPerm, "VaultSlideshow: Fisher-Yates shuffle produces complete non-repeating permutation", "");

        // 3. Slideshow settings normalization & clamping
        var settings = SelfTest.OpenFixtureSettings(Path.Combine(testRoot, "slideshow-cfg"));
        settings.Data.VaultSlideshowIntervalSeconds = 0.2;
        settings.Normalize();
        bool clampedLow = Math.Abs(settings.Data.VaultSlideshowIntervalSeconds - 1.0) < 0.001;
        settings.Data.VaultSlideshowIntervalSeconds = 999.0;
        settings.Normalize();
        bool clampedHigh = Math.Abs(settings.Data.VaultSlideshowIntervalSeconds - 120.0) < 0.001;
        settings.Data.VaultSlideshowIntervalSeconds = double.NaN;
        settings.Normalize();
        bool clampedNan = Math.Abs(settings.Data.VaultSlideshowIntervalSeconds - 4.0) < 0.001;
        report(clampedLow && clampedHigh && clampedNan, "VaultSlideshow: interval settings clamp safely to 1..120s", "");

        // 4. VaultThumbnailCache LRU hit, eviction & cryptographic clear
        VaultThumbnailCache.Clear();
        // Test cache directly via VaultService.Instance when unlocked or standalone key ops
        byte[] samplePixels = new byte[64 * 64 * 4];
        RandomNumberGenerator.Fill(samplePixels);
        bool wasUnlocked = VaultService.Instance.IsUnlocked;
        if (wasUnlocked)
        {
            VaultThumbnailCache.Store("item-a:1024", "item-a", 64, 64, samplePixels);
            bool hit = VaultThumbnailCache.TryGetCopy("item-a:1024", out int w, out int h, out byte[]? copy) &&
                       w == 64 && h == 64 && copy != null && copy.AsSpan().SequenceEqual(samplePixels);
            if (copy != null) CryptographicOperations.ZeroMemory(copy);
            VaultThumbnailCache.RemoveByItemId("item-a");
            bool goneAfterRemove = !VaultThumbnailCache.TryGetCopy("item-a:1024", out _, out _, out _);
            VaultThumbnailCache.Store("item-b:2048", "item-b", 64, 64, samplePixels);
            VaultThumbnailCache.Clear();
            bool cleared = VaultThumbnailCache.CachedCount == 0 && VaultThumbnailCache.CachedBytes == 0;
            report(hit && goneAfterRemove && cleared, "VaultThumbnailCache: LRU copy, item removal & zeroing clear pass", "");
        }
        else
        {
            // Even when locked, Store must refuse caching plaintext pixels!
            VaultThumbnailCache.Store("locked-item:512", "locked-item", 64, 64, samplePixels);
            report(VaultThumbnailCache.CachedCount == 0, "VaultThumbnailCache: refuses storing pixels while vault is locked", "");
        }

        // 5. CryptoService + VaultMediaStream ArrayPool zero-LOH multi-chunk decryption integrity & speed
        string cryptoDir = Path.Combine(testRoot, "crypto-perf");
        Directory.CreateDirectory(cryptoDir);
        string plainPath = Path.Combine(cryptoDir, "sample.bin");
        string encPath = Path.Combine(cryptoDir, "sample.svault");
        byte[] masterKey = CryptoService.GenerateRandomBytes(CryptoService.KeySize);
        byte[] payload = new byte[2 * 1024 * 1024 + 37_123]; // ~2.03 MiB -> 3 chunks
        RandomNumberGenerator.Fill(payload);
        File.WriteAllBytes(plainPath, payload);
        CryptoService.EncryptFile(plainPath, encPath, masterKey);

        var sw = Stopwatch.StartNew();
        using (var stream = new VaultMediaStream(encPath, masterKey))
        {
            byte[] readBack = new byte[payload.Length];
            int total = 0;
            while (total < readBack.Length)
            {
                int n = stream.Read(readBack, total, Math.Min(65536, readBack.Length - total));
                if (n <= 0) break;
                total += n;
            }
            sw.Stop();
            bool exactMatch = total == payload.Length && readBack.AsSpan().SequenceEqual(payload);
            report(exactMatch, "VaultMediaStream: ArrayPool multi-chunk sequential decrypt matches byte-for-byte", $"{sw.ElapsedMilliseconds} ms for 2.03 MiB");
        }

        using (var mem = CryptoService.DecryptToMemoryStream(encPath, masterKey))
        {
            bool memMatch = mem.Length == payload.Length && mem.ToArray().AsSpan().SequenceEqual(payload);
            report(memMatch, "CryptoService: ArrayPool DecryptToMemoryStream matches byte-for-byte", "");
        }

        CryptographicOperations.ZeroMemory(masterKey);
        return Task.CompletedTask;
    }
}

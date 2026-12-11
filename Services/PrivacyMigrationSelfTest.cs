using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using StealthWorkspace.Models;

namespace StealthWorkspace.Services;

internal static class PrivacyMigrationSelfTest
{
    internal static async Task RunAsync(string testRoot, Action<bool, string, string> report)
    {
        string root = Path.Combine(testRoot, "private-catalog-upgrade");
        string media = Directory.CreateDirectory(Path.Combine(root, "MediaVault")).FullName;
        string catalog = Path.Combine(root, "system_catalog.dat");
        string settings = Path.Combine(root, "settings.dat");
        const string password = "HistoricalPrimary#2", secondPassword = "Old#86";
        const string url = "https://fixture.invalid/private-bookmark";
        byte[] bytes = RandomNumberGenerator.GetBytes(CryptoService.DefaultChunkSize + 1234);
        byte[] hash = SHA256.HashData(bytes);
        byte[] entropy = "StealthWorkspace.Preferences.v2"u8.ToArray();

        // Build the historical wire format directly. Neither a current vault writer nor
        // an installed workspace is involved in producing the migration input.
        (string Salt, string Verifier, VaultItem Item) HistoricalSpace(string secret, string name, bool decoy)
        {
            byte[] salt = RandomNumberGenerator.GetBytes(16);
            byte[] key = CryptoService.DeriveKey(secret, salt, CryptoService.LegacyIterations);
            var item = new VaultItem { OriginalFileName = name, StoredFileName = Guid.NewGuid().ToString("N") + ".svault",
                FileExtension = ".png", MediaType = "Image", FileSizeBytes = bytes.Length, IsDecoy = decoy };
            try
            {
                SelfTest.WriteLegacyV1File(Path.Combine(media, item.StoredFileName), bytes, key);
                return (Convert.ToHexString(salt), Convert.ToHexString(CryptoService.HashKey(key)), item);
            }
            finally { CryptographicOperations.ZeroMemory(key); }
        }
        void Check(bool ok, string name) => report(ok, "Privacy migration: " + name, "");
        byte[] Protect<T>(T value) => ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(value), null, DataProtectionScope.CurrentUser);
        bool MatchesMedia(VaultService vault, VaultItem expected)
        {
            if (vault.VisibleItems.Count != 1 || vault.VisibleItems[0].OriginalFileName != expected.OriginalFileName) return false;
            using var stream = vault.OpenDecryptedStream(vault.VisibleItems[0]);
            return hash.AsSpan().SequenceEqual(SHA256.HashData(stream));
        }
        void Open(VaultService vault, string secret)
        {
            using var result = vault.VerifyPassword(secret);
            if (!vault.ApplyUnlock(result, deferMediaUpgrade: true)) throw new InvalidDataException("Migration fixture unlock failed: " + result.Status);
        }
        using (var source = new MemoryStream(new byte[65]))
        using (var limited = new BackupReadStream(source, 64))
        {
            bool stopped = false;
            try { await limited.CopyToAsync(Stream.Null); }
            catch (InvalidDataException) { stopped = true; }
            Check(stopped && limited.Position <= 64, "verified output stops when the actual inflated byte count crosses its limit");
        }
        try
        {
            VerifyCatalogCredentialUpgrade(testRoot, Check);
            var a = HistoricalSpace(password, "personal-fixture.png", false);
            var b = HistoricalSpace(secondPassword, "second-fixture.png", true);
            string singleRoot = Path.Combine(testRoot, "single-space-null-legacy-catalog");
            string singleMedia = Directory.CreateDirectory(Path.Combine(singleRoot, "MediaVault")).FullName;
            File.Copy(Path.Combine(media, a.Item.StoredFileName), Path.Combine(singleMedia, a.Item.StoredFileName));
            string singleCatalog = Path.Combine(singleRoot, "system_catalog.dat");
            File.WriteAllBytes(singleCatalog, Protect(new
            {
                Version = 2, RealSaltHex = a.Salt, RealHashHex = a.Verifier, Iterations = CryptoService.LegacyIterations,
                Items = new[] { a.Item }, DecoySaltHex = (string?)null, DecoyHashHex = (string?)null, DecoyItems = Array.Empty<VaultItem>()
            }));
            File.Copy(singleCatalog, singleCatalog + ".bak");
            var singleVault = new VaultService(singleRoot);
            Check(!singleVault.IsCorrupted && singleVault.HasVault && !singleVault.IsUnlocked, "a historical catalog with null secondary credentials opens at its password screen");
            Open(singleVault, password);
            Check(!singleVault.HasDecoyVault && MatchesMedia(singleVault, a.Item), "upgrading a single-space primary and fallback preserves the original password and media bytes");
            singleVault.Lock();
            var historical = new { Version = 2, RealSaltHex = a.Salt, RealHashHex = a.Verifier, Iterations = CryptoService.LegacyIterations,
                Items = new[] { a.Item }, DecoySaltHex = b.Salt, DecoyHashHex = b.Verifier, DecoyIterations = CryptoService.LegacyIterations,
                DecoyItems = new[] { b.Item } };
            File.WriteAllBytes(catalog, Protect(historical));
            File.Copy(catalog, catalog + ".bak");
            var folder = new BookmarkFolder(Guid.NewGuid().ToString("N"), "", "Private folder");
            var prefs = new AppSettingsData { BrowserFirstExperience = true, AppTheme = "Light", BookmarkFolders = [folder],
                Bookmarks = [new BookmarkItem { Title = "Historical bookmark", Url = url, FolderId = folder.Id }] };
            byte[] oldSettings = Protect(prefs);
            File.WriteAllBytes(settings, oldSettings);
            File.Copy(settings, settings + ".bak");
            var vault = new VaultService(root);
            var library = new SettingsService(root, null, vault);
            bool Enclosed(string path)
            {
                byte[] plain = ProtectedData.Unprotect(File.ReadAllBytes(path), null, DataProtectionScope.CurrentUser);
                try
                {
                    var envelope = JsonSerializer.Deserialize<VaultCatalog>(plain)!;
                    envelope.Validate();
                    string wire = Encoding.UTF8.GetString(plain);
                    return !new[] { "RealHashHex", "Decoy", a.Verifier, b.Verifier, a.Item.OriginalFileName, b.Item.StoredFileName, url }
                        .Any(value => wire.Contains(value, StringComparison.Ordinal));
                }
                finally { CryptographicOperations.ZeroMemory(plain); }
            }
            Check(!vault.IsUnlocked && !vault.HasDecoyVault && vault.VisibleItems.Count == 0 && library.Data.Bookmarks.Count == 0
                && library.Data.AppTheme == "Light" && Enclosed(catalog) && Enclosed(catalog + ".bak"),
                "both historical DPAPI catalogs become equal-sized password-protected slots before unlock");
            Open(vault, secondPassword);
            library.SetBookmarkWorkspace(true);
            var temporarySession = library.ActiveBookmarkSession;
            library.SetBookmarkWorkspace(false);
            Check(temporarySession is { Temporary: true } && ReferenceEquals(temporarySession, library.ActiveBookmarkSession),
                "late personal bookmark initialization preserves the current secondary workspace");
            Check(MatchesMedia(vault, b.Item) && library.CurrentBookmarks.Count == 0 && File.ReadAllBytes(settings).AsSpan().SequenceEqual(oldSettings),
                "opening the secondary space first preserves unread personal bookmarks");
            vault.StartMediaUpgrade();
            await vault.MediaUpgrade;
            vault.Lock();
            library.SetBookmarkWorkspace(null);
            library.SetBookmarkWorkspace(false);
            Check(library.ActiveBookmarkSession == null && library.CurrentBookmarks.Count == 0,
                "late personal bookmark initialization cannot publish into the lock screen");
            Open(vault, password);
            using (File.Open(catalog + ".bak", FileMode.Open, FileAccess.Read, FileShare.Read))
                library.SetBookmarkWorkspace(false);
            Check(File.ReadAllBytes(settings).AsSpan().SequenceEqual(oldSettings), "interrupted catalog publication retains the legacy bookmark source");
            vault.Lock();
            library.SetBookmarkWorkspace(null);
            vault = new VaultService(root);
            library = new SettingsService(root, null, vault);
            Open(vault, password);
            library.SetBookmarkWorkspace(false);
            Check(library.CurrentBookmarks.SingleOrDefault()?.Url == url && library.Data.BookmarkFolders.SingleOrDefault()?.Id == folder.Id,
                "restarted personal unlock imports the original bookmark and its folder");
            bool PublicPreferences(string path)
            {
                byte[] data = File.ReadAllBytes(path);
                byte[] plain = ProtectedData.Unprotect(data, entropy, DataProtectionScope.CurrentUser);
                try
                {
                    using var json = JsonDocument.Parse(plain);
                    if (json.RootElement.TryGetProperty("Bookmarks", out _) || json.RootElement.TryGetProperty("BookmarkFolders", out _)) return false;
                    try { ProtectedData.Unprotect(data, null, DataProtectionScope.CurrentUser); return false; }
                    catch (CryptographicException) { return true; }
                }
                finally { CryptographicOperations.ZeroMemory(plain); }
            }
            Check(PublicPreferences(settings) && PublicPreferences(settings + ".bak"), "both preference generations exclude private fields and use application entropy");
            vault.StartMediaUpgrade();
            await vault.MediaUpgrade;
            Check(new[] { a.Item, b.Item }.All(i => CryptoService.ReadHeader(Path.Combine(media, i.StoredFileName)).Format == VaultFileFormat.V2)
                && MatchesMedia(vault, a.Item), "irregular multi-record V1 media in both spaces upgrades to V2 with the original SHA-256");
            // Restore a stale settings fallback next to the already-upgraded primary.
            File.WriteAllBytes(settings + ".bak", oldSettings);
            var mixedPreferences = new SettingsService(root, null, vault);
            mixedPreferences.SetBookmarkWorkspace(false);
            Check(PublicPreferences(settings + ".bak") && mixedPreferences.CurrentBookmarks.Count == 1,
                "an older settings fallback is sanitized without duplicating or replacing the current private library");
            string backup = Path.Combine(testRoot, "upgraded-library.swbackup");
            await vault.CreateBackupAsync(backup);
            vault.Lock();
            library.SetBookmarkWorkspace(null);
            Check(library.CurrentBookmarks.Count == 0 && library.Data.BookmarkFolders.Count == 0, "relocking drops personal library collections");
            // Model loss of the primary generation after bookmarks have left settings.dat.
            string fallbackRoot = Path.Combine(testRoot, "upgraded-fallback");
            Directory.CreateDirectory(Path.Combine(fallbackRoot, "MediaVault"));
            foreach (var item in new[] { a.Item, b.Item })
                File.Copy(Path.Combine(media, item.StoredFileName), Path.Combine(fallbackRoot, "MediaVault", item.StoredFileName));
            File.Copy(catalog + ".bak", Path.Combine(fallbackRoot, "system_catalog.dat.bak"));
            var fallback = new VaultService(fallbackRoot);
            Open(fallback, password);
            Check(fallback.PrivateBookmarks().Items.SingleOrDefault()?.Url == url, "the independent fallback catalog retains migrated bookmarks");
            fallback.Lock();
            string restoredRoot = Path.Combine(testRoot, "upgraded-restored");
            var restored = new VaultService(restoredRoot);
            await restored.RestoreBackupAsync(backup);
            Open(restored, password);
            var restoredSettings = new SettingsService(restoredRoot, null, restored);
            restoredSettings.SetBookmarkWorkspace(false);
            Check(MatchesMedia(restored, a.Item) && restoredSettings.CurrentBookmarks.SingleOrDefault()?.Url == url,
                "restored backup reopens personal files and bookmarks with the original password");
            restored.Lock();
            restoredSettings.SetBookmarkWorkspace(null);
            Open(restored, secondPassword);
            restoredSettings.SetBookmarkWorkspace(true);
            Check(MatchesMedia(restored, b.Item) && restoredSettings.CurrentBookmarks.Count == 0,
                "restored backup reopens only secondary files with the original secondary password");
            restored.Lock();
            // A batch's fallback must be its predecessor, never a partially imported catalog.
            string batchRoot = Path.Combine(testRoot, "batch-publication");
            var batchVault = new VaultService(batchRoot);
            await batchVault.InitializeVaultAsync(password);
            string batchIndex = Path.Combine(batchRoot, "system_catalog.dat");
            byte[] beforeBatch = File.ReadAllBytes(batchIndex);
            var files = Enumerable.Range(0, 4).Select(i => Path.Combine(testRoot, $"batch-source-{i}.txt")).ToArray();
            foreach (var path in files) File.WriteAllText(path, Path.GetFileName(path));
            var imported = await batchVault.ImportBatchAsync(files, false, null, default);
            Check(imported.Imported == files.Length && imported.Failures.Count == 0 && files.All(File.Exists) &&
                File.ReadAllBytes(batchIndex + ".bak").AsSpan().SequenceEqual(beforeBatch), "four files publish in a single catalog generation");
            using (var json = JsonDocument.Parse(ProtectedData.Unprotect(File.ReadAllBytes(batchIndex), null, DataProtectionScope.CurrentUser)))
            {
                var slots = json.RootElement.GetProperty("Slots");
                Check(slots.GetArrayLength() == 2 && slots[0].GetProperty("Body").GetBytesFromBase64().Length ==
                    slots[1].GetProperty("Body").GetBytesFromBase64().Length, "a single-password vault has two equally padded slots");
            }
            batchVault.Lock();
            // Seed a known threshold using the historical DPAPI record, then verify reopening.
            var previousThrottle = new { Failures = 5, Until = DateTime.UtcNow.AddSeconds(30) };
            File.WriteAllBytes(Path.Combine(restoredRoot, "unlock-state.dat"), ProtectedData.Protect(
                JsonSerializer.SerializeToUtf8Bytes(previousThrottle), "StealthWorkspace.Unlock.v1"u8.ToArray(), DataProtectionScope.CurrentUser));
            using var locked = new VaultService(restoredRoot).VerifyPassword(password);
            Check(locked.Status == VaultUnlockStatus.LockedOut && locked.RetryAfterSeconds > 0, "failed attempts and cooldown survive reopening the vault");
        }
        catch (Exception ex) { report(false, "Privacy migration fixture", ex.ToString()); }
    }

    private static void VerifyCatalogCredentialUpgrade(string testRoot, Action<bool, string> check)
    {
        string root = Directory.CreateDirectory(Path.Combine(testRoot, "credential-upgrade")).FullName;
        string path = Path.Combine(root, "system_catalog.dat"), backup = path + ".bak";
        const string secret = "Synthetic-Archive#2";
        byte[] salt = RandomNumberGenerator.GetBytes(16);
        byte[] key = CryptoService.DeriveKey(secret, salt, CryptoService.LegacyIterations);
        void Save(string target, VaultCatalog envelope) => File.WriteAllBytes(target, ProtectedData.Protect(
            JsonSerializer.SerializeToUtf8Bytes(envelope), null, DataProtectionScope.CurrentUser));
        VaultCatalog Read(string target) => JsonSerializer.Deserialize<VaultCatalog>(ProtectedData.Unprotect(
            File.ReadAllBytes(target), null, DataProtectionScope.CurrentUser))!;
        try
        {
            string oldVerifier = VaultCatalog.Credential(key, false);
            var old = new VaultConfig { RealSaltHex = Convert.ToHexString(salt), RealHashHex = oldVerifier,
                Iterations = CryptoService.LegacyIterations, WebsiteAccountIdentity = Guid.NewGuid().ToString("N") };
            VaultCatalog Generation(string title)
            {
                old.Bookmarks = [new BookmarkItem { Title = title, Url = "https://history.fixture.invalid/" }];
                return VaultCatalog.Pack(old, old.WebsiteAccountIdentity);
            }
            var primary = Generation("primary");
            var previous = Generation("previous");
            Save(path, primary);
            Save(backup, previous);
            byte[] before = File.ReadAllBytes(path), fallbackBefore = File.ReadAllBytes(backup);
            var service = new VaultService(root);
            using (File.Open(backup, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var proof = service.VerifyPassword(secret))
                check(service.ApplyUnlock(proof) && File.ReadAllBytes(path).SequenceEqual(before) &&
                    File.ReadAllBytes(backup).SequenceEqual(fallbackBefore), "unavailable fallback defers credential upgrade without replacing either generation");
            service.Lock();
            // State left immediately after the backup-first commit, before the primary rename.
            Save(backup, previous.UpgradePrimaryCredential(key));
            service = new VaultService(root);
            using (var proof = service.VerifyPassword(secret)) check(service.ApplyUnlock(proof), "mixed-generation upgrade resumes with the real primary password");
            var latest = Read(path);
            var fallback = Read(backup);
            check(latest.Slots[0].UsesKeyCredential && fallback.Slots[0].UsesKeyCredential &&
                !latest.Matches(0, oldVerifier) && !fallback.Matches(0, oldVerifier) &&
                latest.OpenWithKey(0, key).Bookmarks.Single().Title == "primary" &&
                fallback.OpenWithKey(0, key).Bookmarks.Single().Title == "previous",
                "both generations reject the historical verifier and retain their independent bookmark contents");
            service.Lock();
            Save(path, latest with { Version = 999 });
            var newer = new VaultService(root);
            using var refused = newer.VerifyPassword(secret);
            check(newer.IsCorrupted && !newer.IsUnlocked && newer.VisibleItems.Count == 0 && !newer.ApplyUnlock(refused),
                "unrecognized catalog format stays locked without opening an older fallback");
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }
}

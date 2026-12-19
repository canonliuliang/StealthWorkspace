using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace StealthWorkspace.Services.CloudSync;

internal static class CloudSyncSelfTest
{
    private static async Task CheckResetCloudProfileAsync(string root, Action<bool, string, string> report)
    {
        const string password = "SyntheticReset#2026";
        string primary = Path.Combine(root, CloudSyncProfileStore.FileName);
        var vault = new VaultService(root);
        await vault.InitializeVaultAsync(password);
        string oldIdentity = vault.GetWebsiteAccountIdentity();
        var store = new CloudSyncProfileStore(vault, root);
        var service = new CloudSyncService(vault, null, root);
        var original = new CloudSyncPersistedProfile
        {
            LocalVaultIdentity = oldIdentity,
            Config = new() { ServerUrl = "http://127.0.0.1:1", Email = "original@example.invalid", AccessToken = "synthetic-session" }
        };
        byte[] historical = JsonSerializer.SerializeToUtf8Bytes(new { SchemaVersion = 2, original.Config });
        byte[] sealedHistorical = ProtectedData.Protect(historical, "StealthWorkspace.CloudSync.Profile.v2"u8.ToArray(),
            DataProtectionScope.CurrentUser);
        CryptographicOperations.ZeroMemory(historical);
        await File.WriteAllBytesAsync(primary, sealedHistorical);
        var unbound = service.LoadProfile();
        report(!unbound.Config.IsSignedIn && unbound.Config.Email.Length == 0,
            "CloudSync: historical local logins without an owner binding require fresh account authentication", "");
        store.Save(original);
        store.Save(original);
        byte[] saved = await File.ReadAllBytesAsync(primary);
        bool hadBoth = File.Exists(primary + ".bak") && service.LoadProfile().Config.IsSignedIn;
        await vault.ResetVaultAsync(password);
        report(hadBoth && !File.Exists(primary) && !File.Exists(primary + ".bak"),
            "CloudSync: authorized reset erases both local generations of the signed-in cloud profile", "");

        var replacement = new VaultService(root);
        await replacement.InitializeVaultAsync("ReplacementVault#2026");
        var next = new CloudSyncService(replacement, null, root);
        await File.WriteAllBytesAsync(primary, saved);
        var hidden = next.LoadProfile();
        bool denied = false;
        if (!hidden.Config.IsSignedIn)
        {
            try { _ = await next.GetOverviewAsync(); }
            catch (InvalidOperationException) { denied = true; }
        }
        report(!hidden.Config.IsSignedIn && hidden.Config.Email == "" && denied,
            "CloudSync: a replacement vault ignores a retained profile from the previous owner", "");

        var replacementStore = new CloudSyncProfileStore(replacement, root);
        var newProfile = new CloudSyncPersistedProfile
        {
            LocalVaultIdentity = replacement.GetWebsiteAccountIdentity(),
            Config = new() { Email = "replacement@example.invalid", AccessToken = "replacement-session" }
        };
        replacementStore.Save(newProfile);
        bool lateWriteRejected = false, lateClearRejected = false;
        try { store.Save(original); } catch (OperationCanceledException) { lateWriteRejected = true; }
        try { store.Clear(oldIdentity); } catch (OperationCanceledException) { lateClearRejected = true; }
        report(lateWriteRejected && lateClearRejected && next.LoadProfile().Config.Email == newProfile.Config.Email,
            "CloudSync: late callbacks from the old vault cannot replace or clear the new cloud login", "");
    }

    internal static async Task RunAsync(string root, Action<bool, string, string> report)
    {
        void Check(bool ok, string name, string detail = "")
        {
            report(ok, "CloudSync: " + name, detail);
            if (!ok) throw new InvalidOperationException($"CloudSync test failed: {name} ({detail})");
        }

        string syncRoot = Path.Combine(root, "stealth-cloud-sync");
        Directory.CreateDirectory(syncRoot);
        Check(new CloudSyncConfig().EffectiveServerUrl == "https://sync.stealthworkspace.win" &&
            CloudSyncConfig.IsOfficialService(CloudSyncConfig.AccountCenterUrl) &&
            !CloudSyncConfig.IsOfficialService("https://sync.stealthworkspace.win.example.invalid") &&
            !CloudSyncConfig.IsOfficialService("https://updates.stealthworkspace.win") &&
            AppUpdateService.DefaultFeedUrl == "https://updates.stealthworkspace.win/v1/updates/latest.json",
            "account tokens and sync endpoints remain isolated from the dedicated desktop update domain");
        foreach (string server in new[] {CloudSyncConfig.LegacyServerUrl,"https://test.example.invalid/prefix"})
        {
            var saved = new CloudSyncConfig { ServerUrl=server, Email="test@example.invalid", AccessToken="synthetic" };
            var restored = JsonSerializer.Deserialize<CloudSyncConfig>(JsonSerializer.Serialize(saved))!;
            Check(restored.IsSignedIn && restored.EffectiveServerUrl == server && !CloudSyncConfig.IsOfficialService(server),
                "a saved legacy or private server stays bound to its own credentials");
            Check(restored.Display().SignInServer == (server == CloudSyncConfig.LegacyServerUrl ? CloudSyncConfig.DefaultServerUrl : server)
                && restored.EffectiveServerUrl == server && restored.AccessToken == "synthetic",
                "only the new sign-in challenge switches from the previous official origin, never an existing token or private host");
        }
        var noLimitMetadata = JsonSerializer.Deserialize<CloudSyncStorageUsage>("""{"TotalBytes":41}""")!;
        var accountQuota = JsonSerializer.Deserialize<CloudSyncStorageUsage>("""{"TotalBytes":41,"LimitBytes":100000000}""")!;
        Check(noLimitMetadata.LimitBytes == null && accountQuota.LimitBytes == 100000000 && accountQuota.TotalBytes == 41,
            "account storage distinguishes legacy missing quotas from the decimal 100 MB default");
        Check(CloudSyncService.UserMessage(new HttpRequestException(null,null,HttpStatusCode.InsufficientStorage)).Contains("云空间不足"),
            "quota rejection is not reported as a network failure");
        var missingOriginProfile = JsonSerializer.Deserialize<CloudSyncConfig>(
            """{"Email":"test@example.invalid","AccessToken":"synthetic"}""")!;
        bool rejectedMissingOrigin = false;
        try { using var invalidClient = new StealthCloudApiClient(missingOriginProfile); }
        catch (InvalidOperationException) { rejectedMissingOrigin = true; }
        Check(!missingOriginProfile.IsSignedIn && rejectedMissingOrigin, "a login without an origin cannot send its bearer token to the new service");
        await CheckResetCloudProfileAsync(Path.Combine(syncRoot, "reset-profile"), report);
#if DEBUG || CORE_VALIDATION
        await AccountIntegration.RunAsync(syncRoot, Check);
#endif

        // 1. Zero-knowledge dual derivation & AEAD frame integrity
        byte[] testMaster = CryptoService.GenerateRandomBytes(CryptoService.KeySize);
        string authHex = CloudSyncCrypto.DeriveAuthHashHex(testMaster, "Alice@Example.com");
        byte[] syncKey = CloudSyncCrypto.DeriveSyncKey(testMaster, "alice@example.com");
        byte[] otherKey = CloudSyncCrypto.DeriveSyncKey(testMaster, "bob@example.com");
        Check(authHex.Length == 64 && !string.Equals(authHex, Convert.ToHexString(syncKey), StringComparison.OrdinalIgnoreCase),
            "HKDF separates AuthHash and SyncKey cleanly");

        var sampleManifest = new CloudSyncManifest(1, 1, "vault-1", DateTime.UtcNow, "dev-a", "PC-A", new string('A', 64), 123, true, []);
        byte[] sealedM = CloudSyncCrypto.SealManifest(sampleManifest, syncKey);
        var openedM = CloudSyncCrypto.OpenManifest(sealedM, syncKey);
        Check(openedM.Revision == 1 && openedM.VaultIdentity == "vault-1", "manifest AEAD V2 round-trip");

        var validBlob = new CloudSyncBlobEntry("fixture.svault", CryptoService.HeaderSizeV2, new string('B', 64));
        foreach (var invalid in new[] {
            sampleManifest with { Blobs = [validBlob, validBlob with { Name = "FIXTURE.svault" }] },
            sampleManifest with { Blobs = [validBlob with { Name = "NUL.svault" }] },
            sampleManifest with { Blobs = [validBlob with { Length = 0 }] },
            sampleManifest with { IncludesMedia = false, Blobs = [validBlob] } })
        {
            bool refused = false;
            try { _ = CloudSyncCrypto.OpenManifest(CloudSyncCrypto.SealManifest(invalid, syncKey), syncKey); }
            catch (InvalidDataException) { refused = true; }
            Check(refused, "authenticated manifest rejects inconsistent entry " + invalid.Blobs[0].Name + "/" + invalid.Blobs.Count + "/" + invalid.IncludesMedia);
        }

        bool wrongKeyRejected = false;
        try { _ = CloudSyncCrypto.OpenManifest(sealedM, otherKey); }
        catch (InvalidDataException) { wrongKeyRejected = true; }
        Check(wrongKeyRejected, "wrong SyncKey rejected");

        byte[] tampered = (byte[])sealedM.Clone();
        tampered[^1] ^= 0x5A;
        bool tamperRejected = false;
        try { _ = CloudSyncCrypto.OpenManifest(tampered, syncKey); }
        catch (InvalidDataException) { tamperRejected = true; }
        Check(tamperRejected, "tampered ciphertext rejected");

        // 2. Full Stealth Cloud Account Protocol (Register, Zero-Knowledge check, Fresh Restore, Two-Way Merge, Password Rotation)
        await using var cloudServer = new LoopbackCloudSyncServer();
        const string email = "tester@stealth.example";
        const string masterPwd = "MasterVault#2026";
        const string rotatedPwd = "RotatedMaster#2027";

        string dirA = Path.Combine(syncRoot, "device-a");
        string dirB = Path.Combine(syncRoot, "device-b");
        string dirC = Path.Combine(syncRoot, "device-c");
        string srcDir = Path.Combine(syncRoot, "sources");
        Directory.CreateDirectory(srcDir);

        byte[] payload1 = Encoding.UTF8.GetBytes("CLOUD_SECRET_MEDIA_ONE_" + new string('X', 4096));
        byte[] payloadA2 = Encoding.UTF8.GetBytes("CLOUD_DEVICE_A_MEDIA_" + new string('Y', 2048));
        byte[] payloadB2 = Encoding.UTF8.GetBytes("CLOUD_DEVICE_B_MEDIA_" + new string('Z', 3072));
        string file1 = Path.Combine(srcDir, "m1.bin");
        string fileA2 = Path.Combine(srcDir, "a2.bin");
        string fileB2 = Path.Combine(srcDir, "b2.bin");
        await File.WriteAllBytesAsync(file1, payload1);
        await File.WriteAllBytesAsync(fileA2, payloadA2);
        await File.WriteAllBytesAsync(fileB2, payloadB2);

        // Device A initializes local vault, adds bookmark + media, registers with ONLY email
        var vaultA = new VaultService(dirA);
        await vaultA.InitializeVaultAsync(masterPwd);
        string identityA = vaultA.GetWebsiteAccountIdentity();
        var settingsA = new SettingsService(dirA, null, vaultA);
        settingsA.SetBookmarkWorkspace(false);
        Check(settingsA.AddBookmark("Private Alpha", "https://alpha.stealth.example/secret"), "device A bookmark added");
        Check(await vaultA.ImportFileAsync(file1, shredOriginal: false) != null, "device A media 1 imported");

        var syncA = new CloudSyncService(vaultA, settingsA, dirA);
        var regPush = await syncA.RegisterAndSyncAsync(email, cloudServer.BaseUrl);
        Check(regPush.Revision == 1 && regPush.UploadedBlobs == 1, "device A registered with email only and pushed revision #1");

        // Verify ZERO master password or plaintext ever touched the cloud server
        bool leakedPlaintext = cloudServer.SawMasterPassword(masterPwd) || cloudServer.Objects.Values.Any(bytes =>
        {
            string text = Encoding.Latin1.GetString(bytes);
            return text.Contains("alpha.stealth.example", StringComparison.OrdinalIgnoreCase) ||
                   text.Contains("Private Alpha", StringComparison.Ordinal) ||
                   text.Contains("CLOUD_SECRET_MEDIA_ONE", StringComparison.Ordinal);
        });
        Check(!leakedPlaintext, "cloud server never receives master password or plaintext data");

        // Wrong password rejected on Device B login/restore
        var vaultWrong = new VaultService(Path.Combine(syncRoot, "device-wrong"));
        var syncWrong = new CloudSyncService(vaultWrong, null, Path.Combine(syncRoot, "device-wrong"));
        bool wrongLoginRejected = false;
        try { await syncWrong.LoginAndRestoreNewDeviceAsync(email, "WrongMaster#9999", cloudServer.BaseUrl); }
        catch (UnauthorizedAccessException) { wrongLoginRejected = true; }
        Check(wrongLoginRejected, "new device login rejects wrong master password");

        // Device B restores from cloud using ONLY email + original master password
        var vaultB = new VaultService(dirB);
        var settingsB = new SettingsService(dirB, null, vaultB);
        var syncB = new CloudSyncService(vaultB, settingsB, dirB);
        var restoreB = await syncB.LoginAndRestoreNewDeviceAsync(email, masterPwd, cloudServer.BaseUrl);
        Check(restoreB.Revision == 1 && restoreB.DownloadedBlobs == 1, "fresh device B restored revision #1 with email + master password");

        Check(vaultB.HasVault && !vaultB.IsUnlocked && vaultB.VisibleItems.Count == 0,
            "cloud restore commits ciphertext and leaves the workspace locked until a fresh password verification");
        var hidden = syncB.LoadProfile();
        bool denied = false;
        try { _ = await syncB.GetOverviewAsync(); } catch (InvalidOperationException) { denied = true; }
        Check(denied && !hidden.Config.IsSignedIn && hidden.Config.Email.Length == 0 && hidden.State.History.Count == 0,
            "restored locked workspace with a live cloud bearer exposes no account data or device overview");
        using (var verifyB = await vaultB.VerifyPasswordAsync(masterPwd))
            Check(vaultB.ApplyUnlock(verifyB), "device B unlocked restored vault with original master password");
        string identityB = vaultB.GetWebsiteAccountIdentity();
        Check(identityB != identityA, "cloud recovery assigns a distinct local browser profile");
        settingsB.SetBookmarkWorkspace(false);
        Check(settingsB.CurrentBookmarks.Any(b => b.Url.Contains("alpha.stealth.example", StringComparison.OrdinalIgnoreCase)),
            "device B received encrypted bookmarks");
        Check(vaultB.VisibleItems.Count == 1 && (await ReadDecryptedBytesAsync(vaultB, vaultB.VisibleItems[0])).SequenceEqual(payload1),
            "device B decrypted media 1 matches original bytes");

        Check(!syncB.LoadProfile().Config.SyncEnabled, "legacy restore also requires explicit consent for new uploads");
        await syncB.ConfirmScopeAsync(true,true,default);
        // Immediate no-op sync on Device B
        var noopB = await syncB.SyncAsync(CloudSyncMode.SmartMerge);
        Check(noopB.Direction == "noop" && noopB.UploadedBlobs == 0 && noopB.DownloadedBlobs == 0,
            "device B immediate re-sync is a clean no-op");

        // Offline two-way concurrent edits on BOTH Device A and Device B
        Check(settingsA.AddBookmark("Alpha Two", "https://a2.stealth.example/"), "device A offline bookmark");
        Check(await vaultA.ImportFileAsync(fileA2, shredOriginal: false) != null, "device A offline media");
        var pushA2 = await syncA.SyncAsync(CloudSyncMode.SmartMerge);
        Check(pushA2.Revision == 2 && pushA2.UploadedBlobs == 1, "device A incremental push uploaded only 1 new blob");

        Check(settingsB.AddBookmark("Beta Two", "https://b2.stealth.example/"), "device B offline bookmark");
        Check(await vaultB.ImportFileAsync(fileB2, shredOriginal: false) != null, "device B offline media");
        var mergeB = await syncB.SyncAsync(CloudSyncMode.SmartMerge);
        Check(mergeB.Direction == "merged" && mergeB.Revision == 3 && mergeB.DownloadedBlobs == 1 && mergeB.UploadedBlobs == 1,
            "device B two-way merge pulled A's new blob and pushed B's new blob as revision #3");
        Check(settingsB.CurrentBookmarks.Count == 3 && vaultB.VisibleItems.Count == 3,
            "device B retains all 3 bookmarks and 3 media items after two-way merge");
        Check(vaultB.GetWebsiteAccountIdentity() == identityB, "cloud merge retains the receiving device's browser identity");

        var pullA3 = await syncA.SyncAsync(CloudSyncMode.SmartMerge);
        Check(pullA3.Direction == "download" && pullA3.Revision == 3 && pullA3.DownloadedBlobs == 1 && pullA3.UploadedBlobs == 0,
            "device A pure pull fetched only B's new blob without bumping revision");
        Check(settingsA.CurrentBookmarks.Count == 3 && vaultA.VisibleItems.Count == 3,
            "device A has all 3 bookmarks and 3 media items after pull");

        // 3. Overview, storage stats, multi-device session listing, remote revocation & history persistence
        CloudSyncOverview overviewA = await syncA.GetOverviewAsync();
        Check(overviewA.Email == email && overviewA.Revision == 3 && overviewA.Storage == "d1",
            "overview reports account email, revision #3 and storage kind");
        Check(overviewA.Usage.BlobCount == 3 && overviewA.Usage.BlobBytes > 0 && overviewA.Usage.MetaBytes > 0 &&
              overviewA.Usage.TotalBytes == overviewA.Usage.BlobBytes + overviewA.Usage.MetaBytes,
            "overview reports exact cloud storage usage breakdown");
        Check(overviewA.Devices.Count == 2 && overviewA.Devices[0].IsCurrent && !overviewA.Devices[1].IsCurrent,
            "overview lists both active devices with current device first");

        // Remotely revoke Device B from Device A
        CloudSyncDeviceSession deviceBSession = overviewA.Devices.Single(d => !d.IsCurrent);
        bool revokedCurrent = await syncA.RevokeDeviceSessionAsync(deviceBSession.SessionId);
        Check(!revokedCurrent, "revoking other device reports revokedCurrent=false");

        bool deviceBRevokedOnOverview = false;
        try { _ = await syncB.GetOverviewAsync(); }
        catch (UnauthorizedAccessException) { deviceBRevokedOnOverview = true; }
        Check(deviceBRevokedOnOverview && syncB.LoadProfile().State.SessionRevoked,
            "remotely revoked device B immediately rejected with 401 and marked SessionRevoked");

        bool deviceBRevokedOnSync = false;
        try { _ = await syncB.SyncAsync(CloudSyncMode.SmartMerge); }
        catch (UnauthorizedAccessException) { deviceBRevokedOnSync = true; }
        Check(deviceBRevokedOnSync, "remotely revoked device B rejected on SyncAsync too");

        // Device B cleanly re-authenticates and clears SessionRevoked without losing local data
        var reloginB = await syncB.LoginAndSyncAsync(email, cloudServer.BaseUrl);
        Check(reloginB.Revision == 3 && !syncB.LoadProfile().State.SessionRevoked,
            "revoked device B cleanly re-authenticated and cleared SessionRevoked");

        // History persistence & cap check
        var persistedStateA = new CloudSyncService(vaultA, settingsA, dirA).LoadProfile().State;
        Check(persistedStateA.History.Count >= 3 && persistedStateA.History[0].Direction == "download" && persistedStateA.History[0].Revision == 3,
            "sync history persists across profile reloads in newest-first order");

        var capState = new CloudSyncState();
        for (int i = 1; i <= 25; i++)
        {
            capState.AddHistory(new CloudSyncHistoryEntry { TimestampUtc = DateTime.UtcNow.AddSeconds(i), Direction = "upload", Revision = i, Summary = $"rev {i}" });
        }
        capState.AddHistory(new CloudSyncHistoryEntry { TimestampUtc = DateTime.UtcNow.AddSeconds(26), Direction = "noop", Revision = 25, Summary = "noop 1" });
        capState.AddHistory(new CloudSyncHistoryEntry { TimestampUtc = DateTime.UtcNow.AddSeconds(27), Direction = "noop", Revision = 25, Summary = "noop 2" });
        Check(capState.History.Count == CloudSyncState.MaxHistoryEntries &&
              capState.History[0].Direction == "noop" &&
              capState.History[0].Summary == "noop 2" &&
              capState.History[1].Revision == 25,
            "sync history caps at 20 entries and coalesces consecutive identical no-op checks");

        // Master password rotation synced to cloud -> fresh Device C logs in with NEW password!
        byte[] oldMasterKey = vaultA.CopyUnlockedCloudKeyMaterial().MasterKeyCopy;
        try
        {
            await vaultA.ChangeMasterPasswordAsync(rotatedPwd, vaultA.VerifyPassword(masterPwd));
            await syncA.RotateCloudPasswordAsync(oldMasterKey);
            Check(vaultA.GetWebsiteAccountIdentity() == identityA, "cloud-linked password rotation retains the original browser profile");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(oldMasterKey);
        }

        var vaultC = new VaultService(dirC);
        var settingsC = new SettingsService(dirC, null, vaultC);
        var syncC = new CloudSyncService(vaultC, settingsC, dirC);
        var restoreC = await syncC.LoginAndRestoreNewDeviceAsync(email, rotatedPwd, cloudServer.BaseUrl);
        Check(restoreC.DownloadedBlobs == 3, "fresh device C restored all 3 re-encrypted media blobs after password rotation");
        using (var verifyC = await vaultC.VerifyPasswordAsync(rotatedPwd))
            Check(vaultC.ApplyUnlock(verifyC), "device C unlocked with rotated master password");
        settingsC.SetBookmarkWorkspace(false);
        Check(settingsC.CurrentBookmarks.Count == 3 && vaultC.VisibleItems.Count == 3,
            "device C has all 3 bookmarks and 3 media items after password rotation");
        var itemBOnC = vaultC.VisibleItems.Single(i => i.FileSizeBytes == payloadB2.Length);
        Check((await ReadDecryptedBytesAsync(vaultC, itemBOnC)).SequenceEqual(payloadB2),
            "device C decrypts re-encrypted merged media accurately");

        // Fresh Device D joins after password rotation -> Device A revokes all other devices in one click
        string dirD = Path.Combine(syncRoot, "device-d");
        var vaultD = new VaultService(dirD);
        var syncD = new CloudSyncService(vaultD, null, dirD);
        _ = await syncD.LoginAndRestoreNewDeviceAsync(email, rotatedPwd, cloudServer.BaseUrl);
        CloudSyncOverview beforeRevokeAll = await syncA.GetOverviewAsync();
        Check(beforeRevokeAll.Devices.Count == 3, "overview lists all 3 active devices (A, C, D) after password rotation");

        int revokedOthers = await syncA.RevokeOtherDeviceSessionsAsync();
        Check(revokedOthers == 2, "revoke-others revoked exactly 2 other devices");
        CloudSyncOverview afterRevokeAll = await syncA.GetOverviewAsync();
        Check(afterRevokeAll.Devices.Count == 1 && afterRevokeAll.Devices[0].IsCurrent,
            "only current device A remains active after revoke-others");

        bool deviceCKicked = false;
        try { _ = await syncC.GetOverviewAsync(); }
        catch (UnauthorizedAccessException) { deviceCKicked = true; }
        Check(deviceCKicked, "device C rejected after revoke-others");

        syncA.ClearHistory();
        Check(syncA.LoadProfile().State.History.Count == 0, "ClearHistory empties persisted history cleanly");

        var snap = await vaultA.CaptureCloudSyncSnapshotAsync(true, default);
        string validationRoot = Path.Combine(syncRoot, "snapshot-validation");
        string staging = Path.Combine(syncRoot, "snapshot-stage");
        Directory.CreateDirectory(staging);
        var restoring = new VaultService(validationRoot);
        foreach (var blob in snap.Blobs) File.Copy(snap.BlobPaths[blob.Name], Path.Combine(staging, blob.Name));
        bool incomplete = false;
        try { await restoring.RestoreFromCloudSyncAsync(snap.Catalog, staging, snap.Blobs.Skip(1).ToList(), default); }
        catch (InvalidDataException) { incomplete = true; }
        Check(incomplete && !restoring.HasVault, "incomplete snapshot preserves the empty target catalog");
        var first = snap.Blobs[0];
        string existing = Path.Combine(restoring.GetMediaFolderPath(), first.Name);
        await File.WriteAllTextAsync(existing, "preserve existing synthetic media");
        bool conflict = false;
        try { await restoring.RestoreFromCloudSyncAsync(snap.Catalog, staging, snap.Blobs, default); }
        catch (InvalidDataException) { conflict = true; }
        Check(conflict && !restoring.HasVault && await File.ReadAllTextAsync(existing) == "preserve existing synthetic media",
            "same-name restore conflict preserves the original and refuses catalog publication");
        File.Copy(snap.BlobPaths[first.Name], existing, overwrite: true);
        var (resumed, _) = await restoring.RestoreFromCloudSyncAsync(snap.Catalog, staging, snap.Blobs, default);
        Check(resumed == snap.Blobs.Count && restoring.HasVault, "restore resumes only when existing ciphertext matches the manifest");

        syncA.UpdatePreferences(false, false);
        Check(await vaultA.ImportFileAsync(fileB2, false) != null, "bookmark-only sync has a local-only media item");
        Check(settingsA.AddBookmark("Metadata only", "https://metadata.stealth.example/"), "bookmark-only change prepared");
        var partial = await syncA.SyncAsync(CloudSyncMode.SmartMerge);
        var partialRoot = Path.Combine(syncRoot, "bookmark-only-restore");
        var partialVault = new VaultService(partialRoot);
        var partialSync = new CloudSyncService(partialVault, null, partialRoot);
        var recovered = await partialSync.LoginAndRestoreNewDeviceAsync(email, rotatedPwd, cloudServer.BaseUrl);
        Check(partial.UploadedBlobs == 0 && recovered.DownloadedBlobs == snap.Blobs.Count &&
            partialVault.ApplyUnlock(partialVault.VerifyPassword(rotatedPwd)) && partialVault.VisibleItems.Count == snap.Blobs.Count &&
            partialVault.PrivateBookmarks().Items.Any(item => item.Url == "https://metadata.stealth.example/"),
            "bookmark-only upload restores the last complete remote media set with the new bookmarks");
    }

    private static async Task<byte[]> ReadDecryptedBytesAsync(VaultService vault, Models.VaultItem item)
    {
        using var stream = vault.OpenDecryptedStream(item);
        using var ms = new MemoryStream();
        await stream.CopyToAsync(ms);
        return ms.ToArray();
    }

    private sealed class LoopbackCloudSyncServer : IAsyncDisposable
    {
        private sealed class UserRecord
        {
            public required string Id { get; init; }
            public required string Email { get; init; }
            public required string KdfSaltHex { get; set; }
            public required int KdfIterations { get; set; }
            public required string AuthHashHex { get; set; }
            public long Revision { get; set; }
            public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
        }

        private sealed class SessionRecord
        {
            public required string SessionId { get; init; }
            public required string UserId { get; init; }
            public required string DeviceId { get; init; }
            public required string DeviceName { get; init; }
            public string AppVersion { get; set; } = string.Empty;
            public required string Token { get; init; }
            public DateTime CreatedAtUtc { get; init; } = DateTime.UtcNow;
            public DateTime LastSeenAtUtc { get; set; } = DateTime.UtcNow;
            public DateTime ExpiresAtUtc { get; init; } = DateTime.UtcNow.AddDays(30);
        }

        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _acceptLoop;
        private readonly ConcurrentDictionary<string, UserRecord> _users = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, SessionRecord> _sessionsByToken = new(StringComparer.Ordinal);
        private readonly ConcurrentBag<string> _seenBodies = new();

        public string BaseUrl { get; }
        public ConcurrentDictionary<string, byte[]> Objects { get; } = new(StringComparer.OrdinalIgnoreCase);

        public LoopbackCloudSyncServer()
        {
            _listener.Start();
            int port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            BaseUrl = $"http://127.0.0.1:{port}";
            _acceptLoop = Task.Run(AcceptLoopAsync);
        }

        public bool SawMasterPassword(string pwd) => _seenBodies.Any(b => b.Contains(pwd, StringComparison.Ordinal));

        private async Task AcceptLoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient? client = null;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(_cts.Token);
                    _ = Task.Run(() => HandleClientAsync(client));
                }
                catch (OperationCanceledException) { client?.Dispose(); break; }
                catch (ObjectDisposedException) { client?.Dispose(); break; }
                catch { client?.Dispose(); }
            }
        }

        private async Task HandleClientAsync(TcpClient client)
        {
            using (client)
            using (NetworkStream stream = client.GetStream())
            {
                while (!_cts.IsCancellationRequested)
                {
                    var req = await ReadRequestAsync(stream, _cts.Token);
                    if (req == null) break;
                    var (method, path, headers, body) = req.Value;
                    string cleanPath = path.Split('?')[0];
                    if (cleanPath.StartsWith("/v1/auth/", StringComparison.Ordinal))
                        _seenBodies.Add(Encoding.UTF8.GetString(body));

                    if (cleanPath == "/health" && method == "GET")
                    {
                        await WriteJsonAsync(stream, 200, new { ok = true, service = "stealth-cloud-sync", storage = "d1", maxBlobBytes = 26214400 });
                        continue;
                    }

                    if (cleanPath == "/v1/auth/kdf" && method == "POST")
                    {
                        using var doc = JsonDocument.Parse(body);
                        string email = doc.RootElement.GetProperty("email").GetString()!.Trim().ToLowerInvariant();
                        if (_users.TryGetValue(email, out var u))
                            await WriteJsonAsync(stream, 200, new { ok = true, kdfSaltHex = u.KdfSaltHex, kdfIterations = u.KdfIterations });
                        else
                            await WriteJsonAsync(stream, 200, new { ok = true, kdfSaltHex = new string('0', 32), kdfIterations = 600000 });
                        continue;
                    }

                    if (cleanPath == "/v1/auth/register" && method == "POST")
                    {
                        using var doc = JsonDocument.Parse(body);
                        string email = doc.RootElement.GetProperty("email").GetString()!.Trim().ToLowerInvariant();
                        string salt = doc.RootElement.GetProperty("kdfSaltHex").GetString()!;
                        int iters = doc.RootElement.GetProperty("kdfIterations").GetInt32();
                        string authHash = doc.RootElement.GetProperty("authHashHex").GetString()!;
                        var user = new UserRecord { Id = Guid.NewGuid().ToString("N"), Email = email, KdfSaltHex = salt, KdfIterations = iters, AuthHashHex = authHash };
                        if (!_users.TryAdd(email, user))
                        {
                            await WriteJsonAsync(stream, 409, new { ok = false, error = "email exists" });
                            continue;
                        }
                        string deviceId = doc.RootElement.TryGetProperty("deviceId", out var didProp) ? didProp.GetString() ?? "unknown" : "unknown";
                        string deviceName = doc.RootElement.TryGetProperty("deviceName", out var dnameProp) ? dnameProp.GetString() ?? "Windows" : "Windows";
                        string appVer = doc.RootElement.TryGetProperty("appVersion", out var verProp) ? verProp.GetString() ?? "" : "";
                        string token = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
                        var session = new SessionRecord
                        {
                            SessionId = Guid.NewGuid().ToString("D"),
                            UserId = user.Id,
                            DeviceId = deviceId,
                            DeviceName = deviceName,
                            AppVersion = appVer,
                            Token = token
                        };
                        _sessionsByToken[token] = session;
                        await WriteJsonAsync(stream, 201, new { ok = true, userId = user.Id, email, sessionId = session.SessionId, accessToken = token, expiresAtUtc = session.ExpiresAtUtc });
                        continue;
                    }

                    if (cleanPath == "/v1/auth/login" && method == "POST")
                    {
                        using var doc = JsonDocument.Parse(body);
                        string email = doc.RootElement.GetProperty("email").GetString()!.Trim().ToLowerInvariant();
                        string authHash = doc.RootElement.GetProperty("authHashHex").GetString()!;
                        if (!_users.TryGetValue(email, out var user) || !string.Equals(user.AuthHashHex, authHash, StringComparison.OrdinalIgnoreCase))
                        {
                            await WriteJsonAsync(stream, 401, new { ok = false, error = "invalid credentials" });
                            continue;
                        }
                        string deviceId = doc.RootElement.TryGetProperty("deviceId", out var didProp) ? didProp.GetString() ?? "unknown" : "unknown";
                        string deviceName = doc.RootElement.TryGetProperty("deviceName", out var dnameProp) ? dnameProp.GetString() ?? "Windows" : "Windows";
                        string appVer = doc.RootElement.TryGetProperty("appVersion", out var verProp) ? verProp.GetString() ?? "" : "";
                        foreach (var kv in _sessionsByToken.Where(kv => kv.Value.UserId == user.Id && kv.Value.DeviceId == deviceId).ToList())
                            _sessionsByToken.TryRemove(kv.Key, out _);
                        string token = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
                        var session = new SessionRecord
                        {
                            SessionId = Guid.NewGuid().ToString("D"),
                            UserId = user.Id,
                            DeviceId = deviceId,
                            DeviceName = deviceName,
                            AppVersion = appVer,
                            Token = token
                        };
                        _sessionsByToken[token] = session;
                        await WriteJsonAsync(stream, 200, new { ok = true, userId = user.Id, email, sessionId = session.SessionId, accessToken = token, expiresAtUtc = session.ExpiresAtUtc });
                        continue;
                    }

                    if (!headers.TryGetValue("authorization", out string? authHeader) ||
                        !authHeader.StartsWith("Bearer ", StringComparison.Ordinal) ||
                        !_sessionsByToken.TryGetValue(authHeader[7..].Trim(), out SessionRecord? currentSession))
                    {
                        await WriteJsonAsync(stream, 401, new { ok = false, error = "unauthorized" });
                        continue;
                    }
                    string userId = currentSession.UserId;
                    currentSession.LastSeenAtUtc = DateTime.UtcNow;
                    if (headers.TryGetValue("x-stealth-app-version", out string? hdrVer) && !string.IsNullOrWhiteSpace(hdrVer))
                        currentSession.AppVersion = hdrVer;

                    if (cleanPath == "/v1/auth/logout" && method == "POST")
                    {
                        _sessionsByToken.TryRemove(currentSession.Token, out _);
                        await WriteJsonAsync(stream, 200, new { ok = true });
                        continue;
                    }

                    if (cleanPath == "/v1/auth/sessions/revoke-others" && method == "POST")
                    {
                        int revoked = 0;
                        foreach (var kv in _sessionsByToken.Where(kv => kv.Value.UserId == userId && kv.Value.SessionId != currentSession.SessionId).ToList())
                        {
                            if (_sessionsByToken.TryRemove(kv.Key, out _)) revoked++;
                        }
                        await WriteJsonAsync(stream, 200, new { ok = true, revokedCount = revoked });
                        continue;
                    }

                    if (cleanPath.StartsWith("/v1/auth/sessions/", StringComparison.Ordinal) && method == "DELETE")
                    {
                        string targetId = Uri.UnescapeDataString(cleanPath["/v1/auth/sessions/".Length..]).Trim();
                        var match = _sessionsByToken.FirstOrDefault(kv => kv.Value.UserId == userId && kv.Value.SessionId == targetId);
                        if (match.Value == null)
                        {
                            await WriteJsonAsync(stream, 404, new { ok = false, error = "session not found" });
                            continue;
                        }
                        _sessionsByToken.TryRemove(match.Key, out _);
                        await WriteJsonAsync(stream, 200, new { ok = true, revokedSessionId = targetId, revokedCurrent = targetId == currentSession.SessionId });
                        continue;
                    }

                    if (cleanPath == "/v1/sync/overview" && method == "GET")
                    {
                        var user = _users.Values.First(u => u.Id == userId);
                        string prefix = $"{userId}/";
                        var userObjects = Objects.Where(kv => kv.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToList();
                        long totalBytes = userObjects.Sum(kv => (long)kv.Value.Length);
                        var blobs = userObjects.Where(kv => kv.Key.StartsWith($"{userId}/blobs/", StringComparison.OrdinalIgnoreCase)).ToList();
                        long blobBytes = blobs.Sum(kv => (long)kv.Value.Length);
                        long metaBytes = totalBytes - blobBytes;
                        var devices = _sessionsByToken.Values
                            .Where(s => s.UserId == userId)
                            .OrderByDescending(s => s.SessionId == currentSession.SessionId)
                            .ThenByDescending(s => s.LastSeenAtUtc)
                            .Select(s => new
                            {
                                sessionId = s.SessionId,
                                deviceId = s.DeviceId,
                                deviceName = s.DeviceName,
                                appVersion = s.AppVersion,
                                createdAtUtc = s.CreatedAtUtc,
                                lastSeenAtUtc = s.LastSeenAtUtc,
                                expiresAtUtc = s.ExpiresAtUtc,
                                isCurrent = s.SessionId == currentSession.SessionId
                            })
                            .ToList();
                        await WriteJsonAsync(stream, 200, new
                        {
                            ok = true,
                            userId,
                            email = user.Email,
                            revision = user.Revision,
                            storage = "d1",
                            maxBlobBytes = 26214400,
                            usage = new
                            {
                                totalBytes,
                                objectCount = userObjects.Count,
                                blobCount = blobs.Count,
                                blobBytes,
                                metaBytes,
                                lastUpdatedAtUtc = user.UpdatedAtUtc
                            },
                            devices
                        });
                        continue;
                    }

                    if (cleanPath == "/v1/auth/rotate" && method == "POST")
                    {
                        using var doc = JsonDocument.Parse(body);
                        string curAuth = doc.RootElement.GetProperty("currentAuthHashHex").GetString()!;
                        string newSalt = doc.RootElement.GetProperty("newKdfSaltHex").GetString()!;
                        int newIters = doc.RootElement.GetProperty("newKdfIterations").GetInt32();
                        string newAuth = doc.RootElement.GetProperty("newAuthHashHex").GetString()!;
                        var user = _users.Values.First(u => u.Id == userId);
                        if (!string.Equals(user.AuthHashHex, curAuth, StringComparison.OrdinalIgnoreCase))
                        {
                            await WriteJsonAsync(stream, 401, new { ok = false, error = "bad current auth" });
                            continue;
                        }
                        user.KdfSaltHex = newSalt;
                        user.KdfIterations = newIters;
                        user.AuthHashHex = newAuth;
                        foreach (var kv in _sessionsByToken.Where(kv => kv.Value.UserId == userId && kv.Value.SessionId != currentSession.SessionId).ToList())
                            _sessionsByToken.TryRemove(kv.Key, out _);
                        await WriteJsonAsync(stream, 200, new { ok = true });
                        continue;
                    }

                    string? objectKey = cleanPath switch
                    {
                        "/v1/sync/manifest" => $"{userId}/manifest.sealed",
                        "/v1/sync/catalog" => $"{userId}/catalog.sealed",
                        _ when cleanPath.StartsWith("/v1/sync/blobs/", StringComparison.Ordinal) => $"{userId}/blobs/{Uri.UnescapeDataString(cleanPath["/v1/sync/blobs/".Length..])}",
                        _ => null
                    };
                    if (objectKey == null)
                    {
                        await WriteJsonAsync(stream, 404, new { ok = false, error = "not found" });
                        continue;
                    }

                    if (method == "PUT")
                    {
                        Objects[objectKey] = body;
                        if (cleanPath == "/v1/sync/manifest" &&
                            headers.TryGetValue("x-stealth-revision", out string? revStr) &&
                            long.TryParse(revStr, out long nextRev) && nextRev > 0)
                        {
                            var user = _users.Values.First(u => u.Id == userId);
                            user.Revision = nextRev;
                            user.UpdatedAtUtc = DateTime.UtcNow;
                        }
                        await WriteJsonAsync(stream, 200, new { ok = true, length = body.Length });
                    }
                    else if (method == "GET")
                    {
                        if (Objects.TryGetValue(objectKey, out byte[]? data))
                            await WriteBytesAsync(stream, 200, "OK", data);
                        else
                            await WriteBytesAsync(stream, 404, "Not Found", null);
                    }
                    else if (method == "DELETE")
                    {
                        Objects.TryRemove(objectKey, out _);
                        await WriteBytesAsync(stream, 204, "No Content", null);
                    }
                    else
                    {
                        await WriteJsonAsync(stream, 405, new { ok = false });
                    }
                }
            }
        }

        private static async Task<(string Method, string Path, Dictionary<string, string> Headers, byte[] Body)?> ReadRequestAsync(NetworkStream stream, CancellationToken ct)
        {
            var headerBuf = new MemoryStream();
            byte[] one = new byte[1];
            int state = 0;
            while (state < 4)
            {
                int n = await stream.ReadAsync(one.AsMemory(), ct);
                if (n == 0) return null;
                byte b = one[0];
                headerBuf.WriteByte(b);
                state = (state, b) switch
                {
                    (0, (byte)'\r') => 1,
                    (1, (byte)'\n') => 2,
                    (2, (byte)'\r') => 3,
                    (3, (byte)'\n') => 4,
                    (_, (byte)'\r') => 1,
                    _ => 0
                };
            }

            string headerText = Encoding.ASCII.GetString(headerBuf.ToArray());
            string[] lines = headerText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
            if (lines.Length == 0) return null;
            string[] reqLine = lines[0].Split(' ');
            if (reqLine.Length < 2) return null;

            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 1; i < lines.Length; i++)
            {
                int colon = lines[i].IndexOf(':');
                if (colon > 0)
                    headers[lines[i][..colon].Trim()] = lines[i][(colon + 1)..].Trim();
            }

            byte[] body = Array.Empty<byte>();
            if (headers.TryGetValue("content-length", out string? clStr) && int.TryParse(clStr, out int contentLength) && contentLength > 0)
            {
                body = new byte[contentLength];
                int read = 0;
                while (read < contentLength)
                {
                    int n = await stream.ReadAsync(body.AsMemory(read, contentLength - read), ct);
                    if (n == 0) break;
                    read += n;
                }
            }
            return (reqLine[0], reqLine[1], headers, body);
        }

        private static Task WriteJsonAsync(NetworkStream stream, int code, object payload)
        {
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(payload);
            return WriteBytesAsync(stream, code, code is >= 200 and < 300 ? "OK" : "Error", bytes, "application/json; charset=utf-8");
        }

        private static async Task WriteBytesAsync(NetworkStream stream, int code, string reason, byte[]? body, string contentType = "application/octet-stream")
        {
            int len = body?.Length ?? 0;
            string header = $"HTTP/1.1 {code} {reason}\r\nContent-Type: {contentType}\r\nContent-Length: {len}\r\nConnection: keep-alive\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(header));
            if (body != null && body.Length > 0) await stream.WriteAsync(body);
            await stream.FlushAsync();
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            try { _listener.Stop(); } catch { }
            try { await _acceptLoop.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
            _cts.Dispose();
        }
    }
}

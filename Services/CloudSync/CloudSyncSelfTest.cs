using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace StealthWorkspace.Services.CloudSync;

internal static class CloudSyncSelfTest
{
    internal static async Task RunAsync(string root, Action<bool, string, string> report)
    {
        void Check(bool ok, string name, string detail = "")
        {
            report(ok, "CloudSync: " + name, detail);
            if (!ok) throw new InvalidOperationException($"CloudSync test failed: {name} ({detail})");
        }

        string syncRoot = Path.Combine(root, "cloud-sync");
        Directory.CreateDirectory(syncRoot);

        // 1. Zero-knowledge manifest/catalog encryption round-trip & tamper rejection
        var sampleManifest = new CloudSyncManifest(1, 1, "vault-1", DateTime.UtcNow, "dev-a", "PC-A", new string('A', 64), 123, true, []);
        byte[] sealedM = CloudSyncCrypto.SealManifest(sampleManifest, "SyncPass#2026!");
        var openedM = CloudSyncCrypto.OpenManifest(sealedM, "SyncPass#2026!");
        Check(openedM.Revision == 1 && openedM.VaultIdentity == "vault-1", "manifest AEAD round-trip");

        bool wrongPassRejected = false;
        try { _ = CloudSyncCrypto.OpenManifest(sealedM, "WrongPass#2026!"); }
        catch (InvalidDataException) { wrongPassRejected = true; }
        Check(wrongPassRejected, "wrong sync password rejected");

        byte[] tampered = (byte[])sealedM.Clone();
        tampered[^1] ^= 0x5A;
        bool tamperRejected = false;
        try { _ = CloudSyncCrypto.OpenManifest(tampered, "SyncPass#2026!"); }
        catch (InvalidDataException) { tamperRejected = true; }
        Check(tamperRejected, "tampered ciphertext rejected");

        // 2. End-to-end S3 SigV4 multi-device sync, zero-knowledge inspection, restore, and two-way conflict merge
        await using (var s3Server = new LoopbackStorageServer(requireSigV4: true))
        {
            const string masterPwd = "MasterVault#2026";
            const string syncPwd = "ZeroKnowledge#2026";

            string dirA = Path.Combine(syncRoot, "s3-device-a");
            string dirB = Path.Combine(syncRoot, "s3-device-b");
            string dirD = Path.Combine(syncRoot, "s3-device-unrelated");
            string srcDir = Path.Combine(syncRoot, "sources");
            Directory.CreateDirectory(srcDir);

            byte[] payload1 = Encoding.UTF8.GetBytes("SUPER_SECRET_MEDIA_ONE_" + new string('X', 4096));
            byte[] payloadA2 = Encoding.UTF8.GetBytes("DEVICE_A_OFFLINE_MEDIA_" + new string('Y', 2048));
            byte[] payloadB2 = Encoding.UTF8.GetBytes("DEVICE_B_OFFLINE_MEDIA_" + new string('Z', 3072));
            string file1 = Path.Combine(srcDir, "m1.bin");
            string fileA2 = Path.Combine(srcDir, "a2.bin");
            string fileB2 = Path.Combine(srcDir, "b2.bin");
            await File.WriteAllBytesAsync(file1, payload1);
            await File.WriteAllBytesAsync(fileA2, payloadA2);
            await File.WriteAllBytesAsync(fileB2, payloadB2);

            var vaultA = new VaultService(dirA);
            await vaultA.InitializeVaultAsync(masterPwd);
            var settingsA = new SettingsService(dirA, null, vaultA);
            settingsA.SetBookmarkWorkspace(false);
            Check(settingsA.AddBookmark("Private Alpha", "https://alpha.stealth.example/secret-path"), "device A bookmark added");
            var imported1 = await vaultA.ImportFileAsync(file1, shredOriginal: false);
            Check(imported1 != null, "device A media 1 imported");

            var s3ConfigA = new CloudSyncConfig
            {
                Provider = CloudSyncProvider.S3Compatible,
                Endpoint = s3Server.BaseUrl,
                Bucket = "stealth-bucket",
                Region = "auto",
                Prefix = "vault-sync",
                AccessKeyId = "AKIASTEALTHTEST",
                SecretAccessKey = "SecretKeyForStealthSigV4Test123456",
                SyncPassword = syncPwd,
                SyncMediaVault = true,
                DeviceId = "device-a",
                DeviceName = "DeviceA"
            };
            var syncA = new CloudSyncService(vaultA, settingsA, dirA);
            await syncA.TestConnectionAsync(s3ConfigA);
            syncA.SaveConfig(s3ConfigA);

            var push1 = await syncA.SyncAsync(CloudSyncMode.SmartMerge);
            Check(push1.Revision == 1 && push1.UploadedBlobs == 1, "S3 initial push uploaded catalog + 1 blob");
            Check(s3Server.SawSigV4, "S3 backend signed requests with AWS4-HMAC-SHA256");

            // Verify ZERO plaintext leakage in any stored cloud object!
            bool leakedPlaintext = s3Server.Objects.Values.Any(bytes =>
            {
                string text = Encoding.Latin1.GetString(bytes);
                return text.Contains("alpha.stealth.example", StringComparison.OrdinalIgnoreCase) ||
                       text.Contains("Private Alpha", StringComparison.Ordinal) ||
                       text.Contains("SUPER_SECRET_MEDIA_ONE", StringComparison.Ordinal);
            });
            Check(!leakedPlaintext, "cloud storage contains zero plaintext bookmarks or media");

            // Device B: fresh empty vault restores directly from S3 cloud
            var vaultB = new VaultService(dirB);
            var settingsB = new SettingsService(dirB, null, vaultB);
            var syncB = new CloudSyncService(vaultB, settingsB, dirB);
            var s3ConfigB = s3ConfigA.Clone();
            s3ConfigB.DeviceId = "device-b";
            s3ConfigB.DeviceName = "DeviceB";

            var restoreB = await syncB.RestoreFromCloudAsync(s3ConfigB);
            Check(restoreB.Revision == 1 && restoreB.DownloadedBlobs == 1, "S3 fresh device B restored revision #1");

            using (var verifyB = await vaultB.VerifyPasswordAsync(masterPwd))
            {
                Check(vaultB.ApplyUnlock(verifyB), "device B unlocked restored vault with original master password");
            }
            settingsB.SetBookmarkWorkspace(false);
            Check(settingsB.CurrentBookmarks.Any(b => b.Url.Contains("alpha.stealth.example", StringComparison.OrdinalIgnoreCase)),
                "device B received encrypted bookmarks");
            Check(vaultB.VisibleItems.Count == 1, "device B received encrypted media item");
            byte[] decryptedB1 = await ReadDecryptedBytesAsync(vaultB, vaultB.VisibleItems[0]);
            Check(decryptedB1.SequenceEqual(payload1), "device B decrypted media 1 matches original bytes");

            // Immediate no-op sync on device B should upload/download nothing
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

            // Device A pulls merged revision #3
            var pullA3 = await syncA.SyncAsync(CloudSyncMode.SmartMerge);
            Check(pullA3.Direction == "download" && pullA3.Revision == 3 && pullA3.DownloadedBlobs == 1 && pullA3.UploadedBlobs == 0,
                "device A pure pull fetched only B's new blob without bumping revision");
            Check(settingsA.CurrentBookmarks.Count == 3 && vaultA.VisibleItems.Count == 3,
                "device A has all 3 bookmarks and 3 media items after pull");

            var bItemOnA = vaultA.VisibleItems.Single(i => i.FileSizeBytes == payloadB2.Length);
            Check((await ReadDecryptedBytesAsync(vaultA, bItemOnA)).SequenceEqual(payloadB2),
                "device A decrypts device B's merged media accurately");

            // Unrelated vault (different master salt/key) must be safely rejected
            var vaultD = new VaultService(dirD);
            await vaultD.InitializeVaultAsync("OtherMaster#9999");
            var syncD = new CloudSyncService(vaultD, null, dirD);
            syncD.SaveConfig(s3ConfigA.Clone());
            bool mismatchRejected = false;
            try { await syncD.SyncAsync(CloudSyncMode.SmartMerge); }
            catch (InvalidOperationException) { mismatchRejected = true; }
            Check(mismatchRejected, "unrelated local vault safely rejected from overwriting cloud vault");
        }

        // 3. WebDAV backend (Basic Auth + MKCOL + PUT + GET + HEAD + Restore)
        await using (var davServer = new LoopbackStorageServer(requireSigV4: false, expectedBasicUser: "stealth", expectedBasicPass: "app-pass-123"))
        {
            const string davMaster = "WebDavMaster#2026";
            const string davSyncPwd = "WebDavSyncKey#2026";

            string dirSrc = Path.Combine(syncRoot, "dav-src");
            string dirDst = Path.Combine(syncRoot, "dav-dst");
            string srcFile = Path.Combine(syncRoot, "dav-sample.bin");
            byte[] davBytes = Encoding.UTF8.GetBytes("WEBDAV_ENCRYPTED_PAYLOAD_" + new string('W', 2048));
            await File.WriteAllBytesAsync(srcFile, davBytes);

            var vault1 = new VaultService(dirSrc);
            await vault1.InitializeVaultAsync(davMaster);
            var settings1 = new SettingsService(dirSrc, null, vault1);
            settings1.SetBookmarkWorkspace(false);
            Check(settings1.AddBookmark("WebDAV Site", "https://dav.stealth.example/"), "WebDAV bookmark added");
            Check(await vault1.ImportFileAsync(srcFile, shredOriginal: false) != null, "WebDAV media imported");

            var davCfg = new CloudSyncConfig
            {
                Provider = CloudSyncProvider.WebDav,
                WebDavUrl = davServer.BaseUrl + "/dav/Stealth/",
                WebDavUsername = "stealth",
                WebDavPassword = "app-pass-123",
                Prefix = "my-sync",
                SyncPassword = davSyncPwd,
                SyncMediaVault = true
            };
            var sync1 = new CloudSyncService(vault1, settings1, dirSrc);
            await sync1.TestConnectionAsync(davCfg);
            sync1.SaveConfig(davCfg);
            var davPush = await sync1.SyncAsync(CloudSyncMode.SmartMerge);
            Check(davPush.Revision == 1 && davPush.UploadedBlobs == 1 && davServer.SawMkcol && davServer.SawBasicAuth,
                "WebDAV backend created folders with MKCOL, sent Basic Auth, and uploaded vault");

            var vault2 = new VaultService(dirDst);
            var settings2 = new SettingsService(dirDst, null, vault2);
            var sync2 = new CloudSyncService(vault2, settings2, dirDst);
            var davRestore = await sync2.RestoreFromCloudAsync(davCfg.Clone());
            Check(davRestore.Revision == 1 && davRestore.DownloadedBlobs == 1, "WebDAV restore succeeded");
            using (var v2 = await vault2.VerifyPasswordAsync(davMaster))
                Check(vault2.ApplyUnlock(v2), "WebDAV restored vault unlocks with original master password");
            settings2.SetBookmarkWorkspace(false);
            Check(settings2.CurrentBookmarks.Any(b => b.Url.Contains("dav.stealth.example", StringComparison.OrdinalIgnoreCase)) &&
                  vault2.VisibleItems.Count == 1 &&
                  (await ReadDecryptedBytesAsync(vault2, vault2.VisibleItems[0])).SequenceEqual(davBytes),
                "WebDAV restored bookmarks and decrypted media match source");

            // 4. Encrypted pairing code round-trip & wrong-password rejection
            string pairingCode = sync1.ExportPairingCode();
            Check(pairingCode.StartsWith(CloudSyncCrypto.PairingPrefix, StringComparison.Ordinal) &&
                  !pairingCode.Contains("app-pass-123", StringComparison.Ordinal),
                "pairing code hides credentials behind AEAD encryption");
            var decodedPairing = CloudSyncCrypto.OpenPairingCode(pairingCode, davSyncPwd);
            Check(decodedPairing.Provider == CloudSyncProvider.WebDav &&
                  decodedPairing.WebDavPassword == "app-pass-123" &&
                  decodedPairing.Prefix == "my-sync",
                "pairing code round-trips provider credentials accurately");
            bool badPairingRejected = false;
            try { _ = CloudSyncCrypto.OpenPairingCode(pairingCode, "WrongSyncPass#99"); }
            catch (InvalidDataException) { badPairingRejected = true; }
            Check(badPairingRejected, "pairing code rejects wrong sync password");
        }

        // 5. SyncFolder backend (OneDrive / iCloud / Dropbox local sync folder)
        {
            const string folderMaster = "FolderMaster#2026";
            const string folderSyncPwd = "FolderSyncPass#2026";
            string sharedSyncFolder = Path.Combine(syncRoot, "onedrive-simulated");
            string dirF1 = Path.Combine(syncRoot, "folder-dev-1");
            string dirF2 = Path.Combine(syncRoot, "folder-dev-2");
            string sampleFile = Path.Combine(syncRoot, "folder-sample.bin");
            byte[] folderBytes = Encoding.UTF8.GetBytes("ONEDRIVE_ZERO_KNOWLEDGE_MEDIA_" + new string('F', 2048));
            await File.WriteAllBytesAsync(sampleFile, folderBytes);

            var vf1 = new VaultService(dirF1);
            await vf1.InitializeVaultAsync(folderMaster);
            var sf1 = new SettingsService(dirF1, null, vf1);
            sf1.SetBookmarkWorkspace(false);
            Check(sf1.AddBookmark("OneDrive Link", "https://onedrive.stealth.example/"), "SyncFolder bookmark added");
            Check(await vf1.ImportFileAsync(sampleFile, shredOriginal: false) != null, "SyncFolder media imported");

            var folderCfg = new CloudSyncConfig
            {
                Provider = CloudSyncProvider.SyncFolder,
                SyncFolderPath = sharedSyncFolder,
                SyncPassword = folderSyncPwd,
                SyncMediaVault = true
            };
            var syncF1 = new CloudSyncService(vf1, sf1, dirF1);
            await syncF1.TestConnectionAsync(folderCfg);
            syncF1.SaveConfig(folderCfg);
            var fPush = await syncF1.SyncAsync(CloudSyncMode.SmartMerge);
            Check(fPush.Revision == 1 && fPush.UploadedBlobs == 1, "SyncFolder push wrote encrypted manifest, catalog, and blob");

            // Ensure zero plaintext inside the synced folder
            bool folderLeak = Directory.EnumerateFiles(sharedSyncFolder, "*", SearchOption.AllDirectories)
                .Any(p => Encoding.Latin1.GetString(File.ReadAllBytes(p)).Contains("onedrive.stealth.example", StringComparison.OrdinalIgnoreCase));
            Check(!folderLeak, "SyncFolder stores zero plaintext on disk");

            // Restore on second machine via pairing code!
            string folderPair = syncF1.ExportPairingCode();
            var restoredCfg = CloudSyncCrypto.OpenPairingCode(folderPair, folderSyncPwd);
            var vf2 = new VaultService(dirF2);
            var sf2 = new SettingsService(dirF2, null, vf2);
            var syncF2 = new CloudSyncService(vf2, sf2, dirF2);
            var fRestore = await syncF2.RestoreFromCloudAsync(restoredCfg);
            Check(fRestore.Revision == 1 && fRestore.DownloadedBlobs == 1, "SyncFolder restore via pairing code succeeded");
            using (var v = await vf2.VerifyPasswordAsync(folderMaster))
                Check(vf2.ApplyUnlock(v), "SyncFolder restored vault unlocks with original master password");
            sf2.SetBookmarkWorkspace(false);
            Check(sf2.CurrentBookmarks.Any(b => b.Url.Contains("onedrive.stealth.example", StringComparison.OrdinalIgnoreCase)) &&
                  vf2.VisibleItems.Count == 1 &&
                  (await ReadDecryptedBytesAsync(vf2, vf2.VisibleItems[0])).SequenceEqual(folderBytes),
                "SyncFolder restored bookmarks and decrypted media match source");
        }
    }

    private static async Task<byte[]> ReadDecryptedBytesAsync(VaultService vault, Models.VaultItem item)
    {
        using var stream = vault.OpenDecryptedStream(item);
        using var ms = new MemoryStream();
        await stream.CopyToAsync(ms);
        return ms.ToArray();
    }

    private sealed class LoopbackStorageServer : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _acceptLoop;
        private readonly bool _requireSigV4;
        private readonly string? _expectedBasic;

        public string BaseUrl { get; }
        public ConcurrentDictionary<string, byte[]> Objects { get; } = new(StringComparer.OrdinalIgnoreCase);
        public bool SawSigV4 { get; private set; }
        public bool SawBasicAuth { get; private set; }
        public bool SawMkcol { get; private set; }

        public LoopbackStorageServer(bool requireSigV4, string? expectedBasicUser = null, string? expectedBasicPass = null)
        {
            _requireSigV4 = requireSigV4;
            if (expectedBasicUser != null)
                _expectedBasic = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{expectedBasicUser}:{expectedBasicPass ?? ""}"));
            _listener.Start();
            int port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            BaseUrl = $"http://127.0.0.1:{port}";
            _acceptLoop = Task.Run(AcceptLoopAsync);
        }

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

                    if (_requireSigV4)
                    {
                        if (!headers.TryGetValue("authorization", out string? auth) ||
                            !auth.StartsWith("AWS4-HMAC-SHA256 ", StringComparison.Ordinal) ||
                            !headers.ContainsKey("x-amz-date") ||
                            !headers.ContainsKey("x-amz-content-sha256"))
                        {
                            await WriteResponseAsync(stream, 403, "Forbidden", null);
                            continue;
                        }
                        SawSigV4 = true;
                    }
                    else if (_expectedBasic != null)
                    {
                        if (!headers.TryGetValue("authorization", out string? auth) || !string.Equals(auth, _expectedBasic, StringComparison.Ordinal))
                        {
                            await WriteResponseAsync(stream, 401, "Unauthorized", null);
                            continue;
                        }
                        SawBasicAuth = true;
                    }

                    string key = Uri.UnescapeDataString(path.Split('?')[0]);
                    switch (method.ToUpperInvariant())
                    {
                        case "OPTIONS":
                            await WriteResponseAsync(stream, 200, "OK", null);
                            break;
                        case "MKCOL":
                            SawMkcol = true;
                            await WriteResponseAsync(stream, 201, "Created", null);
                            break;
                        case "PUT":
                            Objects[key] = body;
                            await WriteResponseAsync(stream, 200, "OK", null);
                            break;
                        case "HEAD":
                            if (Objects.TryGetValue(key, out byte[]? headVal))
                                await WriteResponseAsync(stream, 200, "OK", null, explicitLength: headVal.Length);
                            else
                                await WriteResponseAsync(stream, 404, "Not Found", null);
                            break;
                        case "GET":
                            if (Objects.TryGetValue(key, out byte[]? getVal))
                                await WriteResponseAsync(stream, 200, "OK", getVal);
                            else
                                await WriteResponseAsync(stream, 404, "Not Found", null);
                            break;
                        case "DELETE":
                            Objects.TryRemove(key, out _);
                            await WriteResponseAsync(stream, 204, "No Content", null);
                            break;
                        default:
                            await WriteResponseAsync(stream, 405, "Method Not Allowed", null);
                            break;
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

        private static async Task WriteResponseAsync(NetworkStream stream, int code, string reason, byte[]? body, int? explicitLength = null)
        {
            int len = explicitLength ?? body?.Length ?? 0;
            string header = $"HTTP/1.1 {code} {reason}\r\nContent-Length: {len}\r\nConnection: keep-alive\r\n\r\n";
            byte[] headerBytes = Encoding.ASCII.GetBytes(header);
            await stream.WriteAsync(headerBytes);
            if (body != null && body.Length > 0)
                await stream.WriteAsync(body);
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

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
    internal static async Task RunAsync(string root, Action<bool, string, string> report)
    {
        void Check(bool ok, string name, string detail = "")
        {
            report(ok, "CloudSync: " + name, detail);
            if (!ok) throw new InvalidOperationException($"CloudSync test failed: {name} ({detail})");
        }

        string syncRoot = Path.Combine(root, "stealth-cloud-sync");
        Directory.CreateDirectory(syncRoot);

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

        using (var verifyB = await vaultB.VerifyPasswordAsync(masterPwd))
            Check(vaultB.ApplyUnlock(verifyB), "device B unlocked restored vault with original master password");
        settingsB.SetBookmarkWorkspace(false);
        Check(settingsB.CurrentBookmarks.Any(b => b.Url.Contains("alpha.stealth.example", StringComparison.OrdinalIgnoreCase)),
            "device B received encrypted bookmarks");
        Check(vaultB.VisibleItems.Count == 1 && (await ReadDecryptedBytesAsync(vaultB, vaultB.VisibleItems[0])).SequenceEqual(payload1),
            "device B decrypted media 1 matches original bytes");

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

        var pullA3 = await syncA.SyncAsync(CloudSyncMode.SmartMerge);
        Check(pullA3.Direction == "download" && pullA3.Revision == 3 && pullA3.DownloadedBlobs == 1 && pullA3.UploadedBlobs == 0,
            "device A pure pull fetched only B's new blob without bumping revision");
        Check(settingsA.CurrentBookmarks.Count == 3 && vaultA.VisibleItems.Count == 3,
            "device A has all 3 bookmarks and 3 media items after pull");

        // Master password rotation synced to cloud -> fresh Device C logs in with NEW password!
        byte[] oldMasterKey = vaultA.CopyUnlockedCloudKeyMaterial().MasterKeyCopy;
        try
        {
            await vaultA.ChangeMasterPasswordAsync(rotatedPwd);
            await syncA.RotateCloudPasswordAsync(oldMasterKey);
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
        }

        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _acceptLoop;
        private readonly ConcurrentDictionary<string, UserRecord> _users = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, string> _tokens = new(StringComparer.Ordinal);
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
                        string token = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
                        _tokens[token] = user.Id;
                        await WriteJsonAsync(stream, 201, new { ok = true, userId = user.Id, email, accessToken = token, expiresAtUtc = DateTime.UtcNow.AddDays(30) });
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
                        string token = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
                        _tokens[token] = user.Id;
                        await WriteJsonAsync(stream, 200, new { ok = true, userId = user.Id, email, accessToken = token, expiresAtUtc = DateTime.UtcNow.AddDays(30) });
                        continue;
                    }

                    if (!headers.TryGetValue("authorization", out string? authHeader) ||
                        !authHeader.StartsWith("Bearer ", StringComparison.Ordinal) ||
                        !_tokens.TryGetValue(authHeader[7..].Trim(), out string? userId))
                    {
                        await WriteJsonAsync(stream, 401, new { ok = false, error = "unauthorized" });
                        continue;
                    }

                    if (cleanPath == "/v1/auth/logout" && method == "POST")
                    {
                        _tokens.TryRemove(authHeader[7..].Trim(), out _);
                        await WriteJsonAsync(stream, 200, new { ok = true });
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

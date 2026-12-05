using System;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;

namespace StealthWorkspace.Services.CloudSync;

/// <summary>
/// Zero-knowledge AEAD envelope for cloud sync metadata and catalog frames.
/// Wire layout: [16B salt][12B nonce][16B GCM tag][ciphertext], authenticated with domain-specific AAD.
/// </summary>
internal static class CloudSyncCrypto
{
    internal const int MinimumPasswordLength = TransferEnvelope.MinimumPasswordLength;
    private const int SaltLength = 16;
    private const int NonceLength = 12;
    private const int TagLength = 16;
    private const int Overhead = SaltLength + NonceLength + TagLength;
    private const int Iterations = 600_000;

    private static ReadOnlySpan<byte> ManifestPurpose => "StealthWorkspace/cloud-sync/v1/manifest"u8;
    private static ReadOnlySpan<byte> CatalogPurpose => "StealthWorkspace/cloud-sync/v1/catalog"u8;
    private static ReadOnlySpan<byte> PairingPurpose => "StealthWorkspace/cloud-sync/v1/pairing"u8;
    internal const string PairingPrefix = "stealth-sync://v1/";

    private sealed record PairingPayload(
        CloudSyncProvider Provider,
        string SyncFolderPath,
        string Endpoint,
        string Region,
        string Bucket,
        string Prefix,
        string AccessKeyId,
        string SecretAccessKey,
        string WebDavUrl,
        string WebDavUsername,
        string WebDavPassword,
        bool SyncMediaVault,
        bool AllowInsecureLocalHttp);

    internal static string CreatePairingCode(CloudSyncConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (!config.IsConfigured)
            throw new InvalidOperationException("请先完成云端同步配置后再生成配对码。");
        var payload = new PairingPayload(
            config.Provider,
            config.SyncFolderPath,
            config.Endpoint,
            config.Region,
            config.Bucket,
            config.Prefix,
            config.AccessKeyId,
            config.SecretAccessKey,
            config.WebDavUrl,
            config.WebDavUsername,
            config.WebDavPassword,
            config.SyncMediaVault,
            config.AllowInsecureLocalHttp);
        byte[] frame = Seal(JsonSerializer.SerializeToUtf8Bytes(payload), config.SyncPassword, PairingPurpose);
        string b64 = Convert.ToBase64String(frame).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return PairingPrefix + b64;
    }

    internal static CloudSyncConfig OpenPairingCode(string pairingCode, string syncPassword)
    {
        if (string.IsNullOrWhiteSpace(pairingCode))
            throw new ArgumentException("请粘贴设备配对码。");
        string trimmed = pairingCode.Trim();
        if (!trimmed.StartsWith(PairingPrefix, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("配对码格式无效，应以 stealth-sync://v1/ 开头。");
        string b64 = trimmed[PairingPrefix.Length..].Replace('-', '+').Replace('_', '/');
        int pad = b64.Length % 4;
        if (pad == 2) b64 += "==";
        else if (pad == 3) b64 += "=";
        else if (pad == 1) throw new InvalidDataException("配对码不完整或已损坏。");

        byte[] frame;
        try { frame = Convert.FromBase64String(b64); }
        catch (FormatException) { throw new InvalidDataException("配对码字符无效，请确认已完整复制。"); }

        byte[] plain = Open(frame, syncPassword, PairingPurpose);
        try
        {
            var payload = JsonSerializer.Deserialize<PairingPayload>(plain)
                ?? throw new InvalidDataException("配对码内容无效。");
            return new CloudSyncConfig
            {
                Provider = payload.Provider,
                SyncFolderPath = payload.SyncFolderPath ?? string.Empty,
                Endpoint = payload.Endpoint ?? string.Empty,
                Region = string.IsNullOrWhiteSpace(payload.Region) ? "auto" : payload.Region,
                Bucket = payload.Bucket ?? string.Empty,
                Prefix = string.IsNullOrWhiteSpace(payload.Prefix) ? "stealth-vault" : payload.Prefix,
                AccessKeyId = payload.AccessKeyId ?? string.Empty,
                SecretAccessKey = payload.SecretAccessKey ?? string.Empty,
                WebDavUrl = payload.WebDavUrl ?? string.Empty,
                WebDavUsername = payload.WebDavUsername ?? string.Empty,
                WebDavPassword = payload.WebDavPassword ?? string.Empty,
                SyncPassword = syncPassword,
                SyncMediaVault = payload.SyncMediaVault,
                AllowInsecureLocalHttp = payload.AllowInsecureLocalHttp,
                DeviceId = Guid.NewGuid().ToString("N"),
                DeviceName = Environment.MachineName
            };
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    internal static byte[] SealManifest(CloudSyncManifest manifest, string password) =>
        Seal(JsonSerializer.SerializeToUtf8Bytes(manifest), password, ManifestPurpose);

    internal static CloudSyncManifest OpenManifest(byte[] frame, string password)
    {
        byte[] plain = Open(frame, password, ManifestPurpose);
        try
        {
            return JsonSerializer.Deserialize<CloudSyncManifest>(plain)
                ?? throw new InvalidDataException("云端同步清单无效。");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    internal static byte[] SealCatalog(VaultCatalog catalog, string password) =>
        Seal(JsonSerializer.SerializeToUtf8Bytes(catalog), password, CatalogPurpose);

    internal static VaultCatalog OpenCatalog(byte[] frame, string password)
    {
        byte[] plain = Open(frame, password, CatalogPurpose);
        try
        {
            var catalog = JsonSerializer.Deserialize<VaultCatalog>(plain)
                ?? throw new InvalidDataException("云端保险箱目录无效。");
            catalog.Validate();
            return catalog;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    private static byte[] Seal(byte[] plain, string password, ReadOnlySpan<byte> purpose)
    {
        if (string.IsNullOrWhiteSpace(password) || password.Length < MinimumPasswordLength)
            throw new ArgumentException($"同步口令至少需要 {MinimumPasswordLength} 个字符。");
        try
        {
            byte[] frame = new byte[checked(plain.Length + Overhead)];
            RandomNumberGenerator.Fill(frame.AsSpan(0, SaltLength + NonceLength));
            using var aes = CreateCipher(password, frame);
            aes.Encrypt(frame.AsSpan(SaltLength, NonceLength), plain, frame.AsSpan(Overhead),
                frame.AsSpan(SaltLength + NonceLength, TagLength), purpose);
            return frame;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    private static byte[] Open(byte[] frame, string password, ReadOnlySpan<byte> purpose)
    {
        if (frame == null || frame.Length <= Overhead)
            throw new InvalidDataException("云端同步数据不完整。");
        if (string.IsNullOrEmpty(password))
            throw new InvalidDataException("请输入云端同步口令。");
        using var aes = CreateCipher(password, frame);
        byte[] plain = new byte[frame.Length - Overhead];
        try
        {
            aes.Decrypt(frame.AsSpan(SaltLength, NonceLength), frame.AsSpan(Overhead),
                frame.AsSpan(SaltLength + NonceLength, TagLength), plain, purpose);
            return plain;
        }
        catch (CryptographicException)
        {
            CryptographicOperations.ZeroMemory(plain);
            throw new InvalidDataException("云端同步口令不正确，或远端同步数据已损坏。");
        }
    }

    private static AesGcm CreateCipher(string password, byte[] frame)
    {
        Span<byte> key = stackalloc byte[CryptoService.KeySize];
        try
        {
            Rfc2898DeriveBytes.Pbkdf2(password.AsSpan(), frame.AsSpan(0, SaltLength), key, Iterations, HashAlgorithmName.SHA256);
            return new AesGcm(key, TagLength);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }
}

/// <summary>
/// Local DPAPI-protected store for cloud sync credentials and sync revision state.
/// Scoped to the active workspace DataRoot so diagnostic/test sandboxes remain isolated.
/// </summary>
internal sealed class CloudSyncProfileStore
{
    private static readonly byte[] Entropy = "StealthWorkspace.CloudSync.Profile.v1"u8.ToArray();
    private readonly string _path;
    private readonly string _backupPath;
    private readonly object _gate = new();

    internal CloudSyncProfileStore(string? dataRootOverride = null)
    {
        string root = string.IsNullOrWhiteSpace(dataRootOverride)
            ? AppPaths.EnsureDataRoot()
            : WorkspaceFileName.FullPath(dataRootOverride);
        _path = Path.Combine(root, "cloud_sync.dat");
        _backupPath = _path + ".bak";
    }

    internal CloudSyncPersistedProfile Load()
    {
        lock (_gate)
        {
            return TryRead(_path) ?? TryRead(_backupPath) ?? new CloudSyncPersistedProfile();
        }
    }

    internal void Save(CloudSyncPersistedProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        lock (_gate)
        {
            string? dir = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            byte[] plain = JsonSerializer.SerializeToUtf8Bytes(profile);
            byte[] protectedBytes;
            try
            {
                protectedBytes = ProtectedData.Protect(plain, Entropy, DataProtectionScope.CurrentUser);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plain);
            }

            string temp = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllBytes(temp, protectedBytes);
                if (File.Exists(_path))
                    File.Replace(temp, _path, _backupPath, ignoreMetadataErrors: true);
                else
                    File.Move(temp, _path);
            }
            finally
            {
                if (File.Exists(temp))
                {
                    try { File.Delete(temp); } catch { }
                }
            }
        }
    }

    internal void Clear()
    {
        lock (_gate)
        {
            foreach (string path in new[] { _path, _backupPath })
            {
                if (!File.Exists(path)) continue;
                try { File.Delete(path); } catch { }
            }
        }
    }

    private static CloudSyncPersistedProfile? TryRead(string path)
    {
        if (!File.Exists(path)) return null;
        try
        {
            byte[] encrypted = File.ReadAllBytes(path);
            byte[] plain = ProtectedData.Unprotect(encrypted, Entropy, DataProtectionScope.CurrentUser);
            try
            {
                return JsonSerializer.Deserialize<CloudSyncPersistedProfile>(plain);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plain);
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn($"读取云同步配置失败（{ex.GetType().Name}）");
            return null;
        }
    }
}

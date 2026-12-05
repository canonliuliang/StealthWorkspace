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

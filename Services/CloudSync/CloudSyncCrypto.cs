using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace StealthWorkspace.Services.CloudSync;

/// <summary>
/// Zero-knowledge dual-derivation cryptography for Stealth Cloud Sync.
/// From the local vault MasterKey (already stretched with 600k PBKDF2-SHA256):
///   - AuthHash = HKDF-SHA256(MasterKey, email, "StealthCloud/auth/v1") -> sent to server for auth
///   - SyncKey  = HKDF-SHA256(MasterKey, email, "StealthCloud/sync-key/v1") -> never leaves device; seals manifest & catalog
/// Frame V2 layout: [1B version=2][12B random nonce][16B GCM tag][ciphertext].
/// </summary>
internal static class CloudSyncCrypto
{
    private const byte FrameVersionV2 = 2;
    private const int NonceLength = 12;
    private const int TagLength = 16;
    private const int OverheadV2 = 1 + NonceLength + TagLength;

    private static ReadOnlySpan<byte> AuthInfo => "StealthCloud/auth/v1"u8;
    private static ReadOnlySpan<byte> SyncKeyInfo => "StealthCloud/sync-key/v1"u8;
    private static ReadOnlySpan<byte> ManifestAad => "StealthWorkspace/cloud-sync/v2/manifest"u8;
    private static ReadOnlySpan<byte> CatalogAad => "StealthWorkspace/cloud-sync/v2/catalog"u8;

    internal static string NormalizeEmail(string email) => (email ?? string.Empty).Trim().ToLowerInvariant();

    internal static string DeriveAuthHashHex(byte[] masterKey, string email)
    {
        if (masterKey == null || masterKey.Length != CryptoService.KeySize)
            throw new ArgumentException("主密钥无效。");
        byte[] salt = Encoding.UTF8.GetBytes(NormalizeEmail(email));
        Span<byte> hash = stackalloc byte[32];
        try
        {
            HKDF.DeriveKey(HashAlgorithmName.SHA256, masterKey, hash, salt, AuthInfo);
            return Convert.ToHexString(hash).ToLowerInvariant();
        }
        finally
        {
            CryptographicOperations.ZeroMemory(hash);
        }
    }

    internal static byte[] DeriveSyncKey(byte[] masterKey, string email)
    {
        if (masterKey == null || masterKey.Length != CryptoService.KeySize)
            throw new ArgumentException("主密钥无效。");
        byte[] salt = Encoding.UTF8.GetBytes(NormalizeEmail(email));
        byte[] key = new byte[CryptoService.KeySize];
        HKDF.DeriveKey(HashAlgorithmName.SHA256, masterKey, key, salt, SyncKeyInfo);
        return key;
    }

    internal static byte[] SealManifest(CloudSyncManifest manifest, byte[] syncKey) =>
        Seal(JsonSerializer.SerializeToUtf8Bytes(manifest), syncKey, ManifestAad);

    internal static CloudSyncManifest OpenManifest(byte[] frame, byte[] syncKey)
    {
        byte[] plain = Open(frame, syncKey, ManifestAad);
        try
        {
            var manifest = JsonSerializer.Deserialize<CloudSyncManifest>(plain)
                ?? throw new InvalidDataException("云端同步清单无效。");
            if (manifest.SchemaVersion != 1 || manifest.Revision <= 0 || manifest.Revision == long.MaxValue ||
                string.IsNullOrWhiteSpace(manifest.VaultIdentity) || manifest.CatalogLength is <= 0 or > 16 * 1024 * 1024 ||
                !IsDigest(manifest.CatalogSha256) || manifest.Blobs is null || manifest.Blobs.Count > 100_000 ||
                (!manifest.IncludesMedia && manifest.Blobs.Count != 0))
                throw new InvalidDataException("云端同步清单的版本、大小或媒体索引无效。");
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            long total = 0;
            foreach (var blob in manifest.Blobs)
            {
                if (blob == null || !WorkspaceFileName.IsSafeLeaf(blob.Name) ||
                    !blob.Name.EndsWith(".svault", StringComparison.OrdinalIgnoreCase) || !names.Add(blob.Name) ||
                    !IsDigest(blob.Sha256) || blob.Parts is { } parts && (parts.Length == 0 ||
                        (blob.Length - 1) / StealthCloudApiClient.PartBytes + 1 != parts.Length ||
                        parts.Any(part => part == null || !IsDigest(part) || part != part.ToLowerInvariant())) ||
                    blob.Length < CryptoService.HeaderSizeV1 || blob.Length > long.MaxValue - total)
                    throw new InvalidDataException("云端清单包含无效或重复的媒体记录。");
                total += blob.Length;
            }
            return manifest;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    private static bool IsDigest(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);

    internal static byte[] SealCatalog(VaultCatalog catalog, byte[] syncKey) =>
        Seal(JsonSerializer.SerializeToUtf8Bytes(catalog), syncKey, CatalogAad);

    internal static VaultCatalog OpenCatalog(byte[] frame, byte[] syncKey)
    {
        byte[] plain = Open(frame, syncKey, CatalogAad);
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

    private static byte[] Seal(byte[] plain, byte[] syncKey, ReadOnlySpan<byte> aad)
    {
        if (syncKey == null || syncKey.Length != CryptoService.KeySize)
            throw new ArgumentException("同步加密密钥无效。");
        try
        {
            byte[] frame = new byte[checked(plain.Length + OverheadV2)];
            frame[0] = FrameVersionV2;
            RandomNumberGenerator.Fill(frame.AsSpan(1, NonceLength));
            using var aes = new AesGcm(syncKey, TagLength);
            aes.Encrypt(
                frame.AsSpan(1, NonceLength),
                plain,
                frame.AsSpan(OverheadV2),
                frame.AsSpan(1 + NonceLength, TagLength),
                aad);
            return frame;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    private static byte[] Open(byte[] frame, byte[] syncKey, ReadOnlySpan<byte> aad)
    {
        if (frame == null || frame.Length <= OverheadV2 || frame[0] != FrameVersionV2)
            throw new InvalidDataException("云端同步数据格式无效或不完整。");
        if (syncKey == null || syncKey.Length != CryptoService.KeySize)
            throw new ArgumentException("同步加密密钥无效。");
        using var aes = new AesGcm(syncKey, TagLength);
        byte[] plain = new byte[frame.Length - OverheadV2];
        try
        {
            aes.Decrypt(
                frame.AsSpan(1, NonceLength),
                frame.AsSpan(OverheadV2),
                frame.AsSpan(1 + NonceLength, TagLength),
                plain,
                aad);
            return plain;
        }
        catch (CryptographicException ex)
        {
            CryptographicOperations.ZeroMemory(plain);
            throw new InvalidDataException("无法用当前主密码解开云端同步数据，请确认主密码正确或云端数据未损坏。", ex);
        }
    }
}

/// <summary>
/// Local DPAPI-protected store for Stealth Cloud Sync session and sync revision state.
/// Scoped to the active workspace DataRoot so diagnostic/test sandboxes remain isolated.
/// </summary>
internal sealed class CloudSyncProfileStore
{
    internal const int ProfileLimit = 32 * 1024 * 1024;
    private static readonly byte[] Entropy = "StealthWorkspace.CloudSync.Profile.v2"u8.ToArray();
    internal const string FileName = "cloud_sync.dat";
    private readonly VaultService _vault;
    private readonly string _path;
    private readonly string _backupPath;
    private readonly object _gate = new();

    internal CloudSyncProfileStore(VaultService vault, string root)
    {
        _vault = vault;
        _path = Path.Combine(WorkspaceFileName.FullPath(root), FileName);
        _backupPath = _path + ".bak";
    }

    internal CloudSyncPersistedProfile Load(string localIdentity)
    {
        lock (_gate)
        {
            var profile = TryRead(_path) ?? TryRead(_backupPath);
            if (profile?.SchemaVersion != 3 || profile.LocalVaultIdentity != localIdentity)
                return new CloudSyncPersistedProfile { LocalVaultIdentity = localIdentity };
            return profile;
        }
    }

    internal void Save(CloudSyncPersistedProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        lock (_gate)
        {
            using var owner = _vault.PinCloudProfileOwner(profile.LocalVaultIdentity);
            string? dir = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            byte[] plain = JsonSerializer.SerializeToUtf8Bytes(profile);
            byte[] protectedBytes;
            try
            {
                protectedBytes = ProtectedData.Protect(plain, Entropy, DataProtectionScope.CurrentUser);
                if (protectedBytes.Length > ProfileLimit) throw new InvalidDataException("同步记录超出本机容量。");
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plain);
            }

            string temp = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                SafeFileSystem.WriteWorkspaceFileAtomically(temp, protectedBytes);
                if (File.Exists(_path))
                    File.Replace(temp, _path, _backupPath, ignoreMetadataErrors: true);
                else
                    File.Move(temp, _path);
            }
            finally
            {
                if (File.Exists(temp)) { try { File.Delete(temp); } catch { } }
            }
        }
    }

    internal void Clear(string localIdentity)
    {
        lock (_gate)
        {
            using var owner = _vault.PinCloudProfileOwner(localIdentity);
            // Never resurrect a backup token on logout. Failure must be visible to the caller.
            foreach (string path in new[] { _backupPath, _path })
            {
                if (File.Exists(path)) SafeFileSystem.DeleteReadOnlyFile(path, workspace:true);
            }
        }
    }

    private static CloudSyncPersistedProfile? TryRead(string path)
    {
        if (!File.Exists(path)) return null;
        try
        {
            byte[] encrypted = SafeFileSystem.ReadBoundedFile(path, ProfileLimit);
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
            AppLog.Warn($"读取云同步会话失败（{ex.GetType().Name}）");
            return null;
        }
    }
}

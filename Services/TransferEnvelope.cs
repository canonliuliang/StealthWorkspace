using System.Security.Cryptography;
using System.Text.Json;

namespace StealthWorkspace.Services;

// V1 frames contain a fresh salt, nonce, tag and ciphertext in that order.
// Both record type and format version are authenticated. The sealed manifest
// binds the catalog and every original media ciphertext to the same snapshot.
internal static class TransferEnvelope
{
    internal const string Extension = ".swtransfer";
    internal static bool IsPackage(string path) => Path.GetExtension(path).Equals(Extension, StringComparison.OrdinalIgnoreCase);
    internal const string ManifestName = "transfer-v1.sealed";
    internal const int MinimumPasswordLength = VaultService.MinPasswordLength;
    private const int SaltLength = 16, NonceLength = 12, TagLength = 16;
    private const int Overhead = SaltLength + NonceLength + TagLength;
    private const int V1Iterations = 600_000;
    private static ReadOnlySpan<byte> CatalogPurpose => "StealthWorkspace/transfer/v1/catalog"u8;
    private static ReadOnlySpan<byte> ManifestPurpose => "StealthWorkspace/transfer/v1/manifest"u8;

    internal static byte[] SealCatalog(VaultCatalog catalog, string password) =>
        Seal(JsonSerializer.SerializeToUtf8Bytes(catalog), password, CatalogPurpose);

    internal static byte[] SealManifest<T>(T manifest, string password) =>
        Seal(JsonSerializer.SerializeToUtf8Bytes(manifest), password, ManifestPurpose);

    internal static byte[] OpenCatalog(byte[] frame, string password) => Open(frame, password, CatalogPurpose);

    internal static async Task<T> ReadManifestAsync<T>(Stream input, int length, string password, CancellationToken token)
    {
        byte[] frame = new byte[length];
        await input.ReadExactlyAsync(frame, token);
        if (input.ReadByte() != -1) throw new InvalidDataException("迁移清单长度不一致。");
        byte[] plain = Open(frame, password, ManifestPurpose);
        try { return JsonSerializer.Deserialize<T>(plain) ?? throw new InvalidDataException("迁移清单无效。"); }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    private static byte[] Seal(byte[] plain, string password, ReadOnlySpan<byte> purpose)
    {
        try
        {
            byte[] frame = new byte[checked(plain.Length + Overhead)];
            RandomNumberGenerator.Fill(frame.AsSpan(0, SaltLength + NonceLength));
            using var aes = CreateCipher(password, frame);
            aes.Encrypt(frame.AsSpan(SaltLength, NonceLength), plain, frame.AsSpan(Overhead),
                frame.AsSpan(SaltLength + NonceLength, TagLength), purpose);
            return frame;
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    private static byte[] Open(byte[] frame, string password, ReadOnlySpan<byte> purpose)
    {
        if (frame.Length <= Overhead) throw new InvalidDataException("迁移包不完整。");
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
            throw new InvalidDataException("迁移口令不正确，或迁移包已损坏。");
        }
    }

    private static AesGcm CreateCipher(string password, byte[] frame)
    {
        Span<byte> key = stackalloc byte[CryptoService.KeySize];
        try
        {
            Rfc2898DeriveBytes.Pbkdf2(password.AsSpan(), frame.AsSpan(0, SaltLength), key, V1Iterations, HashAlgorithmName.SHA256);
            return new AesGcm(key, TagLength);
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }
}

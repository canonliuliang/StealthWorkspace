using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using StealthWorkspace.Models;

namespace StealthWorkspace.Services;

// Both slots have the same wire shape, even when only one password exists.
// The encrypted length lets either slot grow without a second password to repad its peer.
internal sealed record CatalogSlot(string Salt, int Iterations, byte[] Body, bool UsesKeyCredential = false);
internal sealed record VaultCatalog(int Version, string WebsiteAccountIdentity, CatalogSlot[] Slots, string[] Inventory,
    string[]? LegacyMedia = null, string? LocalProfileNonce = null)
{
    internal const int InitialVersion = 3;
    internal const int MediaFoldersVersion = 4;
    internal const int KeyCredentialVersion = 5;
    internal const int KeyCredentialFoldersVersion = 6;
    internal bool SupportsFolders => Version is MediaFoldersVersion or KeyCredentialFoldersVersion;
    internal static bool Supports(int version) => version is >= InitialVersion and <= KeyCredentialFoldersVersion;
    private const int Prefix = 32; // nonce + tag + four encrypted length bytes
    private const int Frame = 28;  // nonce + tag
    private sealed record Space(List<VaultItem> Items, string RecoveryKey, string? ManagedSlot,
        ImmutableList<BookmarkItem>? Bookmarks, ImmutableList<BookmarkFolder>? Folders, bool Migrated = false, bool UpgradeMedia = false,
        MediaDirectory? MediaDirectory = null, string? BoundWebsiteIdentity = null);

    // A transfer cannot reseal the source slot before its first real unlock.
    // A fresh nonce selects a new profile without accepting a supplied profile ID.
    internal string LocalWebsiteIdentity => LocalProfileNonce == null ? WebsiteAccountIdentity :
        Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(
            "StealthWorkspace/browser-profile/v1/" + WebsiteAccountIdentity + "/" + LocalProfileNonce)).AsSpan(0, 16)).ToLowerInvariant();

    internal VaultCatalog WithFreshBrowserProfile() => Slots[0].UsesKeyCredential
        ? this with { LocalProfileNonce = Guid.NewGuid().ToString("N") }
        : this with { WebsiteAccountIdentity = Guid.NewGuid().ToString("N"), LocalProfileNonce = null };

    internal static string Proof(string name, long length) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(name.ToUpperInvariant() + "/" +
            length.ToString(System.Globalization.CultureInfo.InvariantCulture))));

    internal void Validate()
    {
        if (!Supports(Version) || !Guid.TryParseExact(WebsiteAccountIdentity, "N", out _) ||
            (LocalProfileNonce != null && (!Guid.TryParseExact(LocalProfileNonce, "N", out _) || Version < KeyCredentialVersion)) ||
            Slots is not { Length: 2 } || Slots.Any(s => s == null || s.Salt?.Length != 32 ||
                !s.Salt.All(Uri.IsHexDigit) || s.Iterations is < 10000 or > 10000000 || s.Body is not { Length: >= 4096 }) ||
            Slots[0].Body.Length != Slots[1].Body.Length ||
            (Version >= KeyCredentialVersion) != Slots.Any(slot => slot.UsesKeyCredential) || Inventory == null ||
            Inventory.Any(p => p?.Length != 64 || !p.All(Uri.IsHexDigit)) ||
            Inventory.Distinct(StringComparer.Ordinal).Count() != Inventory.Length)
            throw new InvalidDataException("保险箱目录封装无效。");
    }

    internal VaultConfig LockedView() => new() { Version = Version, Envelope = this, WebsiteAccountIdentity = LocalWebsiteIdentity,
        RealSaltHex = Slots[0].Salt, Iterations = Slots[0].Iterations,
        DecoySaltHex = Slots[1].Salt, DecoyIterations = Slots[1].Iterations,
        RealUsesKeyCredential = Slots[0].UsesKeyCredential, DecoyUsesKeyCredential = Slots[1].UsesKeyCredential };

    internal static string Credential(byte[] key, bool useKeyCredential)
    {
        Span<byte> credential = stackalloc byte[32];
        try
        {
            if (useKeyCredential) HMACSHA256.HashData(key, "StealthWorkspace/catalog/password-key/v1"u8, credential);
            else SHA256.HashData(key, credential);
            return Convert.ToHexString(credential);
        }
        finally { CryptographicOperations.ZeroMemory(credential); }
    }

    internal string CredentialForKey(int index, byte[] key) => Credential(key, Slots[index].UsesKeyCredential);
    internal bool MatchesKey(int index, byte[] key) => Matches(index, CredentialForKey(index, key));
    internal VaultConfig OpenWithKey(int index, byte[] key) => Open(index, CredentialForKey(index, key));

    // Legacy slots accept their historical verifier. New slots require a
    // domain-separated credential derived directly from the stretched password key.
    private static AesGcm Cipher(CatalogSlot slot, string credential, int index)
    {
        byte[] seed = Convert.FromHexString(credential);
        Span<byte> key = stackalloc byte[32];
        try
        {
            HKDF.DeriveKey(HashAlgorithmName.SHA256, seed, key, Convert.FromHexString(slot.Salt),
                index == 0 ? "StealthWorkspace/catalog/v3/0"u8 : "StealthWorkspace/catalog/v3/1"u8);
            return new AesGcm(key, 16);
        }
        finally { CryptographicOperations.ZeroMemory(seed); CryptographicOperations.ZeroMemory(key); }
    }

    private static void Encrypt(AesGcm aes, ReadOnlySpan<byte> plain, Span<byte> frame, ReadOnlySpan<byte> aad)
    {
        RandomNumberGenerator.Fill(frame[..12]);
        aes.Encrypt(frame[..12], plain, frame[Frame..], frame[12..Frame], aad);
    }

    private static void Decrypt(AesGcm aes, ReadOnlySpan<byte> frame, Span<byte> plain, ReadOnlySpan<byte> aad) =>
        aes.Decrypt(frame[..12], frame[Frame..], frame[12..Frame], plain, aad);

    internal bool Matches(int index, string credential)
    {
        using var aes = Cipher(Slots[index], credential, index);
        Span<byte> length = stackalloc byte[4];
        try { Decrypt(aes, Slots[index].Body.AsSpan(0, Prefix), length, "length"u8); return true; }
        catch (AuthenticationTagMismatchException) { return false; }
    }

    private Space OpenSlot(int index, string credential)
    {
        var slot = Slots[index];
        using var aes = Cipher(slot, credential, index);
        Span<byte> encoded = stackalloc byte[4];
        Decrypt(aes, slot.Body.AsSpan(0, Prefix), encoded, "length"u8);
        int length = BinaryPrimitives.ReadInt32LittleEndian(encoded);
        if (length < 0 || length > slot.Body.Length - Prefix - Frame) throw new InvalidDataException("目录长度无效。");
        byte[] plain = new byte[length];
        try
        {
            Decrypt(aes, slot.Body.AsSpan(Prefix, Frame + length), plain, "space"u8);
            return JsonSerializer.Deserialize<Space>(plain) ?? throw new InvalidDataException("保险箱目录无效。");
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    internal VaultConfig Open(int index, string credential)
    {
        var config = LockedView();
        var space = OpenSlot(index, credential);
        if (index == 0 && Slots[0].UsesKeyCredential && space.BoundWebsiteIdentity != WebsiteAccountIdentity)
            throw new InvalidDataException("网站账户身份与已认证的主目录不一致。");
        config.RecoveryKey = space.RecoveryKey;
        config.NeedsMediaUpgrade = space.UpgradeMedia;
        if (index == 0)
        {
            config.RealHashHex = credential;
            config.Items = space.Items;
            config.MediaDirectory = space.MediaDirectory ?? MediaDirectory.Empty;
            config.BookmarksMigrated = space.Migrated;
            config.Bookmarks = space.Bookmarks ?? [];
            config.BookmarkFolders = space.Folders ?? [];
            config.DecoyHashHex = space.ManagedSlot ?? "";
            if (space.ManagedSlot != null)
            {
                var peer = OpenSlot(1, space.ManagedSlot);
                config.DecoyItems = peer.Items;
                config.DecoyMediaDirectory = peer.MediaDirectory ?? MediaDirectory.Empty;
                config.PeerNeedsMediaUpgrade = peer.UpgradeMedia;
            }
            else config.DecoySaltHex = "";
        }
        else
        {
            config.DecoyHashHex = credential;
            config.DecoyItems = space.Items;
            config.DecoyMediaDirectory = space.MediaDirectory ?? MediaDirectory.Empty;
            config.OtherProofs = Inventory.Except(space.Items.Select(i => Proof(i.StoredFileName, i.FileSizeBytes))).ToArray();
        }
        // A restored backup can contain V1 payloads even if its catalog had no migration flag.
        // These proofs reveal only which already-visible media headers use the old format.
        if (LegacyMedia is { Length: > 0 })
        {
            var legacy = LegacyMedia.ToHashSet(StringComparer.Ordinal);
            bool ContainsLegacy(IEnumerable<VaultItem> items) => items.Any(i => legacy.Contains(Proof(i.StoredFileName, i.FileSizeBytes)));
            config.NeedsMediaUpgrade |= ContainsLegacy(index == 0 ? config.Items : config.DecoyItems);
            if (index == 0) config.PeerNeedsMediaUpgrade |= ContainsLegacy(config.DecoyItems);
        }
        return config;
    }

    private static CatalogSlot Seal(string salt, int iterations, int index, string credential, bool usesKeyCredential, Space space)
    {
        byte[] plain = JsonSerializer.SerializeToUtf8Bytes(space);
        try
        {
            byte[] body = new byte[checked(Prefix + Frame + plain.Length)];
            var slot = new CatalogSlot(salt, iterations, body, usesKeyCredential);
            using var aes = Cipher(slot, credential, index);
            Span<byte> length = stackalloc byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(length, plain.Length);
            Encrypt(aes, length, body.AsSpan(0, Prefix), "length"u8);
            Encrypt(aes, plain, body.AsSpan(Prefix), "space"u8);
            return slot;
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    internal static VaultCatalog Pack(VaultConfig config, string identity)
    {
        config.RecoveryKey ??= Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var previous = config.Envelope;
        bool secondaryOnly = config.OtherProofs != null;
        string? managed = config.DecoyHashHex.Length == 0 ? null : config.DecoyHashHex;
        var first = secondaryOnly ? previous!.Slots[0] : Seal(config.RealSaltHex, config.Iterations, 0,
            config.RealHashHex, config.RealUsesKeyCredential, new(config.Items, config.RecoveryKey, managed, config.Bookmarks, config.BookmarkFolders, config.BookmarksMigrated, config.NeedsMediaUpgrade, config.MediaDirectory,
                config.RealUsesKeyCredential ? identity : null));
        var second = managed != null ? Seal(config.DecoySaltHex, config.DecoyIterations, 1, managed, config.DecoyUsesKeyCredential,
                new(config.DecoyItems, config.RecoveryKey, null, null, null, UpgradeMedia: secondaryOnly ? config.NeedsMediaUpgrade : config.PeerNeedsMediaUpgrade, MediaDirectory: config.DecoyMediaDirectory))
            : new CatalogSlot(previous?.Slots[1].Salt ?? Convert.ToHexString(RandomNumberGenerator.GetBytes(16)),
                previous?.Slots[1].Iterations ?? config.Iterations, [], previous?.Slots[1].UsesKeyCredential ?? config.DecoyUsesKeyCredential);
        int size = checked((Math.Max(first.Body.Length, second.Body.Length) + 4095) / 4096 * 4096);
        var real = config.OtherProofs ?? config.Items.Select(i => Proof(i.StoredFileName, i.FileSizeBytes)).ToArray();
        // RC2.1.1 opens only envelope v3. Once folder metadata exists it must
        // refuse the whole vault instead of dropping unknown fields on write.
        bool folders = previous?.SupportsFolders == true || config.MediaDirectory.Folders.Count != 0 || config.DecoyMediaDirectory.Folders.Count != 0;
        int version = first.UsesKeyCredential || second.UsesKeyCredential
            ? (folders ? KeyCredentialFoldersVersion : KeyCredentialVersion)
            : (folders ? MediaFoldersVersion : InitialVersion);
        return new(version, secondaryOnly ? previous!.WebsiteAccountIdentity : identity, [Pad(first, size), Pad(second, size)],
            real.Concat(config.DecoyItems.Select(i => Proof(i.StoredFileName, i.FileSizeBytes))).Order(StringComparer.Ordinal).ToArray(),
            secondaryOnly && previous!.LegacyMedia is { Length: > 0 } pending
                ? pending.Intersect(real, StringComparer.Ordinal).ToArray() : null,
            secondaryOnly ? previous!.LocalProfileNonce : null);
    }

    private static CatalogSlot Pad(CatalogSlot slot, int size)
    {
        if (slot.Body.Length == size) return slot;
        byte[] bytes = new byte[size];
        slot.Body.CopyTo(bytes, 0);
        RandomNumberGenerator.Fill(bytes.AsSpan(slot.Body.Length));
        return slot with { Body = bytes };
    }

    internal VaultCatalog UpgradePrimaryCredential(byte[] key)
    {
        // Read the actual generation being converted. Its bookmarks, inventory
        // and secondary slot may differ from those in the other generation.
        string oldCredential = CredentialForKey(0, key);
        var primary = OpenSlot(0, oldCredential);
        if (Slots[0].UsesKeyCredential)
        {
            if (primary.BoundWebsiteIdentity != WebsiteAccountIdentity) throw new InvalidDataException("备用目录的网站账户身份不一致。");
            return this;
        }
        var first = Seal(Slots[0].Salt, Slots[0].Iterations, 0, Credential(key, true), true, primary with { BoundWebsiteIdentity = WebsiteAccountIdentity });
        int size = checked((Math.Max(first.Body.Length, Slots[1].Body.Length) + 4095) / 4096 * 4096);
        return this with { Version = SupportsFolders ? KeyCredentialFoldersVersion : KeyCredentialVersion,
            Slots = [Pad(first, size), Pad(Slots[1], size)] };
    }
}

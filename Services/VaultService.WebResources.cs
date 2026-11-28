using System.Security.Cryptography;
using StealthWorkspace.Models;

namespace StealthWorkspace.Services;

public partial class VaultService
{
    private sealed record WebImport(string? Host, long? ContentLength, bool AllowEmpty, byte[]? Icon);
    private CancellationTokenSource? _activeWebImport;
    private CancellationTokenSource? _exportLifetime;

    internal async Task<(VaultItem Item, bool IsDuplicate)> ImportWebResourceAsync(Stream source, string fileName,
        string? pageUrl, IProgress<double>? progress = null, CancellationToken cancellationToken = default,
        long? contentLength = null, bool allowEmpty = false, byte[]? sourceIcon = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (!source.CanRead || contentLength < 0) throw new InvalidDataException("网页资源无法读取。");
        long epoch = CaptureUnlockEpoch();
        var web = new WebImport(WebSourceHost(pageUrl), contentLength, allowEmpty, ValidSiteIcon(sourceIcon) ? sourceIcon : null);
        fileName = BrowserDownloadPath.SanitizeName(fileName);
        using var operation = await EnterMutationAsync(cancellationToken).ConfigureAwait(false);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        lock (_sync)
        {
            RequireUnlockEpoch(epoch);
            _activeWebImport = lifetime;
        }
        try
        {
            var result = await ImportStreamCoreAsync(source, fileName, epoch, progress, lifetime.Token, web: web).ConfigureAwait(false);
            if (!result.IsDuplicate) RefreshVisibleItems();
            progress?.Report(1);
            return result;
        }
        finally { lock (_sync) _activeWebImport = null; }
    }

    // Called under _sync at all credential-generation transitions. CancelAsync
    // signals readers immediately without running their callbacks on the UI thread.
    private void AdvanceUnlockEpoch()
    {
        _unlockEpoch++;
        if (_exportLifetime != null) _ = _exportLifetime.CancelAsync();
        if (_upgradeToken != null) _ = _upgradeToken.CancelAsync();
        if (_activeWebImport != null) _ = _activeWebImport.CancelAsync();
    }

    internal static bool ValidSiteIcon(byte[]? bytes) => bytes is { Length: >= 33 and <= 4096 } &&
        bytes.AsSpan(0, 8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }) &&
        System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(16)) is > 0 and <= 64 &&
        System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(20)) is > 0 and <= 64;

    private static string? WebSourceHost(string? pageUrl)
    {
        if (!Uri.TryCreate(pageUrl, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")) return null;
        try
        {
            string host = uri.IdnHost.TrimEnd('.').ToLowerInvariant();
            return IsValidWebHost(host) ? host : null;
        }
        catch (UriFormatException) { return null; }
    }

    private static bool IsValidWebHost(string? host) => host is { Length: > 0 and <= 253 }
        && !host.Contains('%') && Uri.CheckHostName(host) is UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6;

    // Only equal-sized entries in the current space can be duplicates. Old
    // catalogs have no fingerprints. Learn their hashes on demand during the
    // same atomic catalog write, never by decrypting an entire library at startup.
    private VaultItem? FindWebDuplicate(VaultItem incoming, long epoch, Dictionary<VaultItem, string> legacyHashes,
        CancellationToken token)
    {
        VaultItem[] candidates;
        lock (_sync)
        {
            RequireUnlockEpoch(epoch);
            candidates = CurrentItemListLocked(_isDecoyMode).Where(entry => entry.FileSizeBytes == incoming.FileSizeBytes
                && (entry.ContentSha256 == null || string.Equals(entry.ContentSha256, incoming.ContentSha256, StringComparison.OrdinalIgnoreCase)))
                .OrderBy(entry => entry.ContentSha256 == null).ToArray();
        }
        if (candidates.Length == 0) return null;
        byte[] buffer = new byte[64 * 1024];
        try
        {
            foreach (var candidate in candidates)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    if (!SafeFileSystem.IsPlainWorkspacePath(Path.Combine(_mediaFolder, candidate.StoredFileName))) continue;
                    // Authenticate the previous copy before discarding new bytes.
                    // A missing or damaged payload must never report a successful duplicate.
                    using var previous = OpenDecryptedStream(candidate);
                    using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                    int count;
                    while ((count = previous.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        token.ThrowIfCancellationRequested();
                        hash.AppendData(buffer, 0, count);
                    }
                    string actual = Convert.ToHexString(hash.GetHashAndReset());
                    if (candidate.ContentSha256 == null) legacyHashes[candidate] = actual;
                    if (actual == incoming.ContentSha256) return candidate;
                }
                catch (Exception ex) when (ex is IOException or CryptographicException or InvalidDataException or UnauthorizedAccessException)
                {
                    // Keep the original entry available for manual recovery.
                    AppLog.Warn("媒体库中的已有副本无法验证，保留新资源。");
                }
            }
            return null;
        }
        finally { CryptographicOperations.ZeroMemory(buffer); }
    }

    private void NotifyWebCollectionChanged(VaultItem item) => OnUiContext(() =>
    {
        int index = VisibleItems.IndexOf(item);
        if (index < 0) return;
        item.NotifySourceChanged();
        VisibleItems[index] = item; // Re-evaluate the active gallery search and source filter.
    });
}

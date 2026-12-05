using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using StealthWorkspace.Models;
using StealthWorkspace.Services.CloudSync;

namespace StealthWorkspace.Services;

public partial class VaultService
{
    internal sealed class CloudSyncSnapshot
    {
        internal required long Epoch { get; init; }
        internal required VaultCatalog Catalog { get; init; }
        internal required string RealSaltHex { get; init; }
        internal required string RealHashHex { get; init; }
        internal required int BookmarkCount { get; init; }
        internal required int MediaCount { get; init; }
        internal required List<CloudSyncBlobEntry> Blobs { get; init; }
        internal required Dictionary<string, string> BlobPaths { get; init; }
        internal required string MediaFolder { get; init; }
        internal required string VaultRoot { get; init; }
    }

    internal async Task<CloudSyncSnapshot> CaptureCloudSyncSnapshotAsync(bool includeMedia, CancellationToken ct)
    {
        long epoch = CaptureUnlockEpoch();
        VaultCatalog catalog;
        string realSalt;
        string realHash;
        int bookmarkCount;
        List<VaultItem> allItems;

        using (await EnterMutationAsync(ct))
        {
            lock (_sync)
            {
                EnsureUnlocked(requireReal: true);
                RequireUnlockEpoch(epoch);
                VaultConfig cfg = _config ?? throw new InvalidOperationException("保险箱未加载。");
                catalog = cfg.Envelope ?? VaultCatalog.Pack(cfg, WebsiteIdentityFor(cfg));
                realSalt = cfg.RealSaltHex;
                realHash = cfg.RealHashHex;
                bookmarkCount = cfg.Bookmarks.Count;
                allItems = cfg.Items.Concat(cfg.DecoyItems).ToList();
            }
        }

        var blobs = new List<CloudSyncBlobEntry>();
        var paths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (includeMedia)
        {
            foreach (VaultItem item in allItems)
            {
                ct.ThrowIfCancellationRequested();
                if (!IsCurrentUnlockSession(epoch, decoy: false))
                    throw new OperationCanceledException("保险箱会话已变化，同步已取消。");
                string name = item.StoredFileName;
                if (!IsSafeFileName(name) || !name.EndsWith(".svault", StringComparison.OrdinalIgnoreCase)) continue;
                if (paths.ContainsKey(name)) continue;
                string fullPath = Path.Combine(_mediaFolder, name);
                if (!File.Exists(fullPath) || !SafeFileSystem.IsPlainWorkspacePath(fullPath)) continue;

                using var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
                long length = fs.Length;
                string sha = Convert.ToHexString(await SHA256.HashDataAsync(fs, ct));
                blobs.Add(new CloudSyncBlobEntry(name, length, sha));
                paths[name] = fullPath;
            }
        }

        return new CloudSyncSnapshot
        {
            Epoch = epoch,
            Catalog = catalog,
            RealSaltHex = realSalt,
            RealHashHex = realHash,
            BookmarkCount = bookmarkCount,
            MediaCount = allItems.Count,
            Blobs = blobs,
            BlobPaths = paths,
            MediaFolder = _mediaFolder,
            VaultRoot = _vaultRoot
        };
    }

    internal bool IsCloudSyncSessionValid(long epoch) => IsCurrentUnlockSession(epoch, decoy: false);

    internal string GetMediaFolderPath() => _mediaFolder;

    internal string GetVaultRootPath() => _vaultRoot;

    internal (byte[] MasterKeyCopy, string RealSaltHex, int Iterations) CopyUnlockedCloudKeyMaterial()
    {
        lock (_sync)
        {
            EnsureUnlocked(requireReal: true);
            if (_currentKey == null || _currentKey.Length != CryptoService.KeySize || _config == null)
                throw new InvalidOperationException("主保险箱密钥未就绪，请重新解锁后重试。");
            byte[] copy = new byte[_currentKey.Length];
            Buffer.BlockCopy(_currentKey, 0, copy, 0, _currentKey.Length);
            return (copy, _config.RealSaltHex, _config.Iterations);
        }
    }

    internal bool TryOpenRemoteCatalogForCurrentVault(VaultCatalog remoteCatalog, out VaultConfig? opened, out string error)
    {
        opened = null;
        error = string.Empty;
        string realHash;
        string localSalt;
        lock (_sync)
        {
            if (!_isUnlocked || _isDecoyMode || _config == null)
            {
                error = "请先解锁主保险箱后再执行云端同步。";
                return false;
            }
            realHash = _config.RealHashHex;
            localSalt = _config.RealSaltHex;
        }

        if (!string.Equals(remoteCatalog.Slots[0].Salt, localSalt, StringComparison.OrdinalIgnoreCase) ||
            !remoteCatalog.Matches(0, realHash))
        {
            error = "云端保险箱的密钥与本机不一致（可能是另一套独立初始化的保险箱）。若要在新设备上接管云端数据，请在首次设置页使用「从云端同步恢复」。";
            return false;
        }

        try
        {
            opened = remoteCatalog.Open(0, realHash);
            return true;
        }
        catch (Exception ex)
        {
            error = $"无法解开云端保险箱目录：{ex.Message}";
            return false;
        }
    }

    internal async Task<(VaultCatalog PackedCatalog, int TotalBookmarks, int TotalMediaItems)> ApplyCloudSyncCatalogAsync(
        long epoch,
        VaultConfig remoteOpened,
        string? stagedMediaDir,
        CloudSyncMode mode,
        bool includeMedia,
        CancellationToken ct)
    {
        using (await EnterMutationAsync(ct))
        {
            var movedFiles = new List<string>();
            bool committed = false;
            try
            {
                VaultCatalog packed;
                int bookmarkCount;
                int mediaCount;

                lock (_sync)
                {
                    EnsureUnlocked(requireReal: true);
                    RequireUnlockEpoch(epoch);
                    VaultConfig local = _config ?? throw new InvalidOperationException("保险箱未加载。");
                    VaultConfig next = local.Snapshot();

                    if (!string.IsNullOrEmpty(stagedMediaDir) && Directory.Exists(stagedMediaDir))
                    {
                        EnsureMediaDirectory();
                        foreach (string stagedFile in Directory.EnumerateFiles(stagedMediaDir, "*.svault"))
                        {
                            string name = Path.GetFileName(stagedFile);
                            if (!IsSafeFileName(name)) continue;
                            string target = Path.Combine(_mediaFolder, name);
                            if (File.Exists(target)) continue;
                            File.Move(stagedFile, target);
                            movedFiles.Add(target);
                        }
                    }

                    if (mode == CloudSyncMode.ForceDownload)
                    {
                        next.Bookmarks = remoteOpened.Bookmarks;
                        next.BookmarkFolders = remoteOpened.BookmarkFolders;
                        next.BookmarksMigrated = true;
                        if (includeMedia)
                        {
                            next.Items = FilterAvailableMedia(remoteOpened.Items);
                            next.MediaDirectory = remoteOpened.MediaDirectory;
                            if (!string.IsNullOrEmpty(remoteOpened.DecoyHashHex))
                            {
                                next.DecoySaltHex = remoteOpened.DecoySaltHex;
                                next.DecoyHashHex = remoteOpened.DecoyHashHex;
                                next.DecoyIterations = remoteOpened.DecoyIterations;
                                next.DecoyItems = FilterAvailableMedia(remoteOpened.DecoyItems);
                                next.DecoyMediaDirectory = remoteOpened.DecoyMediaDirectory;
                            }
                        }
                    }
                    else
                    {
                        next.BookmarkFolders = MergeBookmarkFolders(local.BookmarkFolders, remoteOpened.BookmarkFolders);
                        next.Bookmarks = MergeBookmarks(local.Bookmarks, remoteOpened.Bookmarks);
                        next.BookmarksMigrated = true;
                        if (includeMedia)
                        {
                            next.Items = MergeVaultItems(local.Items, FilterAvailableMedia(remoteOpened.Items));
                            next.MediaDirectory = MergeMediaDirectories(local.MediaDirectory, remoteOpened.MediaDirectory);
                            if (!string.IsNullOrEmpty(remoteOpened.DecoyHashHex) &&
                                (string.IsNullOrEmpty(local.DecoyHashHex) || string.Equals(local.DecoyHashHex, remoteOpened.DecoyHashHex, StringComparison.OrdinalIgnoreCase)))
                            {
                                next.DecoySaltHex = remoteOpened.DecoySaltHex;
                                next.DecoyHashHex = remoteOpened.DecoyHashHex;
                                next.DecoyIterations = remoteOpened.DecoyIterations;
                                next.DecoyItems = MergeVaultItems(local.DecoyItems, FilterAvailableMedia(remoteOpened.DecoyItems));
                                next.DecoyMediaDirectory = MergeMediaDirectories(local.DecoyMediaDirectory, remoteOpened.DecoyMediaDirectory);
                            }
                        }
                    }

                    SanitizeConfig(next);
                    SaveConfigOrThrow(next);
                    _config = next;
                    packed = next.Envelope!;
                    bookmarkCount = next.Bookmarks.Count;
                    mediaCount = next.Items.Count + next.DecoyItems.Count;
                    committed = true;
                }

                RefreshVisibleItems();
                return (packed, bookmarkCount, mediaCount);
            }
            finally
            {
                if (!committed)
                {
                    foreach (string path in movedFiles) TryDelete(path);
                }
            }
        }
    }

    internal async Task<int> RestoreFromCloudSyncAsync(
        VaultCatalog remoteCatalog,
        string stagedMediaDir,
        IReadOnlyList<CloudSyncBlobEntry> downloadedBlobs,
        CancellationToken ct)
    {
        using var op = await EnterMutationAsync(ct);
        EnsureRestoreTargetHasNoCatalog();
        remoteCatalog.Validate();

        var proofs = remoteCatalog.Inventory.ToHashSet(StringComparer.Ordinal);
        var legacy = new List<string>();
        var verifiedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (CloudSyncBlobEntry entry in downloadedBlobs)
        {
            ct.ThrowIfCancellationRequested();
            if (!IsSafeFileName(entry.Name) || !entry.Name.EndsWith(".svault", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("云端媒体文件名不合法。");
            string filePath = Path.Combine(stagedMediaDir, entry.Name);
            if (!File.Exists(filePath))
                throw new InvalidDataException($"缺少已下载的加密媒体：{entry.Name}");
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, true);
            var header = CryptoService.ReadHeader(fs, fs.Length, ct);
            if (header.Format == VaultFileFormat.LegacyV1)
                legacy.Add(VaultCatalog.Proof(entry.Name, header.PlainLength));
            proofs.Remove(VaultCatalog.Proof(entry.Name, header.PlainLength));
            verifiedNames.Add(entry.Name);
        }

        // Fresh local browser account identity so restored machine gets its own WebView2 profile.
        VaultCatalog localCatalog = remoteCatalog with
        {
            WebsiteAccountIdentity = Guid.NewGuid().ToString("N"),
            LegacyMedia = legacy.Count > 0 ? legacy.ToArray() : remoteCatalog.LegacyMedia
        };

        var moved = new List<string>();
        bool committed = false;
        string catalogTemp = Path.Combine(_vaultRoot, ".cloud-restore-" + Guid.NewGuid().ToString("N") + ".dat");
        try
        {
            WriteCatalogTemp(catalogTemp, ProtectCatalog(localCatalog));
            lock (_sync)
            {
                EnsureRestoreTargetHasNoCatalog();
                foreach (string name in verifiedNames)
                {
                    ct.ThrowIfCancellationRequested();
                    string src = Path.Combine(stagedMediaDir, name);
                    string dst = Path.Combine(_mediaFolder, name);
                    if (!File.Exists(dst))
                    {
                        File.Move(src, dst);
                        moved.Add(dst);
                    }
                }
                File.Move(catalogTemp, _configPath);
                committed = true;
                LoadConfig();
                UpgradeLegacyCatalog();
            }
            return verifiedNames.Count;
        }
        finally
        {
            if (!committed)
            {
                foreach (string p in moved) TryDelete(p);
                TryDelete(catalogTemp);
            }
        }
    }

    private List<VaultItem> FilterAvailableMedia(List<VaultItem> items)
    {
        var list = new List<VaultItem>(items.Count);
        foreach (VaultItem item in items)
        {
            if (item == null || !IsSafeFileName(item.StoredFileName)) continue;
            string full = Path.Combine(_mediaFolder, item.StoredFileName);
            if (File.Exists(full)) list.Add(item);
        }
        return list;
    }

    private static List<VaultItem> MergeVaultItems(List<VaultItem> local, List<VaultItem> remote)
    {
        var merged = new List<VaultItem>(local.Count + remote.Count);
        var seenFile = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenId = new HashSet<string>(StringComparer.Ordinal);
        foreach (VaultItem item in local)
        {
            if (item == null || !seenFile.Add(item.StoredFileName)) continue;
            if (!string.IsNullOrWhiteSpace(item.Id)) seenId.Add(item.Id);
            merged.Add(item);
        }
        foreach (VaultItem item in remote)
        {
            if (item == null || !seenFile.Add(item.StoredFileName)) continue;
            if (!string.IsNullOrWhiteSpace(item.Id) && !seenId.Add(item.Id)) continue;
            merged.Add(item);
        }
        return merged;
    }

    private static MediaDirectory MergeMediaDirectories(MediaDirectory local, MediaDirectory remote)
    {
        var byId = new Dictionary<string, MediaFolder>(StringComparer.Ordinal);
        var result = ImmutableList.CreateBuilder<MediaFolder>();
        foreach (MediaFolder folder in local.Folders)
        {
            if (byId.TryAdd(folder.Id, folder)) result.Add(folder);
        }
        foreach (MediaFolder folder in remote.Folders)
        {
            if (byId.TryAdd(folder.Id, folder)) result.Add(folder);
        }
        return new MediaDirectory(result.ToImmutable());
    }

    private static ImmutableList<BookmarkFolder> MergeBookmarkFolders(
        ImmutableList<BookmarkFolder> local,
        ImmutableList<BookmarkFolder> remote)
    {
        var byId = new Dictionary<string, BookmarkFolder>(StringComparer.Ordinal);
        var builder = ImmutableList.CreateBuilder<BookmarkFolder>();
        foreach (BookmarkFolder folder in local)
        {
            if (byId.TryAdd(folder.Id, folder)) builder.Add(folder);
        }
        foreach (BookmarkFolder folder in remote)
        {
            if (byId.TryAdd(folder.Id, folder)) builder.Add(folder);
        }
        return builder.ToImmutable();
    }

    private static ImmutableList<BookmarkItem> MergeBookmarks(
        ImmutableList<BookmarkItem> local,
        ImmutableList<BookmarkItem> remote)
    {
        var seen = new HashSet<(string FolderId, string Url)>();
        var builder = ImmutableList.CreateBuilder<BookmarkItem>();
        foreach (BookmarkItem item in local)
        {
            var key = (item.FolderId ?? "", (item.Url ?? "").Trim().ToLowerInvariant());
            if (seen.Add(key)) builder.Add(item);
        }
        foreach (BookmarkItem item in remote)
        {
            var key = (item.FolderId ?? "", (item.Url ?? "").Trim().ToLowerInvariant());
            if (seen.Add(key)) builder.Add(item);
        }
        return builder.ToImmutable();
    }
}

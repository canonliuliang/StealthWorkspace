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
                if (!IsSafeFileName(name) || !name.EndsWith(".svault", StringComparison.OrdinalIgnoreCase) || paths.ContainsKey(name))
                    throw new InvalidDataException("本机目录含有无效或重复的媒体记录。");
                string fullPath = Path.Combine(_mediaFolder, name);
                if (!SafeFileSystem.IsPlainWorkspacePath(fullPath)) throw new IOException("本机媒体不可读取，未上传不完整的目录。");

                using var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
                long length = fs.Length;
                CryptoService.ValidateItemHeader(item, CryptoService.ReadHeader(fs, length, ct));
                fs.Position = 0;
                string sha = Convert.ToHexString(await SHA256.HashDataAsync(fs, ct));
                blobs.Add(new CloudSyncBlobEntry(name, length, sha));
                paths[name] = fullPath;
            }
        }

        return new CloudSyncSnapshot
        {
            Epoch = epoch,
            Catalog = catalog,
            BookmarkCount = bookmarkCount,
            MediaCount = allItems.Count,
            Blobs = blobs,
            BlobPaths = paths,
            MediaFolder = _mediaFolder,
            VaultRoot = _vaultRoot
        };
    }

    internal bool IsCloudSyncSessionValid(long epoch) => IsCurrentUnlockSession(epoch, decoy: false);

    internal bool MatchesCloudSalt(string salt, int iterations)
    {
        lock (_sync)
        {
            EnsureUnlocked(requireReal: true);
            return _config!.Iterations == iterations && string.Equals(_config.RealSaltHex,salt,StringComparison.OrdinalIgnoreCase);
        }
    }

    internal SyncEstimate CloudEstimate(long max)
    {
        int bookmarks, groups;
        long epoch;
        string[] files;
        lock (_sync)
        {
            EnsureUnlocked(requireReal: true);
            var c = _config!;
            epoch = CollectionEpoch;
            bookmarks = c.Bookmarks.Count;
            groups = c.BookmarkFolders.Count(f => f.IsTabGroup);
            files = c.Items.Concat(c.DecoyItems).Select(x => x.StoredFileName).ToArray();
        }
        long bytes = 0;
        int large = 0;
        foreach (string name in files)
        {
            if (!IsCloudSyncSessionValid(epoch)) throw new OperationCanceledException();
            if (!IsSafeFileName(name)) throw new InvalidDataException();
            var path = Path.Combine(_mediaFolder, name);
            if (!SafeFileSystem.IsPlainWorkspacePath(path)) throw new IOException("无法读取媒体。");
            long size = new FileInfo(path).Length;
            bytes = checked(bytes + size);
            if (max > 0 && size > max) large++;
        }
        if (!IsCloudSyncSessionValid(epoch)) throw new OperationCanceledException();
        return new(bookmarks, groups, files.Length, bytes, large);
    }

    internal string? CloudProfileIdentityForSession(long epoch)
    {
        lock (_sync) return IsCloudSyncSessionValid(epoch) ? WebsiteIdentityFor(_config!) : null;
    }

    internal string GetMediaFolderPath() => _mediaFolder;

    internal string GetVaultRootPath() => _vaultRoot;

    internal IDisposable PinCloudProfileOwner(string localIdentity)
    {
        // Keep the primary catalog unreplaceable until this short profile mutation commits.
        // Reset deletes this catalog before deleting either generation of the cloud profile.
        var lease = new FileStream(_configPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            if (!IsDefinitelyMissing(RemovalJournalPath) || TryLoadConfigFile(_configPath) is not { } disk ||
                WebsiteIdentityFor(disk) != localIdentity)
                throw new OperationCanceledException("云同步操作所属的本机保险箱已改变。");
            return lease;
        }
        catch { lease.Dispose(); throw; }
    }

    internal (byte[] MasterKeyCopy, string RealSaltHex, int Iterations, string LocalIdentity) CopyUnlockedCloudKeyMaterial()
    {
        lock (_sync)
        {
            EnsureUnlocked(requireReal: true);
            if (_currentKey == null || _currentKey.Length != CryptoService.KeySize || _config == null)
                throw new InvalidOperationException("主保险箱密钥未就绪，请重新解锁后重试。");
            byte[] copy = new byte[_currentKey.Length];
            Buffer.BlockCopy(_currentKey, 0, copy, 0, _currentKey.Length);
            return (copy, _config.RealSaltHex, _config.Iterations, WebsiteIdentityFor(_config));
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
            realHash = remoteCatalog.CredentialForKey(0, _currentKey!);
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

    internal static Dictionary<string, VaultItem> ValidateCloudMediaManifest(VaultConfig opened, IReadOnlyList<CloudSyncBlobEntry> blobs)
    {
        var items = ReadBackupItems(opened).Values.ToDictionary(item => item.StoredFileName, StringComparer.OrdinalIgnoreCase);
        if (items.Count != blobs.Count || blobs.Any(blob => !items.ContainsKey(blob.Name)))
            throw new InvalidDataException("云端媒体清单与保险箱目录不一致。");
        return items;
    }

    internal async Task<(VaultCatalog PackedCatalog, int TotalBookmarks, int TotalMediaItems)> ApplyCloudSyncCatalogAsync(
        long epoch,
        VaultCatalog expected,
        VaultConfig merged,
        string? stagedMediaDir,
        IReadOnlyList<CloudSyncBlobEntry> downloaded,
        bool includeMedia,
        bool includeBookmarks,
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

                // An earlier sync may have retired a reference without destroying the
                // ciphertext. Reuse an identical file only after hashing it again.
                var reusable = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var blob in downloaded)
                {
                    if (!IsSafeFileName(blob.Name)) throw new InvalidDataException("媒体名称无效。");
                    string path = Path.Combine(_mediaFolder,blob.Name);
                    if (!File.Exists(path)) continue;
                    if (!SafeFileSystem.IsPlainWorkspacePath(path)) throw new IOException("本地文件路径无效。");
                    using var file = new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read,131072,true);
                    if (file.Length != blob.Length ||
                        !Convert.ToHexString(await SHA256.HashDataAsync(file,ct)).Equals(blob.Sha256,StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("已有同名加密文件，已保留原文件。");
                    reusable.Add(blob.Name);
                }
                lock (_sync)
                {
                    EnsureUnlocked(requireReal: true);
                    RequireUnlockEpoch(epoch);
                    VaultConfig local = _config ?? throw new InvalidOperationException("保险箱未加载。");
                    if (local.Envelope != null && !ReferenceEquals(local.Envelope,expected))
                        throw new InvalidOperationException("同步期间本机资料已更改，请重新同步。");
                    VaultConfig next = local.Snapshot();

                    if (!string.IsNullOrEmpty(stagedMediaDir) && Directory.Exists(stagedMediaDir))
                    {
                        EnsureMediaDirectory();
                        foreach (var blob in downloaded)
                        {
                            ct.ThrowIfCancellationRequested();
                            string name = blob.Name;
                            string stagedFile = Path.Combine(stagedMediaDir, name);
                            if (!IsSafeFileName(name) || !SafeFileSystem.IsPlainWorkspacePath(stagedFile))
                                throw new InvalidDataException("下载暂存文件不可安全读取。");
                            string target = Path.Combine(_mediaFolder, name);
                            if (reusable.Contains(name)) continue;
                            File.Move(stagedFile, target);
                            movedFiles.Add(target);
                        }
                    }

                    ct.ThrowIfCancellationRequested();
                    if (includeBookmarks)
                    {
                        next.Bookmarks = merged.Bookmarks;
                        next.BookmarkFolders = merged.BookmarkFolders;
                        next.BookmarksMigrated = true;
                    }
                    if (includeMedia)
                    {
                        next.Items = FilterAvailableMedia(merged.Items);
                        next.MediaDirectory = merged.MediaDirectory;
                        SyncBaseline.CopySecondaryCredential(next,merged);
                        next.DecoyItems = FilterAvailableMedia(merged.DecoyItems);
                        next.DecoyMediaDirectory = merged.DecoyMediaDirectory;
                    }
                    // Deletions from a peer retire the catalog reference only. Never
                    // shred an encrypted file based on a remote metadata operation.
                    SyncBaseline.Validate(next,includeMedia);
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

    internal async Task<(int Count, string LocalIdentity)> RestoreFromCloudSyncAsync(
        VaultCatalog remoteCatalog,
        string stagedMediaDir,
        IReadOnlyList<CloudSyncBlobEntry> downloadedBlobs,
        CancellationToken ct,
        IReadOnlyDictionary<string, VaultItem>? expectedItems = null)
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
            if (!IsSafeFileName(entry.Name) || !entry.Name.EndsWith(".svault", StringComparison.OrdinalIgnoreCase) || !verifiedNames.Add(entry.Name))
                throw new InvalidDataException("云端媒体文件名不合法。");
            string filePath = Path.Combine(stagedMediaDir, entry.Name);
            if (!SafeFileSystem.IsPlainWorkspacePath(filePath))
                throw new InvalidDataException($"缺少已下载的加密媒体：{entry.Name}");
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, true);
            var header = CryptoService.ReadHeader(fs, fs.Length, ct);
            if (expectedItems != null) CryptoService.ValidateItemHeader(expectedItems[entry.Name], header);
            string proof = VaultCatalog.Proof(entry.Name, header.PlainLength);
            if (fs.Length != entry.Length || !proofs.Remove(proof))
                throw new InvalidDataException("云端媒体与目录不匹配。");
            if (header.Format == VaultFileFormat.LegacyV1)
                legacy.Add(proof);
        }
        if (proofs.Count != 0) throw new InvalidDataException("云端快照缺少目录引用的媒体，未写入本机。");
        var matching = await VerifyExistingRestoreMediaAsync(downloadedBlobs.ToDictionary(blob => blob.Name,
            blob => new BackupEntry(blob.Name, blob.Length, blob.Sha256), StringComparer.OrdinalIgnoreCase), ct);

        // Fresh local browser account identity so restored machine gets its own WebView2 profile.
        VaultCatalog localCatalog = remoteCatalog.WithFreshBrowserProfile() with
        {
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
                    if (matching.ContainsKey(name)) continue;
                    string src = Path.Combine(stagedMediaDir, name);
                    string dst = Path.Combine(_mediaFolder, name);
                    File.Move(src, dst);
                    moved.Add(dst);
                }
                CheckRestoreMediaUnchanged(matching, moved);
                ct.ThrowIfCancellationRequested();
                File.Move(catalogTemp, _configPath);
                committed = true;
                LoadConfig();
                UpgradeLegacyCatalog();
            }
            return (verifiedNames.Count, localCatalog.LocalWebsiteIdentity);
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
            if (item == null || !IsSafeFileName(item.StoredFileName)) throw new InvalidDataException("云端媒体名称无效。");
            string full = Path.Combine(_mediaFolder, item.StoredFileName);
            if (!SafeFileSystem.IsPlainWorkspacePath(full)) throw new IOException("云端目录引用的媒体缺失，未提交变更。");
            list.Add(item);
        }
        return list;
    }

}

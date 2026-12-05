using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace StealthWorkspace.Services.CloudSync;

public sealed class CloudSyncService
{
    private const string ManifestKey = "sync-v1/manifest.sealed";
    private const string CatalogKey = "sync-v1/catalog.sealed";
    private const string BlobPrefix = "sync-v1/blobs/";

    private static readonly Lazy<CloudSyncService> Shared = new(() => new CloudSyncService(VaultService.Instance, SettingsService.Instance));
    public static CloudSyncService Instance => Shared.Value;

    private readonly VaultService _vault;
    private readonly SettingsService? _settings;
    private readonly CloudSyncProfileStore _store;
    private readonly SemaphoreSlim _syncLock = new(1, 1);

    public event Action? StateChanged;
    public bool IsSyncing => _syncLock.CurrentCount == 0;

    internal CloudSyncService(VaultService vault, SettingsService? settings = null, string? dataRootOverride = null)
    {
        _vault = vault ?? throw new ArgumentNullException(nameof(vault));
        _settings = settings;
        _store = new CloudSyncProfileStore(dataRootOverride ?? vault.GetVaultRootPath());
    }

    public (CloudSyncConfig Config, CloudSyncState State) LoadProfile()
    {
        var profile = _store.Load();
        return (profile.Config.Clone(), profile.State);
    }

    public void SaveConfig(CloudSyncConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        var current = _store.Load();
        current.Config = config.Clone();
        _store.Save(current);
        StateChanged?.Invoke();
    }

    public void ClearConfig()
    {
        _store.Clear();
        StateChanged?.Invoke();
    }

    public string ExportPairingCode()
    {
        var profile = _store.Load();
        return CloudSyncCrypto.CreatePairingCode(profile.Config);
    }

    public async Task TestConnectionAsync(CloudSyncConfig config, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (string.IsNullOrWhiteSpace(config.SyncPassword) || config.SyncPassword.Length < CloudSyncCrypto.MinimumPasswordLength)
            throw new ArgumentException($"同步加密口令至少需要 {CloudSyncCrypto.MinimumPasswordLength} 个字符。");
        using ICloudSyncBackend backend = CloudSyncBackendFactory.Create(config);
        await backend.TestConnectionAsync(ct);

        byte[]? manifestFrame = await backend.GetBytesAsync(ManifestKey, ct);
        if (manifestFrame != null)
        {
            // Verify passphrase against existing remote manifest so typos are caught immediately!
            _ = CloudSyncCrypto.OpenManifest(manifestFrame, config.SyncPassword);
        }
    }

    public async Task<CloudSyncResult> SyncAsync(
        CloudSyncMode mode = CloudSyncMode.SmartMerge,
        IProgress<CloudSyncProgress>? progress = null,
        CancellationToken ct = default)
    {
        if (!_vault.IsUnlocked || _vault.IsDecoyMode)
            throw new InvalidOperationException("请先解锁主保险箱后再执行云端同步。");

        var persisted = _store.Load();
        CloudSyncConfig config = persisted.Config;
        if (!config.IsConfigured)
            throw new InvalidOperationException("尚未完成云端同步配置，请先填写存储信息与同步口令。");

        if (!await _syncLock.WaitAsync(0, ct))
            throw new InvalidOperationException("已有云端同步任务正在进行，请稍候。");

        string? downloadStage = null;
        try
        {
            using ICloudSyncBackend backend = CloudSyncBackendFactory.Create(config);
            progress?.Report(new CloudSyncProgress("正在连接云端并检查版本清单…", 0.05));

            var localSnapshot = await _vault.CaptureCloudSyncSnapshotAsync(config.SyncMediaVault, ct);
            string prePullLocalFingerprint = ComputeCatalogFingerprint(localSnapshot.Catalog);
            byte[]? remoteManifestBytes = await backend.GetBytesAsync(ManifestKey, ct);
            CloudSyncManifest? remoteManifest = remoteManifestBytes == null
                ? null
                : CloudSyncCrypto.OpenManifest(remoteManifestBytes, config.SyncPassword);

            if (remoteManifest != null && remoteManifest.SchemaVersion != 1)
                throw new InvalidDataException($"不支持的云端同步格式版本：{remoteManifest.SchemaVersion}");

            int downloadedBlobs = 0;
            long downloadedBytes = 0;
            int uploadedBlobs = 0;
            long uploadedBytes = 0;
            int deletedRemoteBlobs = 0;

            VaultCatalog finalCatalog = localSnapshot.Catalog;
            int totalBookmarks = localSnapshot.BookmarkCount;
            int totalMediaItems = localSnapshot.MediaCount;
            bool needUpload = false;
            string direction;

            // Step 1: Pull / Merge when remote exists and mode is not ForceUpload
            if (remoteManifest != null && mode != CloudSyncMode.ForceUpload)
            {
                bool remoteChanged = remoteManifest.Revision != persisted.State.LastSyncedRevision ||
                                     mode == CloudSyncMode.ForceDownload;
                if (remoteChanged)
                {
                    progress?.Report(new CloudSyncProgress($"发现云端版本 #{remoteManifest.Revision}，正在下载加密目录…", 0.15));
                    byte[] remoteCatalogBytes = await backend.GetBytesAsync(CatalogKey, ct)
                        ?? throw new InvalidDataException("云端缺少加密目录文件，无法同步。");
                    string remoteCatHash = Convert.ToHexString(SHA256.HashData(remoteCatalogBytes));
                    if (!string.Equals(remoteCatHash, remoteManifest.CatalogSha256, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("云端加密目录校验失败，数据可能已损坏。");

                    VaultCatalog remoteCatalog = CloudSyncCrypto.OpenCatalog(remoteCatalogBytes, config.SyncPassword);
                    if (!_vault.TryOpenRemoteCatalogForCurrentVault(remoteCatalog, out VaultConfig? remoteOpened, out string openError) || remoteOpened == null)
                        throw new InvalidOperationException(openError);

                    // Download missing media blobs if syncing media
                    downloadStage = Path.Combine(localSnapshot.VaultRoot, ".cloud-pull-" + Guid.NewGuid().ToString("N"));
                    Directory.CreateDirectory(downloadStage);

                    var toDownload = new List<CloudSyncBlobEntry>();
                    if (config.SyncMediaVault && remoteManifest.IncludesMedia)
                    {
                        foreach (CloudSyncBlobEntry blob in remoteManifest.Blobs)
                        {
                            if (!localSnapshot.BlobPaths.ContainsKey(blob.Name))
                                toDownload.Add(blob);
                        }
                    }

                    long totalDownSize = Math.Max(1, toDownload.Sum(b => b.Length));
                    long doneDownSize = 0;
                    for (int i = 0; i < toDownload.Count; i++)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (!_vault.IsCloudSyncSessionValid(localSnapshot.Epoch))
                            throw new OperationCanceledException("保险箱已锁定，同步已停止。");

                        CloudSyncBlobEntry blob = toDownload[i];
                        progress?.Report(new CloudSyncProgress($"正在下载加密媒体 ({i + 1}/{toDownload.Count})…", 0.2 + 0.35 * doneDownSize / totalDownSize));
                        string stagePath = Path.Combine(downloadStage, blob.Name);
                        string actualSha = await backend.DownloadFileAsync(
                            BlobPrefix + blob.Name, stagePath, blob.Length,
                            bytes =>
                            {
                                doneDownSize += bytes;
                                progress?.Report(new CloudSyncProgress($"正在下载加密媒体 ({i + 1}/{toDownload.Count})…", 0.2 + 0.35 * Math.Min(1.0, (double)doneDownSize / totalDownSize)));
                            }, ct);
                        if (!string.Equals(actualSha, blob.Sha256, StringComparison.OrdinalIgnoreCase))
                            throw new InvalidDataException($"云端加密媒体校验失败：{blob.Name}");
                        // Validate encrypted V1/V2 header before admitting into local vault
                        using (var fs = File.OpenRead(stagePath))
                            _ = CryptoService.ReadHeader(fs, fs.Length, ct);
                        downloadedBlobs++;
                        downloadedBytes += blob.Length;
                    }

                    progress?.Report(new CloudSyncProgress("正在合并收藏夹与保险库目录…", 0.58));
                    var applied = await _vault.ApplyCloudSyncCatalogAsync(
                        localSnapshot.Epoch, remoteOpened, downloadStage, mode, config.SyncMediaVault && remoteManifest.IncludesMedia, ct);
                    finalCatalog = applied.PackedCatalog;
                    totalBookmarks = applied.TotalBookmarks;
                    totalMediaItems = applied.TotalMediaItems;
                    _settings?.ReloadPrivateBookmarksFromVault();

                    if (mode == CloudSyncMode.ForceDownload)
                    {
                        persisted.State.LastSyncedRevision = remoteManifest.Revision;
                        persisted.State.LastSyncedCatalogSha256 = remoteManifest.CatalogSha256;
                        persisted.State.LastSyncedUtc = DateTime.UtcNow;
                        persisted.State.RemoteVaultIdentity = remoteManifest.VaultIdentity;
                        string pullSummary = $"已从云端覆盖同步（版本 #{remoteManifest.Revision}，下载 {downloadedBlobs} 个媒体，当前 {totalBookmarks} 条收藏 / {totalMediaItems} 个媒体）。";
                        persisted.State.LastSummary = pullSummary;
                        _store.Save(persisted);
                        StateChanged?.Invoke();
                        progress?.Report(new CloudSyncProgress("同步完成", 1.0));
                        return new CloudSyncResult("download", remoteManifest.Revision, 0, downloadedBlobs, 0, 0, downloadedBytes, totalBookmarks, totalMediaItems, pullSummary);
                    }

                    // Re-capture local snapshot after merge so upload reflects merged state + any local-only items
                    localSnapshot = await _vault.CaptureCloudSyncSnapshotAsync(config.SyncMediaVault, ct);
                    finalCatalog = localSnapshot.Catalog;
                    totalBookmarks = localSnapshot.BookmarkCount;
                    totalMediaItems = localSnapshot.MediaCount;

                    // Check whether local had independent changes or blobs not present on remote
                    bool hasLocalOnlyBlobs = config.SyncMediaVault &&
                        localSnapshot.Blobs.Any(b => !remoteManifest.Blobs.Any(rb => string.Equals(rb.Name, b.Name, StringComparison.OrdinalIgnoreCase) && string.Equals(rb.Sha256, b.Sha256, StringComparison.OrdinalIgnoreCase)));
                    bool hasLocalBookmarkOrItemAdditions =
                        localSnapshot.BookmarkCount > remoteOpened.Bookmarks.Count ||
                        localSnapshot.MediaCount > (remoteOpened.Items.Count + remoteOpened.DecoyItems.Count);
                    bool localEditedSinceLastSync = persisted.State.LastSyncedRevision > 0 &&
                        !string.Equals(prePullLocalFingerprint, persisted.State.LastSyncedCatalogSha256, StringComparison.OrdinalIgnoreCase);
                    needUpload = hasLocalOnlyBlobs || hasLocalBookmarkOrItemAdditions || localEditedSinceLastSync;

                    if (!needUpload)
                    {
                        persisted.State.LastSyncedRevision = remoteManifest.Revision;
                        persisted.State.LastSyncedCatalogSha256 = ComputeCatalogFingerprint(finalCatalog);
                        persisted.State.LastSyncedUtc = DateTime.UtcNow;
                        persisted.State.RemoteVaultIdentity = remoteManifest.VaultIdentity;
                        string summary = $"已拉取云端更新（版本 #{remoteManifest.Revision}，下载 {downloadedBlobs} 个加密媒体，共 {totalBookmarks} 条收藏 / {totalMediaItems} 个媒体）。";
                        persisted.State.LastSummary = summary;
                        _store.Save(persisted);
                        StateChanged?.Invoke();
                        progress?.Report(new CloudSyncProgress("同步完成", 1.0));
                        return new CloudSyncResult("download", remoteManifest.Revision, 0, downloadedBlobs, 0, 0, downloadedBytes, totalBookmarks, totalMediaItems, summary);
                    }
                    direction = "merged";
                }
                else
                {
                    // Remote revision unchanged; check if local changed since last sync
                    string currentFingerprint = ComputeCatalogFingerprint(localSnapshot.Catalog);
                    bool missingRemoteMedia = config.SyncMediaVault &&
                        localSnapshot.Blobs.Any(b => !remoteManifest.Blobs.Any(rb => string.Equals(rb.Name, b.Name, StringComparison.OrdinalIgnoreCase) && string.Equals(rb.Sha256, b.Sha256, StringComparison.OrdinalIgnoreCase)));
                    if (string.Equals(currentFingerprint, persisted.State.LastSyncedCatalogSha256, StringComparison.OrdinalIgnoreCase) && !missingRemoteMedia)
                    {
                        persisted.State.LastSyncedUtc = DateTime.UtcNow;
                        string upToDate = $"云端与本机已是最新一致（版本 #{remoteManifest.Revision}，共 {totalBookmarks} 条收藏 / {totalMediaItems} 个媒体）。";
                        persisted.State.LastSummary = upToDate;
                        _store.Save(persisted);
                        StateChanged?.Invoke();
                        progress?.Report(new CloudSyncProgress("已是最新", 1.0));
                        return new CloudSyncResult("noop", remoteManifest.Revision, 0, 0, 0, 0, 0, totalBookmarks, totalMediaItems, upToDate);
                    }
                    needUpload = true;
                    direction = "upload";
                }
            }
            else
            {
                needUpload = true;
                direction = remoteManifest == null ? "initial-upload" : "force-upload";
            }

            // Step 2: Upload missing media blobs + sealed catalog + sealed manifest (commit last!)
            long newRevision = (remoteManifest?.Revision ?? 0) + 1;
            string vaultIdentity = !string.IsNullOrWhiteSpace(remoteManifest?.VaultIdentity)
                ? remoteManifest.VaultIdentity
                : (!string.IsNullOrWhiteSpace(persisted.State.RemoteVaultIdentity)
                    ? persisted.State.RemoteVaultIdentity
                    : Guid.NewGuid().ToString("N"));

            var remoteBlobIndex = remoteManifest?.Blobs
                .ToDictionary(b => b.Name, b => b.Sha256, StringComparer.OrdinalIgnoreCase)
                ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            var toUpload = config.SyncMediaVault
                ? localSnapshot.Blobs.Where(b => !remoteBlobIndex.TryGetValue(b.Name, out string? existingSha) ||
                    !string.Equals(existingSha, b.Sha256, StringComparison.OrdinalIgnoreCase)).ToList()
                : new List<CloudSyncBlobEntry>();

            long totalUpSize = Math.Max(1, toUpload.Sum(b => b.Length));
            long doneUpSize = 0;
            for (int i = 0; i < toUpload.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                if (!_vault.IsCloudSyncSessionValid(localSnapshot.Epoch))
                    throw new OperationCanceledException("保险箱已锁定，同步已停止。");

                CloudSyncBlobEntry blob = toUpload[i];
                string filePath = localSnapshot.BlobPaths[blob.Name];
                progress?.Report(new CloudSyncProgress($"正在上传加密媒体 ({i + 1}/{toUpload.Count})…", 0.62 + 0.28 * doneUpSize / totalUpSize));
                await backend.UploadFileAsync(
                    BlobPrefix + blob.Name, filePath, blob.Sha256,
                    bytes =>
                    {
                        doneUpSize += bytes;
                        progress?.Report(new CloudSyncProgress($"正在上传加密媒体 ({i + 1}/{toUpload.Count})…", 0.62 + 0.28 * Math.Min(1.0, (double)doneUpSize / totalUpSize)));
                    }, ct);
                uploadedBlobs++;
                uploadedBytes += blob.Length;
            }

            progress?.Report(new CloudSyncProgress("正在加密并提交云端目录清单…", 0.93));
            byte[] sealedCatalog = CloudSyncCrypto.SealCatalog(finalCatalog, config.SyncPassword);
            string sealedCatalogSha = Convert.ToHexString(SHA256.HashData(sealedCatalog));
            await backend.PutBytesAsync(CatalogKey, sealedCatalog, ct);

            var finalBlobs = config.SyncMediaVault
                ? localSnapshot.Blobs
                : (remoteManifest?.Blobs ?? new List<CloudSyncBlobEntry>());
            var newManifest = new CloudSyncManifest(
                SchemaVersion: 1,
                Revision: newRevision,
                VaultIdentity: vaultIdentity,
                UpdatedUtc: DateTime.UtcNow,
                DeviceId: config.DeviceId,
                DeviceName: config.DeviceName,
                CatalogSha256: sealedCatalogSha,
                CatalogLength: sealedCatalog.LongLength,
                IncludesMedia: config.SyncMediaVault || (remoteManifest?.IncludesMedia ?? false),
                Blobs: finalBlobs);

            byte[] sealedManifest = CloudSyncCrypto.SealManifest(newManifest, config.SyncPassword);
            await backend.PutBytesAsync(ManifestKey, sealedManifest, ct);

            // Best-effort cleanup of orphaned blobs on ForceUpload after new manifest is safely committed
            if (mode == CloudSyncMode.ForceUpload && config.SyncMediaVault && remoteManifest != null)
            {
                var kept = finalBlobs.Select(b => b.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (CloudSyncBlobEntry oldBlob in remoteManifest.Blobs)
                {
                    if (kept.Contains(oldBlob.Name)) continue;
                    try
                    {
                        await backend.DeleteAsync(BlobPrefix + oldBlob.Name, ct);
                        deletedRemoteBlobs++;
                    }
                    catch (Exception ex)
                    {
                        AppLog.Warn($"清理远端旧媒体块失败（{ex.GetType().Name}）");
                    }
                }
            }

            persisted.State.LastSyncedRevision = newRevision;
            persisted.State.LastSyncedCatalogSha256 = ComputeCatalogFingerprint(finalCatalog);
            persisted.State.LastSyncedUtc = DateTime.UtcNow;
            persisted.State.RemoteVaultIdentity = vaultIdentity;
            string finalSummary = direction switch
            {
                "merged" => $"已完成双向合并同步（版本 #{newRevision}，上传 {uploadedBlobs} 个 / 下载 {downloadedBlobs} 个媒体，共 {totalBookmarks} 条收藏 / {totalMediaItems} 个媒体）。",
                "force-upload" => $"已强制上传覆盖云端（版本 #{newRevision}，上传 {uploadedBlobs} 个媒体，清理 {deletedRemoteBlobs} 个旧块）。",
                _ => $"已上传至云端（版本 #{newRevision}，新增上传 {uploadedBlobs} 个加密媒体，共 {totalBookmarks} 条收藏 / {totalMediaItems} 个媒体）。"
            };
            persisted.State.LastSummary = finalSummary;
            _store.Save(persisted);
            StateChanged?.Invoke();
            progress?.Report(new CloudSyncProgress("同步完成", 1.0));

            return new CloudSyncResult(direction, newRevision, uploadedBlobs, downloadedBlobs, deletedRemoteBlobs, uploadedBytes, downloadedBytes, totalBookmarks, totalMediaItems, finalSummary);
        }
        finally
        {
            if (!string.IsNullOrEmpty(downloadStage) && Directory.Exists(downloadStage))
            {
                try { Directory.Delete(downloadStage, recursive: true); } catch { }
            }
            _syncLock.Release();
        }
    }

    public async Task<CloudSyncResult> RestoreFromCloudAsync(
        CloudSyncConfig config,
        IProgress<CloudSyncProgress>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (!config.IsConfigured)
            throw new ArgumentException("请先填写完整的云端存储配置与同步加密口令。");
        if (!await _syncLock.WaitAsync(0, ct))
            throw new InvalidOperationException("已有云端同步任务正在进行，请稍候。");

        string? stageDir = null;
        try
        {
            using ICloudSyncBackend backend = CloudSyncBackendFactory.Create(config);
            progress?.Report(new CloudSyncProgress("正在连接云端并读取同步清单…", 0.08));
            byte[] manifestBytes = await backend.GetBytesAsync(ManifestKey, ct)
                ?? throw new InvalidDataException("云端存储中未找到 Stealth 同步数据，请确认端点、Bucket/目录与前缀是否正确。");
            CloudSyncManifest manifest = CloudSyncCrypto.OpenManifest(manifestBytes, config.SyncPassword);
            if (manifest.SchemaVersion != 1)
                throw new InvalidDataException($"不支持的云端同步格式版本：{manifest.SchemaVersion}");

            progress?.Report(new CloudSyncProgress($"正在下载云端保险箱目录（版本 #{manifest.Revision}）…", 0.18));
            byte[] catalogBytes = await backend.GetBytesAsync(CatalogKey, ct)
                ?? throw new InvalidDataException("云端缺少加密目录文件。");
            string actualCatSha = Convert.ToHexString(SHA256.HashData(catalogBytes));
            if (!string.Equals(actualCatSha, manifest.CatalogSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("云端加密目录校验失败。");
            VaultCatalog remoteCatalog = CloudSyncCrypto.OpenCatalog(catalogBytes, config.SyncPassword);

            stageDir = Path.Combine(_vault.GetVaultRootPath(), ".cloud-restore-stage-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(stageDir);

            long totalSize = Math.Max(1, manifest.Blobs.Sum(b => b.Length));
            long doneSize = 0;
            for (int i = 0; i < manifest.Blobs.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                CloudSyncBlobEntry blob = manifest.Blobs[i];
                progress?.Report(new CloudSyncProgress($"正在下载加密媒体 ({i + 1}/{manifest.Blobs.Count})…", 0.22 + 0.68 * doneSize / totalSize));
                string path = Path.Combine(stageDir, blob.Name);
                string sha = await backend.DownloadFileAsync(
                    BlobPrefix + blob.Name, path, blob.Length,
                    bytes =>
                    {
                        doneSize += bytes;
                        progress?.Report(new CloudSyncProgress($"正在下载加密媒体 ({i + 1}/{manifest.Blobs.Count})…", 0.22 + 0.68 * Math.Min(1.0, (double)doneSize / totalSize)));
                    }, ct);
                if (!string.Equals(sha, blob.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"媒体文件校验失败：{blob.Name}");
            }

            progress?.Report(new CloudSyncProgress("正在校验并写入本地保险箱…", 0.94));
            int restoredCount = await _vault.RestoreFromCloudSyncAsync(remoteCatalog, stageDir, manifest.Blobs, ct);

            // Persist sync config & state so this device is immediately linked!
            var profile = new CloudSyncPersistedProfile
            {
                Config = config.Clone(),
                State = new CloudSyncState
                {
                    LastSyncedRevision = manifest.Revision,
                    LastSyncedCatalogSha256 = ComputeCatalogFingerprint(remoteCatalog),
                    LastSyncedUtc = DateTime.UtcNow,
                    RemoteVaultIdentity = manifest.VaultIdentity,
                    LastSummary = $"已从云端恢复（版本 #{manifest.Revision}，恢复 {restoredCount} 个加密媒体）。"
                }
            };
            _store.Save(profile);
            StateChanged?.Invoke();
            progress?.Report(new CloudSyncProgress("恢复完成", 1.0));

            return new CloudSyncResult("restore", manifest.Revision, 0, restoredCount, 0, 0, doneSize, 0, restoredCount,
                $"已从云端恢复保险箱（版本 #{manifest.Revision}，共 {restoredCount} 个加密媒体），请使用原保险箱密码解锁。");
        }
        finally
        {
            if (!string.IsNullOrEmpty(stageDir) && Directory.Exists(stageDir))
            {
                try { Directory.Delete(stageDir, recursive: true); } catch { }
            }
            _syncLock.Release();
        }
    }

    private static string ComputeCatalogFingerprint(VaultCatalog catalog)
    {
        // Deterministic fingerprint of both encrypted catalog slot bodies + inventory proofs
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (CatalogSlot slot in catalog.Slots)
        {
            hash.AppendData(slot.Body);
        }
        foreach (string proof in catalog.Inventory)
        {
            hash.AppendData(System.Text.Encoding.UTF8.GetBytes(proof));
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }
}

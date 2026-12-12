using StealthWorkspace.Models;

namespace StealthWorkspace.Services;

public partial class VaultService
{
    internal (System.Collections.Immutable.ImmutableList<BookmarkItem> Items, System.Collections.Immutable.ImmutableList<BookmarkFolder> Folders, bool Migrated) PrivateBookmarks()
    {
        lock (_sync) { EnsureUnlocked(requireReal: true); return (_config!.Bookmarks, _config.BookmarkFolders, _config.BookmarksMigrated); }
    }

    internal bool SavePrivateBookmarks(System.Collections.Immutable.ImmutableList<BookmarkItem> items,
        System.Collections.Immutable.ImmutableList<BookmarkFolder> folders, Func<bool> sessionIsCurrent, bool migrate = false)
    {
        // UI callers queue edits on a worker. Never wait on an async mutation
        // that needs the UI thread to finish while switching workspaces.
        if (!_mutationGate.Wait(0)) return false;
        try
        {
            VaultConfig candidate;
            long epoch;
            bool alreadyMigrated;
            lock (_sync)
            {
                EnsureUnlocked(requireReal: true);
                if (!sessionIsCurrent()) return false;
                if (_loadedFromBackup || File.Exists(RemovalJournalPath) || File.Exists(_rotationJournalPath)) return false;
                epoch = _unlockEpoch;
                alreadyMigrated = migrate && _config!.BookmarksMigrated;
                candidate = _config!.Snapshot();
                candidate.Bookmarks = items;
                candidate.BookmarkFolders = folders;
                candidate.BookmarksMigrated = true;
            }
            if (!alreadyMigrated)
                CommitSnapshotAsync(candidate, epoch, CancellationToken.None, stillCurrent: sessionIsCurrent).GetAwaiter().GetResult();
            if (migrate)
            {
                // Both independently recoverable generations must contain the library
                // before SettingsService may retire the last historical copy.
                string backupTemp = _configBackupPath + ".tmp";
                try
                {
                    WriteCatalogTemp(backupTemp, ReadCatalogFile(_configPath));
                    lock (_sync) { RequireUnlockEpoch(epoch); File.Move(backupTemp, _configBackupPath, true); }
                }
                finally { TryDelete(backupTemp); }
            }
            return true;
        }
        catch (Exception ex) { AppLog.Warn("保存私密收藏失败", ex); return false; }
        finally { _mutationGate.Release(); }
    }

    private async Task CommitSnapshotAsync(VaultConfig candidate, long epoch, CancellationToken token, Action? publishEdits = null, Func<bool>? stillCurrent = null)
    {
        string temp = _configPath + ".tmp";
        string? upgradedFallback = null;
        // The mutation lease orders writers. Only the final rename and the in-memory
        // publication need to exclude Lock(); directory encryption and I/O run on a worker.
        try
        {
            var envelope = await Task.Run(() =>
            {
                token.ThrowIfCancellationRequested();
                var packed = VaultCatalog.Pack(candidate, WebsiteIdentityFor(candidate));
                WriteCatalogTemp(temp, ProtectCatalog(packed));
                if (candidate.Envelope is { SupportsFolders: false } previous && packed.SupportsFolders)
                {
                    // Preserve the last committed slots byte for byte. Mark their envelope
                    // too, so an older client cannot use .bak while the primary is busy.
                    upgradedFallback = _configBackupPath + ".upgrade.tmp";
                    WriteCatalogTemp(upgradedFallback, ProtectCatalog(previous with { Version = packed.Version }));
                }
                return packed;
            }, token).ConfigureAwait(false);
            for (int attempt = 0; ; attempt++)
            {
                lock (_sync)
                {
                    token.ThrowIfCancellationRequested();
                    RequireUnlockEpoch(epoch);
                    if (stillCurrent?.Invoke() == false) throw new OperationCanceledException("收藏会话已结束。");
                    if (TryPublishSnapshot(temp, attempt, upgradedFallback))
                    {
                        publishEdits?.Invoke();
                        candidate.Envelope = envelope;
                        _config = candidate;
                        if (ReferenceEquals(this,Instance) && !SmokeTest.Enabled && !_isDecoyMode)
                            CloudSync.CloudSyncService.Instance.ScheduleAutoSync();
                        return;
                    }
                }
                // Keep the mutation lease and prepared ciphertext, but let Lock() cancel the save.
                await Task.Delay(25 << attempt, token).ConfigureAwait(false);
            }
        }
        finally
        {
            TryDelete(temp);
            if (upgradedFallback != null) TryDelete(upgradedFallback);
        }
    }

    private bool TryPublishSnapshot(string temp, int attempt, string? upgradedFallback)
    {
        try
        {
            if (upgradedFallback == null) PublishCatalog(temp);
            else
            {
                // The rename of the primary is the commit point. If it is interrupted
                // before then, the previous primary and previous-generation backup agree.
                if (File.Exists(upgradedFallback)) File.Move(upgradedFallback, _configBackupPath, overwrite: true);
                File.Move(temp, _configPath, overwrite: true);
            }
            return true;
        }
        // A reader can briefly prevent deleting the primary or the previous backup.
        // ReplaceFileW leaves both original names intact after these errors.
        catch (IOException ex) when (attempt < 5 &&
            unchecked((uint)ex.HResult) is 0x80070020 or 0x80070021 or 0x80070497)
        {
            return false;
        }
    }

    internal sealed record BatchImportResult(int Imported, int OriginalsRetained, List<(string Path, Exception Error)> Failures);

    internal async Task<BatchImportResult> ImportBatchAsync(IReadOnlyList<string> paths, bool shred,
        IProgress<(int Index, double Fraction)>? progress, CancellationToken token, string? mediaFolderId = null)
    {
        long epoch = CaptureUnlockEpoch();
        using var lease = await EnterMutationAsync(token).ConfigureAwait(false);
        lock (_sync) RequireMediaFolder(mediaFolderId, epoch);
        var staged = new List<VaultItem>();
        var originals = new List<(string Path, SafeShred.FileIdentity Identity, VaultItem Item)>();
        var failures = new List<(string, Exception)>();
        bool committed = false;
        try
        {
            for (int i = 0; i < paths.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                lock (_sync) RequireUnlockEpoch(epoch);
                int index = i;
                string path = paths[i];
                progress?.Report((index, 0));
                try
                {
                    string full = Path.GetFullPath(path);
                    if (IsInsideVault(full)) throw new InvalidOperationException("不能导入保险箱自身的文件。");
                    using var input = File.OpenRead(full);
                    var identity = shred ? SafeShred.CaptureIdentity(input.SafeFileHandle) : default;
                    var (item, _) = await ImportStreamCoreAsync(input, Path.GetFileName(full), epoch,
                        new InlineProgress(fraction => progress?.Report((index, fraction))), token, staged: staged).ConfigureAwait(false);
                    if (shred) originals.Add((full, identity, item));
                    item.MediaFolderId = mediaFolderId;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    lock (_sync) RequireUnlockEpoch(epoch);
                    failures.Add((path, ex));
                }
            }
            if (staged.Count == 0) return new(0, 0, failures);
            VaultConfig candidate;
            lock (_sync)
            {
                RequireUnlockEpoch(epoch);
                candidate = _config!.Snapshot();
                if (_isDecoyMode) candidate.DecoyItems = [.. candidate.DecoyItems, .. staged];
                else candidate.Items = [.. candidate.Items, .. staged];
            }
            await CommitSnapshotAsync(candidate, epoch, token).ConfigureAwait(false);
            committed = true;
            RefreshVisibleItems();
            int retained = 0;
            foreach (var (path, identity, item) in originals)
            {
                bool Authorized() => !token.IsCancellationRequested && IsCurrentUnlockSession(epoch, item.IsDecoy);
                if (!Authorized() || !CryptoService.ShredImportedFile(path, identity, Convert.FromHexString(item.ContentSha256!), Authorized)) retained++;
            }
            return new(staged.Count, retained, failures);
        }
        finally
        {
            if (!committed) foreach (var item in staged) TryDelete(Path.Combine(_mediaFolder, item.StoredFileName));
        }
    }

    private sealed class InlineProgress(Action<double> report) : IProgress<double>
    {
        public void Report(double value) => report(value);
    }

    internal static bool IsValidDisplayName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 255 || name.EndsWith('.') ||
            name.EndsWith(' ') || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return false;
        string device = name.Split('.')[0].TrimEnd().ToUpperInvariant();
        return device is not ("CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$")
            && !(device.Length == 4 && (device.StartsWith("COM") || device.StartsWith("LPT"))
                && "123456789¹²³".Contains(device[3]));
    }

    internal async Task RenameItemAsync(VaultItem item, string name, CancellationToken token = default)
    {
        if (!IsValidDisplayName(name)) throw new ArgumentException("请输入有效的文件名。");
        long epoch = CaptureUnlockEpoch();
        using var operation = await EnterMutationAsync(token).ConfigureAwait(false);
        VaultConfig candidate;
        List<VaultItem> current;
        bool decoy;
        DateTime modified = DateTime.UtcNow;
        lock (_sync)
        {
            token.ThrowIfCancellationRequested();
            RequireUnlockEpoch(epoch);
            item = GetCurrentItemLocked(item);
            if (!name.EndsWith(item.FileExtension, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("请保留原格式的扩展名。");
            decoy = _isDecoyMode;
            current = CurrentItemListLocked(decoy);
            var renamed = item.CopyForCatalog();
            renamed.OriginalFileName = name;
            renamed.ModifiedUtc = modified;
            var items = current.Select(value => ReferenceEquals(value, item) ? renamed : value).ToList();
            candidate = _config!.Snapshot();
            if (decoy) candidate.DecoyItems = items; else candidate.Items = items;
        }
        await CommitSnapshotAsync(candidate, epoch, token, () =>
        {
            item.OriginalFileName = name;
            item.ModifiedUtc = modified;
            if (decoy) candidate.DecoyItems = current; else candidate.Items = current;
        }).ConfigureAwait(false);
        OnUiContext(item.NotifyNameChanged);
    }

    private CancellationTokenSource? _upgradeToken;
    internal Task MediaUpgrade { get; private set; } = Task.CompletedTask;

    internal void StartMediaUpgrade()
    {
        lock (_sync)
        {
            if (!_isUnlocked || _config?.Envelope == null || !_config.NeedsMediaUpgrade ||
                _upgradeToken is { IsCancellationRequested: false }) return;
            var indexed = CurrentItemListLocked(_isDecoyMode);
            if (indexed.Count == 0) return;
            var items = indexed.ToArray();
            HashSet<VaultItem>? remaining = null;
            var lifetime = _upgradeToken = new CancellationTokenSource();
            long epoch = _unlockEpoch;
            MediaUpgrade = Task.Run(async () =>
            {
                try
                {
                    foreach (var item in items)
                    {
                        using var lease = await EnterMutationAsync(lifetime.Token).ConfigureAwait(false);
                        byte[] key;
                        string path;
                        lock (_sync)
                        {
                            RequireUnlockEpoch(epoch);
                            var current = CurrentItemListLocked(_isDecoyMode);
                            if (!ReferenceEquals(indexed, current)) { indexed = current; remaining = current.ToHashSet(); }
                            if (remaining != null && !remaining.Contains(item)) continue;
                            path = Path.Combine(_mediaFolder, item.StoredFileName);
                            key = CloneCurrentKey();
                        }
                        string temp = path + "." + Guid.NewGuid().ToString("N") + ".part";
                        try
                        {
                            var header = CryptoService.ReadHeader(path);
                            if (header.Format != VaultFileFormat.LegacyV1) continue;
                            ValidateStoredLength(item, header.PlainLength);
                            CryptoService.ReEncryptFile(path, temp, key, key, null, lifetime.Token, item, null);
                            ValidateStoredLength(item, CryptoService.ReadHeader(temp).PlainLength);
                            lock (_sync) { RequireUnlockEpoch(epoch); File.Replace(temp, path, null); }
                        }
                        finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(key); TryDelete(temp); }
                    }
                    using var final = await EnterMutationAsync(lifetime.Token).ConfigureAwait(false);
                    VaultConfig candidate;
                    lock (_sync) { RequireUnlockEpoch(epoch); candidate = _config!.Snapshot(); candidate.NeedsMediaUpgrade = false; }
                    await CommitSnapshotAsync(candidate, epoch, lifetime.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { }
                catch (Exception ex) { AppLog.Warn("旧媒体升级将在下次解锁重试", ex); }
                finally { lock (_sync) { if (_upgradeToken == lifetime) _upgradeToken = null; lifetime.Dispose(); } }
            });
        }
    }

    private static void PublishUniqueExport(string temporary, string destination)
    {
        string directory = Path.GetDirectoryName(destination)!;
        string stem = Path.GetFileNameWithoutExtension(destination);
        string extension = Path.GetExtension(destination);
        string candidate = destination;
        for (int index = 2; ; index++)
        {
            try { File.Move(temporary, candidate); return; }
            catch (IOException) when (File.Exists(candidate) || Directory.Exists(candidate))
            {
                string suffix = $" ({index})";
                int maxStem = 255 - extension.Length - suffix.Length;
                if (maxStem < 1) throw new IOException("文件扩展名过长，无法为同名文件生成副本。");
                candidate = Path.Combine(directory, stem[..Math.Min(stem.Length, maxStem)] + suffix + extension);
            }
        }
    }
}

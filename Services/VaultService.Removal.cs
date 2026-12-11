using System.Security.Cryptography;
using System.Text.Json;
using StealthWorkspace.Models;

namespace StealthWorkspace.Services;

public partial class VaultService
{
    private string RemovalJournalPath => Path.Combine(_vaultRoot, "remove.dat");
    internal bool CanResumeReset { get; private set; }

    // Durable user intent is written before changing any payload. Failed removals remain
    // indexed; a crash after removal but before saving the index can be completed safely.
    private sealed class RemovalJournal
    {
        public int Version { get; set; } = 1;
        public string Operation { get; set; } = "";
        public string RealHashHex { get; set; } = "";
        public string DecoyHashHex { get; set; } = "";
        public List<string> Files { get; set; } = new();
        public string? ResetSalt { get; set; }
        public int ResetIterations { get; set; }
        public string? CatalogDigest { get; set; }
        public string? BackupDigest { get; set; }
        public string? ResetTag { get; set; }
    }

    private static readonly byte[] JournalMagic = "SWJ3"u8.ToArray();
    private static bool JournalIsSealed(string path)
    {
        using var stream = File.OpenRead(path);
        Span<byte> magic = stackalloc byte[4];
        return stream.Read(magic) == 4 && magic.SequenceEqual(JournalMagic);
    }

    private byte[] ProtectJournal(byte[] plain, bool reset = false, VaultConfig? owner = null)
    {
        try
        {
            owner ??= _config;
            if (reset || owner?.Envelope == null) return ProtectedData.Protect(plain, null, DataProtectionScope.CurrentUser);
            byte[] key = Convert.FromHexString(owner.RecoveryKey ?? throw new InvalidOperationException("保险箱已锁定。"));
            try
            {
                byte[] frame = new byte[32 + plain.Length];
                JournalMagic.CopyTo(frame, 0);
                RandomNumberGenerator.Fill(frame.AsSpan(4, 12));
                using var aes = new AesGcm(key, 16);
                aes.Encrypt(frame.AsSpan(4, 12), plain, frame.AsSpan(32), frame.AsSpan(16, 16), JournalMagic);
                return frame;
            }
            finally { CryptographicOperations.ZeroMemory(key); }
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    private byte[] OpenJournal(byte[] frame)
    {
        if (!frame.AsSpan().StartsWith(JournalMagic)) return ProtectedData.Unprotect(frame, null, DataProtectionScope.CurrentUser);
        byte[] key = Convert.FromHexString(_config?.RecoveryKey ?? throw new InvalidOperationException("请解锁后恢复操作。"));
        try
        {
            using var aes = new AesGcm(key, 16);
            byte[] plain = new byte[frame.Length - 32];
            aes.Decrypt(frame.AsSpan(4, 12), frame.AsSpan(32), frame.AsSpan(16, 16), plain, JournalMagic);
            return plain;
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    private RemovalJournal ReadRemovalJournal()
    {
        byte[] plain = OpenJournal(ReadCatalogFile(RemovalJournalPath));
        try
        {
            var journal = JsonSerializer.Deserialize<RemovalJournal>(plain);
            if (journal == null || journal.Version is not (1 or 2 or 3) || journal.Operation is not ("real-item" or "decoy-item" or "clear-decoy" or "reset")
                || (journal.Version == 3 && (journal.Operation != "reset" || !IsHexSalt(journal.ResetSalt)
                    || journal.ResetIterations is < 10_000 or > 10_000_000 || !IsHexHash(journal.ResetTag)))
                || journal.Files == null || journal.Files.Any(name => !IsSafeFileName(name))
                || journal.Files.Distinct(StringComparer.OrdinalIgnoreCase).Count() != journal.Files.Count)
                throw new InvalidDataException("删除恢复记录无效，现有文件已保留。");
            return journal;
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    private void WriteRemovalJournal(RemovalJournal journal)
    {
        byte[] plain = JsonSerializer.SerializeToUtf8Bytes(journal);
        try
        {
            byte[] cipher = ProtectJournal(plain, journal.Operation == "reset");
            string temporary = RemovalJournalPath + ".tmp";
            WriteCatalogTemp(temporary, cipher);
            File.Move(temporary, RemovalJournalPath, overwrite: true);
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    // File.Exists also returns false on denied access. Only definite absence permits
    // removing an index entry or declaring a reset complete.
    private static bool IsDefinitelyMissing(string path)
    {
        try { _ = File.GetAttributes(path); return false; }
        catch (FileNotFoundException) { return true; }
        catch (DirectoryNotFoundException) { return true; }
    }

    private RemovalJournal BeginRemoval(string operation, List<string> files)
    {
        if (!IsDefinitelyMissing(RemovalJournalPath))
        {
            var existing = ReadRemovalJournal();
            ValidateRemovalJournal(existing);
            var remaining = existing.Files
                .Where(name => !IsDefinitelyMissing(Path.Combine(_mediaFolder, name)))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            if (existing.Operation == "decoy-item" && operation == "clear-decoy")
            {
                existing.Operation = "clear-decoy";
                existing.Files = files;
                ValidateRemovalJournal(existing);
                WriteRemovalJournal(existing);
                return existing;
            }

            // Clear-decoy retries or subset retries of previously authorized items may proceed.
            bool matchesExisting = existing.Operation == operation &&
                (operation == "clear-decoy"
                 || existing.Files.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(files)
                 || remaining.SetEquals(files)
                 || (files.Count > 0 && files.All(remaining.Contains)));
            if (!matchesExisting)
                throw new InvalidOperationException("请先重试尚未完成的删除操作，再进行其他删除。");
            return existing;
        }
        RemovalJournal journal;
        lock (_sync)
            journal = new RemovalJournal { Version = 2, Operation = operation, Files = files,
                RealHashHex = _config!.RealSaltHex, DecoyHashHex = _config.DecoySaltHex };
        ValidateRemovalJournal(journal);
        WriteRemovalJournal(journal);
        return journal;
    }

    private void ValidateRemovalJournal(RemovalJournal journal)
    {
        lock (_sync)
        {
            if (_corrupted || _config == null || journal.Operation == "reset"
                || journal.RealHashHex != (journal.Version == 2 ? _config.RealSaltHex : _config.RealHashHex))
                throw new InvalidDataException("删除记录与当前保险箱状态不一致，原文件已保留。");
            bool decoy = journal.Operation != "real-item";
            if (_config.Envelope != null && (!_isUnlocked || _isDecoyMode && !decoy)) throw new InvalidDataException("请在原空间中恢复删除操作。");
            var references = new HashSet<string>((decoy ? _config.DecoyItems : _config.Items).Select(item => item.StoredFileName), StringComparer.OrdinalIgnoreCase);
            if ((decoy ? _config.Items : _config.DecoyItems).Any(item => journal.Files.Contains(item.StoredFileName, StringComparer.OrdinalIgnoreCase)))
                throw new InvalidDataException("删除记录与另一个保险箱空间的媒体冲突。");
            bool allGone = journal.Files.All(name => IsDefinitelyMissing(Path.Combine(_mediaFolder, name)));
            if (decoy && journal.DecoyHashHex != (journal.Version == 2 ? _config.DecoySaltHex : _config.DecoyHashHex)
                && !(journal.Operation == "clear-decoy" && allGone && _config.DecoyItems.Count == 0 && _config.DecoyHashHex.Length == 0))
                throw new InvalidDataException("诱饵空间已改变，删除记录未执行。");
            if (journal.Files.Any(name => !IsSafeFileName(name) || (!references.Contains(name) && !IsDefinitelyMissing(Path.Combine(_mediaFolder, name)))))
                throw new InvalidDataException("删除记录包含未授权的文件，原文件已保留。");
            if (journal.Operation == "clear-decoy" && references.Except(journal.Files, StringComparer.OrdinalIgnoreCase).Any())
                throw new InvalidDataException("诱饵空间包含不在删除记录中的文件，原文件已保留。");
        }
    }

    private async Task ExecuteRemovalAsync(RemovalJournal journal, IProgress<double>? progress = null, IReadOnlyList<string>? requested = null)
    {
        ValidateRemovalJournal(journal);
        var files = requested ?? journal.Files;
        await Task.Run(() =>
        {
            for (int i = 0; i < files.Count; i++)
            {
                string path = Path.Combine(_mediaFolder, files[i]);
                // Failure is retained in the index, even if another item succeeded.
                if (!IsDefinitelyMissing(path) && !CryptoService.ShredWorkspaceFile(path, 1))
                    AppLog.Warn("保险箱删除未完成，已保留索引和重试记录");
                progress?.Report((i + 1.0) / files.Count);
            }
        });
        bool complete;
        try { complete = FinalizeRemovalIndex(journal); }
        finally { RefreshVisibleItems(); }
        if (!complete && files.Any(name => !IsDefinitelyMissing(Path.Combine(_mediaFolder, name))))
            throw new IOException("部分文件未能移除，记录仍保留。请关闭占用的播放器或预览后，重试本次删除。");
    }

    private bool FinalizeRemovalIndex(RemovalJournal journal)
    {
        ValidateRemovalJournal(journal);
        var missing = new HashSet<string>(journal.Files.Where(name => IsDefinitelyMissing(Path.Combine(_mediaFolder, name))), StringComparer.OrdinalIgnoreCase);
        bool complete = missing.Count == journal.Files.Count;
        bool closeJournal = complete;
        lock (_sync)
        {
            ValidateRemovalJournal(journal);
            var config = _config!;
            bool realItems = journal.Operation == "real-item";
            var oldItems = realItems ? config.Items : config.DecoyItems;
            var remaining = oldItems.Where(item => !missing.Contains(item.StoredFileName)).ToList();
            bool clearSlot = journal.Operation == "clear-decoy" && complete && config.DecoyHashHex.Length != 0;
            // The primary slot authenticates the secondary slot it manages. The
            // secondary password can reconcile its own rows, but only a primary
            // session can durably retire both credentials together after a crash.
            if (clearSlot && _isDecoyMode) { clearSlot = false; closeJournal = false; }
            if (clearSlot || remaining.Count != oldItems.Count || _loadedFromBackup)
            {
                var candidate = config.Snapshot();
                if (realItems) candidate.Items = remaining; else candidate.DecoyItems = remaining;
                if (clearSlot)
                {
                    candidate.DecoySaltHex = candidate.DecoyHashHex = "";
                    candidate.DecoyMediaDirectory = Models.MediaDirectory.Empty;
                    candidate.DecoyIterations = 0;
                }
                try { SaveConfigOrThrow(candidate); }
                catch (Exception ex) { throw new IOException("删除索引尚未保存，恢复记录已保留。请重新打开保险箱完成恢复。", ex); }
                _config = candidate;
            }
        }
        if (missing.Count > 0 || complete)
        {
            // A crash while mirroring the committed index must leave the previous
            // fallback intact. Retry the mirror even when recovery already removed the rows.
            string temp = _configBackupPath + ".tmp";
            try
            {
                WriteCatalogTemp(temp, ReadCatalogFile(_configPath));
                File.Move(temp, _configBackupPath, true);
            }
            finally { TryDelete(temp); }
        }
        if (closeJournal) File.Delete(RemovalJournalPath);
        return closeJournal;
    }

    private void RecoverPendingRemoval()
    {
        try
        {
            if (IsDefinitelyMissing(RemovalJournalPath)) return;
            var journal = ReadRemovalJournal();
            if (journal.Operation == "reset") { MarkResetIncomplete(); return; }
            if (_primaryReadDeferred || !IsDefinitelyMissing(_rotationJournalPath)) return;
            lock (_sync)
                if (_loadedFromBackup && !_corrupted) ValidateBackupMedia(Array.Empty<string>(), journal.Files);
            // Recovery only reconciles confirmed missing files. It never starts a new wipe.
            FinalizeRemovalIndex(journal);
        }
        catch (Exception ex)
        {
            AppLog.Warn("删除恢复尚未完成，索引、媒体和恢复记录均已保留", ex);
            lock (_sync)
            {
                if (!HasVaultCore)
                {
                    _corrupted = true;
                    _loadError = "删除或重置记录尚未恢复，现有文件已保留。请检查文件占用后重试读取。";
                }
            }
        }
    }

    private void MarkResetIncomplete()
    {
        lock (_sync)
        {
            _corrupted = true;
            CanResumeReset = true;
            _loadError = "上次重置尚未完成。请关闭占用文件的程序，输入原主密码后可继续已确认的重置。";
        }
    }

    private void PersistLegacyImportDisabled()
    {
        string marker = Path.Combine(_vaultRoot, AppPaths.LegacyImportDisabledFileName);
        if (!SafeFileSystem.IsPlainWorkspacePath(_vaultRoot) ||
            (!IsDefinitelyMissing(marker) && !SafeFileSystem.IsPlainWorkspacePath(marker)))
            throw new IOException("无法安全保存重置状态，保险箱内容尚未移除。");
        // This tombstone intentionally survives reset and migration of the data root.
        // Persist it before deleting anything so a preserved legacy copy cannot return.
        using var stream = new FileStream(marker, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
        stream.WriteByte(1);
        stream.SetLength(1);
        stream.Flush(true);
    }

    private string[] ResetMediaEntries()
    {
        if (!SafeFileSystem.IsPlainWorkspacePath(_mediaFolder)) throw new IOException("媒体目录不可安全访问，重置未执行。");
        string[] entries = Directory.GetFileSystemEntries(_mediaFolder);
        if (entries.Any(path => !SafeFileSystem.IsPlainWorkspacePath(path) || (File.GetAttributes(path) & FileAttributes.Directory) != 0))
            throw new IOException("媒体目录包含链接或子目录，重置未执行。请先检查目录。");
        return entries;
    }

    private static string? DigestResetCatalog(string path)
    {
        if (IsDefinitelyMissing(path)) return null;
        using var input = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(input));
    }

    private RemovalJournal CreateResetIntent(byte[] key, VaultConfig owner)
    {
        // A portable vault may have been replaced outside this instance since unlock.
        // Pin the exact primary used to authorize the new intent while taking its digest.
        using var primary = File.OpenRead(_configPath);
        var disk = TryLoadConfigFile(_configPath);
        if (disk == null || disk.RealSaltHex != owner.RealSaltHex ||
            disk.Envelope?.LocalWebsiteIdentity != owner.Envelope?.LocalWebsiteIdentity ||
            !(disk.Envelope?.MatchesKey(0, key) ?? CryptoService.VerifyKeyHash(key, disk.RealHashHex)))
            throw new UnauthorizedAccessException("磁盘保险箱与当前会话不一致。请重新打开并验证主密码。");
        var journal = new RemovalJournal
        {
            Version = 3, Operation = "reset",
            ResetSalt = owner.RealSaltHex, ResetIterations = owner.Iterations,
            CatalogDigest = Convert.ToHexString(SHA256.HashData(primary)), BackupDigest = DigestResetCatalog(_configBackupPath),
            Files = ResetMediaEntries().Select(path => Path.GetFileName(path)!).ToList()
        };
        journal.ResetTag = Convert.ToHexString(ComputeResetTag(key, journal));
        return journal;
    }

    private static byte[] ComputeResetTag(byte[] key, RemovalJournal journal)
    {
        // Use a distinct purpose and authenticate the original scope. This tag cannot unlock a catalog.
        byte[] scope = JsonSerializer.SerializeToUtf8Bytes(new { Purpose = "StealthWorkspace/reset/v3",
            journal.ResetSalt, journal.ResetIterations, journal.CatalogDigest, journal.BackupDigest, journal.Files });
        try { return HMACSHA256.HashData(key, scope); }
        finally { CryptographicOperations.ZeroMemory(scope); }
    }

    internal async Task ResumeResetAsync(string masterPassword)
    {
        long epoch = CaptureUnlockEpoch();
        using var operation = await EnterMutationAsync(allowPendingRecovery: true, allowPendingRemoval: true);
        var journal = ReadRemovalJournal();
        if (!IsCorrupted || journal.Operation != "reset")
            throw new InvalidOperationException("没有可继续的重置记录。");
        // Old reset records have no separate proof. Only a surviving primary-space catalog can authorize them.
        var original = journal.Version < 3 ? _config : null;
        string? salt = original?.RealSaltHex ?? journal.ResetSalt;
        int iterations = original?.Iterations ?? journal.ResetIterations;
        if (!IsHexSalt(salt)) throw new InvalidDataException("原目录已不可验证，请保留现有文件，在空目录恢复备份。");
        bool Verify()
        {
            byte[] key = CryptoService.DeriveKey(masterPassword, Convert.FromHexString(salt!), iterations);
            try
            {
                return original != null
                    ? original.Envelope?.MatchesKey(0, key) ?? CryptoService.VerifyKeyHash(key, original.RealHashHex)
                    : CryptographicOperations.FixedTimeEquals(ComputeResetTag(key, journal), Convert.FromHexString(journal.ResetTag!));
            }
            finally { CryptographicOperations.ZeroMemory(key); }
        }
        await Task.Run(() => VerifyResetRecoveryCredential(() => masterPassword is { Length: > 0 and <= 1024 } && Verify()));
        if (epoch != CaptureUnlockEpoch()) throw new UnauthorizedAccessException("会话已变更，请重新验证原主密码。");
        await FinishResetAsync(journal);
    }

    private async Task FinishResetAsync(RemovalJournal journal)
    {
        string[] entries = ResetMediaEntries();
        var authorized = journal.Files.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (entries.Any(path => !authorized.Contains(Path.GetFileName(path))) ||
            journal.Version == 3 && (DigestResetCatalog(_configPath) is { } primary && primary != journal.CatalogDigest ||
                                    DigestResetCatalog(_configBackupPath) is { } backup && backup != journal.BackupDigest))
            throw new IOException("保险箱文件自确认重置后有变动。现有文件已保留。");
        try
        {
            if (WebsiteIdentityForReset() is { } identity)
                await BrowserAccountDirectory.RemoveForReplacementAsync(_vaultRoot, identity);
            await Task.Run(() =>
            {
                PersistLegacyImportDisabled();
                foreach (string file in entries)
                    if (!IsDefinitelyMissing(file) && !CryptoService.ShredWorkspaceFile(file, 1))
                        throw new IOException("重置未完成：媒体文件仍被占用或无法移除。关闭占用程序后可再次重置。");
                if (Directory.EnumerateFileSystemEntries(_mediaFolder).Any())
                    throw new IOException("重置未完成：媒体目录仍非空。");
                string cloudProfile = Path.Combine(_vaultRoot, CloudSync.CloudSyncProfileStore.FileName);
                foreach (string path in new[] { _configBackupPath, _configPath, cloudProfile + ".bak", cloudProfile, _rotationJournalPath,
                    ThrottlePath, ThrottlePath + ".tmp", _configBackupPath + ".tmp", _configPath + ".tmp", _rotationJournalPath + ".tmp", RemovalJournalPath + ".tmp" })
                    if (!IsDefinitelyMissing(path) && !CryptoService.ShredWorkspaceFile(path, 1))
                        throw new IOException("重置未完成：保险箱配置仍被占用或无法移除。请稍后重试。");
                File.Delete(RemovalJournalPath); // Last: until this succeeds, reset is visibly incomplete.
            });
            lock (_sync)
            {
                Volatile.Write(ref _attemptState, VaultAttemptState.Empty);
                _config = new VaultConfig();
                CanResumeReset = false;
                _corrupted = _loadedFromBackup = _primaryReadDeferred = false;
                _loadError = "";
            }
        }
        finally { RefreshVisibleItems(); }
    }
}

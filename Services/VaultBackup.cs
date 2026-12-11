using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using StealthWorkspace.Models;

namespace StealthWorkspace.Services;

public partial class VaultService
{
    private sealed record BackupEntry(string Name, long Length, string Sha256);
    private sealed record BackupManifest(int Version, DateTime CreatedUtc, List<BackupEntry> Files);

    // Payload entries contain ciphertext. Allow older ZIP writers ample room for
    // framing/compression variation without inflating unbounded data into staging.
    internal static long BackupExpansionBudget(long archiveBytes) =>
        archiveBytes > (long.MaxValue - 8 * 1024 * 1024) / 4 ? long.MaxValue : archiveBytes * 4 + 8 * 1024 * 1024;

    // Backups contain the DPAPI-protected catalog and original encrypted media only.
    // File handles pin a coherent snapshot while imports/rotations may continue.
    public Task CreateBackupAsync(string destination, IProgress<double>? progress = null,
        CancellationToken cancellationToken = default) => CreateVerifiedBackupAsync(destination, progress, cancellationToken);

    internal Task<int> CreateVerifiedBackupAsync(string destination, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        long epoch = CaptureUnlockEpoch();
        return Task.Run(() => CreateBackupCoreAsync(destination, epoch, progress, cancellationToken), cancellationToken);
    }

    internal Task<int> CreateTransferPackageAsync(string destination, string password, IProgress<double>? progress = null,
        CancellationToken token = default)
    {
        ValidateNewPassword(password, nameof(password));
        long epoch = CaptureUnlockEpoch();
        return Task.Run(() => CreateBackupCoreAsync(destination, epoch, progress, token, password), token);
    }

    internal Task<int> ExportBookmarksAsync(string destination, IReadOnlyList<BookmarkItem> bookmarks, CancellationToken token,
        IReadOnlyList<BookmarkFolder>? folders = null)
    {
        long epoch = CaptureUnlockEpoch();
        return Task.Run(() =>
        {
            string target = Path.GetFullPath(destination);
            ValidatePersonalExport(target, epoch, token);
            return BookmarkHtml.Write(target, bookmarks, token, (temp, final) => CommitPersonalExport(temp, final, epoch, token), folders);
        }, token);
    }

    private void ValidatePersonalExport(string target, long epoch, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!IsCurrentUnlockSession(epoch, decoy: false)) throw new OperationCanceledException("保险箱会话已改变，导出已取消。");
        if (IsInsideVault(target) || IsInsideVault(Path.GetDirectoryName(target) ?? target))
            throw new InvalidDataException("请选择保险箱目录以外的位置保存文件。");
    }

    private void CommitPersonalExport(string temporary, string target, long epoch, CancellationToken token)
    {
        lock (_sync)
        {
            ValidatePersonalExport(target, epoch, token);
            File.Move(temporary, target, overwrite: true);
        }
    }

    private async Task<int> CreateBackupCoreAsync(string destination, long epoch, IProgress<double>? progress,
        CancellationToken cancellationToken, string? transferPassword = null)
    {
        string target = Path.GetFullPath(destination);
        ValidatePersonalExport(target, epoch, cancellationToken);
        string temporary = target + "." + Guid.NewGuid().ToString("N") + ".part";
        var pinned = new List<(VaultItem Item, FileStream Stream)>();
        byte[] catalog;
        try
        {
            // Exclude catalog mutations while pinning, without holding the state lock
            // needed by the lock button and the system session-lock handler.
            using (await EnterMutationAsync(cancellationToken))
            {
                lock (_sync)
                {
                    EnsureUnlocked(requireReal: true);
                    RequireUnlockEpoch(epoch);
                }
                VaultConfig snapshot;
                lock (_sync) { RequireUnlockEpoch(epoch); snapshot = _config!; }
                catalog = transferPassword == null ? ReadCatalogFile(_configPath) :
                    TransferEnvelope.SealCatalog(snapshot.Envelope ?? throw new InvalidDataException("请先重新解锁并完成保险箱升级。"), transferPassword);
                foreach (var item in ReadBackupItems(snapshot).Values)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!IsCurrentUnlockSession(epoch, decoy: false)) throw new OperationCanceledException("保险箱会话已改变，备份已取消。");
                    string path = Path.Combine(_mediaFolder, item.StoredFileName);
                    if (!SafeFileSystem.IsPlainWorkspacePath(path)) throw new InvalidDataException("保险箱媒体不可安全读取。");
                    pinned.Add((item, new FileStream(path, FileMode.Open,
                        FileAccess.Read, FileShare.Read, 128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan)));
                }
            }

            var entries = new List<BackupEntry>();
            double totalBytes = catalog.LongLength + pinned.Sum(file => (double)file.Stream.Length);
            long copied = 0;
            void Report(double fraction)
            {
                if (!IsCurrentUnlockSession(epoch, decoy: false)) throw new OperationCanceledException("保险箱会话已改变，备份已取消。");
                progress?.Report(fraction);
            }
            void ReportBytes(int written)
            {
                copied += written;
                Report(0.5 * copied / totalBytes);
            }
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var archive = new ZipArchive(output, ZipArchiveMode.Create))
            {
                using var catalogStream = new MemoryStream(catalog, writable: false);
                entries.Add(await WriteBackupEntryAsync(archive, "system_catalog.dat", catalogStream, cancellationToken, ReportBytes));
                foreach (var (item, stream) in pinned)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    CryptoService.ValidateItemHeader(item, CryptoService.ReadHeader(stream));
                    stream.Position = 0;
                    entries.Add(await WriteBackupEntryAsync(archive, "MediaVault/" + Path.GetFileName(stream.Name), stream, cancellationToken, ReportBytes));
                }
                var manifest = new BackupManifest(1, DateTime.UtcNow, entries);
                string manifestName = transferPassword == null ? "manifest.json" : TransferEnvelope.ManifestName;
                using Stream manifestStream = archive.CreateEntry(manifestName, CompressionLevel.NoCompression).Open();
                if (transferPassword == null) await JsonSerializer.SerializeAsync(manifestStream, manifest, cancellationToken: cancellationToken);
                else await manifestStream.WriteAsync(TransferEnvelope.SealManifest(manifest, transferPassword), cancellationToken);
            }
            // Release the source snapshot during read-back. The catalog and media
            // being verified now belong to the closed archive on the target volume.
            foreach (var file in pinned) file.Stream.Dispose();
            pinned.Clear();
            int count = await ReadBackupAsync(temporary, null, cancellationToken, fraction => Report(0.5 + 0.5 * fraction),
                transferPassword: transferPassword);
            CommitPersonalExport(temporary, target, epoch, cancellationToken);
            progress?.Report(1);
            return count;
        }
        finally
        {
            foreach (var file in pinned) file.Stream.Dispose();
            TryDelete(temporary);
        }
    }

    private static async Task<BackupEntry> WriteBackupEntryAsync(ZipArchive archive, string name, Stream source, CancellationToken token, Action<int> reportBytes)
    {
        using Stream destination = archive.CreateEntry(name, CompressionLevel.NoCompression).Open();
        var (length, hash) = await CopyAndHashAsync(source, destination, source.Length, token, reportBytes);
        return new BackupEntry(name, length, hash);
    }

    public Task<int> VerifyBackupAsync(string source, CancellationToken token = default, IProgress<double>? progress = null) =>
        ReadBackupAsync(source, null, token, progress == null ? null : progress.Report);

    internal Task<int> VerifyTransferPackageAsync(string source, string password, CancellationToken token = default, IProgress<double>? progress = null) =>
        ReadBackupAsync(source, null, token, progress == null ? null : progress.Report, transferPassword: password ?? throw new ArgumentNullException(nameof(password)));

    internal Task<int> RestoreTransferPackageAsync(string source, string password, CancellationToken token = default) =>
        RestoreArchiveAsync(source, token, password ?? throw new ArgumentNullException(nameof(password)));

    // A restore interrupted before its catalog commit may have placed some ciphertext.
    // It can be resumed only with a backup that accounts for every existing byte.
    public Task<int> RestoreBackupAsync(string source, CancellationToken token = default) => RestoreArchiveAsync(source, token, null);

    private async Task<int> RestoreArchiveAsync(string source, CancellationToken token, string? transferPassword)
    {
        using var operation = await EnterMutationAsync(token);
        EnsureRestoreTargetHasNoCatalog();
        string staging = Path.Combine(_vaultRoot, ".restore-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        var media = new Dictionary<string, BackupEntry>(StringComparer.OrdinalIgnoreCase);
        var moved = new List<string>();
        bool committed = false;
        try
        {
            string? identity = null;
            var legacy = new List<string>();
            int count = await ReadBackupAsync(source, staging, token, verifiedMedia: media, websiteIdentity: value => identity = value,
                legacyMedia: legacy, transferPassword: transferPassword);
            if (legacy.Count > 0)
            {
                string path = Path.Combine(staging, "system_catalog.dat");
                if (TryLoadConfigFile(path)?.Envelope is { } catalog)
                    WriteCatalogTemp(path, ProtectCatalog(catalog with { LegacyMedia = legacy.ToArray() }));
            }
            var matching = await VerifyExistingRestoreMediaAsync(media, token);
            token.ThrowIfCancellationRequested();
            await BrowserAccountDirectory.RemoveForReplacementAsync(_vaultRoot, identity ?? throw new InvalidDataException("无法辨识备份的网站账户。"));
            lock (_sync)
            {
                EnsureRestoreTargetHasNoCatalog();
                string stagedMedia = Path.Combine(staging, "MediaVault");
                if (Directory.Exists(stagedMedia))
                    foreach (string file in Directory.EnumerateFiles(stagedMedia))
                    {
                        token.ThrowIfCancellationRequested();
                        string name = Path.GetFileName(file);
                        if (matching.ContainsKey(name)) continue;
                        string target = Path.Combine(_mediaFolder, name);
                        File.Move(file, target);
                        moved.Add(target);
                    }
                // Commit last. Before this rename the target has no usable catalog.
                CheckRestoreMediaUnchanged(matching, moved);
                token.ThrowIfCancellationRequested();
                File.Move(Path.Combine(staging, "system_catalog.dat"), _configPath);
                committed = true;
                LoadConfig();
                UpgradeLegacyCatalog();
            }
            return count;
        }
        finally
        {
            if (!committed) foreach (string path in moved) TryDelete(path);
            try { Directory.Delete(staging, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { AppLog.Warn("恢复临时目录尚未清除", ex); }
        }
    }

    private async Task<Dictionary<string, SafeShred.FileIdentity>> VerifyExistingRestoreMediaAsync(
        Dictionary<string, BackupEntry> media, CancellationToken token)
    {
        var matching = new Dictionary<string, SafeShred.FileIdentity>(StringComparer.OrdinalIgnoreCase);
        foreach (string existing in Directory.EnumerateFileSystemEntries(_mediaFolder))
        {
            string name = Path.GetFileName(existing);
            if (!media.TryGetValue(name, out var entry) || !SafeFileSystem.IsPlainWorkspacePath(existing) || Directory.Exists(existing))
                throw new InvalidOperationException("媒体目录含有快照之外的内容，原件已保留。");
            using var held = new FileStream(existing, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, true);
            if (!matching.TryAdd(name, SafeShred.CaptureIdentity(held.SafeFileHandle)) || held.Length != entry.Length ||
                !string.Equals(Convert.ToHexString(await SHA256.HashDataAsync(held, token)), entry.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("已有媒体与快照中的同名文件不同，原件已保留。");
        }
        return matching;
    }

    private void CheckRestoreMediaUnchanged(Dictionary<string, SafeShred.FileIdentity> matching, List<string> moved)
    {
        var expected = new HashSet<string>(matching.Keys, StringComparer.OrdinalIgnoreCase);
        foreach (string path in moved) expected.Add(Path.GetFileName(path));
        if (!expected.SetEquals(Directory.EnumerateFileSystemEntries(_mediaFolder).Select(path => Path.GetFileName(path))))
            throw new IOException("恢复期间媒体目录已改变，请重试。");
        foreach (var (name, identity) in matching)
        {
            using var existing = File.OpenRead(Path.Combine(_mediaFolder, name));
            if (SafeShred.CaptureIdentity(existing.SafeFileHandle) != identity)
                throw new IOException("恢复期间已有媒体发生变化。");
        }
    }

    private void EnsureRestoreTargetHasNoCatalog()
    {
        lock (_sync)
        {
            if (HasVault || IsUnlocked || !IsDefinitelyMissing(_configPath) ||
                !IsDefinitelyMissing(_configBackupPath) || !IsDefinitelyMissing(_rotationJournalPath) || !IsDefinitelyMissing(RemovalJournalPath))
                throw new InvalidOperationException("恢复需要空保险箱，已有数据不会被覆盖。请保留现有保险箱后，在首次设置页面恢复备份。");
            EnsureMediaDirectory();
        }
    }

    private static Task<int> ReadBackupAsync(string path, string? staging, CancellationToken token, Action<double>? reportProgress = null,
        Dictionary<string, BackupEntry>? verifiedMedia = null, Action<string>? websiteIdentity = null, List<string>? legacyMedia = null,
        string? transferPassword = null) => Task.Run(async () =>
    {
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var archive = new ZipArchive(input, ZipArchiveMode.Read);
        string manifestName = transferPassword == null ? "manifest.json" : TransferEnvelope.ManifestName;
        var manifestEntry = archive.GetEntry(manifestName) ?? throw new InvalidDataException("文件类型不符或缺少清单。");
        if (manifestEntry.Length > 32 * 1024 * 1024) throw new InvalidDataException("备份清单过大。");
        BackupManifest manifest;
        using (Stream inflater = manifestEntry.Open())
        using (var stream = new BackupReadStream(inflater, 32L * 1024 * 1024))
            manifest = transferPassword != null
                ? await TransferEnvelope.ReadManifestAsync<BackupManifest>(stream, checked((int)manifestEntry.Length), transferPassword, token)
                : await JsonSerializer.DeserializeAsync<BackupManifest>(stream, cancellationToken: token) ?? throw new InvalidDataException("备份清单无效。");
        if (manifest.Version != 1 || manifest.Files == null || manifest.Files.Count == 0 || manifest.Files.Count > 100_000)
            throw new InvalidDataException("不支持的备份版本或文件数量。");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long remaining = BackupExpansionBudget(input.Length);
        foreach (var entry in manifest.Files)
        {
            if (entry is null) throw new InvalidDataException("备份清单包含空记录。");
            string leaf = entry.Name?.StartsWith("MediaVault/", StringComparison.Ordinal) == true ? entry.Name[11..] : "";
            if (entry.Name != "system_catalog.dat" && (!IsSafeFileName(leaf) || !leaf.EndsWith(".svault", StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("备份包含不允许的路径。");
            if (!names.Add(entry.Name!) || entry.Length < 0 || entry.Length > remaining ||
                entry.Sha256 is not { Length: 64 } || !entry.Sha256.All(Uri.IsHexDigit))
                throw new InvalidDataException("备份清单存在重复或无效记录。");
            remaining -= entry.Length;
        }
        if (!names.Contains("system_catalog.dat") || archive.Entries.Count != names.Count + 1 ||
            archive.Entries.Select(e => e.FullName).Distinct(StringComparer.OrdinalIgnoreCase).Count() != archive.Entries.Count)
            throw new InvalidDataException("备份文件与清单不一致。");

        Dictionary<string, VaultItem>? items = null;
        HashSet<string>? proofs = null;
        double totalBytes = Math.Max(1, manifest.Files.Sum(file => (double)file.Length));
        long verifiedBytes = 0;
        void ReportBytes(int read)
        {
            verifiedBytes += read;
            reportProgress?.Invoke(verifiedBytes / totalBytes);
        }
        // Validate the catalog first even for older archives with a different entry order.
        var catalogEntry = manifest.Files.Single(file => file.Name == "system_catalog.dat");
        foreach (BackupEntry entry in manifest.Files.Where(file => file != catalogEntry).Prepend(catalogEntry))
        {
            token.ThrowIfCancellationRequested();
            var zipEntry = archive.GetEntry(entry.Name) ?? throw new InvalidDataException("备份缺少媒体文件。");
            if (zipEntry.Length != entry.Length) throw new InvalidDataException("备份文件长度不一致。");
            bool isCatalog = entry.Name == "system_catalog.dat";
            if (isCatalog && entry.Length > MaxCatalogBytes) throw new InvalidDataException("备份索引过大。");
            string? target = staging == null ? null : Path.Combine(staging, entry.Name.Replace('/', Path.DirectorySeparatorChar));
            if (target != null) Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            using Stream inflater = zipEntry.Open();
            using Stream destination = isCatalog ? new MemoryStream() : target == null ? Stream.Null :
                new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None, 128 * 1024, true);
            using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            using var source = new BackupReadStream(inflater, entry.Length, destination, digest, ReportBytes);
            if (!isCatalog)
            {
                var header = CryptoService.ReadHeader(source, entry.Length, token);
                long plainLength = header.PlainLength;
                string name = entry.Name[11..];
                if (header.Format == VaultFileFormat.LegacyV1) legacyMedia?.Add(VaultCatalog.Proof(name, plainLength));
                if (proofs != null)
                {
                    if (!proofs.Remove(VaultCatalog.Proof(name, plainLength))) throw new InvalidDataException("媒体与目录不匹配。");
                }
                else if (items!.TryGetValue(entry.Name, out var item)) ValidateStoredLength(item, plainLength);
                else throw new InvalidDataException("备份索引中缺少媒体。");
                verifiedMedia?.Add(name, entry);
            }
            await source.CopyToAsync(Stream.Null, token);
            if (source.Position != entry.Length || !Convert.ToHexString(digest.GetHashAndReset()).Equals(entry.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("备份完整性校验失败，文件可能损坏。");
            if (isCatalog)
            {
                byte[] encrypted = ((MemoryStream)destination).ToArray();
                byte[] plain;
                try { plain = transferPassword == null ? ProtectedData.Unprotect(encrypted, null, DataProtectionScope.CurrentUser) :
                    TransferEnvelope.OpenCatalog(encrypted, transferPassword); }
                catch (CryptographicException) { throw new InvalidDataException("此备份只能由原 Windows 用户恢复，或备份索引已经损坏。"); }
                try
                {
                    var config = ReadCatalog(plain);
                    if (transferPassword != null)
                    {
                        var portable = config?.Envelope ?? throw new InvalidDataException("迁移包索引版本无效。");
                        // The new installation starts with its own browser account directory.
                        var local = portable with { WebsiteAccountIdentity = Guid.NewGuid().ToString("N") };
                        config = local.LockedView();
                        if (target != null) encrypted = ProtectCatalog(local);
                    }
                    if (config?.Envelope is { } envelope) proofs = envelope.Inventory.ToHashSet(StringComparer.Ordinal);
                    else items = ReadBackupItems(config);
                    string identity = WebsiteIdentityFor(config!);
                    websiteIdentity?.Invoke(identity);
                }
                finally { CryptographicOperations.ZeroMemory(plain); }
                if (items != null && !names.SetEquals(items.Keys.Append("system_catalog.dat"))) throw new InvalidDataException("媒体文件与保险箱索引不匹配。");
                if (target != null) await File.WriteAllBytesAsync(target, encrypted, token);
            }
        }
        if (proofs?.Count > 0) throw new InvalidDataException("备份缺少索引中的媒体。");
        return manifest.Files.Count - 1;
    }, token);

    private static Dictionary<string, VaultItem> ReadBackupItems(VaultConfig? config)
    {
        if (config == null || !IsHexHash(config.RealHashHex) || !IsHexSalt(config.RealSaltHex) || config.Items == null || config.DecoyItems == null)
            throw new InvalidDataException("备份中的保险箱索引无效。");
        if ((config.DecoyItems.Count != 0 || !string.IsNullOrEmpty(config.DecoyHashHex) || !string.IsNullOrEmpty(config.DecoySaltHex))
            && (!IsHexHash(config.DecoyHashHex) || !IsHexSalt(config.DecoySaltHex)))
            throw new InvalidDataException("备份中的诱饵空间缺少密码校验信息。");
        var files = new Dictionary<string, VaultItem>(StringComparer.OrdinalIgnoreCase);
        foreach (var space in new[] { config.Items, config.DecoyItems })
        {
            var identifiers = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in space)
                if (item == null || item.FileSizeBytes < 0 || !IsSafeFileName(item.StoredFileName) ||
                    !item.StoredFileName.EndsWith(".svault", StringComparison.OrdinalIgnoreCase) ||
                    !files.TryAdd("MediaVault/" + item.StoredFileName, item) ||
                    (!string.IsNullOrWhiteSpace(item.Id) && !identifiers.Add(item.Id)))
                    throw new InvalidDataException("媒体文件与保险箱索引不匹配。");
        }
        return files;
    }

    private static async Task<(long Length, string Hash)> CopyAndHashAsync(Stream source, Stream destination, long expected, CancellationToken token, Action<int> reportBytes)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[128 * 1024];
        long total = 0;
        int count;
        while ((count = await source.ReadAsync(buffer.AsMemory(), token)) != 0)
        {
            total = checked(total + count);
            if (total > expected) throw new InvalidDataException("备份文件超出声明长度。");
            hash.AppendData(buffer, 0, count);
            await destination.WriteAsync(buffer.AsMemory(0, count), token);
            reportBytes(count);
        }
        return (total, Convert.ToHexString(hash.GetHashAndReset()));
    }
}

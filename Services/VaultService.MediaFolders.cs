using System.Collections.Immutable;
using StealthWorkspace.Models;

namespace StealthWorkspace.Services;

public partial class VaultService
{
    internal ImmutableList<MediaFolder> GetMediaFolders()
    {
        lock (_sync)
            return _isUnlocked && _config != null ? CurrentMediaDirectory.Folders : [];
    }

    private MediaDirectory CurrentMediaDirectory => _isDecoyMode ? _config!.DecoyMediaDirectory : _config!.MediaDirectory;
    internal bool UsesMediaFolderCatalog { get { lock (_sync) return _isUnlocked && _config?.Envelope?.Version == VaultCatalog.MediaFoldersVersion; } }

    private void RequireMediaFolder(string? id, long epoch)
    {
        RequireUnlockEpoch(epoch);
        if (!string.IsNullOrEmpty(id) && !CurrentMediaDirectory.Folders.Any(folder => folder.Id == id))
            throw new InvalidOperationException("目标文件夹已不存在。");
    }

    private static void CheckFolderName(IEnumerable<MediaFolder> folders, string parent, string name, string? except)
    {
        if (!IsValidDisplayName(name) || NormalizeCollectionName(name) == null)
            throw new ArgumentException("请输入有效的文件夹名称（最多 80 个字符）。");
        if (folders.Any(f => f.Id != except && f.Parent == parent && string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("目标位置已有同名文件夹。");
    }

    private async Task EditMediaDirectoryAsync(long epoch, CancellationToken token,
        Func<ImmutableList<MediaFolder>, IReadOnlyList<VaultItem>, ImmutableList<MediaFolder>> edit)
    {
        using var lease = await EnterMutationAsync(token).ConfigureAwait(false);
        VaultConfig candidate;
        lock (_sync)
        {
            RequireUnlockEpoch(epoch);
            var folders = edit(CurrentMediaDirectory.Folders, CurrentItemListLocked(_isDecoyMode));
            candidate = _config!.Snapshot();
            if (_isDecoyMode) candidate.DecoyMediaDirectory = new(folders);
            else candidate.MediaDirectory = new(folders);
        }
        await CommitSnapshotAsync(candidate, epoch, token).ConfigureAwait(false);
    }

    internal async Task<string> CreateMediaFolderAsync(string parent, string name, long epoch, CancellationToken token)
    {
        string id = Guid.NewGuid().ToString("N");
        name = name.Trim();
        await EditMediaDirectoryAsync(epoch, token, (folders, _) =>
        {
            RequireMediaFolder(parent, epoch);
            CheckFolderName(folders, parent, name, null);
            return folders.Add(new(id, parent, name, DateTime.UtcNow));
        }).ConfigureAwait(false);
        return id;
    }

    internal Task RenameMediaFolderAsync(string id, string name, long epoch, CancellationToken token) =>
        EditMediaDirectoryAsync(epoch, token, (folders, _) =>
        {
            var folder = folders.FirstOrDefault(f => f.Id == id) ?? throw new InvalidOperationException("文件夹已不存在。");
            string display = name.Trim();
            CheckFolderName(folders, folder.Parent, display, id);
            return folders.Replace(folder, folder with { Name = display, ModifiedUtc = DateTime.UtcNow });
        });

    internal Task DeleteEmptyMediaFoldersAsync(IReadOnlySet<string> ids, long epoch, CancellationToken token) =>
        EditMediaDirectoryAsync(epoch, token, (folders, files) =>
        {
            if (folders.Count(f => ids.Contains(f.Id)) != ids.Count)
                throw new InvalidOperationException("部分文件夹已不存在。");
            if (folders.Any(f => ids.Contains(f.Parent)) || files.Any(f => f.MediaFolderId != null && ids.Contains(f.MediaFolderId)))
                throw new InvalidOperationException("只能删除空文件夹，请先移走或删除其中的项目。");
            return folders.RemoveAll(f => ids.Contains(f.Id));
        });

    internal async Task MoveMediaEntriesAsync(IReadOnlySet<string> folderIds, IReadOnlySet<string> fileIds,
        string destination, long epoch, CancellationToken token)
    {
        using var lease = await EnterMutationAsync(token).ConfigureAwait(false);
        VaultConfig candidate;
        bool decoy;
        List<VaultItem> current, moving;
        DateTime modified = DateTime.UtcNow;
        string? fileParent = destination.Length == 0 ? null : destination;
        lock (_sync)
        {
            RequireMediaFolder(destination, epoch);
            var folders = CurrentMediaDirectory.Folders;
            var byId = folders.ToDictionary(f => f.Id);
            var ancestors = new HashSet<string>();
            for (var parent = destination; parent.Length > 0; parent = byId[parent].Parent)
                if (!ancestors.Add(parent) || folderIds.Contains(parent))
                    throw new InvalidOperationException("不能将文件夹移入自身或其子文件夹。");
            var selectedFolders = folders.Where(f => folderIds.Contains(f.Id)).ToArray();
            decoy = _isDecoyMode;
            current = CurrentItemListLocked(decoy);
            moving = current.Where(f => fileIds.Contains(f.Id)).ToList();
            if (selectedFolders.Length != folderIds.Count || moving.Count != fileIds.Count)
                throw new InvalidOperationException("部分所选项目已不存在。");
            foreach (var folder in selectedFolders)
            {
                CheckFolderName(folders, destination, folder.Name, folder.Id);
                folders = folders.Replace(folder, folder with { Parent = destination, ModifiedUtc = modified });
            }
            candidate = _config!.Snapshot();
            var staged = current.Select(file =>
            {
                if (!fileIds.Contains(file.Id)) return file;
                var copy = file.CopyForCatalog();
                copy.MediaFolderId = fileParent;
                copy.ModifiedUtc = modified;
                return copy;
            }).ToList();
            if (decoy) { candidate.DecoyMediaDirectory = new(folders); candidate.DecoyItems = staged; }
            else { candidate.MediaDirectory = new(folders); candidate.Items = staged; }
        }
        await CommitSnapshotAsync(candidate, epoch, token, () =>
        {
            foreach (var file in moving) { file.MediaFolderId = fileParent; file.ModifiedUtc = modified; }
            if (decoy) candidate.DecoyItems = current; else candidate.Items = current;
        }).ConfigureAwait(false);
    }

    internal async Task CopyMediaFilesAsync(IReadOnlySet<string> fileIds, string destination, long epoch, CancellationToken token)
    {
        using var lease = await EnterMutationAsync(token).ConfigureAwait(false);
        VaultItem[] sources;
        VaultConfig candidate;
        bool decoy;
        lock (_sync)
        {
            RequireMediaFolder(destination, epoch);
            decoy = _isDecoyMode;
            sources = CurrentItemListLocked(decoy).Where(item => fileIds.Contains(item.Id)).ToArray();
            if (sources.Length == 0 || sources.Length != fileIds.Count) throw new InvalidOperationException("所选文件已不存在。");
            candidate = _config!.Snapshot();
        }
        var staged = new List<VaultItem>();
        bool committed = false;
        try
        {
            foreach (var source in sources)
            {
                token.ThrowIfCancellationRequested();
                using var stream = await Task.Run(() => OpenDecryptedStream(source, token), token).ConfigureAwait(false);
                var (copy, _) = await ImportStreamCoreAsync(stream, source.OriginalFileName, epoch, null, token, staged: staged).ConfigureAwait(false);
                copy.MediaFolderId = destination.Length == 0 ? null : destination;
                copy.IsWebCollection = source.IsWebCollection;
                copy.SourceHost = source.SourceHost;
                if ((source.MediaFolderId ?? "") == destination)
                {
                    string stem = Path.GetFileNameWithoutExtension(source.OriginalFileName);
                    int maxLength = Math.Max(0, 255 - source.FileExtension.Length - 3);
                    if (stem.Length > maxLength) stem = stem[..maxLength];
                    string name = stem + " 副本" + source.FileExtension;
                    if (IsValidDisplayName(name)) copy.OriginalFileName = name;
                }
            }
            if (decoy) candidate.DecoyItems = [.. candidate.DecoyItems, .. staged];
            else candidate.Items = [.. candidate.Items, .. staged];
            await CommitSnapshotAsync(candidate, epoch, token).ConfigureAwait(false);
            committed = true;
            RefreshVisibleItems();
        }
        finally
        {
            if (!committed) foreach (var item in staged) TryDelete(Path.Combine(_mediaFolder, item.StoredFileName));
        }
    }
}

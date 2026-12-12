using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using StealthWorkspace.Models;

namespace StealthWorkspace.Services.CloudSync;

/// <summary>
/// The profile stores only pairs of 128-bit fingerprints (identity and content),
/// protected with the rest of the profile. No bookmark URLs, titles or filenames.
/// A missing baseline on older clients never counts as evidence of a deletion.
/// </summary>
internal sealed class SyncBaseline
{
    public byte[] Bookmarks { get; set; } = [];
    public byte[] Media { get; set; } = [];

    private static Guid Digest(ReadOnlySpan<byte> data) => new(SHA256.HashData(data).AsSpan(0,16));
    private static Guid Key(string kind, string id) => Digest(Encoding.UTF8.GetBytes(kind + ":" + id));
    private static long Ticks(DateTime value) => value.Kind == DateTimeKind.Unspecified ? value.Ticks : value.ToUniversalTime().Ticks;

    private static Guid Hash(BookmarkItem item) => HashValue(new
    {
        item.Title,item.Url,item.FolderId,item.Position,Created=Ticks(item.CreatedAt)
    });
    private static Guid Hash(VaultItem item) => HashValue(new
    {
        item.Id,item.OriginalFileName,item.StoredFileName,item.FileExtension,item.FileSizeBytes,
        Imported=Ticks(item.ImportedAt), item.MediaFolderId,item.ModifiedUtc,item.Tags,item.CollectionNames,
        item.ContentSha256,item.FileSaltHex,item.IsWebCollection,item.SourceHost
    });
    private static Guid HashValue<T>(T value)
    {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(value);
        try { return Digest(bytes); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private static byte[] Pack(Dictionary<Guid,Guid> entries)
    {
        var bytes = new byte[checked(entries.Count * 32)];
        int offset = 0;
        foreach (var (key,hash) in entries.OrderBy(p=>p.Key))
        {
            key.TryWriteBytes(bytes.AsSpan(offset));
            hash.TryWriteBytes(bytes.AsSpan(offset+16));
            offset += 32;
        }
        return bytes;
    }

    private static Dictionary<Guid,Guid> Read(byte[]? bytes)
    {
        if (bytes == null) return [];
        if (bytes.Length%32 != 0) throw new InvalidDataException("同步基准已损坏。");
        var entries = new Dictionary<Guid,Guid>(bytes.Length/32);
        for (int i=0;i<bytes.Length;i+=32)
            if (!entries.TryAdd(new Guid(bytes.AsSpan(i,16)),new Guid(bytes.AsSpan(i+16,16))))
                throw new InvalidDataException("同步基准重复。");
        return entries;
    }

    private static Guid DecoyCredential(VaultConfig vault) => string.IsNullOrEmpty(vault.DecoyHashHex)
        ? Guid.Empty : HashValue(new { vault.DecoyHashHex,vault.DecoyIterations,vault.DecoySaltHex,vault.DecoyUsesKeyCredential });

    private static Dictionary<Guid,Guid> CaptureSet(VaultConfig vault, bool media)
    {
        var entries = new Dictionary<Guid,Guid>();
        void Add(string kind, string id, Guid value)
        {
            if (string.IsNullOrEmpty(id) || !entries.TryAdd(Key(kind,id),value))
                throw new SyncConflictException("存在重复的记录标识。");
        }
        if (!media)
        {
            foreach (var folder in vault.BookmarkFolders) Add("folder",folder.Id,HashValue(folder));
            foreach (var item in vault.Bookmarks) Add("link",item.StableId,Hash(item));
        }
        else
        {
            Add("slot","2",DecoyCredential(vault));
            foreach (var item in vault.Items) Add("file",item.Id,Hash(item));
            foreach (var item in vault.DecoyItems) Add("secondary",item.Id,Hash(item));
            foreach (var folder in vault.MediaDirectory.Folders) Add("dir",folder.Id,HashValue(folder));
            foreach (var folder in vault.DecoyMediaDirectory.Folders) Add("dir2",folder.Id,HashValue(folder));
        }
        return entries;
    }

    internal static SyncBaseline Capture(VaultConfig vault, bool includeMedia, SyncBaseline? previous = null, bool includeBookmarks = true) => new()
    {
        Bookmarks = includeBookmarks ? Pack(CaptureSet(vault,false)) : previous?.Bookmarks ?? [],
        Media = includeMedia ? Pack(CaptureSet(vault,true)) : previous?.Media ?? []
    };

    // An empty media inventory still has a single entry for the secondary slot.
    [System.Text.Json.Serialization.JsonIgnore]
    internal bool HasMediaData => Media.Length > 0 && (Media.Length != 32 ||
        new Guid(Media.AsSpan(0,16)) != Key("slot","2") || new Guid(Media.AsSpan(16)) != Guid.Empty);

    internal bool SameAs(SyncBaseline other, bool media, bool bookmarks = true) =>
        (!bookmarks || Bookmarks.AsSpan().SequenceEqual(other.Bookmarks)) && (!media || Media.AsSpan().SequenceEqual(other.Media));

    private static List<T> Merge<T>(string kind,IEnumerable<T> local,IEnumerable<T> remote,
        Dictionary<Guid,Guid> prior, Func<T,string> id, Func<T,Guid> hash) where T:class
    {
        var ours = new Dictionary<Guid,T>();
        var theirs = new Dictionary<Guid,T>();
        foreach (var row in local)
            if (!ours.TryAdd(Key(kind,id(row)),row)) throw new SyncConflictException("本机存在重复的记录。");
        foreach (var row in remote)
            if (!theirs.TryAdd(Key(kind,id(row)),row)) throw new SyncConflictException("云端存在重复的记录。");
        var result = new List<T>(Math.Max(ours.Count,theirs.Count));
        foreach (var key in ours.Keys.Union(theirs.Keys))
        {
            var a = ours.GetValueOrDefault(key);
            var b = theirs.GetValueOrDefault(key);
            Guid? x = a == null ? null : hash(a);
            Guid? y = b == null ? null : hash(b);
            Guid? original = prior.TryGetValue(key,out var old) ? old : null;
            // A missing item is a deletion only if the same id was present at the last successful sync.
            T? winner = x == y ? a : x == original ? b : y == original ? a
                : throw new SyncConflictException("两台设备更改了同一条资料。");
            if (winner != null) result.Add(winner);
        }
        return result;
    }

    private static void MergeLinks(VaultConfig next, VaultConfig local, VaultConfig remote, SyncBaseline? baseline)
    {
        var links = Read(baseline?.Bookmarks);
        next.BookmarkFolders = Merge("folder",local.BookmarkFolders,remote.BookmarkFolders,links,f=>f.Id,HashValue).ToImmutableList();
        var list = Merge("link",local.Bookmarks,remote.Bookmarks,links,b=>b.StableId,Hash);
        var groups = next.BookmarkFolders.Where(f=>f.IsTabGroup).Select(f=>f.Id).ToHashSet();
        // Two devices can independently add the same link. Only collapse truly equivalent
        // additions, keeping a deterministic id. Tab groups deliberately allow repeated sites.
        var byAddress = new Dictionary<(string,BrowserAddress.PageKey),int>();
        var kept = ImmutableList.CreateBuilder<BookmarkItem>();
        foreach (var item in list)
        {
            if (!groups.Contains(item.FolderId))
            {
                var page = (item.FolderId,BrowserAddress.PageKey.From(item.Url));
                if (byAddress.TryGetValue(page,out int duplicate))
                {
                    var earlier = kept[duplicate];
                    if (earlier.Title != item.Title || earlier.Url != item.Url || earlier.Position != item.Position)
                        throw new SyncConflictException("同一个网址在两台设备上的内容不同。");
                    if (string.CompareOrdinal(item.StableId,earlier.StableId)<0) kept[duplicate] = item;
                    continue;
                }
                byAddress.Add(page,kept.Count);
            }
            kept.Add(item);
        }
        next.Bookmarks = kept.ToImmutable();
    }

    internal static VaultConfig Reconcile(VaultConfig local, VaultConfig remote, SyncBaseline? baseline, bool media, bool bookmarks = true)
    {
        var next = local.Snapshot();
        if (bookmarks) MergeLinks(next,local,remote,baseline);
        if (media)
        {
            var files = Read(baseline?.Media);
            next.Items = Merge("file",local.Items,remote.Items,files,f=>f.Id,Hash);
            next.MediaDirectory = new(Merge("dir",local.MediaDirectory.Folders,remote.MediaDirectory.Folders,
                files,f=>f.Id,HashValue).ToImmutableList());
            var mine = DecoyCredential(local);
            var theirs = DecoyCredential(remote);
            if (mine != theirs)
            {
                bool known = files.TryGetValue(Key("slot","2"),out Guid previous);
                if (!known && mine != Guid.Empty && theirs != Guid.Empty || known && mine != previous && theirs != previous)
                    throw new SyncConflictException("两边的保险箱密码设置不同。");
                if (known ? mine == previous : mine == Guid.Empty)
                    CopySecondaryCredential(next,remote);
            }
            next.DecoyItems = Merge("secondary",local.DecoyItems,remote.DecoyItems,files,f=>f.Id,Hash);
            next.DecoyMediaDirectory = new(Merge("dir2",local.DecoyMediaDirectory.Folders,remote.DecoyMediaDirectory.Folders,
                files,f=>f.Id,HashValue).ToImmutableList());
            if (mine != theirs)
            {
                var authority = DecoyCredential(next) == mine ? local : remote;
                if (!next.DecoyItems.Select(x=>x.StoredFileName).ToHashSet().SetEquals(authority.DecoyItems.Select(x=>x.StoredFileName)))
                    throw new SyncConflictException("有文件仍使用另一套密钥。");
            }
        }
        Validate(next,media);
        return next;
    }

    internal static void CopySecondaryCredential(VaultConfig target, VaultConfig source)
    {
        target.DecoyHashHex = source.DecoyHashHex;
        target.DecoySaltHex = source.DecoySaltHex;
        target.DecoyIterations = source.DecoyIterations;
        target.DecoyUsesKeyCredential = source.DecoyUsesKeyCredential;
        target.PeerNeedsMediaUpgrade = source.PeerNeedsMediaUpgrade;
    }

    internal static void Validate(VaultConfig config,bool media)
    {
        static void Tree(IEnumerable<(string Id,string Parent)> folders,IEnumerable<string?> references)
        {
            var parents = new Dictionary<string,string>(StringComparer.Ordinal);
            foreach (var (id,parent) in folders)
                if (string.IsNullOrEmpty(id) || parent == null || !parents.TryAdd(id,parent))
                    throw new SyncConflictException("文件夹标识无效。");
            var checkedIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (string id in parents.Keys)
            {
                var chain = new HashSet<string>(StringComparer.Ordinal);
                string current = id;
                while (current.Length != 0 && !checkedIds.Contains(current))
                {
                    if (!chain.Add(current) || !parents.TryGetValue(current,out string? parent))
                        throw new SyncConflictException("文件夹层级在两边不一致。");
                    current = parent;
                }
                checkedIds.UnionWith(chain);
            }
            if (references.Any(id=>!string.IsNullOrEmpty(id) && !parents.ContainsKey(id)))
                throw new SyncConflictException("一台设备删除了文件夹，另一台添加了内容。");
        }
        Tree(config.BookmarkFolders.Select(x=>(x.Id,x.ParentId)),config.Bookmarks.Select(x=>x.FolderId));
        if (!media) return;
        Tree(config.MediaDirectory.Folders.Select(x=>(x.Id,x.Parent)),config.Items.Select(x=>x.MediaFolderId));
        Tree(config.DecoyMediaDirectory.Folders.Select(x=>(x.Id,x.Parent)),config.DecoyItems.Select(x=>x.MediaFolderId));
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (config.Items.Concat(config.DecoyItems).Any(x=>!names.Add(x.StoredFileName)) ||
            (config.DecoyItems.Count>0 && string.IsNullOrEmpty(config.DecoyHashHex)))
            throw new SyncConflictException("加密媒体的目录存在冲突。");
    }
}

internal sealed class SyncConflictException(string reason) : InvalidOperationException(
    reason + " 已暂停同步，保留两边的版本。请先备份，再在「同步」的「更多」中选择保留的版本。");

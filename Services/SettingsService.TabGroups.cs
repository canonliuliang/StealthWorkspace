namespace StealthWorkspace.Services;

public partial class SettingsService
{
    internal static bool IsGroupAddress(string url) => Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && uri.Scheme is "http" or "https" && uri.Host.Length > 0 && uri.UserInfo.Length == 0;

    internal bool SaveTabGroup(BookmarkSession session, string name, IReadOnlyList<BookmarkItem> tabs,
        BookmarkFolder? original = null, IReadOnlyList<BookmarkItem>? originalSites = null)
    {
        name = name.Trim();
        if (name.Length is 0 or > 200 || tabs.Count == 0 || tabs.Any(t => !IsGroupAddress(t.Url))) return false;
        lock (_saveGate)
        {
            if (!ReferenceEquals(session, PersonalBookmarkSession)) return false;
            var library = GetBookmarkLibrary();
            string parent = original?.ParentId ?? "";
            if (library.Folders.Any(f => f.Id != original?.Id && f.ParentId == parent && string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase))) return false;
            if (original != null && (!original.IsTabGroup || !library.Folders.Contains(original) || originalSites == null ||
                !library.Children(original.Id).OfType<BookmarkItem>().SequenceEqual(originalSites))) return false;
            var folder = original == null ? new BookmarkFolder(Guid.NewGuid().ToString("N"), parent, name) { IsTabGroup = true }
                : original with { Name = name };
            var members = originalSites?.Select(item=>item.StableId).ToHashSet(StringComparer.Ordinal);
            var items = tabs.Select((tab, index) => NewBookmark(tab.Title, new Uri(tab.Url), tab.CreatedAt, folder.Id, index,
                tab.SyncId != null && members?.Remove(tab.SyncId) == true ? tab.SyncId : null));
            var retained = original == null ? library.Items : library.Items.RemoveAll(item => item.FolderId == original.Id);
            return SaveLibrary(session, new(retained.AddRange(items), original == null ? library.Folders.Add(folder) : library.Folders.Replace(original, folder)));
        }
    }
}

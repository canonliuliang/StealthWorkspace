namespace StealthWorkspace.Services;

public partial class SettingsService
{
    internal static bool IsGroupAddress(string url) => Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && uri.Scheme is "http" or "https" && uri.Host.Length > 0 && uri.UserInfo.Length == 0;

    internal bool SaveTabGroup(BookmarkSession session, string name, IReadOnlyList<BookmarkItem> tabs)
    {
        name = name.Trim();
        if (name.Length is 0 or > 200 || tabs.Count == 0 || tabs.Any(t => !IsGroupAddress(t.Url))) return false;
        lock (_saveGate)
        {
            if (!ReferenceEquals(session, PersonalBookmarkSession)) return false;
            var library = GetBookmarkLibrary();
            if (library.Folders.Any(f => f.ParentId == "" && string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase))) return false;
            var folder = new BookmarkFolder(Guid.NewGuid().ToString("N"), "", name) { IsTabGroup = true };
            var items = tabs.Select((tab, index) => NewBookmark(tab.Title, new Uri(tab.Url), DateTime.Now, folder.Id, index));
            return SaveLibrary(session, new(library.Items.AddRange(items), library.Folders.Add(folder)));
        }
    }
}

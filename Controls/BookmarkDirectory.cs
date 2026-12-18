using System.Collections.ObjectModel;
using Microsoft.UI.Xaml;
using StealthWorkspace.Services;

namespace StealthWorkspace.Controls;

public sealed record BookmarkFolderNode(string Id, string Name, int Depth, int Count, bool IsTabGroup = false)
{
    public bool IsAll => Id == BookmarkDirectory.All;
    public bool IsGroupsScope => Id == BookmarkDirectory.Groups;
    public string Glyph => IsAll ? "\uE734" : IsGroupsScope || IsTabGroup ? "\uE8F1" : Id.Length == 0 ? "\uE728" : "\uE8B7";
    public string CountLabel => Count == 0 ? "" : Count.ToString("N0");
    public string AccessibleName => $"{Name}，{Count:N0} 项";
    public Visibility IsRealFolderVisibility => !IsAll && !IsGroupsScope && !IsTabGroup && Id.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility CanAddChildVisibility => !IsAll && !IsGroupsScope && !IsTabGroup ? Visibility.Visible : Visibility.Collapsed;
    // Keep the label and count visible even when an imported path is very deep.
    public Thickness IndentMargin => new(Math.Min(Depth, 4) * 12, 0, 0, 0);
    public override string ToString() => Name;
}

public sealed partial class BookmarkDirectorySection(string title, IEnumerable<BookmarkFolderNode> nodes)
    : ObservableCollection<BookmarkFolderNode>(nodes)
{
    public string Title { get; } = title;
    public Thickness HeaderMargin => this[0].IsAll ? new(0) : new(0, 12, 0, 0);
    public Thickness HeaderBorder => this[0].IsAll ? new(0) : new(0, 1, 0, 0);
}

internal sealed class BookmarkDirectory
{
    internal const string All = "__ALL__";
    internal const string Groups = "__GROUPS__";

    internal List<BookmarkDirectorySection> Sections { get; } = [];
    internal BookmarkFolderNode Selected { get; }

    internal BookmarkDirectory(BookmarkLibrary library, string selected, bool temporary, bool separateGroups)
    {
        var byParent = library.Folders.ToLookup(f => f.ParentId, StringComparer.Ordinal);
        var links = library.Items.ToLookup(link => link.FolderId, StringComparer.Ordinal);
        // Match the unfiltered detail list, including child folders as well as links.
        int Count(string id) => byParent[id].Count() + links[id].Count();
        var views = new BookmarkDirectorySection("快捷访问", [
            new(All, "全部收藏", 0, library.Items.Count + library.Folders.Count),
            new("", "收藏栏", 0, Count(""))
        ]);
        if (separateGroups && !temporary)
        {
            views.Add(new(Groups, "网站组", 0, library.Folders.Count(f => f.IsTabGroup)));
            // The browser rail can hand off a specific group's contents to the full page.
            if (library.Folders.Find(f => f.IsTabGroup && f.Id == selected) is { } group)
                views.Add(new(group.Id, group.Name, 1, Count(group.Id), IsTabGroup: true));
        }
        Sections.Add(views);

        var folders = new List<BookmarkFolderNode>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Stack<(BookmarkFolder Folder, int Depth)>();
        void PushChildren(string id, int depth)
        {
            foreach (var child in byParent[id].Reverse())
                if (!child.IsTabGroup || !separateGroups) pending.Push((child, depth));
        }
        PushChildren("", 0);
        while (pending.TryPop(out var next))
        {
            var (folder, depth) = next;
            if (!seen.Add(folder.Id)) continue;
            folders.Add(new(folder.Id, folder.Name, depth, Count(folder.Id), folder.IsTabGroup));
            PushChildren(folder.Id, depth + 1);
        }
        if (folders.Count > 0) Sections.Add(new("文件夹", folders));
        Selected = Sections.SelectMany(section => section).FirstOrDefault(node => node.Id == selected) ?? views[0];
    }
}

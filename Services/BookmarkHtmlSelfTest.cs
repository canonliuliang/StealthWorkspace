using System.Net;
using System.Net.Sockets;

namespace StealthWorkspace.Services;

internal static class BookmarkHtmlSelfTest
{
    private sealed class ChangeAfterLastRow(BookmarkItem row, Action change) : IReadOnlyList<BookmarkItem>
    {
        public int Count => 1;
        public BookmarkItem this[int index] => index == 0 ? row : throw new ArgumentOutOfRangeException(nameof(index));
        public IEnumerator<BookmarkItem> GetEnumerator()
        {
            yield return row;
            change();
        }
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    internal static async Task RunAsync(string root, Action<bool, string, string> report)
    {
        string html = Path.Combine(root, "bookmarks.html");
        async Task<bool> ExceedsLimit(string markup)
        {
            await File.WriteAllTextAsync(html, markup);
            try { await BookmarkHtml.ReadAsync(html, default); return false; }
            catch (InvalidDataException) { return true; }
        }
        report(await ExceedsLimit(string.Concat(Enumerable.Repeat("<dl>", 33))) &&
            await ExceedsLimit(string.Concat(Enumerable.Repeat("<a></a>", 50_001))) &&
            await ExceedsLimit(string.Concat(Enumerable.Repeat("<dt><h3>f</h3><dl></dl>", 10_001))),
            "Bookmark HTML enforces depth, link and folder limits before publishing any rows", "");
        await File.WriteAllTextAsync(html, "<a href='https://fixture.invalid/'>" + new string('t', 800) +
            "</a><a href='https://fixture.invalid/" + new string('s', 8192) + "'>too long</a>");
        var bounded = await BookmarkHtml.ReadAsync(html, default);
        report(bounded.Items.Count == 1 && bounded.Items[0].Title.Length == 512 && bounded.Skipped == 1,
            "Bookmark HTML bounds imported titles and normalized URL length", "");
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        string local = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}";
        await File.WriteAllTextAsync(html, $$"""
            <!DOCTYPE NETSCAPE-Bookmark-file-1>
            <META HTTP-EQUIV="Content-Type" CONTENT="text/html; charset=UTF-8">
            <BASE HREF="{{local}}/"><SCRIPT SRC="{{local}}/test.js"></SCRIPT><IMG SRC="{{local}}/icon">
            <DL><p><DT><H3>Research</H3><DL><p>
            <DT><A
               HREF="https://example.org/Case?x=1&amp;y=2#demo" ADD_DATE="1700000000">中文 &lt;note&gt; &amp; α</A>
            <DT><A HREF='relative'>Relative</A><DT><A HREF='file:///C:/example'>Local</A>
            <DT><A HREF='javascript:void(0)'>Script</A><DT><A HREF='https://user:pass@example.org/'>Private</A>
            <DT><A HREF='https://example.org/Other'></A></DL></DL>
            """);
        var first = await BookmarkHtml.ReadAsync(html, default);
        report(first.Items.Count == 2 && first.Skipped == 4 && first.Items[0].Title == "中文 <note> & α"
            && first.Items[0].Url == "https://example.org/Case?x=1&y=2#demo" && first.Items[1].Title == "example.org"
            && new DateTimeOffset(first.Items[0].CreatedAt).ToUnixTimeSeconds() == 1700000000,
            "Bookmark HTML reads nested, multiline, Unicode and escaped bookmarks without importing credentials or non-Web URLs", "");
        report(!listener.Pending(), "Bookmark HTML loader makes no connection to the embedded loopback script or image", "");
        first.Items.Add(new BookmarkItem { Url = "https://user:private@example.org", Title = "Excluded" });
        string output = Path.Combine(root, "bookmarks-export.html");
        string vaultRoot = Path.Combine(root, "bookmark-export-vault");
        var vault = new VaultService(vaultRoot);
        await vault.InitializeVaultAsync("Fixture-Export#123", "DecoyExport#123");
        int written = await vault.ExportBookmarksAsync(output, first.Items, default);
        var second = await BookmarkHtml.ReadAsync(output, default);
        string data = await File.ReadAllTextAsync(output);
        report(written == 2 && !data.Contains("private") && !data.Contains("<note>") && data.Contains("&amp;")
            && second.Items.Select(b => (b.Title, b.Url)).SequenceEqual(first.Items.Take(2).Select(b => (b.Title, b.Url))),
            "Bookmark HTML export escapes untrusted titles, omits credentials and round-trips ordered web addresses", "");
        report(first.Items[1].CreatedAt == DateTime.MinValue && second.Items[1].CreatedAt == DateTime.MinValue &&
            data.Split("ADD_DATE=").Length == 2 && second.Items[0].CreatedAt == first.Items[0].CreatedAt,
            "Import and re-export preserve unknown bookmark dates and the supplied UTC timestamp", "");
        try { await vault.ExportBookmarksAsync(output, [], new CancellationToken(true)); }
        catch (OperationCanceledException) { }
        report(await File.ReadAllTextAsync(output) == data, "Cancelled bookmark export preserves the previous file", "");
        try { await vault.ExportBookmarksAsync(output, [new BookmarkItem { Url = "file:///private" }], default); }
        catch (InvalidDataException) { }
        report(await File.ReadAllTextAsync(output) == data, "An export with no portable addresses preserves the previous file", "");
        first.Items[0].CreatedAt = DateTime.MinValue;
        await vault.ExportBookmarksAsync(output, first.Items, default);
        var restored = await BookmarkHtml.ReadAsync(output, default);
        report(restored.Items.Count == 2 && restored.Items[0].Title == first.Items[0].Title,
            "Bookmark HTML exports legacy entries with unknown creation dates", "");
        string previous = await File.ReadAllTextAsync(output);
        bool isolated = true;
        foreach (string? unlock in new string?[] { null, "Fixture-Export#123", "DecoyExport#123" })
        {
            var switched = new ChangeAfterLastRow(new BookmarkItem { Title = "Do not commit", Url = "https://fixture.invalid/new" }, () =>
            {
                vault.Lock();
                if (unlock != null && !vault.ApplyUnlock(vault.VerifyPassword(unlock))) throw new InvalidOperationException("Could not switch test session");
            });
            try { await vault.ExportBookmarksAsync(output, switched, default); isolated = false; }
            catch (OperationCanceledException) { }
            isolated &= await File.ReadAllTextAsync(output) == previous && !Directory.EnumerateFiles(root, ".stealth-bookmarks-*.tmp").Any();
            vault.Lock();
            if (!vault.ApplyUnlock(vault.VerifyPassword("Fixture-Export#123"))) throw new InvalidOperationException("Could not restore test session");
        }
        report(isolated, "Lock, same-space re-unlock and decoy switch before bookmark export commit preserve the old file", "");
        string internalTarget = Path.Combine(vaultRoot, "private.html");
        await File.WriteAllTextAsync(internalTarget, "preserve original");
        bool guarded = false;
        try { await vault.ExportBookmarksAsync(internalTarget, first.Items, default); }
        catch (InvalidDataException) { guarded = true; }
        vault.Lock();
        bool locked = false;
        try { await vault.ExportBookmarksAsync(output, first.Items, default); }
        catch (OperationCanceledException) { locked = true; }
        report(locked && guarded && await File.ReadAllTextAsync(internalTarget) == "preserve original" &&
            await File.ReadAllTextAsync(output) == previous && !Directory.EnumerateFiles(vaultRoot, ".stealth-bookmarks-*.tmp").Any(),
            "Already locked bookmark exports and destinations inside the vault leave existing files intact", "");
        using (var large = File.Create(html)) large.SetLength(BookmarkHtml.MaxImportBytes + 1L);
        try
        {
            await BookmarkHtml.ReadAsync(html, default);
            report(false, "Bookmark HTML enforces input size before parsing", "");
        }
        catch (InvalidDataException) { report(true, "Bookmark HTML enforces input size before parsing", ""); }
        await CheckFolderWorkflowAsync(root, report);
    }

    private static async Task CheckFolderWorkflowAsync(string root, Action<bool,string,string> report)
    {
        string source = Path.Combine(root, "chrome-bookmark-folders.html");
        await File.WriteAllTextAsync(source, """
            <!DOCTYPE NETSCAPE-Bookmark-file-1>
            <META HTTP-EQUIV="Content-Type" CONTENT="text/html; charset=UTF-8">
            <TITLE>Bookmarks</TITLE><H1>Bookmarks</H1><DL><p>
              <DT><H3 PERSONAL_TOOLBAR_FOLDER="true">Bookmarks bar</H3><DL><p>
                <DT><A HREF="https://video.example/watch?v=7">片段入口</A>
                <DT><H3>视频</H3><DL><p>
                  <DT><H3>片段</H3><DL><p>
                    <DT><A HREF="https://video.example/watch?v=7">第七集</A>
                    <DT><A HREF="https://video.example/watch?v=7">同夹重复</A>
                  </DL><p>
                </DL><p>
                <DT><H3>图片 &amp; 图册</H3><DL><p></DL><p>
              </DL><p>
              <DT><A HREF="https://news.example/">其他链接</A>
            </DL><p>
            """);
        string settingsRoot = Path.Combine(root, "chrome-bookmark-data");
        var settings = SelfTest.OpenFixtureSettings(settingsRoot, null);
        var session = settings.PersonalBookmarkSession!;
        settings.AddBookmark("旧收藏", "https://legacy.example/");
        var parsed = await BookmarkHtml.ReadAsync(source, default);
        bool imported = settings.ImportBookmarkLibrary(parsed, session, default, out int added, out int foldersAdded);
        var library = settings.GetBookmarkLibrary();
        var folder = library.Folders.Single(f => f.Name == "视频");
        var nested = library.Folders.Single(f => f.Name == "片段");
        var photos = library.Folders.Single(f => f.Name == "图片 & 图册");
        var other = library.Folders.Single(f => f.Id == BookmarkFolder.Other);
        report(imported && added == 3 && foldersAdded == 4 && nested.ParentId == folder.Id && folder.ParentId == "" &&
            photos.ParentId == "" && !library.Children(photos.Id).Any() && library.Children(other.Id).OfType<BookmarkItem>().Single().Title == "其他链接" &&
            library.Children("").Take(3).Select(x => x.ToString()).SequenceEqual(new[]{"片段入口", "视频", "图片 & 图册"}),
            "Chrome toolbar marker, mixed order, nested and empty folders and non-toolbar links retain their places", "");
        report(library.Items.Count(b => b.Url == "https://video.example/watch?v=7") == 2 && settings.ImportBookmarkLibrary(parsed, session, default, out added, out foldersAdded)
            && added == 0 && foldersAdded == 0 && library.Items.Single(b => b.Title == "旧收藏").FolderId == "",
            "Reimport skips duplicates within each folder while preserving the same URL in distinct folders and legacy root bookmarks", "");
        var fresh = SelfTest.OpenFixtureSettings(settingsRoot, null).GetBookmarkLibrary();
        var large = library with { Items = library.Items.AddRange(Enumerable.Range(0, 300).Select(i =>
            new BookmarkItem { Title = "large-" + i, Url = $"https://example.test/watch/{i}", FolderId = nested.Id, Position = i })) };
        var otherTab = new BookmarkLibrary(large.Items, large.Folders);
        var movedSnapshot = large with { Folders = large.Folders.Replace(nested, nested with { ParentId = photos.Id }) };
        var duplicateAddress = new Uri("https://video.example/watch?v=7");
        report(new[] { library.Items, large.Items }.All(items =>
                settings.FirstBookmark(items, duplicateAddress, nested.Id)?.Title == "第七集" &&
                settings.FirstBookmark(items, duplicateAddress, "")?.Title == "片段入口" &&
                ReferenceEquals(settings.FirstBookmark(items, duplicateAddress, photos.Id), settings.FirstBookmark(items, duplicateAddress))),
            "Small and indexed libraries choose the duplicate in the current folder and fall back when that folder has no copy", "");
        report(ReferenceEquals(settings.FirstBookmark(large.Items, duplicateAddress), large.Items.First(b => b.Url == duplicateAddress.AbsoluteUri)) &&
            settings.FirstBookmark(large.Items, new Uri("https://example.test/absent")) == null &&
            ReferenceEquals(large.Children(nested.Id), otherTab.Children(nested.Id)) &&
            !large.Children(photos.Id).Any() && movedSnapshot.Children(photos.Id).OfType<BookmarkFolder>().Single().Id == nested.Id &&
            otherTab.Children(nested.Id).OfType<BookmarkItem>().Select(b => b.Position).SequenceEqual(
                large.Items.Where(b => b.FolderId == nested.Id).OrderBy(b => b.Position ?? int.MaxValue).Select(b => b.Position)),
            "Large folder and star indexes share a snapshot, preserve duplicate URLs and mixed order, and refresh after a folder-only edit", "");
        report(fresh.Items.Count == library.Items.Count && fresh.Folders.SequenceEqual(library.Folders) &&
            fresh.Items.Select(b => b.FolderId).SequenceEqual(library.Items.Select(b => b.FolderId)),
            "Bookmark folders and bookmark parents survive encrypted settings reload", "");
        string html = Path.Combine(root, "chrome-round-trip-folders.html");
        BookmarkHtml.Write(html, library.Items, default, (tmp,dest) => File.Move(tmp,dest,true), library.Folders);
        var again = await BookmarkHtml.ReadAsync(html, default);
        var clone = SelfTest.OpenFixtureSettings(Path.Combine(root,"chrome-reimport"), null);
        clone.ImportBookmarkLibrary(again,clone.PersonalBookmarkSession!,default,out _,out _);
        var importedAgain = clone.GetBookmarkLibrary();
        report(importedAgain.Items.Select(b => (b.Title,b.Url,Path:importedAgain.PathName(b.FolderId))).OrderBy(b=>b.Title)
            .SequenceEqual(library.Items.Select(b => (b.Title,b.Url,Path:library.PathName(b.FolderId))).OrderBy(b=>b.Title)) &&
            importedAgain.Folders.Select(f=>importedAgain.PathName(f.Id)).Order().SequenceEqual(library.Folders.Select(f=>library.PathName(f.Id)).Order()),
            "Exported Chrome HTML preserves folder paths including empty folders and duplicates in separate folders", "");
        CheckConcurrentFolderChanges(clone, importedAgain, report);
        var groupSettings = SelfTest.OpenFixtureSettings(Path.Combine(root, "saved-tab-groups"), null);
        var groupSession = groupSettings.PersonalBookmarkSession!;
        BookmarkItem[] tabs = [new() { Title = "Second", Url = "https://example.test/#second" },
            new() { Title = "First", Url = "https://example.test/#first" },
            new() { Title = "Copy", Url = "https://example.test/#second" }];
        bool saved = groupSettings.SaveTabGroup(groupSession, "Research", tabs);
        var restoredGroup = SelfTest.OpenFixtureSettings(Path.Combine(root, "saved-tab-groups"), null).GetBookmarkLibrary();
        var group = restoredGroup.Folders.SingleOrDefault(f => f.IsTabGroup);
        report(saved && group?.Name == "Research" && restoredGroup.Children(group.Id).OfType<BookmarkItem>()
            .Select(t => (t.Url, t.Title)).SequenceEqual(tabs.Select(t => (t.Url, t.Title))),
            "A named tab group persists exact ordered addresses, fragments and repeated tabs after reopening the vault", "");
        bool rejected = !groupSettings.SaveTabGroup(groupSession, "research", tabs) &&
            !groupSettings.SaveTabGroup(groupSession, "private", [tabs[0], new() { Url = "https://u:p@example.test" }]) &&
            groupSettings.GetBookmarkLibrary().Folders.Count == 1;
        var groupSnapshot = groupSettings.GetBookmarkLibrary();
        var liveGroup = groupSnapshot.Folders.Single();
        var liveMembers = groupSnapshot.Children(liveGroup.Id).OfType<BookmarkItem>().ToArray();
        BookmarkItem[] reordered = [liveMembers[2], liveMembers[0], new() { Title = "Added", Url = "https://extra.test/" }];
        bool updatedGroup = groupSettings.SaveTabGroup(groupSession, "Workspace", reordered, liveGroup, liveMembers);
        var diskGroup = SelfTest.OpenFixtureSettings(Path.Combine(root, "saved-tab-groups"), null).GetBookmarkLibrary();
        var changedGroup = diskGroup.Folders.Single();
        report(updatedGroup && changedGroup.Id == liveGroup.Id && changedGroup.Name == "Workspace" &&
            diskGroup.Children(changedGroup.Id).OfType<BookmarkItem>().Select(x => (x.Url, x.Title, x.CreatedAt))
                .SequenceEqual(reordered.Select(x => (x.Url, x.Title, x.CreatedAt))) &&
            !groupSettings.SaveTabGroup(groupSession, "Lost update", tabs, liveGroup, liveMembers),
            "Website group atomic edit preserves identity, order and creation dates and rejects stale edits", "");
        groupSettings.SetBookmarkWorkspace(true);
        report(rejected && groupSettings.GetBookmarkLibrary().Folders.Count == 0 &&
            !groupSettings.SaveTabGroup(groupSession, "late", tabs) &&
            !groupSettings.SaveTabGroup(groupSettings.ActiveBookmarkSession!, "temporary", tabs),
            "Group save rejects duplicates, invalid URLs and expired or temporary sessions without partial publication", "");
        var clip = library.Items.Single(b => b.Title == "第七集");
        bool edited = settings.EditBookmark(session,clip,"片段重命名",clip.Url,photos.Id) &&
            settings.EditBookmarkFolder(session,photos.Id,folder.Id,"图像") &&
            !settings.EditBookmarkFolder(session,folder.Id,photos.Id,"循环") &&
            settings.EditBookmarkFolder(session,null,photos.Id,"新建");
        var moved = settings.GetBookmarkLibrary();
        var changed = moved.Items.Single(b=>b.Title=="片段重命名");
        report(edited && moved.PathName(changed.FolderId) == "视频 › 图像" && moved.Folders.Any(f=>f.ParentId==photos.Id && f.Name=="新建") &&
            settings.RemoveBookmarkEntry(session,moved.Folders.Single(f=>f.Id==photos.Id)) && settings.IsBookmarked(clip.Url),
            "Folder creation, rename, move, cycle rejection and subtree removal preserve other copies of the URL", "");
        settings.SetBookmarkWorkspace(true);
        var decoy = settings.ActiveBookmarkSession!;
        bool isolated = settings.GetBookmarkLibrary().Folders.Count == 0 && settings.EditBookmarkFolder(decoy,null,"","临时") &&
            !settings.EditBookmarkFolder(session,null,"","过期") && !settings.ImportBookmarkLibrary(parsed,decoy,default,out _,out _);
        settings.SetBookmarkWorkspace(null);
        report(!settings.ImportBookmarkLibrary(parsed, settings.PersonalBookmarkSession, default, out added, out foldersAdded) &&
            added == 0 && foldersAdded == 0 && !settings.EditBookmarkFolder(null, null, "", "Locked") &&
            !settings.EditBookmark(null, null, "Locked", "https://locked.example/", "") && !settings.RemoveBookmarkEntry(null, folder),
            "A locked bookmark library rejects absent sessions on import, save and removal", "");
        settings.SetBookmarkWorkspace(true);
        isolated &= settings.GetBookmarkLibrary().Folders.Count == 0;
        settings.SetBookmarkWorkspace(false);
        report(isolated && !settings.GetBookmarkLibrary().Folders.Any(f=>f.Name is "临时" or "过期") &&
            settings.GetBookmarkLibrary().Folders.Any(f=>f.Name=="视频"), "Decoy folders expire on lock and revoked bookmark sessions cannot import or change the real library", "");
    }

    private static void CheckConcurrentFolderChanges(SettingsService settings, BookmarkLibrary original, Action<bool,string,string> report)
    {
        var session = settings.PersonalBookmarkSession!;
        var video = original.Folders.Single(f => f.Name == "视频");
        var clips = original.Folders.Single(f => f.Name == "片段");
        bool renamed = settings.EditBookmarkFolder(session, clips.Id, video.Id, "剪辑", clips);
        bool staleMove = settings.EditBookmarkFolder(session, clips.Id, "", "旧窗口的名称", clips);
        var afterRename = settings.GetBookmarkLibrary();
        report(renamed && !staleMove && afterRename.PathName(clips.Id) == "视频 › 剪辑",
            "An older tab cannot overwrite or move a folder renamed by another tab", "");
        report(!settings.RemoveBookmarkEntry(session, video, original) && settings.GetBookmarkLibrary().Folders.Any(f => f.Id == clips.Id && f.Name == "剪辑"),
            "A descendant rename invalidates its parent's pending delete confirmation", "");

        const string addedUrl = "https://video.example/watch?v=8";
        bool added = settings.EditBookmark(session, null, "第八集", addedUrl, clips.Id);
        bool staleDelete = settings.RemoveBookmarkEntry(session, video, afterRename);
        var afterAdd = settings.GetBookmarkLibrary();
        report(added && !staleDelete && afterAdd.Items.Any(item => item.Url == addedUrl && item.FolderId == clips.Id),
            "A link saved in a nested folder after delete confirmation survives the stale delete", "");
        const string outsideUrl = "https://news.example/today";
        bool outsideAdded = settings.EditBookmark(session, null, "今日新闻", outsideUrl, "");
        bool removed = settings.RemoveBookmarkEntry(session, video, afterAdd);
        var final = settings.GetBookmarkLibrary();
        report(outsideAdded && removed && !final.Folders.Any(f => f.Id == video.Id || f.Id == clips.Id) &&
            !final.Items.Any(item => item.Url == addedUrl) && final.Items.Any(item => item.Url == outsideUrl),
            "A fresh confirmation removes the intended subtree while preserving independent changes in another folder", "");
    }
}

using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Controls;
using StealthWorkspace.Controls;
using StealthWorkspace.Services;

namespace StealthWorkspace.Pages;

public sealed partial class BrowserPage
{
    private async Task CheckGroupPerformanceAsync(bool eager)
    {
        const int count = 18;
        await using var fixture = new BrowserHttpFixture();
        var members = Enumerable.Range(0, count).Select(i => new BookmarkItem
        {
            Title = $"Saved page {i}", Url = $"{fixture.Address}/group/{i}"
        }).ToArray();
        var original = (TabViewItem)BrowserTabView.SelectedItem;
        int previous = BrowserTabView.TabItems.Count - (eager ? 0 : 1);
        TabViewItem[] Group() => BrowserTabView.TabItems.OfType<TabViewItem>().Skip(previous).ToArray();
        int Requests() => Enumerable.Range(0, count).Sum(i => fixture.CountRequests("/group/" + i));
        int LoadedPages() => Group().Count(item => item.Content is BrowserTabControl
            { IsSmokeNavigationComplete: true, CurrentTitle: "HTTP fixture" });
        Button? quickOpen = null;
        if (!eager)
        {
            await VerifyGroupEditorAsync(fixture.Address);
            var settings = SettingsService.Instance;
            AuditRequire(settings.SaveTabGroup(settings.PersonalBookmarkSession!, "18 个测试网站", members), "saved the synthetic group");
            string id = settings.GetBookmarkLibrary().Folders.Single(f => f.Name == "18 个测试网站").Id;
            await WaitAuditAsync(() => (quickOpen = FindGroupPart<Button>(original.Content as DependencyObject,
                b => AutomationProperties.GetAutomationId(b) == "OpenSiteGroup_" + id)) is { IsEnabled: true });
            await Task.Delay(400); // Let the ListView row entrance finish before capturing its appearance.
            await UiCapture.SaveAsync((FrameworkElement)original.Content, "website-group-start.png");
        }
        var timer = Stopwatch.StartNew();
        if (eager)
        {
            // Prior version created a browser and requested every URL as it added each tab.
            for (int i = 0; i < count; i++)
            {
                CreateNewTab(members[i].Url, select: i == 0);
                await Task.Yield();
            }
        }
        else
        {
            MediaAcceptance.Invoke(quickOpen!);
            await WaitAuditAsync(() => Group().Length == count && !_openingSiteGroup);
            AuditRequire(ReferenceEquals(BrowserTabView.SelectedItem, original),
                "one click on the start page opens the entire group and reuses the selected blank");
        }
        double listedMs = timer.Elapsed.TotalMilliseconds;
        await WaitAuditAsync(() => Group()[0].Content is BrowserTabControl { CurrentTitle: "HTTP fixture" }, 100_000);
        double firstPageMs = timer.Elapsed.TotalMilliseconds;
        int expected = eager ? count : 1;
        await WaitAuditAsync(() => LoadedPages() == expected && Requests() >= expected, 100_000);
        // Allow unrelated queued UI callbacks a chance to start an accidental background navigation.
        await Task.Delay(700);
        var group = Group();
        int live = group.Count(item => item.Content is BrowserTabControl);
        int views = group.Count(item => item.Content is BrowserTabControl { HasBrowserControl: true });
        SmokeTest.Report(FormattableString.Invariant($"group-measure eager={eager} tabs={group.Length} listedMs={listedMs:F1} firstPageMs={firstPageMs:F1} controls={live} webviews={views} loaded={LoadedPages()} requests={Requests()}"));
        AuditRequire(group.Length == count && views == expected && live == expected && Requests() == expected, "group startup creates only required browsers and local page requests");
        if (eager) return;
        var reopened = await OpenSavedGroupAsync(members, () => true);
        AuditRequire(reopened == (0, count) && Group().Length == count && Requests() == 1, "opening the same group again reuses all tabs without a new request");
        AuditRequire(group.Select(TabAddress).SequenceEqual(members.Select(m => m.Url)) &&
            group.Skip(1).Select(t => t.Header?.ToString()).SequenceEqual(members.Skip(1).Select(m => m.Title)), "pending pages retain original order, addresses and titles");
        BrowserTabView.SelectedItem = group[7];
        await WaitAuditAsync(() => LoadedPages() == 2, 30_000);
        AuditRequire(fixture.CountRequests("/group/7") == 1 && Requests() == 2, "selecting one pending page loads only that page");
        await CloseTabAsync(group[11]);
        AuditRequire(fixture.CountRequests("/group/11") == 0 && BrowserSessionHistory.RecentlyClosed[0].Url == members[11].Url,
            "closing a pending page retains its URL without contact");
        BrowserTabView.SelectedItem = group[0];
        await Task.Delay(100);
        AuditRequire(Requests() == 2, "reselecting a loaded page reuses its controller");
        MainWindow.Current!.LockWorkspace();
        await WaitAuditAsync(() => BrowserTabView.TabItems.Count == 0 && BrowserSessionHistory.RecentlyClosed.Count == 0, 30_000);
        AuditRequire(group.All(t => t.Tag == null) && Requests() == 2, "lock removes pending addresses without loading pages");
    }

    private static T? FindGroupPart<T>(DependencyObject? node, Func<T, bool> match) where T : FrameworkElement
    {
        if (node == null) return null;
        if (node is T item && match(item)) return item;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
            if (FindGroupPart(VisualTreeHelper.GetChild(node, i), match) is { } child) return child;
        return null;
    }

    private async Task VerifyGroupEditorAsync(string loopback)
    {
        var settings = SettingsService.Instance;
        var start = _selectedTab!;
        T? Popup<T>(Func<T, bool> predicate) where T : FrameworkElement => VisualTreeHelper.GetOpenPopupsForXamlRoot(XamlRoot)
            .Select(p => FindGroupPart(p.Child, predicate)).FirstOrDefault(p => p != null);
        async Task ClickStart(Func<Button, bool> match)
        {
            Button? button = null;
            await WaitAuditAsync(() => (button = FindGroupPart(start, match)) is { IsEnabled: true });
            MediaAcceptance.Invoke(button!);
        }
        async Task ClickDialog(string command, string label)
        {
            Button? button = null;
            await WaitAuditAsync(() => (button = Popup<Button>(b => b.Name == command && Equals(b.Content, label))) is { IsEnabled: true });
            MediaAcceptance.Invoke(button!);
        }
        async Task<WebsiteGroupEditor> Editor()
        {
            WebsiteGroupEditor? editor = null;
            await WaitAuditAsync(() => (editor = Popup<WebsiteGroupEditor>(e => e.IsLoaded)) != null);
            return editor!;
        }
        await ClickStart(b => b.Name == "CreateGroupButton");
        var form = await Editor();
        TextBox Field(string name) => (TextBox)form.FindName(name);
        void Invoke(string name) => MediaAcceptance.Invoke((Button)form.FindName(name));
        Field("GroupName").Text = "编辑测试";
        Field("SiteTitle").Text = "首页";
        Field("SiteAddress").Text = loopback + "/a";
        await WaitAuditAsync(() => form.CanSave && form.Snapshot().FirstOrDefault()?.Url == loopback + "/a");
        Invoke("AddSite");
        await WaitAuditAsync(() => ((ListView)form.FindName("Sites")) is { Items.Count: 2, SelectedIndex: 1 });
        Field("SiteTitle").Text = "文档";
        Field("SiteAddress").Text = loopback + "/b";
        await WaitAuditAsync(() => form.CanSave && form.Snapshot().LastOrDefault()?.Url == loopback + "/b");
        Invoke("MoveUp");
        await WaitAuditAsync(() => ((ListView)form.FindName("Sites")).SelectedIndex == 0);
        await Task.Delay(400);
        var dialogRoot = VisualTreeHelper.GetOpenPopupsForXamlRoot(XamlRoot)
            .Single(p => FindGroupPart<WebsiteGroupEditor>(p.Child, e => ReferenceEquals(e, form)) != null).Child;
        await UiCapture.SaveAsync(dialogRoot, "website-group-editor.png");
        await ClickDialog("PrimaryButton", "保存");
        BookmarkFolder? group = null;
        await WaitAuditAsync(() => (group = settings.GetBookmarkLibrary().Folders.Find(g => g.Name == "编辑测试")) != null && !form.IsLoaded);
        string id = group!.Id;
        var saved = settings.GetBookmarkLibrary().Children(id).OfType<BookmarkItem>().ToArray();
        AuditRequire(saved.Select(s => s.Title).SequenceEqual(["文档", "首页"]), "editor creates, names, adds and reorders sites");
        await ClickStart(b => AutomationProperties.GetAutomationId(b) == "EditSiteGroup_" + id);
        form = await Editor();
        Field("GroupName").Text = "已改名";
        Invoke("Remove");
        await WaitAuditAsync(() => ((ListView)form.FindName("Sites")).Items.Count == 1);
        await ClickDialog("PrimaryButton", "保存");
        await WaitAuditAsync(() => !form.IsLoaded && settings.GetBookmarkLibrary().Folders.Any(g => g.Id == id && g.Name == "已改名"));
        AuditRequire(settings.GetBookmarkLibrary().Children(id).OfType<BookmarkItem>().Single().Url == loopback + "/a",
            "editing preserves group identity and removes only the chosen website");
        await ClickStart(b => AutomationProperties.GetAutomationId(b) == "EditSiteGroup_" + id);
        form = await Editor();
        await ClickDialog("SecondaryButton", "删除此组");
        await ClickDialog("PrimaryButton", "删除网站组");
        await WaitAuditAsync(() => settings.GetBookmarkLibrary().Folders.All(g => g.Id != id));
        AuditRequire(!settings.GetBookmarkLibrary().Items.Any(i => i.FolderId == id), "confirmed group removal clears its saved members");
    }
}

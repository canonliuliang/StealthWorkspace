using System.Diagnostics;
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
        int previous = BrowserTabView.TabItems.Count;
        TabViewItem[] Group() => BrowserTabView.TabItems.OfType<TabViewItem>().Skip(previous).ToArray();
        int Requests() => Enumerable.Range(0, count).Sum(i => fixture.CountRequests("/group/" + i));
        int LoadedPages() => Group().Count(item => item.Content is BrowserTabControl
            { IsSmokeNavigationComplete: true, CurrentTitle: "HTTP fixture" });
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
        else await OpenSavedGroupAsync(members, () => true);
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
}

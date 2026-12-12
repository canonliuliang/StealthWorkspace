using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using StealthWorkspace.Controls;
using StealthWorkspace.Services;

namespace StealthWorkspace.Pages;

public sealed partial class BrowserPage
{
    private bool _openingSiteGroup;
    private bool IsGroupSession(SettingsService.BookmarkSession? session) => session != null &&
        _isPageLoaded && !_isBurningAll && !_isUnloading && VaultService.Instance.IsUnlocked &&
        ReferenceEquals(session, SettingsService.Instance.PersonalBookmarkSession);

    private async void TabGroups_Click(object sender, RoutedEventArgs args) => await ShowTabGroupsAsync(saveOnly: false);

    private async Task ShowTabGroupsAsync(bool saveOnly)
    {
        var session = SettingsService.Instance.PersonalBookmarkSession;
        if (!IsGroupSession(session)) return;
        TabListFlyout.Hide();
        if (saveOnly)
        {
            await EditWebsiteGroupAsync(null, includeOpen: true);
            return;
        }
        var shelf = new WebsiteGroupShelf { Width = Math.Clamp(XamlRoot.Size.Width - 96, 260, 380) };
        var dialog = new ContentDialog { Content = shelf, XamlRoot = XamlRoot };
        shelf.EnableDismiss(dialog.Hide);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(dialog, "管理网站组");
        (string? Id, bool Edit)? action = null;
        shelf.Requested += (id, edit) => { action = (id, edit); dialog.Hide(); };
        await WorkspaceDialogs.ShowAsync(dialog, () => IsGroupSession(session));
        if (action is { } choice && IsGroupSession(session)) await DispatchGroupActionAsync(choice.Id, choice.Edit);
    }

    private async Task DispatchGroupActionAsync(string? id, bool edit)
    {
        var settings = SettingsService.Instance;
        var session = settings.PersonalBookmarkSession;
        if (!IsGroupSession(session)) return;
        var library = settings.GetBookmarkLibrary();
        var group = library.Folders.Find(f => f.Id == id && f.IsTabGroup);
        if (id != null && group == null) return;
        if (edit) { await EditWebsiteGroupAsync(group, includeOpen: false); return; }
        if (group == null || _openingSiteGroup) return;
        _openingSiteGroup = true;
        try
        {
            var members = library.Children(group.Id).OfType<BookmarkItem>().Where(t => SettingsService.IsGroupAddress(t.Url)).ToArray();
            var (added, reused) = await OpenSavedGroupAsync(members, () => IsGroupSession(session));
            if (IsGroupSession(session)) GroupNotice(group.Name, $"已打开 {added} 个网站，沿用 {reused} 个已有标签页。");
        }
        finally { _openingSiteGroup = false; }
    }

    private async Task EditWebsiteGroupAsync(BookmarkFolder? group, bool includeOpen, IReadOnlyList<BookmarkItem>? initialMembers = null)
    {
        var settings = SettingsService.Instance;
        var session = settings.PersonalBookmarkSession;
        if (session == null || !IsGroupSession(session)) return;
        bool Current() => IsGroupSession(session);
        var library = settings.GetBookmarkLibrary();
        var members = group == null ? [] : library.Children(group.Id).OfType<BookmarkItem>().ToArray();
        if (members.Any(m => !SettingsService.IsGroupAddress(m.Url)))
        {
            GroupNotice("请先整理此组的收藏", "组内有无法安全打开的网址。请在收藏夹中修改后再编辑网站组。", error: true);
            return;
        }

        var opened = new List<BookmarkItem>();
        var icons = new Dictionary<string, ImageSource>(StringComparer.OrdinalIgnoreCase);
        foreach (var tab in BrowserTabView.TabItems.OfType<TabViewItem>())
        {
            string url = TabAddress(tab);
            if (!SettingsService.IsGroupAddress(url)) continue;
            opened.Add(new BookmarkItem { Title = tab.Header?.ToString() ?? "", Url = url });
            if (tab.Content is BrowserTabControl browser && browser.SiteIcon is { } icon)
                icons[new Uri(url).GetLeftPart(UriPartial.Authority)] = icon;
        }
        ImageSource? Icon(string address) => SettingsService.IsGroupAddress(address)
            ? icons.GetValueOrDefault(new Uri(address).GetLeftPart(UriPartial.Authority)) : null;
        bool Taken(string name) => library.Folders.Any(f => f.Id != group?.Id && f.ParentId == (group?.ParentId ?? "") &&
            string.Equals(name, f.Name, StringComparison.OrdinalIgnoreCase));
        var editor = new WebsiteGroupEditor();
        editor.SetGroup(group?.Name ?? "", initialMembers ?? (includeOpen ? opened : members), opened, Icon, Taken);
        var dialog = new ContentDialog { XamlRoot = XamlRoot, Title = group == null ? "新建网站组" : "编辑网站组",
            Content = editor, PrimaryButtonText = "保存", CloseButtonText = "取消",
            SecondaryButtonText = group == null ? "" : "删除此组", DefaultButton = ContentDialogButton.Primary,
            IsPrimaryButtonEnabled = editor.CanSave };
        dialog.Resources["ContentDialogMaxWidth"] = 580d;
        editor.Changed += () => dialog.IsPrimaryButtonEnabled = editor.CanSave;
        bool saved = false;
        dialog.PrimaryButtonClick += async (_, args) =>
        {
            var deferral = args.GetDeferral();
            try
            {
                if (editor.CanSave && Current())
                {
                    string name = editor.GroupTitle;
                    var sites = editor.Snapshot();
                    saved = await Task.Run(() => settings.SaveTabGroup(session, name, sites, group, members));
                }
                args.Cancel = !saved && Current();
                if (args.Cancel) editor.ShowError("保存失败。请检查组名、磁盘空间，或重新打开编辑器以取得最新内容。");
            }
            catch (Exception ex)
            {
                AppLog.Warn("Website group save: " + ex.GetType().Name);
                args.Cancel = Current();
                if (args.Cancel) editor.ShowError("无法写入网站组，原有数据已保留。");
            }
            finally { deferral.Complete(); }
        };
        var result = await WorkspaceDialogs.ShowAsync(dialog, Current);
        if (!Current()) return;
        if (saved) { GroupNotice("网站组已保存", $"在新标签页点击「{editor.GroupTitle}」即可打开。"); return; }
        if (result != ContentDialogResult.Secondary || group == null) return;
        var confirm = new ContentDialog { XamlRoot = XamlRoot, Title = $"删除「{group.Name}」？",
            Content = "组内收藏及子文件夹会一并删除。已经打开的标签页会保留。", PrimaryButtonText = "删除网站组",
            CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close };
        if (await WorkspaceDialogs.ShowAsync(confirm, Current) != ContentDialogResult.Primary || !Current()) return;
        bool deleted = await Task.Run(() => settings.RemoveBookmarkEntry(session, group, library));
        if (Current()) GroupNotice(deleted ? "网站组已删除" : "网站组未删除", deleted ? group.Name : "收藏内容可能已改变。请重新检查后再试。", !deleted);
    }

    private void GroupNotice(string title, string message, bool error = false)
    {
        SessionNotice.Title = title;
        SessionNotice.Message = message;
        SessionNotice.Severity = error ? InfoBarSeverity.Error : InfoBarSeverity.Informational;
        UiMotion.Open(SessionNotice);
    }

    private async Task<(int Added, int Reused)> OpenSavedGroupAsync(IReadOnlyList<BookmarkItem> members, Func<bool> current)
    {
        TabViewItem? origin = BrowserTabView.SelectedItem as TabViewItem;
        var blank = origin?.Content is BrowserTabControl { CanReuseBlankTab: true } fresh ? fresh : null;
        bool foreground = blank != null || SettingsService.Instance.Data.ActivateNewBrowserTabs;
        var existing = BrowserTabView.TabItems.OfType<TabViewItem>()
            .GroupBy(t => BrowserAddress.PageKey.From(t.Content is BrowserTabControl b ? b.GroupMatchAddress : TabAddress(t)))
            .ToDictionary(g => g.Key, g => new Queue<TabViewItem>(g));
        TabViewItem? first = null;
        int added = 0, reused = 0;
        for (int i = 0; i < members.Count && current(); i++)
        {
            var member = members[i];
            if (!SettingsService.IsGroupAddress(member.Url)) continue;
            TabViewItem? item;
            var key = BrowserAddress.PageKey.From(member.Url);
            if (existing.TryGetValue(key, out var matches) && matches.TryDequeue(out var match) && BrowserTabView.TabItems.Contains(match))
            {
                item = match;
                reused++;
            }
            else if (blank?.CanReuseBlankTab == true && ReferenceEquals(origin, BrowserTabView.SelectedItem))
            {
                blank.NavigateToText(member.Url);
                blank = null;
                item = origin;
                added++;
            }
            else
            {
                item = CreateNewTab(select: foreground && first == null, savedTab: member);
                if (item == null) break;
                added++;
            }
            first ??= item;
            if ((i + 1) % 8 == 0 && i + 1 < members.Count) await Task.Yield();
        }
        if (current() && foreground && first != null && BrowserTabView.TabItems.Contains(first) &&
            (ReferenceEquals(BrowserTabView.SelectedItem, origin) || ReferenceEquals(BrowserTabView.SelectedItem, first)))
        {
            BrowserTabView.SelectedItem = first;
            if (blank != null && origin != null && !ReferenceEquals(first, origin) &&
                origin.Content is BrowserTabControl { IsUnusedStartPage: true }) await CloseTabAsync(origin);
        }
        return (added, reused);
    }
}

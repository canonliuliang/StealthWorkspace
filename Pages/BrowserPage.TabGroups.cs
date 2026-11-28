using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using StealthWorkspace.Controls;
using StealthWorkspace.Services;

namespace StealthWorkspace.Pages;

public sealed partial class BrowserPage
{
    private async void TabGroups_Click(object sender, RoutedEventArgs args) => await ShowTabGroupsAsync(saveOnly: false);

    private async Task ShowTabGroupsAsync(bool saveOnly)
    {
        var settings = SettingsService.Instance;
        var session = settings.PersonalBookmarkSession;
        if (session == null) return;
        bool Current() => _isPageLoaded && !_isBurningAll && !_isUnloading && VaultService.Instance.IsUnlocked &&
            ReferenceEquals(session, settings.PersonalBookmarkSession);
        TabListFlyout.Hide();
        var library = settings.GetBookmarkLibrary();
        var groups = saveOnly ? [] : library.Folders.Where(f => f.IsTabGroup).OrderBy(f => f.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
        if (groups.Length > 0)
        {
            var picker = new ComboBox { Header = "已保存的标签组", ItemsSource = groups, SelectedIndex = 0,
                HorizontalAlignment = HorizontalAlignment.Stretch };
            var detail = new TextBlock { TextWrapping = TextWrapping.Wrap };
            BookmarkItem[] Members() => picker.SelectedItem is BookmarkFolder group
                ? library.Children(group.Id).OfType<BookmarkItem>().Where(t => SettingsService.IsGroupAddress(t.Url)).ToArray() : [];
            var open = new ContentDialog { Title = "标签组", XamlRoot = XamlRoot,
                PrimaryButtonText = "打开整组", SecondaryButtonText = "保存新组", CloseButtonText = "取消",
                Content = new StackPanel { Spacing = 8, Children = { picker, detail } } };
            void Update()
            {
                var tabs = Members();
                open.IsPrimaryButtonEnabled = tabs.Length > 0;
                detail.Text = $"共 {tabs.Length} 个网页。打开后先加载第一页，其余页面在选中时加载。";
            }
            picker.SelectionChanged += (_, _) => Update();
            Update();
            var action = await WorkspaceDialogs.ShowAsync(open, Current);
            if (!Current()) return;
            if (action == ContentDialogResult.Primary)
            {
                await OpenSavedGroupAsync(Members(), Current);
                return;
            }
            if (action != ContentDialogResult.Secondary) return;
        }

        var tabsToSave = new List<BookmarkItem>();
        foreach (var item in BrowserTabView.TabItems.OfType<TabViewItem>())
        {
            string url = TabAddress(item);
            if (!SettingsService.IsGroupAddress(url)) continue;
            tabsToSave.Add(new BookmarkItem { Title = item.Header?.ToString() ?? "", Url = url });
        }
        if (tabsToSave.Count == 0)
        {
            await WorkspaceDialogs.ShowAsync(new ContentDialog { XamlRoot = XamlRoot, Title = "还没有可保存的网页",
                Content = "打开网页后，可在这里选择标签并命名保存。", CloseButtonText = "知道了" }, Current);
            return;
        }
        var name = new TextBox { Header = "组名", PlaceholderText = "为这组网页命名", MaxLength = 200 };
        var list = new ListView { ItemsSource = tabsToSave, SelectionMode = ListViewSelectionMode.Multiple,
            MaxHeight = 240, ItemTemplate = (DataTemplate)Resources["GroupTabTemplate"] };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(list, "选择要保存的网页");
        var hint = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var save = new ContentDialog { Title = "保存标签组", XamlRoot = XamlRoot, CloseButtonText = "取消", DefaultButton = ContentDialogButton.Primary,
            PrimaryButtonText = "保存", Content = new StackPanel { Spacing = 10, Children = { name, list, hint } } };
        void Validate()
        {
            string title = name.Text.Trim();
            bool exists = library.Folders.Any(f => f.ParentId == "" && string.Equals(f.Name, title, StringComparison.OrdinalIgnoreCase));
            save.IsPrimaryButtonEnabled = title.Length > 0 && !exists && list.SelectedItems.Count > 0;
            hint.Text = exists ? "收藏夹中已有同名文件夹，请换一个组名。" : $"已选 {list.SelectedItems.Count} 个网页，将加密保存到收藏夹。";
        }
        name.TextChanged += (_, _) => Validate();
        list.SelectionChanged += (_, _) => Validate();
        save.Opened += (_, _) => { list.SelectAll(); Validate(); name.Focus(FocusState.Programmatic); };
        Validate();
        if (await WorkspaceDialogs.ShowAsync(save, Current) != ContentDialogResult.Primary || !Current()) return;
        var selection = list.SelectedItems.Cast<BookmarkItem>().ToHashSet();
        bool saved = settings.SaveTabGroup(session, name.Text, tabsToSave.Where(selection.Contains).ToArray());
        if (!Current()) return;
        SessionNotice.Title = saved ? "标签组已保存" : "标签组保存失败";
        SessionNotice.Message = saved ? "可从标签页菜单重新打开，也可以在收藏夹中整理。" : "请检查组名后重试。";
        SessionNotice.Severity = saved ? InfoBarSeverity.Success : InfoBarSeverity.Error;
        UiMotion.Open(SessionNotice);
    }

    private async Task OpenSavedGroupAsync(IReadOnlyList<BookmarkItem> members, Func<bool> current)
    {
        for (int index = 0; index < members.Count && current(); index++)
        {
            if (CreateNewTab(select: index == 0, savedTab: members[index]) == null) return;
            // Present the first page immediately and let lock/navigation input run between batches.
            if (index % 8 == 0) await Task.Yield();
        }
    }
}

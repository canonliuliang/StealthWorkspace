using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using StealthWorkspace.Models;
using StealthWorkspace.Services;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;
using Windows.UI.Core;

namespace StealthWorkspace.Pages;

public sealed partial class VaultPage
{
    private readonly ObservableRangeCollection<MediaEntry> _entries = new();
    private string _folderId = "";
    private MediaEntry[]? _dragEntries;
    private string? _dragTicket;
    private (MediaEntry[] Entries, bool Copy)? _fileClipboard;
    private const string DragProperty = "Stealth.MediaSelection";
    private bool InExplorer => FolderViewToggle?.IsChecked == true;
    private bool _folderToggleReady;
    private static VaultService MediaVault => VaultService.Instance;
    private MediaEntry[] ExplorerSelection => ExplorerGrid.SelectedItems.OfType<MediaEntry>().ToArray();

    private async void ToggleExplorer_Changed(object sender, RoutedEventArgs e)
    {
        if (!_loaded || !_folderToggleReady) return;
        if (InExplorer && (_collectionName != null || _batchId != null)) SwitchCollection(null);
        SetExplorerLayout();
        RefreshCollectionChoices();
        ApplyFilterAndSearch();
        UpdateUIState();
        if (InExplorer) RevealExplorerLocation(MotionCue.ContentForward);
        else if (_displayedItems.Count != 0) UiMotion.Reveal(MediaGridView, MotionCue.ContentBack);
        SettingsService.Instance.Data.MediaFolderView = InExplorer;
        if (!await SettingsService.Instance.QueuePreferences() && _loaded) StatusText.Text = "视图已切换，本次未能保存偏好。";
    }

    private void SetExplorerLayout()
    {
        var gallery = InExplorer ? Visibility.Collapsed : Visibility.Visible;
        var explorer = InExplorer ? Visibility.Visible : Visibility.Collapsed;
        MediaGridView.Visibility = MediaSort.Visibility = BatchMode.Visibility = LibraryActions.Visibility = gallery;
        ExplorerPanel.Visibility = ExplorerSort.Visibility = explorer;
        BatchActions.Visibility = !InExplorer && BatchMode.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        if (InExplorer) _displayedItems.Clear();
        else { _entries.Clear(); _fileClipboard = null; }
        UpdateExplorerCommands();
    }

    private void ExplorerToolbar_SizeChanged(object sender, SizeChangedEventArgs args)
    {
        ExplorerCommands.DefaultLabelPosition = WorkspaceTypography.Available(args.NewSize.Width) < 640
            ? CommandBarDefaultLabelPosition.Collapsed : CommandBarDefaultLabelPosition.Right;
        ExplorerCommands.MaxWidth = Math.Max(56, args.NewSize.Width * 0.62);
    }

    private static string PathFor(string id, IReadOnlyDictionary<string,MediaFolder> folders)
    {
        var path = new Stack<string>();
        var visited = new HashSet<string>();
        while (folders.TryGetValue(id, out var folder) && visited.Add(id))
        {
            path.Push(folder.Name);
            id = folder.Parent;
        }
        return string.Join("  /  ", new[] { "媒体库" }.Concat(path));
    }

    private void RefreshExplorer()
    {
        var folders = MediaVault.GetMediaFolders();
        var byId = folders.ToDictionary(f => f.Id);
        if (!byId.ContainsKey(_folderId)) _folderId = "";
        string query = SearchBox.Text?.Trim() ?? "";
        bool Match(string value) => value.Contains(query, StringComparison.OrdinalIgnoreCase);
        IEnumerable<MediaEntry> files = MediaVault.VisibleItems.Where(f =>
            (f.MediaFolderId != null && byId.ContainsKey(f.MediaFolderId) ? f.MediaFolderId : "") == _folderId &&
            (Match(f.OriginalFileName) || f.SourceHost != null && Match(f.SourceHost)) &&
            (MediaFilter.SelectedIndex switch { 1 => f.MediaType == "Video", 2 => f.MediaType is "Image" or "Vector",
                WebCollectionFilter => f.IsWebCollection, 4 => f.MediaType == "Audio", 5 => f.MediaType == "Document",
                6 => f.MediaType == "Other", _ => true })).Select(f => new MediaEntry { File = f, Name = f.OriginalFileName });
        var entries = folders.Where(f => f.Parent == _folderId && Match(f.Name))
            .Select(f => new MediaEntry { Folder = f, Name = f.Name }).Concat(files);
        var order = entries.OrderByDescending(e => e.Folder != null);
        var sorted = (ExplorerSort.SelectedIndex switch
        {
            1 => order.ThenByDescending(e => e.Modified),
            2 => order.ThenBy(e => e.File?.FileExtension, StringComparer.OrdinalIgnoreCase),
            3 => order.ThenByDescending(e => e.File?.FileSizeBytes),
            _ => order
        }).ThenBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase).ThenBy(e => e.Id, StringComparer.Ordinal).ToArray();
        var selected = ExplorerSelection.Select(e => e.Id).ToHashSet();
        if (_entries.Reconcile(sorted) && selected.Count != 0)
            foreach (var item in _entries.Where(e => selected.Contains(e.Id)))
                if (!ExplorerGrid.SelectedItems.Contains(item)) ExplorerGrid.SelectedItems.Add(item);
        var crumbs = new Stack<Destination>();
        var visited = new HashSet<string>();
        for (var id = _folderId; byId.TryGetValue(id, out var crumb) && visited.Add(id); id = crumb.Parent)
            crumbs.Push(new(crumb.Id, crumb.Name));
        crumbs.Push(new("", "媒体库"));
        if (ExplorerPath.ItemsSource is not Destination[] old || !old.SequenceEqual(crumbs))
        {
            ExplorerPath.ItemsSource = crumbs.ToArray();
            ToolTipService.SetToolTip(ExplorerPath, string.Join("  /  ", crumbs));
        }
        ExplorerUp.IsEnabled = _folderId.Length > 0;
        ExplorerEmpty.Visibility = _entries.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ExplorerEmptyTitle.Text = query.Length > 0 || MediaFilter.SelectedIndex > 0 ? "此文件夹没有匹配的项目" : "文件夹为空";
        UpdateExplorerCommands();
    }

    private void SelectExplorerEntry(string id)
    {
        if (_entries.FirstOrDefault(e => e.Id == id) is not { } selected) return;
        ExplorerGrid.SelectedItem = selected;
        ExplorerGrid.ScrollIntoView(selected);
    }

    private void RevealExplorerLocation(MotionCue direction) =>
        UiMotion.Reveal(_entries.Count == 0 ? (FrameworkElement)ExplorerEmpty : ExplorerGrid, direction);

    private void Explore(string id, bool returning = false)
    {
        bool moved = _folderId != id;
        _folderId = id;
        ExplorerGrid.SelectedItem = null;
        SearchBox.Text = "";
        RefreshExplorer();
        UpdateUIState();
        ExplorerGrid.Focus(FocusState.Programmatic);
        if (moved) RevealExplorerLocation(returning ? MotionCue.ContentBack : MotionCue.ContentForward);
    }

    private void ExplorerUp_Click(object sender, RoutedEventArgs e) => ExploreParent();
    private void ExplorerPath_ItemClicked(BreadcrumbBar sender, BreadcrumbBarItemClickedEventArgs args)
    {
        if (args.Item is Destination crumb && crumb.Id != _folderId) Explore(crumb.Id, returning: true);
    }
    private void ExploreParent()
    {
        if (MediaVault.GetMediaFolders().FirstOrDefault(f => f.Id == _folderId) is { } folder)
        {
            Explore(folder.Parent, returning: true);
            SelectExplorerEntry(folder.Id);
        }
    }

    private void OpenExplorerEntry(MediaEntry? entry)
    {
        if (_busy || entry == null || !MediaVault.IsUnlocked) return;
        if (entry.Folder != null) Explore(entry.Id);
        else if (entry.File is { } file) MainWindow.Current?.NavigateToPlayer(file);
    }

    private MediaEntry? ExplorerSource(object? source)
    {
        DependencyObject? element = source as DependencyObject;
        while (element != null && element is not GridViewItem && !ReferenceEquals(element, ExplorerGrid))
            element = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(element);
        return element is GridViewItem container ? ExplorerGrid.ItemFromContainer(container) as MediaEntry : null;
    }

    private void ExplorerGrid_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (ExplorerSource(e.OriginalSource) is not { } entry) return;
        e.Handled = true;
        OpenExplorerEntry(entry);
    }

    private void ExplorerGrid_SelectionChanged(object sender, SelectionChangedEventArgs args) => UpdateExplorerCommands();

    private void UpdateExplorerCommands()
    {
        if (!_loaded || ExplorerGrid == null) return;
        bool available = !_busy && !VaultWork.IsBusy && MediaVault.IsUnlocked;
        FolderViewToggle.IsEnabled = available;
        if (!InExplorer) return;
        var selection = ExplorerSelection;
        ExplorerMove.IsEnabled = available && selection.Length > 0;
        ExplorerCopy.IsEnabled = ExplorerMove.IsEnabled && selection.All(e => e.File != null);
        ExplorerRename.IsEnabled = available && selection.Length == 1;
        ExplorerDelete.IsEnabled = ExplorerMove.IsEnabled && (selection.All(e => e.File != null) || selection.All(e => e.Folder != null));
    }

    private async Task<bool> RunDirectoryEditAsync(string label, long epoch, Func<CancellationToken,Task> edit)
    {
        if (!_loaded || !InExplorer || _busy || MediaVault.CollectionEpoch != epoch) return false;
        using var work = VaultWork.TryBegin(label);
        if (work == null) return false;
        try
        {
            StatusText.Text = label;
            await edit(work.Token);
            if (_loaded && MediaVault.CollectionEpoch == epoch) StatusText.Text = "已完成";
            return true;
        }
        catch (OperationCanceledException) { if (_loaded) StatusText.Text = "操作已取消"; }
        catch (Exception ex) { if (_loaded) StatusText.Text = "操作失败：" + ex.Message; }
        finally { if (_loaded && MediaVault.IsUnlocked) { RefreshExplorer(); UpdateUIState(); } }
        return false;
    }

    private async Task<string?> PromptNameAsync(string title, string value, bool firstFolder = false)
    {
        var input = new TextBox { Header = "文件夹名称", Text = value, MaxLength = VaultService.CollectionNameLimit };
        AutomationProperties.SetAutomationId(input, "VaultFolderName");
        var fields = new StackPanel { Spacing = 10 };
        fields.Children.Add(input);
        if (firstFolder)
            fields.Children.Add(new TextBlock { TextWrapping = TextWrapping.Wrap,
                Text = "首次创建文件夹会升级保险箱目录。若需要继续使用 RC2.1.1，请先到设置中备份当前保险箱。" });
        var dialog = new ContentDialog { XamlRoot = XamlRoot, Title = title, Content = fields,
            PrimaryButtonText = "保存", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Primary };
        void Validate() => dialog.IsPrimaryButtonEnabled = VaultService.NormalizeCollectionName(input.Text) != null && VaultService.IsValidDisplayName(input.Text.Trim());
        Validate();
        input.TextChanged += (_, _) => Validate();
        input.Loaded += (_, _) => { input.Focus(FocusState.Programmatic); input.SelectAll(); };
        return await WorkspaceDialogs.ShowAsync(dialog) == ContentDialogResult.Primary ? input.Text.Trim() : null;
    }

    private async void ExplorerCreate_Click(object sender, RoutedEventArgs args)
    {
        if (_busy || VaultWork.IsBusy || !MediaVault.IsUnlocked) return;
        long epoch = MediaVault.CollectionEpoch;
        string parent = _folderId;
        if (await PromptNameAsync("新建文件夹", "", !MediaVault.UsesMediaFolderCatalog) is not { } name) return;
        string? id = null;
        await RunDirectoryEditAsync("创建文件夹", epoch, async token => { id = await MediaVault.CreateMediaFolderAsync(parent, name, epoch, token); });
        if (_loaded && id != null) SelectExplorerEntry(id);
    }

    private async void ExplorerRename_Click(object sender, RoutedEventArgs args) => await RenameExplorerAsync();
    private async Task RenameExplorerAsync()
    {
        if (!ExplorerRename.IsEnabled || ExplorerGrid.SelectedItem is not MediaEntry entry) return;
        if (entry.File != null) { await RenameAsync(entry.File); return; }
        long epoch = MediaVault.CollectionEpoch;
        if (await PromptNameAsync("重命名文件夹", entry.Name) is { } name)
            await RunDirectoryEditAsync("重命名文件夹", epoch, token => MediaVault.RenameMediaFolderAsync(entry.Id, name, epoch, token));
    }

    private async void ExplorerMove_Click(object sender, RoutedEventArgs args) => await PickDestinationAsync(false);
    private async void ExplorerCopy_Click(object sender, RoutedEventArgs args) => await PickDestinationAsync(true);

    private sealed record Destination(string Id, string Path) { public override string ToString() => Path; }

    private async Task PickDestinationAsync(bool copy)
    {
        if (!(copy ? ExplorerCopy : ExplorerMove).IsEnabled) return;
        var selection = ExplorerSelection;
        long epoch = MediaVault.CollectionEpoch;
        var byId = MediaVault.GetMediaFolders().ToDictionary(f => f.Id);
        var excluded = selection.Where(e => e.Folder != null).Select(e => e.Id).ToHashSet();
        bool Allowed(string id)
        {
            for (var visited = new HashSet<string>(); byId.TryGetValue(id, out var folder); id = folder.Parent)
                if (excluded.Contains(id) || !visited.Add(id)) return false;
            return true;
        }
        var destinations = byId.Keys.Prepend("").Where(id => (copy || id != _folderId) && Allowed(id))
            .Select(id => new Destination(id, PathFor(id, byId))).OrderBy(d => d.Path, StringComparer.CurrentCultureIgnoreCase).ToList();
        if (destinations.Count == 0) { StatusText.Text = "请先新建目标文件夹。"; return; }
        var picker = new ComboBox { Header = "目标文件夹", ItemsSource = destinations, SelectedIndex = 0,
            HorizontalAlignment = HorizontalAlignment.Stretch, MaxDropDownHeight = 300 };
        AutomationProperties.SetAutomationId(picker, "VaultFolderDestination");
        var dialog = new ContentDialog { XamlRoot = XamlRoot, Title = $"{(copy ? "复制" : "移动")} {selection.Length} 项",
            Content = picker, PrimaryButtonText = copy ? "复制" : "移动", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Primary };
        if (await WorkspaceDialogs.ShowAsync(dialog) == ContentDialogResult.Primary && picker.SelectedItem is Destination destination)
            await TransferAsync(selection, copy, destination.Id, epoch);
    }

    private Task<bool> TransferAsync(MediaEntry[] entries, bool copy, string destination, long epoch)
    {
        var folders = entries.Where(e => e.Folder != null).Select(e => e.Id).ToHashSet();
        var files = entries.Where(e => e.File != null).Select(e => e.Id).ToHashSet();
        if (entries.Length == 0 || copy && folders.Count != 0) return Task.FromResult(false);
        return RunDirectoryEditAsync(copy ? "复制文件" : "移动项目", epoch, token => copy
            ? MediaVault.CopyMediaFilesAsync(files, destination, epoch, token)
            : MediaVault.MoveMediaEntriesAsync(folders, files, destination, epoch, token));
    }

    private async void ExplorerDelete_Click(object sender, RoutedEventArgs args) => await DeleteExplorerAsync();
    private async Task DeleteExplorerAsync()
    {
        if (!ExplorerDelete.IsEnabled) return;
        var selection = ExplorerSelection;
        if (selection[0].File != null) { await DoDeleteAsync(selection.Select(e => e.File!).ToArray()); return; }
        long epoch = MediaVault.CollectionEpoch;
        var confirm = new ContentDialog { XamlRoot = XamlRoot, Title = "删除空文件夹？",
            Content = selection.Length == 1 ? selection[0].Name : $"已选择 {selection.Length} 个文件夹。",
            PrimaryButtonText = "删除", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close };
        if (await WorkspaceDialogs.ShowAsync(confirm) == ContentDialogResult.Primary)
            await RunDirectoryEditAsync("删除空文件夹", epoch, token =>
                MediaVault.DeleteEmptyMediaFoldersAsync(selection.Select(e => e.Id).ToHashSet(), epoch, token));
    }

    private void ExplorerGrid_ContextRequested(UIElement sender, ContextRequestedEventArgs args)
    {
        var entry = ExplorerSource(args.OriginalSource);
        if (entry == null) return;
        if (!ExplorerGrid.SelectedItems.Contains(entry)) { ExplorerGrid.SelectedItems.Clear(); ExplorerGrid.SelectedItem = entry; }
        var menu = new MenuFlyout();
        void Action(string title, RoutedEventHandler run, bool enabled = true)
        {
            var item = new MenuFlyoutItem { Text = title, IsEnabled = enabled };
            item.Click += run;
            menu.Items.Add(item);
        }
        Action("打开", (_, _) => OpenExplorerEntry(entry), ExplorerGrid.SelectedItems.Count == 1);
        Action("移动到…", ExplorerMove_Click, ExplorerMove.IsEnabled);
        Action("复制到…", ExplorerCopy_Click, ExplorerCopy.IsEnabled);
        Action("重命名", ExplorerRename_Click, ExplorerRename.IsEnabled);
        menu.Items.Add(new MenuFlyoutSeparator());
        Action("删除…", ExplorerDelete_Click, ExplorerDelete.IsEnabled);
        if (args.TryGetPosition(ExplorerGrid, out var point)) menu.ShowAt(ExplorerGrid, point);
        else menu.ShowAt((FrameworkElement)ExplorerGrid.ContainerFromItem(entry));
        args.Handled = true;
    }

    private async void ExplorerGrid_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.KeyStatus.WasKeyDown || _busy || VaultWork.IsBusy) return;
        bool Down(VirtualKey key) => InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(CoreVirtualKeyStates.Down);
        bool ctrl = Down(VirtualKey.Control);
        e.Handled = true;
        switch (e.Key)
        {
            case VirtualKey.Up when Down(VirtualKey.Menu): ExploreParent(); break;
            case VirtualKey.Enter: OpenExplorerEntry(ExplorerSource(e.OriginalSource) ?? ExplorerGrid.SelectedItem as MediaEntry); break;
            case VirtualKey.F2: await RenameExplorerAsync(); break;
            case VirtualKey.Delete: await DeleteExplorerAsync(); break;
            case VirtualKey.A when ctrl: ExplorerGrid.SelectAll(); break;
            case VirtualKey.F when ctrl: SearchBox.Focus(FocusState.Keyboard); break;
            case VirtualKey.N when ctrl && Down(VirtualKey.Shift): ExplorerCreate_Click(sender, e); break;
            case VirtualKey.X when ctrl && ExplorerMove.IsEnabled:
            case VirtualKey.C when ctrl && ExplorerCopy.IsEnabled:
                _fileClipboard = (ExplorerSelection, e.Key == VirtualKey.C);
                StatusText.Text = "已选取项目，进入目标文件夹后按 Ctrl+V。";
                break;
            case VirtualKey.V when ctrl && _fileClipboard is { } clip:
                if (await TransferAsync(clip.Entries, clip.Copy, _folderId, MediaVault.CollectionEpoch) && !clip.Copy)
                    _fileClipboard = null;
                break;
            default: e.Handled = false; break;
        }
    }

    private void ExplorerGrid_DragItemsStarting(object sender, DragItemsStartingEventArgs args)
    {
        if (_busy || VaultWork.IsBusy) { args.Cancel = true; return; }
        _dragEntries = args.Items.OfType<MediaEntry>().ToArray();
        _dragTicket = Guid.NewGuid().ToString("N");
        args.Data.Properties[DragProperty] = _dragTicket;
        args.Data.RequestedOperation = DataPackageOperation.Move;
    }

    private void ExplorerGrid_DragItemsCompleted(ListViewBase sender, DragItemsCompletedEventArgs args)
    {
        _dragTicket = null;
        _dragEntries = null;
    }

    private string? DropFolder(object sender, DragEventArgs e)
    {
        if (_dragEntries == null || _dragTicket == null || !e.DataView.Properties.TryGetValue(DragProperty, out var value) ||
            !Equals(value, _dragTicket)) return null;
        if (ReferenceEquals(sender, ExplorerUp)) return MediaVault.GetMediaFolders().FirstOrDefault(f => f.Id == _folderId)?.Parent;
        return (sender as FrameworkElement)?.DataContext is MediaEntry { Folder: { } folder } &&
            !_dragEntries.Any(i => i.Id == folder.Id) ? folder.Id : null;
    }

    private void ExplorerTarget_DragOver(object sender, DragEventArgs e)
    {
        if (DropFolder(sender, e) == null) return;
        e.AcceptedOperation = DataPackageOperation.Move;
        e.DragUIOverride.Caption = "移入文件夹";
        e.Handled = true;
    }

    private async void ExplorerTarget_Drop(object sender, DragEventArgs e)
    {
        if (DropFolder(sender, e) is not { } id || _dragEntries == null) return;
        e.Handled = true;
        await TransferAsync(_dragEntries, false, id, MediaVault.CollectionEpoch);
    }
}

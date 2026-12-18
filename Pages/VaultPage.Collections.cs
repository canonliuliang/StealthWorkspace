using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using StealthWorkspace.Services;

namespace StealthWorkspace.Pages;

public sealed partial class VaultPage
{
    private string? _collectionName;
    private long _collectionEpoch;
    private string[] _collectionChoices = [];
    private bool _settingCollectionSelector, _collectionOperation;
    private int _availableBatchFiles;
    private bool IsCollectionCurrent => _collectionName != null && VaultService.Instance.IsUnlocked &&
        _collectionEpoch == VaultService.Instance.CollectionEpoch;

    private void LibraryTools_SizeChanged(object sender, SizeChangedEventArgs args)
    {
        double width = WorkspaceTypography.Available(args.NewSize.Width);
        bool singleRow = width >= 800;
        bool separateCommands = width < 384;
        Grid.SetColumnSpan(SearchBox, singleRow ? 1 : 3);
        Grid.SetRow(LibraryFilters, singleRow ? 0 : 1);
        Grid.SetColumn(LibraryFilters, singleRow ? 1 : 0);
        Grid.SetColumnSpan(LibraryFilters, singleRow ? 1 : 2);
        Grid.SetRow(LibraryCommands, singleRow ? 0 : separateCommands ? 2 : 1);
        Grid.SetColumn(LibraryCommands, separateCommands ? 0 : 2);
        Grid.SetColumnSpan(LibraryCommands, separateCommands ? 3 : 1);
        LibraryCommands.HorizontalAlignment = separateCommands ? HorizontalAlignment.Left : HorizontalAlignment.Right;
        LibraryCommands.Margin = LibraryFilters.Margin = singleRow ? new Thickness(0) : new Thickness(0, 8, 0, 0);
        Grid.SetRow(SelectionActions, separateCommands ? 1 : 0);
        Grid.SetColumn(SelectionActions, separateCommands ? 0 : 1);
        Grid.SetColumnSpan(SelectionActions, separateCommands ? 2 : 1);
        SelectionActions.Margin = separateCommands ? new Thickness(0, 8, 0, 0) : new Thickness(0);
    }

    private void LibraryHeader_SizeChanged(object sender, SizeChangedEventArgs args)
    {
        // Use actual content width so an open navigation pane and high DPI are accounted for.
        double available = WorkspaceTypography.Available(args.NewSize.Width);
        bool stacked = available < 400;
        int row = stacked ? 2 : available < 720 ? 1 : 0;
        Grid.SetColumnSpan(LibraryHeading, stacked ? 3 : 1);
        Grid.SetRow(LibraryHeaderActions, stacked ? 1 : 0);
        Grid.SetColumn(LibraryHeaderActions, stacked ? 0 : 2);
        Grid.SetColumnSpan(LibraryHeaderActions, stacked ? 3 : 1);
        LibraryHeaderActions.Margin = stacked ? new Thickness(0, 8, 0, 0) : new Thickness(0);
        Grid.SetRow(CollectionNavigation, row);
        Grid.SetColumn(CollectionNavigation, row > 0 ? 0 : 1);
        Grid.SetColumnSpan(CollectionNavigation, row > 0 ? 3 : 1);
        CollectionNavigation.Margin = row > 0 ? new Thickness(0, 8, 0, 0) : new Thickness(0);
    }
    private void CollectionsChanged()
    {
        if (!_loaded) return;
        RefreshCollectionChoices();
        ApplyFilterAndSearch();
        UpdateUIState();
    }

    private void RefreshCollectionChoices()
    {
        var names = VaultService.Instance.GetCollectionNames();
        _settingCollectionSelector = true;
        try
        {
            if (!names.SequenceEqual(_collectionChoices))
            {
                _collectionChoices = names;
                CollectionSelector.ItemsSource = names;
            }
            CollectionSelector.SelectedItem = IsCollectionCurrent ? _collectionName : null;
            CollectionNavigation.Visibility = names.Length == 0 || InExplorer ? Visibility.Collapsed : Visibility.Visible;
        }
        finally { _settingCollectionSelector = false; }
    }

    private void ClearCollectionChoices()
    {
        _collectionChoices = [];
        CollectionSelector.SelectedItem = null;
        CollectionSelector.ItemsSource = null;
        if (!VaultService.Instance.IsUnlocked) { _collectionName = null; BatchScopeTitle.Text = ""; StatusText.Text = ""; }
    }

    private void CollectionSelector_SelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (!_loaded || _settingCollectionSelector || _collectionOperation || !VaultService.Instance.IsUnlocked) return;
        if (CollectionSelector.SelectedItem is string name) SwitchCollection(name);
    }

    private void SwitchCollection(string? name)
    {
        if (_batch != null) _batch.Changed -= BatchChanged;
        _batch = null;
        _batchId = null;
        _collectionName = name;
        _collectionEpoch = VaultService.Instance.CollectionEpoch;
        RefreshCollectionChoices();
        SearchBox.Text = "";
        MediaFilter.SelectedIndex = 0;
        ApplyFilterAndSearch();
        UpdateUIState();
    }

    private void UpdateCollectionCommands()
    {
        bool unlocked = VaultService.Instance.IsUnlocked;
        bool canEdit = _loaded && unlocked && !_busy && !_collectionOperation && !VaultWork.IsBusy;
        SaveCollectionButton.Visibility = _batchId != null ? Visibility.Visible : Visibility.Collapsed;
        SaveCollectionButton.IsEnabled = canEdit && _batch?.IsCurrent == true && _availableBatchFiles > 0;
        bool exists = IsCollectionCurrent && _collectionName != null &&
            Array.IndexOf(_collectionChoices, _collectionName) >= 0;
        ForgetCollectionButton.Visibility = exists ? Visibility.Visible : Visibility.Collapsed;
        ForgetCollectionButton.IsEnabled = canEdit && exists;
        CollectionSelector.IsEnabled = unlocked && !_busy && !_collectionOperation;
    }

    private async void SaveCollection_Click(object sender, RoutedEventArgs args)
    {
        if (!SaveCollectionButton.IsEnabled || _batch is not { IsCurrent: true } batch || XamlRoot == null) return;
        var vault = VaultService.Instance;
        var ids = vault.VisibleItems.Where(item => batch.SavedIds.Contains(item.Id)).Select(item => item.Id).ToArray();
        if (ids.Length == 0) { StatusText.Text = "这批文件已从媒体库移除。"; return; }
        _collectionOperation = true;
        UpdateCollectionCommands();
        var input = new TextBox { Header = "收藏集名称", MaxLength = VaultService.CollectionNameLimit };
        AutomationProperties.SetName(input, "收藏集名称");
        AutomationProperties.SetAutomationId(input, "CollectionNameInput");
        var content = new StackPanel { Spacing = 10 };
        content.Children.Add(input);
        content.Children.Add(new TextBlock
        {
            Text = $"将本批已保存的 {ids.Length} 个文件加入收藏集。同名收藏集会合并，每个文件只保留一个引用。" +
                (batch.PendingCount > 0 ? "其余项目完成后，可用相同名称继续添加。" : ""),
            TextWrapping = TextWrapping.Wrap
        });
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot, Title = "保存为收藏集", Content = content, PrimaryButtonText = "保存",
            CloseButtonText = "取消", DefaultButton = ContentDialogButton.Primary, IsPrimaryButtonEnabled = false
        };
        input.TextChanged += (_, _) => dialog.IsPrimaryButtonEnabled = VaultService.NormalizeCollectionName(input.Text) != null;
        input.Loaded += (_, _) => input.Focus(FocusState.Programmatic);
        try
        {
            if (await WorkspaceDialogs.ShowAsync(dialog) != ContentDialogResult.Primary ||
                !_loaded || !ReferenceEquals(_batch, batch) || !batch.IsCurrent) return;
            using var work = VaultWork.TryBegin("保存收藏集");
            if (work == null) { StatusText.Text = "当前操作正在处理，请稍后保存收藏集。"; return; }
            var result = await vault.SaveCollectionAsync(input.Text, ids, work.Token);
            if (!_loaded || !batch.IsCurrent) return;
            SwitchCollection(result.Name);
            StatusText.Text = result.Merged
                ? $"已合并到「{result.Name}」，新增 {result.AddedCount} 个文件，共 {result.TotalCount} 个。"
                : $"已保存收藏集「{result.Name}」，共 {result.TotalCount} 个文件。";
        }
        catch (Exception ex)
        {
            if (_loaded && batch.IsCurrent) StatusText.Text = "收藏集未保存，请检查剩余空间后重试。";
            AppLog.Warn("Save media collection: " + ex.GetType().Name);
        }
        finally
        {
            input.Text = "";
            _collectionOperation = false;
            if (_loaded) UpdateCollectionCommands();
        }
    }

    private async void ForgetCollection_Click(object sender, RoutedEventArgs args)
    {
        if (!ForgetCollectionButton.IsEnabled || _collectionName is not { } name || !IsCollectionCurrent || XamlRoot == null) return;
        long epoch = _collectionEpoch;
        _collectionOperation = true;
        UpdateCollectionCommands();
        try
        {
            var dialog = new ContentDialog
            {
                XamlRoot = XamlRoot, Title = $"移除收藏集「{name}」？", Content = "媒体文件仍会保留在加密媒体库和其他收藏集中。",
                PrimaryButtonText = "移除收藏集", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close
            };
            if (await WorkspaceDialogs.ShowAsync(dialog) != ContentDialogResult.Primary || !_loaded ||
                !IsCollectionCurrent || _collectionName != name || _collectionEpoch != epoch) return;
            using var work = VaultWork.TryBegin("移除收藏集");
            if (work == null) { StatusText.Text = "当前操作正在处理，请稍后移除收藏集。"; return; }
            await VaultService.Instance.ForgetCollectionAsync(name, work.Token);
            if (!_loaded || !IsCollectionCurrent || _collectionEpoch != epoch) return;
            SwitchCollection(null);
            StatusText.Text = "收藏集已移除，媒体文件已保留。";
        }
        catch (Exception ex)
        {
            if (_loaded && IsCollectionCurrent) StatusText.Text = "收藏集未能移除，请重试。";
            AppLog.Warn("Remove media collection: " + ex.GetType().Name);
        }
        finally
        {
            _collectionOperation = false;
            if (_loaded) UpdateCollectionCommands();
        }
    }
}

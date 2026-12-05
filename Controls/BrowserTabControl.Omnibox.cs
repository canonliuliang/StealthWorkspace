using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using StealthWorkspace.Models;
using StealthWorkspace.Services;

namespace StealthWorkspace.Controls;

public sealed partial class BrowserTabControl
{
    private BrowserAddressSuggestions.EditSession? _addressEdit;
    private bool _addressHasUserInput;
    private int _addressSubmissions;
    internal event Action<string>? FindOpenTabRequested;

    private static bool TryReadScope(string input, string prefix, out string query)
    {
        string text = input.TrimStart();
        if (text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
            (text.Length == prefix.Length || char.IsWhiteSpace(text[prefix.Length])))
        {
            query = text[prefix.Length..].Trim();
            return true;
        }
        query = "";
        return false;
    }

    private static bool TryReadTabScope(string text, out string query) =>
        TryReadScope(text, "@标签", out query) || TryReadScope(text, "@tabs", out query);

    internal void FocusSearchBar()
    {
        FocusAddressBar();
        UrlTextBox.Text = "? ";
        _addressHasUserInput = true;
        if (FindAddressEditor(UrlTextBox) is { } editor) editor.Select(editor.Text.Length, 0);
        UrlTextBox.IsSuggestionListOpen = false;
    }

    private static TextBox? FindAddressEditor(DependencyObject root)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is TextBox editor) return editor;
            if (FindAddressEditor(child) is { } nested) return nested;
        }
        return null;
    }

    private void SelectAddressText() => FindAddressEditor(UrlTextBox)?.SelectAll();

    private void AddressBar_Loaded(object sender, RoutedEventArgs args)
    {
        if (FindAddressEditor(UrlTextBox) is { } editor)
            AutomationProperties.SetAutomationId(editor, "BrowserAddressInput");
    }

    private bool IsAddressBarFocused =>
        UrlTextBox.FocusState != FocusState.Unfocused ||
        (FindAddressEditor(UrlTextBox)?.FocusState ?? FocusState.Unfocused) != FocusState.Unfocused;

    private bool IsEditingAddress => _addressHasUserInput && IsAddressBarFocused;

    private void AddressTextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (_isDisposed || args.Reason != AutoSuggestionBoxTextChangeReason.UserInput) return;
        _addressHasUserInput = true;
        // No request leaves the computer while typing. Enter alone commits a
        // search/navigation; arrows select only local bookmarks/session history.
        if (TryReadTabScope(sender.Text, out var tabQuery))
        {
            _addressEdit = null;
            sender.ItemsSource = new[] { new BrowserAddressSuggestion { Title = "查找此窗口的标签页",
                Input = sender.Text, Detail = tabQuery.Length == 0 ? "按 Enter 浏览已打开的标签" : tabQuery, Glyph = "\uE8FD" } };
            return;
        }
        if (TryReadScope(sender.Text, "?", out var searchQuery))
        {
            _addressEdit = null;
            sender.ItemsSource = searchQuery.Length == 0 ? Array.Empty<BrowserAddressSuggestion>() :
                new[] { new BrowserAddressSuggestion { Title = $"搜索“{searchQuery}”", Input = sender.Text,
                    Detail = "使用当前搜索引擎" } };
            return;
        }
        var bookmarks = SettingsService.Instance.CurrentBookmarks;
        _addressEdit = BrowserAddressSuggestions.ForBookmarkCount(bookmarks.Count, _addressEdit);
        sender.ItemsSource = BrowserAddressSuggestions.Get(sender.Text, bookmarks,
            BrowserSessionHistory.Items, SettingsService.Instance.GetSearchUrl, _addressEdit);
    }

    private void AddressLostFocus(object sender, RoutedEventArgs args)
    {
        AddressBarChrome.ClearValue(Border.BorderBrushProperty);
        _addressEdit = null;
        _addressHasUserInput = false;
    }

    private void AddressQuerySubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
        => SubmitAddressQuery(args.QueryText, args.ChosenSuggestion as BrowserAddressSuggestion);

    private void OpenAddress_Click(object sender, RoutedEventArgs args)
    {
        if (_isDisposed || !IsForegroundTab || MainWindow.Current?.CanOpenBrowserWindow != true) return;
        // A UIA Value write can reach the template editor before AutoSuggestBox.Text.
        string text = FindAddressEditor(UrlTextBox)?.Text ?? UrlTextBox.Text;
        if (string.IsNullOrWhiteSpace(text)) return;
        SubmitAddressQuery(text, null);
        AutomationProperties.SetItemStatus((Button)sender, "submitted." + ++_addressSubmissions);
    }

    private void SubmitAddressQuery(string query, BrowserAddressSuggestion? suggestion)
    {
        _addressEdit = null;
        _addressHasUserInput = false;
        UrlTextBox.IsSuggestionListOpen = false;
        string input = suggestion?.Input ?? query;
        if (TryReadTabScope(input, out var tabQuery))
        {
            UrlTextBox.Text = DisplayAddress(CurrentUrl);
            if (IsForegroundTab && !_isDisposed) FindOpenTabRequested?.Invoke(tabQuery);
            return;
        }
        if (TryReadScope(input, "?", out var searchQuery))
        {
            if (searchQuery.Length > 0) SubmitAddress(SettingsService.Instance.GetSearchUrl(searchQuery));
            return;
        }
        SubmitAddress(suggestion?.Target ?? input);
    }

    private void AddressSuggestionChosen(AutoSuggestBox sender, AutoSuggestBoxSuggestionChosenEventArgs args)
    {
        if (args.SelectedItem is BrowserAddressSuggestion suggestion) sender.Text = suggestion.Input;
    }
}

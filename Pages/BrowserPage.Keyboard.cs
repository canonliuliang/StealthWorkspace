using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using StealthWorkspace.Services;
using Windows.System;

namespace StealthWorkspace.Pages;

public sealed partial class BrowserPage
{
    private void BrowserShortcut_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (ResolveShortcut(sender.Key, sender.Modifiers) is not { } action) return;
        args.Handled = true;
        action();
    }

    private Action? ResolveShortcut(VirtualKey key, VirtualKeyModifiers modifiers)
    {
        if (!CanOpenBrowserWindow ||
            _selectedTab is not { } tab || BrowserTabView.SelectedItem is not TabViewItem item) return null;
        const VirtualKeyModifiers ctrl = VirtualKeyModifiers.Control, shifted = ctrl | VirtualKeyModifiers.Shift;
        return (key, modifiers) switch
        {
            (VirtualKey.L, ctrl) or (VirtualKey.D, VirtualKeyModifiers.Menu) or (VirtualKey.F4, 0) => tab.FocusAddressBar,
            (VirtualKey.K or VirtualKey.E, ctrl) => tab.FocusSearchBar,
            (VirtualKey.N, ctrl) => () => _ = OpenKeyboardWindowAsync(),
            (VirtualKey.T, ctrl) => () => CreateNewTab(),
            (VirtualKey.T, shifted) => () => ReopenClosedTab(),
            (VirtualKey.W, ctrl) => () => _ = CloseTabAsync(item),
            (VirtualKey.W, shifted) => () => _ = RequestEndSessionAsync(),
            (VirtualKey.H, ctrl) => tab.OpenSessionHistory,
            (VirtualKey.J, ctrl) => tab.OpenDownloadsFromShortcut,
            (VirtualKey.D, ctrl) => tab.ToggleBookmarkFromShortcut,
            (VirtualKey.D, shifted) when SettingsService.Instance.PersonalBookmarkSession != null => () => _ = ShowTabGroupsAsync(saveOnly: true),
            (VirtualKey.A, shifted) => () => FindOpenTab(""),
            (VirtualKey.Tab, ctrl or shifted) => () => SwitchTab(modifiers == shifted ? -1 : 1),
            (>= VirtualKey.Number1 and <= VirtualKey.Number9, ctrl) => () => SelectNumberedTab(key),
            _ => null
        };
    }

    private void SwitchTab(int direction)
    {
        int count = BrowserTabView.TabItems.Count;
        if (count > 0) BrowserTabView.SelectedIndex = (BrowserTabView.SelectedIndex + direction + count) % count;
    }

    private void SelectNumberedTab(VirtualKey key)
    {
        int index = key == VirtualKey.Number9 ? BrowserTabView.TabItems.Count - 1 : (int)key - (int)VirtualKey.Number1;
        if (index >= 0 && index < BrowserTabView.TabItems.Count) BrowserTabView.SelectedIndex = index;
    }
}

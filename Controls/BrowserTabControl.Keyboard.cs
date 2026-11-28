using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using StealthWorkspace.Services;
using Windows.System;

namespace StealthWorkspace.Controls;

public sealed partial class BrowserTabControl
{
    internal Func<VirtualKey, VirtualKeyModifiers, Action?>? ResolveWebShortcut;
    private nint _keyWindow;
    private NativeMethods.SubclassProc? _keyWindowProc;
    private const nuint ShortcutSubclass = 0x5357;

    [DllImport("user32.dll")] private static extern nint GetFocus();
    [DllImport("user32.dll")] private static extern bool IsChild(nint parent, nint child);
    [DllImport("user32.dll")] private static extern short GetKeyState(int key);

    private void WebView_GotFocus(object sender, RoutedEventArgs args)
    {
        // The XAML GotFocus event can precede the handoff to WebView2's native
        // keyboard focus window. GetFocus sees only this UI thread's focus.
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_isDisposed || !IsForegroundTab || !ReferenceEquals(sender, _browserControl) ||
                XamlRoot == null || (FocusManager.GetFocusedElement(XamlRoot) as WebView2) != _browserControl) return;
            var handle = GetFocus();
            if (handle == 0 || handle == _keyWindow || !IsChild(BrowserWindowHandle, handle)) return;
            DetachKeyWindow();
            _keyWindowProc ??= WebKeyMessage;
            if (NativeMethods.SetWindowSubclass(handle, _keyWindowProc, ShortcutSubclass, 0)) _keyWindow = handle;
        });
    }

    private void DetachKeyWindow()
    {
        if (_keyWindow != 0 && _keyWindowProc != null)
            NativeMethods.RemoveWindowSubclass(_keyWindow, _keyWindowProc, ShortcutSubclass);
        _keyWindow = 0;
    }

    private nint WebKeyMessage(nint window, uint message, nint wParam, nint lParam, nuint id, nuint data)
    {
        const uint KeyDown = 0x100, SystemKeyDown = 0x104, Destroyed = 0x82;
        try
        {
            if (message == Destroyed && window == _keyWindow) DetachKeyWindow();
            if (message is KeyDown or SystemKeyDown && !_isDisposed && IsForegroundTab && GetFocus() == window)
            {
                var key = (VirtualKey)(int)wParam;
                static bool Down(VirtualKey modifier) => GetKeyState((int)modifier) < 0;
                bool control = Down(VirtualKey.Control), alt = Down(VirtualKey.Menu);
                if ((control != alt || key == VirtualKey.F4) && !Down(VirtualKey.LeftWindows) && !Down(VirtualKey.RightWindows) &&
                    XamlRoot != null && (FocusManager.GetFocusedElement(XamlRoot) as WebView2) == _browserControl)
                {
                    var mods = (control ? VirtualKeyModifiers.Control : 0) | (alt ? VirtualKeyModifiers.Menu : 0) |
                        (Down(VirtualKey.Shift) ? VirtualKeyModifiers.Shift : 0);
                    if (ResolveWebShortcut?.Invoke(key, mods) is { } action)
                    {
                        // Leave the native input callback before switching pages or opening a dialog.
                        if ((lParam.ToInt64() & (1L << 30)) == 0)
                            DispatcherQueue.TryEnqueue(() => { if (!_isDisposed && IsForegroundTab && BrowserZoomInput.IsOwnerForeground(BrowserWindowHandle)) action(); });
                        return 0;
                    }
                }
            }
        }
        catch (Exception ex) { AppLog.Warn("Browser shortcut: " + ex.GetType().Name); }
        return NativeMethods.DefSubclassProc(window, message, wParam, lParam);
    }
}

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Automation;

namespace StealthWorkspace.Controls;

internal static class BrowserTabHeader
{
    internal static void RevealSelection(TabView view, TabViewItem tab)
    {
        if (tab.IsLoaded)
        {
            tab.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
            return;
        }
        // Native TabView uses a virtualized horizontal list. A programmatically
        // selected off-screen container can have no visual tree yet.
        if (FindTabList(view) is { } list) list.ScrollIntoView(tab);
    }

    private static ListViewBase? FindTabList(DependencyObject element)
    {
        if (element is ListViewBase { Name: "TabListView" } list) return list;
        for (int i = 0; i < Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(element); i++)
            if (FindTabList(Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(element, i)) is { } match) return match;
        return null;
    }

    // Directly added containers can miss the initial OnPointerOver setting.
    // Keep the native close button and tab semantics, and update the two
    // template states on this item only when its interaction state changes.
    internal static void Configure(TabViewItem tab)
    {
        AutomationProperties.SetAutomationId(tab, "BrowserTab." + Guid.NewGuid().ToString("N"));
        AutomationProperties.SetName(tab, tab.Header?.ToString() ?? "新标签页");
        tab.RegisterPropertyChangedCallback(TabViewItem.HeaderProperty, static (element, _) =>
        {
            var item = (TabViewItem)element;
            AutomationProperties.SetName(item, item.Header?.ToString() ?? "新标签页");
        });
        bool pointerInside = false;
        void Refresh()
        {
            if (!tab.IsLoaded) return;
            bool show = tab.IsSelected || pointerInside || tab.FocusState == FocusState.Keyboard;
            VisualStateManager.GoToState(tab, show ? "CloseButtonVisible" : "CloseButtonCollapsed", false);
        }
        tab.Loaded += (_, _) => Refresh();
        tab.Unloaded += (_, _) => pointerInside = false;
        tab.PointerEntered += (_, _) => { pointerInside = true; Refresh(); };
        tab.PointerExited += (_, _) => { pointerInside = false; Refresh(); };
        tab.GotFocus += (_, _) => Refresh();
        tab.LostFocus += (_, _) => Refresh();
        tab.RegisterPropertyChangedCallback(TabViewItem.IsSelectedProperty, (_, _) => Refresh());
    }
}

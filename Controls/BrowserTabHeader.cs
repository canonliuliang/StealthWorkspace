using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Media.Animation;
using StealthWorkspace.Services;

namespace StealthWorkspace.Controls;

internal static class BrowserTabHeader
{
    internal static void TuneTabListTransitions(TabView view)
    {
        if (FindTabList(view) is { ItemContainerTransitions: { } transitions })
        {
            for (int i = transitions.Count - 1; i >= 0; i--)
                if (transitions[i] is AddDeleteThemeTransition) transitions.RemoveAt(i);
            return;
        }
        void OnLoaded(object sender, RoutedEventArgs e)
        {
            view.Loaded -= OnLoaded;
            if (FindTabList(view) is not { ItemContainerTransitions: { } loadedTransitions }) return;
            for (int i = loadedTransitions.Count - 1; i >= 0; i--)
                if (loadedTransitions[i] is AddDeleteThemeTransition) loadedTransitions.RemoveAt(i);
        }
        view.Loaded += OnLoaded;
    }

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
    internal static void Configure(TabViewItem tab, bool animateEntrance = false)
    {
        AutomationProperties.SetAutomationId(tab, "BrowserTab." + Guid.NewGuid().ToString("N"));
        AutomationProperties.SetName(tab, tab.Header?.ToString() ?? "新标签页");
        tab.RegisterPropertyChangedCallback(TabViewItem.HeaderProperty, static (element, _) =>
        {
            var item = (TabViewItem)element;
            AutomationProperties.SetName(item, item.Header?.ToString() ?? "新标签页");
        });
        bool pointerInside = false;
        bool entrancePlayed = !animateEntrance;
        void Refresh()
        {
            if (!tab.IsLoaded) return;
            bool show = tab.IsSelected || pointerInside || tab.FocusState == FocusState.Keyboard;
            VisualStateManager.GoToState(tab, show ? "CloseButtonVisible" : "CloseButtonCollapsed", false);
        }
        tab.Loaded += (_, _) =>
        {
            Refresh();
            if (!entrancePlayed)
            {
                entrancePlayed = true;
                UiMotion.Reveal(tab, MotionCue.TabStripItem);
            }
        };
        tab.Unloaded += (_, _) => pointerInside = false;
        tab.PointerEntered += (_, _) => { pointerInside = true; Refresh(); };
        tab.PointerExited += (_, _) => { pointerInside = false; Refresh(); };
        tab.GotFocus += (_, _) => Refresh();
        tab.LostFocus += (_, _) => Refresh();
        tab.RegisterPropertyChangedCallback(TabViewItem.IsSelectedProperty, (_, _) => Refresh());
    }
}

using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml;
using StealthWorkspace.Services;

namespace StealthWorkspace.Models;

public sealed class BrowserTabSearchItem
{
    internal TabViewItem? Tab { get; }
    internal ClosedBrowserTab? Closed { get; }
    public string Title { get; }
    public string Address { get; }
    public IconSource Icon { get; }
    public string CloseLabel => "关闭标签页 " + Title;
    public Visibility CloseVisibility { get; }
    public Visibility AddressVisibility => Address.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    public Visibility BlankVisibility => Address.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility CurrentVisibility { get; } = Visibility.Collapsed;
    public override string ToString() => Address.Length == 0 ? Title : Title + " · " + Address;

    internal BrowserTabSearchItem(TabViewItem tab, string title, string address, IconSource icon, bool canClose, bool current)
    {
        Tab = tab; Title = title; Address = address; Icon = icon;
        CloseVisibility = canClose ? Visibility.Visible : Visibility.Collapsed;
        CurrentVisibility = current ? Visibility.Visible : Visibility.Collapsed;
    }

    internal BrowserTabSearchItem(ClosedBrowserTab closed, IconSource icon)
    {
        Closed = closed; Title = closed.Title; Address = closed.Url; Icon = icon;
        CloseVisibility = Visibility.Collapsed;
    }
}

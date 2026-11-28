using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace StealthWorkspace.Controls;

// Base the gutters on the content area, including when the navigation pane is open.
public sealed class WorkspacePageLayout : Grid
{
    public WorkspacePageLayout()
    {
        SizeChanged += (_, args) =>
        {
            var key = args.NewSize.Width < 640 ? "WorkspaceNarrowPadding" : "WorkspacePagePadding";
            Padding = (Thickness)Application.Current.Resources[key];
        };
    }
}

using Windows.UI.ViewManagement;

namespace StealthWorkspace;

internal static class WorkspaceTypography
{
    // XAML already measures DIPs and scales the actual text. Only bring forward
    // layout breakpoints, leaving icon targets, gutters and artwork at native size.
    private static readonly UISettings Preferences = new();

    internal static double Available(double width) => Available(width, Preferences.TextScaleFactor);

    internal static double Available(double width, double textScale) =>
        width / (1 + 0.65 * Math.Max(0, textScale - 1));
}

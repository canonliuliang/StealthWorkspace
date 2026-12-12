using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace StealthWorkspace.Controls;

internal static class WorkspaceBrushes
{
    internal static Brush? ResolveThemeBrush(bool isDarkTheme, string key)
    {
        string themeKey = isDarkTheme ? "Dark" : "Light";
        if (Application.Current.Resources.ThemeDictionaries.TryGetValue(themeKey, out object? dictObj) &&
            dictObj is ResourceDictionary themeDict &&
            themeDict.TryGetValue(key, out object? themedVal) &&
            themedVal is Brush themedBrush)
        {
            return themedBrush;
        }
        return Application.Current.Resources.TryGetValue(key, out object? val) ? val as Brush : null;
    }
}

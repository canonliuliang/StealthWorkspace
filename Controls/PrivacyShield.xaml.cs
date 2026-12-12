using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using StealthWorkspace.Services;

namespace StealthWorkspace.Controls;

public sealed partial class PrivacyShield : UserControl
{
    public PrivacyShield() => InitializeComponent();

    internal void PreviewSystemContrast()
    {
        if (!SmokeTest.UiSmoke || !AppPaths.HasDataRootOverride) throw new InvalidOperationException();
        var palette = (ResourceDictionary)Application.Current.Resources.ThemeDictionaries["HighContrast"];
        Mark.Fill = (Brush)palette["StealthBrandBrush"];
    }
}

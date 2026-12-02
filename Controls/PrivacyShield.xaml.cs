using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using StealthWorkspace.Services;

namespace StealthWorkspace.Controls;

public sealed partial class PrivacyShield : UserControl
{
    public PrivacyShield() => InitializeComponent();

    private Storyboard? _sweep;

    internal void PlaySweep()
    {
        StopSweep();
        if (Compact || !UiMotion.AnimationsEnabled || new Windows.UI.ViewManagement.AccessibilitySettings().HighContrast) return;
        if (_sweep == null)
        {
            var travel = new DoubleAnimation
            {
                From = -0.18, To = 1.12, Duration = TimeSpan.FromSeconds(1.35),
                EnableDependentAnimation = true
            };
            Storyboard.SetTarget(travel, SweepPosition);
            Storyboard.SetTargetProperty(travel, "X");
            _sweep = new Storyboard { FillBehavior = FillBehavior.Stop };
            _sweep.Children.Add(travel);
        }
        _sweep.Begin();
    }

    internal void StopSweep() => _sweep?.Stop();

    public bool Compact
    {
        get => Outline.Visibility == Visibility.Visible;
        set
        {
            Outline.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
            Artwork.Visibility = value ? Visibility.Collapsed : Visibility.Visible;
        }
    }

    // Use the same brushes as the real system contrast theme in an isolated visual audit.
    internal void PreviewSystemContrast()
    {
        if (!SmokeTest.UiSmoke || !AppPaths.HasDataRootOverride) throw new InvalidOperationException();
        var palette = (ResourceDictionary)Resources.ThemeDictionaries["HighContrast"];
        Outline.Stroke = (Brush)palette["ShieldBase"];
        Base.Fill = (Brush)palette["ShieldBase"];
        Fold.Fill = (Brush)palette["ShieldFold"];
        Face.Fill = (Brush)palette["ShieldFace"];
        Base.Stroke = (Brush)palette["ShieldRim"];
    }
}

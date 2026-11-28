using System.Numerics;
using System.Runtime.CompilerServices;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Windows.UI.ViewManagement;

namespace StealthWorkspace.Services;

internal enum MotionCue { Fade, Inline, FromAbove, FromBelow, FromLeft, FromRight, Drawer, Page }

internal static class UiMotion
{
    private static readonly UISettings Settings = new();
    private static readonly ConditionalWeakTable<Compositor, MotionResources> Resources = new();
    private static readonly Dictionary<UIElement, Transition> Running = new();
    internal static bool AnimationsEnabled => Settings.AnimationsEnabled && !SmokeTest.ReduceMotion;

    private sealed class Transition(bool exiting, bool hitTestVisible)
    {
        internal bool Exiting { get; } = exiting;
        internal bool HitTestVisible { get; } = hitTestVisible;
        internal TaskCompletionSource? Observer { get; set; }
    }

    internal static Task ObserveTransitionAsync(FrameworkElement element)
    {
        if (!Running.TryGetValue(element, out var active)) return Task.CompletedTask;
        active.Observer ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
        return active.Observer.Task;
    }

    private static Vector3 Offset(MotionCue cue) => cue switch
    {
        MotionCue.FromAbove => new(0, -8, 0),
        MotionCue.FromBelow => new(0, 8, 0),
        MotionCue.FromLeft => new(-12, 0, 0),
        MotionCue.FromRight => new(12, 0, 0),
        MotionCue.Drawer => new(20, 0, 0),
        MotionCue.Page => new(0, 12, 0),
        _ => Vector3.Zero
    };

    private sealed class MotionResources(Compositor compositor)
    {
        private readonly CubicBezierEasingFunction _enter = compositor.CreateCubicBezierEasingFunction(new(.1f, .9f), new(.2f, 1));
        private readonly CubicBezierEasingFunction _exit = compositor.CreateCubicBezierEasingFunction(new(.7f, 0), new(1, .5f));
        private readonly Dictionary<(MotionCue, bool), (ScalarKeyFrameAnimation Fade, Vector3KeyFrameAnimation Slide)> _cache = new();

        internal (ScalarKeyFrameAnimation Fade, Vector3KeyFrameAnimation Slide) Get(MotionCue cue, bool exiting)
        {
            if (_cache.TryGetValue((cue, exiting), out var pair)) return pair;
            int milliseconds = cue switch
            {
                MotionCue.Inline or MotionCue.Fade => exiting ? 80 : 120,
                MotionCue.Drawer => exiting ? 120 : 200,
                MotionCue.Page => 220,
                _ => exiting ? 100 : 167
            };
            var duration = TimeSpan.FromMilliseconds(milliseconds);
            var easing = exiting ? _exit : _enter;
            var fade = compositor.CreateScalarKeyFrameAnimation();
            fade.Duration = duration;
            fade.InsertExpressionKeyFrame(0, "this.StartingValue");
            fade.InsertKeyFrame(1, exiting ? 0 : 1, easing);
            var slide = compositor.CreateVector3KeyFrameAnimation();
            slide.Duration = duration;
            slide.InsertExpressionKeyFrame(0, "this.StartingValue");
            slide.InsertKeyFrame(1, exiting ? Offset(cue) * .75f : Vector3.Zero, easing);
            return _cache[(cue, exiting)] = (fade, slide);
        }
    }

    internal static void Reveal(UIElement element, MotionCue cue = MotionCue.Inline) => Animate(element, cue, exiting: false);

    internal static void SetVisible(FrameworkElement element, bool visible, MotionCue cue = MotionCue.Inline)
    {
        if (!visible)
        {
            element.Visibility = Visibility.Collapsed;
            Reset(element);
        }
        else if (element.Visibility != Visibility.Visible || Running.GetValueOrDefault(element)?.Exiting == true)
        {
            element.Visibility = Visibility.Visible;
            Reveal(element, cue);
        }
    }

    internal static void SetOverlayVisible(FrameworkElement element, bool visible, MotionCue cue)
    {
        if (visible || !AnimationsEnabled || !element.IsLoaded)
            SetVisible(element, visible, cue);
        else if (element.Visibility == Visibility.Visible && Running.GetValueOrDefault(element)?.Exiting != true)
            Animate(element, cue, exiting: true);
    }

    private static void Animate(UIElement element, MotionCue cue, bool exiting)
    {
        if (!AnimationsEnabled) { Reset(element); return; }
        var visual = ElementCompositionPreview.GetElementVisual(element);
        ElementCompositionPreview.SetIsTranslationEnabled(element, true);
        Running.TryGetValue(element, out var previous);
        if (previous == null && !exiting)
        {
            visual.Opacity = cue == MotionCue.Page ? .2f : cue is MotionCue.Inline or MotionCue.Fade ? .25f : 0;
            visual.Properties.InsertVector3("Translation", Offset(cue));
        }
        var active = new Transition(exiting, previous?.HitTestVisible ?? element.IsHitTestVisible);
        Running[element] = active;
        element.IsHitTestVisible = !exiting && active.HitTestVisible;
        previous?.Observer?.TrySetResult();
        if (previous == null && element is FrameworkElement owner) owner.Unloaded += OnUnloaded;

        var motion = Resources.GetValue(visual.Compositor, static c => new(c)).Get(cue, exiting);
        var batch = visual.Compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
        batch.Completed += (_, _) =>
        {
            if (Running.GetValueOrDefault(element) == active)
            {
                if (exiting) element.Visibility = Visibility.Collapsed;
                Reset(element);
            }
            batch.Dispose();
        };
        // Replacing both animations in the same batch samples their in-flight values.
        visual.StartAnimation("Opacity", motion.Fade);
        visual.StartAnimation("Translation", motion.Slide);
        batch.End();
    }

    internal static void Reset(UIElement element)
    {
        if (!Running.Remove(element, out var active)) return;
        if (element is FrameworkElement owner) owner.Unloaded -= OnUnloaded;
        var visual = ElementCompositionPreview.GetElementVisual(element);
        visual.StopAnimation("Opacity");
        visual.StopAnimation("Translation");
        visual.Opacity = 1;
        visual.Properties.InsertVector3("Translation", Vector3.Zero);
        if (active.Exiting) element.IsHitTestVisible = active.HitTestVisible;
        active.Observer?.TrySetResult();
    }

    private static void OnUnloaded(object sender, RoutedEventArgs args)
    {
        var element = (FrameworkElement)sender;
        if (Running.GetValueOrDefault(element)?.Exiting == true) element.Visibility = Visibility.Collapsed;
        Reset(element);
    }

    internal static void Open(InfoBar bar)
    {
        if (bar.IsOpen) return;
        bar.IsOpen = true;
        Reveal(bar, MotionCue.Inline);
    }
}

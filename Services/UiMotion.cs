using System.Numerics;
using System.Runtime.CompilerServices;
using Microsoft.UI.Composition;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Windows.UI.ViewManagement;

namespace StealthWorkspace.Services;

internal enum MotionCue
{
    Fade, Inline, FromAbove, FromBelow, FromLeft, FromRight, Drawer,
    Page, PageBack, ContentForward, ContentBack, TabStripItem, NewTab
}

internal static class UiMotion
{
    private const int FeedbackMilliseconds = 100;
    private const int StepMilliseconds = 167;
    private static class ReaderSettings
    {
        internal static readonly string Json = System.Text.Json.JsonSerializer.Serialize(new
        {
            step = StepMilliseconds, dismiss = FeedbackMilliseconds,
            enterEase = "cubic-bezier(0.22,0.65,0.25,1)", exitEase = "cubic-bezier(0.4,0,0.85,0.55)"
        });
    }
    internal static string ReaderProfile => AnimationsEnabled ? ReaderSettings.Json : "null";
    private static readonly UISettings Settings = new();
    private static readonly ConditionalWeakTable<Compositor, MotionResources> Resources = new();
    private static readonly Dictionary<UIElement, Transition> Running = new();
    internal static bool AnimationsEnabled => Settings.AnimationsEnabled && !SmokeTest.ReduceMotion;

    private static DispatcherQueue? _uiQueue;

    static UiMotion()
    {
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041))
            Settings.AnimationsEnabledChanged += (_, _) => _uiQueue?.TryEnqueue(() =>
            {
                // UISettings raises this notification off the XAML thread.
                if (!AnimationsEnabled) CompleteTransitions();
            });
    }

    // The workspace windows share one XAML dispatcher. Apply the latest target state
    // immediately when Windows disables animations halfway through a transition.
    internal static void CompleteTransitions()
    {
        foreach (var (element, active) in Running.ToArray())
        {
            if (active.Exiting) element.Visibility = Visibility.Collapsed;
            Reset(element);
        }
    }

    private sealed class Transition(MotionCue cue, bool exiting, bool translates, bool hitTestVisible)
    {
        internal MotionCue Cue { get; } = cue;
        internal bool Translates { get; } = translates;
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

    // Pages and decoded images replace content that has already been removed.
    // Keep the new content legible from frame one, without retaining a snapshot.
    private readonly record struct Profile(Vector3 Offset, float Opacity, int MoveMs, int FadeMs);

    private static Profile For(MotionCue cue) => cue switch
    {
        MotionCue.Page           => new(new(0, 12, 0), .68f, 200, 117),
        MotionCue.PageBack       => new(new(0, -12, 0), .68f, 200, 117),
        MotionCue.ContentForward => new(new(10, 0, 0), .88f, StepMilliseconds, 83),
        MotionCue.ContentBack    => new(new(-10, 0, 0), .88f, StepMilliseconds, 83),
        MotionCue.Inline         => new(new(0, 4, 0), .48f, 133, 100),
        MotionCue.FromAbove      => new(new(0, -8, 0), .12f, StepMilliseconds, 117),
        MotionCue.FromBelow      => new(new(0, 8, 0), .12f, StepMilliseconds, 117),
        MotionCue.FromLeft       => new(new(-14, 0, 0), .25f, StepMilliseconds, 117),
        MotionCue.FromRight      => new(new(14, 0, 0), .25f, StepMilliseconds, 117),
        MotionCue.Drawer         => new(new(22, 0, 0), .16f, 217, 133),
        MotionCue.TabStripItem   => new(new(-6, 0, 0), .65f, 133, 83),
        MotionCue.NewTab         => new(new(0, 10, 0), .54f, 183, 117),
        _                        => new(Vector3.Zero, .45f, 117, 117)
    };

    private sealed class MotionResources(Compositor compositor)
    {
        private readonly CubicBezierEasingFunction _enter = compositor.CreateCubicBezierEasingFunction(new(.22f, .65f), new(.25f, 1f));
        private readonly CubicBezierEasingFunction _exit = compositor.CreateCubicBezierEasingFunction(new(.4f, 0), new(.85f, .55f));
        private readonly Dictionary<(int, bool), ScalarKeyFrameAnimation> _fades = new();
        private readonly Dictionary<(MotionCue, bool), Vector3KeyFrameAnimation> _slides = new();

        internal void Start(Visual visual, MotionCue cue, bool exiting, bool translates)
        {
            var profile = For(cue);
            int fadeMs = exiting ? FeedbackMilliseconds : profile.FadeMs;
            var easing = exiting ? _exit : _enter;
            if (!_fades.TryGetValue((fadeMs, exiting), out var fade))
            {
                fade = compositor.CreateScalarKeyFrameAnimation();
                fade.Duration = TimeSpan.FromMilliseconds(fadeMs);
                fade.InsertExpressionKeyFrame(0, "this.StartingValue");
                fade.InsertKeyFrame(1, exiting ? 0 : 1, easing);
                _fades.Add((fadeMs, exiting), fade);
            }
            visual.StartAnimation("Opacity", fade);
            if (!translates) return;
            if (!_slides.TryGetValue((cue, exiting), out var slide))
            {
                slide = compositor.CreateVector3KeyFrameAnimation();
                slide.Duration = TimeSpan.FromMilliseconds(exiting ? fadeMs : profile.MoveMs);
                slide.InsertExpressionKeyFrame(0, "this.StartingValue");
                slide.InsertKeyFrame(1, exiting ? profile.Offset * .5f : Vector3.Zero, easing);
                _slides.Add((cue, exiting), slide);
            }
            visual.StartAnimation("Translation", slide);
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
        if (!AnimationsEnabled)
        {
            if (exiting) element.Visibility = Visibility.Collapsed;
            Reset(element);
            return;
        }
        Running.TryGetValue(element, out var previous);
        if (previous?.Cue == cue && previous.Exiting == exiting) return;
        _uiQueue ??= element.DispatcherQueue;
        var profile = For(cue);
        bool translates = profile.Offset != Vector3.Zero || previous?.Translates == true;
        var visual = ElementCompositionPreview.GetElementVisual(element);
        if (translates) ElementCompositionPreview.SetIsTranslationEnabled(element, true);
        if (previous == null && !exiting)
        {
            visual.Opacity = profile.Opacity;
            if (translates) visual.Properties.InsertVector3("Translation", profile.Offset);
        }
        var active = new Transition(cue, exiting, translates, previous?.HitTestVisible ?? element.IsHitTestVisible);
        Running[element] = active;
        element.IsHitTestVisible = !exiting && active.HitTestVisible;
        previous?.Observer?.TrySetResult();
        if (previous == null && element is FrameworkElement owner) owner.Unloaded += OnUnloaded;

        var motion = Resources.GetValue(visual.Compositor, static c => new(c));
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
        // A reversal samples in-flight values. A pure fade needs no translation channel.
        motion.Start(visual, cue, exiting, translates);
        batch.End();
    }

    internal static void Reset(UIElement element)
    {
        if (!Running.Remove(element, out var active)) return;
        if (element is FrameworkElement owner) owner.Unloaded -= OnUnloaded;
        var visual = ElementCompositionPreview.GetElementVisual(element);
        visual.StopAnimation("Opacity");
        visual.Opacity = (float)element.Opacity;
        if (active.Translates)
        {
            visual.StopAnimation("Translation");
            visual.Properties.InsertVector3("Translation", Vector3.Zero);
        }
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

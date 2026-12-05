using System.Numerics;
using System.Runtime.CompilerServices;
using Microsoft.UI.Composition;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Windows.UI.ViewManagement;

namespace StealthWorkspace.Services;

internal enum MotionCue { Fade, Inline, FromAbove, FromBelow, FromLeft, FromRight, Drawer, Page, TabStripItem, NewTab, NewTabSecondary }

internal static class UiMotion
{
    private const int FeedbackMilliseconds = 130;
    private const int StepMilliseconds = 210;
    private const int SurfaceMilliseconds = 260;
    private static class ReaderSettings
    {
        internal static readonly string Json = System.Text.Json.JsonSerializer.Serialize(new
        {
            step = StepMilliseconds, dismiss = FeedbackMilliseconds,
            enterEase = "cubic-bezier(0.1,0.9,0.2,1)", exitEase = "cubic-bezier(0.7,0,1,0.5)"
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

    private static Vector3 Offset(MotionCue cue) => cue switch
    {
        MotionCue.Inline => new(0, 6, 0),
        MotionCue.Page => new(0, 12, 0),
        MotionCue.FromAbove => new(0, -12, 0),
        MotionCue.FromBelow => new(0, 12, 0),
        MotionCue.FromLeft => new(-20, 0, 0),
        MotionCue.FromRight => new(20, 0, 0),
        MotionCue.Drawer => new(28, 0, 0),
        MotionCue.TabStripItem => new(-12, 0, 0),
        MotionCue.NewTab => new(0, 12, 0),
        MotionCue.NewTabSecondary => new(0, 16, 0),
        _ => Vector3.Zero
    };

    private sealed class MotionResources(Compositor compositor)
    {
        private readonly CubicBezierEasingFunction _fluentDecelerate = compositor.CreateCubicBezierEasingFunction(new(0.1f, 0.9f), new(0.2f, 1.0f));
        private readonly CubicBezierEasingFunction _fluentAccelerate = compositor.CreateCubicBezierEasingFunction(new(0.7f, 0.0f), new(1.0f, 0.5f));
        private readonly Dictionary<(int, int, bool), ScalarKeyFrameAnimation> _fades = new();
        private readonly Dictionary<(MotionCue, bool), Vector3KeyFrameAnimation> _slides = new();

        internal void Start(Visual visual, MotionCue cue, bool exiting, bool translates)
        {
            int delayMs = cue == MotionCue.NewTabSecondary && !exiting ? 35 : 0;
            int fadeMs = cue switch
            {
                MotionCue.Fade => exiting ? FeedbackMilliseconds : 160,
                MotionCue.Inline => exiting ? FeedbackMilliseconds : 140,
                MotionCue.Page => exiting ? FeedbackMilliseconds : 180,
                MotionCue.Drawer => exiting ? 150 : 180,
                MotionCue.TabStripItem => 160,
                MotionCue.NewTab => 180,
                MotionCue.NewTabSecondary => 200,
                _ => exiting ? FeedbackMilliseconds : 160
            };
            int slideMs = cue switch
            {
                MotionCue.Inline => exiting ? FeedbackMilliseconds : 190,
                MotionCue.Page => exiting ? FeedbackMilliseconds : 240,
                MotionCue.Drawer => exiting ? 160 : SurfaceMilliseconds,
                MotionCue.FromLeft or MotionCue.FromRight => exiting ? FeedbackMilliseconds : 220,
                MotionCue.FromAbove or MotionCue.FromBelow => exiting ? FeedbackMilliseconds : StepMilliseconds,
                MotionCue.TabStripItem => 200,
                MotionCue.NewTab => 240,
                MotionCue.NewTabSecondary => 260,
                _ => fadeMs
            };
            var easing = exiting ? _fluentAccelerate : _fluentDecelerate;
            var fadeKey = (fadeMs, delayMs, exiting);
            if (!_fades.TryGetValue(fadeKey, out var fade))
            {
                fade = compositor.CreateScalarKeyFrameAnimation();
                fade.Duration = TimeSpan.FromMilliseconds(fadeMs);
                if (delayMs > 0)
                {
                    fade.DelayTime = TimeSpan.FromMilliseconds(delayMs);
                    fade.DelayBehavior = AnimationDelayBehavior.SetInitialValueBeforeDelay;
                    fade.InsertKeyFrame(0, 0);
                }
                else
                {
                    fade.InsertExpressionKeyFrame(0, "this.StartingValue");
                }
                fade.InsertKeyFrame(1, exiting ? 0 : 1, easing);
                _fades.Add(fadeKey, fade);
            }
            visual.StartAnimation("Opacity", fade);
            if (!translates) return;
            if (!_slides.TryGetValue((cue, exiting), out var slide))
            {
                slide = compositor.CreateVector3KeyFrameAnimation();
                slide.Duration = TimeSpan.FromMilliseconds(slideMs);
                if (delayMs > 0)
                {
                    slide.DelayTime = TimeSpan.FromMilliseconds(delayMs);
                    slide.DelayBehavior = AnimationDelayBehavior.SetInitialValueBeforeDelay;
                    slide.InsertKeyFrame(0, Offset(cue));
                }
                else
                {
                    slide.InsertExpressionKeyFrame(0, "this.StartingValue");
                }
                slide.InsertKeyFrame(1, exiting ? Offset(cue) * .7f : Vector3.Zero, easing);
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
        bool translates = Offset(cue) != Vector3.Zero || previous?.Translates == true;
        var visual = ElementCompositionPreview.GetElementVisual(element);
        if (translates) ElementCompositionPreview.SetIsTranslationEnabled(element, true);
        if (previous == null && !exiting)
        {
            visual.Opacity = cue == MotionCue.Inline ? .15f : 0;
            if (translates) visual.Properties.InsertVector3("Translation", Offset(cue));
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

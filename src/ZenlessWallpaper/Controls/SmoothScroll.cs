using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Animation;

namespace ZenlessWallpaper.Controls;

/// <summary>
/// Animates a ScrollViewer's offset so wheel input glides instead of jumping.
/// Every wheel notch advances a fixed number of pixels, so N notches move N times
/// that distance regardless of how quickly they arrive.
/// </summary>
public static class SmoothScroll
{
    private const double DurationMilliseconds = 180.0;

    /// <summary>Pixels scrolled per wheel notch (MouseWheelEventArgs.Delta of 120).</summary>
    private const double StepPixelsPerNotch = 60.0;

    /// <summary>The wheel delta that represents one notch.</summary>
    private const double NotchDelta = 120.0;

    /// <summary>After this much idle time the pending destination is re-synced to the rendered offset.</summary>
    private const double IdleResetMilliseconds = 300.0;

    public static readonly DependencyProperty IsEnabledProperty = DependencyProperty.RegisterAttached(
        "IsEnabled",
        typeof(bool),
        typeof(SmoothScroll),
        new PropertyMetadata(false, OnIsEnabledChanged));

    private static readonly DependencyProperty AnimatedOffsetProperty = DependencyProperty.RegisterAttached(
        "AnimatedOffset",
        typeof(double),
        typeof(SmoothScroll),
        new PropertyMetadata(0.0, OnAnimatedOffsetChanged));

    private static readonly DependencyProperty AnimatedHorizontalOffsetProperty = DependencyProperty.RegisterAttached(
        "AnimatedHorizontalOffset",
        typeof(double),
        typeof(SmoothScroll),
        new PropertyMetadata(0.0, OnAnimatedHorizontalOffsetChanged));

    private static readonly ConditionalWeakTable<ScrollViewer, ScrollState> States = new();

    public static bool GetIsEnabled(DependencyObject element) => (bool)element.GetValue(IsEnabledProperty);

    public static void SetIsEnabled(DependencyObject element, bool value) => element.SetValue(IsEnabledProperty, value);

    /// <summary>Glides the viewer by <paramref name="delta"/> (positive scrolls down).</summary>
    public static void ScrollBy(ScrollViewer viewer, double delta)
    {
        var state = States.GetOrCreateValue(viewer);
        var now = DateTime.UtcNow;

        if ((now - state.LastVerticalUtc).TotalMilliseconds > IdleResetMilliseconds)
        {
            state.PendingVertical = viewer.VerticalOffset;
        }

        state.PendingVertical = Math.Clamp(
            state.PendingVertical + (delta / NotchDelta * StepPixelsPerNotch),
            0.0,
            viewer.ScrollableHeight);
        state.LastVerticalUtc = now;

        viewer.BeginAnimation(
            AnimatedOffsetProperty,
            new DoubleAnimation(viewer.VerticalOffset, state.PendingVertical, TimeSpan.FromMilliseconds(DurationMilliseconds))
            {
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut },
                FillBehavior = FillBehavior.HoldEnd,
            });
    }

    /// <summary>Glides the viewer horizontally by <paramref name="delta"/> (positive scrolls right).</summary>
    public static void ScrollByHorizontal(ScrollViewer viewer, double delta)
    {
        var state = States.GetOrCreateValue(viewer);
        var now = DateTime.UtcNow;

        if ((now - state.LastHorizontalUtc).TotalMilliseconds > IdleResetMilliseconds)
        {
            state.PendingHorizontal = viewer.HorizontalOffset;
        }

        state.PendingHorizontal = Math.Clamp(
            state.PendingHorizontal + (delta / NotchDelta * StepPixelsPerNotch),
            0.0,
            viewer.ScrollableWidth);
        state.LastHorizontalUtc = now;

        viewer.BeginAnimation(
            AnimatedHorizontalOffsetProperty,
            new DoubleAnimation(viewer.HorizontalOffset, state.PendingHorizontal, TimeSpan.FromMilliseconds(DurationMilliseconds))
            {
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut },
                FillBehavior = FillBehavior.HoldEnd,
            });
    }

    /// <summary>
    /// Cancels any in-flight glide and leaves the viewer where it is rendered.
    /// Called when a dropdown closes so a hidden popup cannot keep animating.
    /// </summary>
    public static void Stop(ScrollViewer viewer)
    {
        // Pin the base value to the rendered offset first: clearing a HoldEnd
        // animation otherwise reverts the attached property to its default 0.0
        // and yanks the viewer back to the top.
        viewer.SetValue(AnimatedOffsetProperty, viewer.VerticalOffset);
        viewer.SetValue(AnimatedHorizontalOffsetProperty, viewer.HorizontalOffset);
        viewer.BeginAnimation(AnimatedOffsetProperty, null);
        viewer.BeginAnimation(AnimatedHorizontalOffsetProperty, null);

        if (States.TryGetValue(viewer, out var state))
        {
            state.PendingVertical = viewer.VerticalOffset;
            state.PendingHorizontal = viewer.HorizontalOffset;
        }
    }

    private static void OnIsEnabledChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not ScrollViewer viewer)
        {
            return;
        }

        if ((bool)e.NewValue)
        {
            viewer.PreviewMouseWheel += Viewer_PreviewMouseWheel;
        }
        else
        {
            viewer.PreviewMouseWheel -= Viewer_PreviewMouseWheel;
        }
    }

    private static void Viewer_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (sender is not ScrollViewer viewer)
        {
            return;
        }

        ScrollBy(viewer, -e.Delta);
        e.Handled = true;
    }

    private static void OnAnimatedOffsetChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is ScrollViewer viewer)
        {
            viewer.ScrollToVerticalOffset((double)e.NewValue);
        }
    }

    private static void OnAnimatedHorizontalOffsetChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is ScrollViewer viewer)
        {
            viewer.ScrollToHorizontalOffset((double)e.NewValue);
        }
    }

    private sealed class ScrollState
    {
        public double PendingVertical;
        public double PendingHorizontal;
        public DateTime LastVerticalUtc;
        public DateTime LastHorizontalUtc;
    }
}

using System.Windows;

namespace ZenlessWallpaper.Controls;

/// <summary>
/// Attached properties that tell a slanted segment control which edge of its
/// geometry is slanted: "Left", "Right" or "Both". It lives beside
/// <see cref="SlantedEdgeGeometry"/> so templates can build the same shape for
/// idle, hover and checked fills. Kept separate from FrameworkElement.Tag
/// because the layer segment radios already use Tag for their LayerRadioTag.
/// </summary>
public static class SegmentShape
{
    public static readonly DependencyProperty SideProperty = DependencyProperty.RegisterAttached(
        "Side",
        typeof(string),
        typeof(SegmentShape),
        new FrameworkPropertyMetadata("Right"));

    public static string GetSide(DependencyObject element)
    {
        ArgumentNullException.ThrowIfNull(element);
        return (string)element.GetValue(SideProperty);
    }

    public static void SetSide(DependencyObject element, string value)
    {
        ArgumentNullException.ThrowIfNull(element);
        element.SetValue(SideProperty, value);
    }

    /// <summary>
    /// Outer margin applied to the inner (track-height) box inside a segment
    /// control. The control itself spans the full shell height so its press
    /// effect can paint over the grey border; this margin pulls the checkerboard
    /// track back to the 22px inner height and lines its slanted seams up with
    /// the shell geometry.
    /// </summary>
    public static readonly DependencyProperty InnerMarginProperty = DependencyProperty.RegisterAttached(
        "InnerMargin",
        typeof(Thickness),
        typeof(SegmentShape),
        new FrameworkPropertyMetadata(new Thickness(0)));

    public static Thickness GetInnerMargin(DependencyObject element)
    {
        ArgumentNullException.ThrowIfNull(element);
        return (Thickness)element.GetValue(InnerMarginProperty);
    }

    public static void SetInnerMargin(DependencyObject element, Thickness value)
    {
        ArgumentNullException.ThrowIfNull(element);
        element.SetValue(InnerMarginProperty, value);
    }
}

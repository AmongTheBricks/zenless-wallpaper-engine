using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace ZenlessWallpaper.Settings;

/// <summary>
/// Shows an element only while a ScrollViewer still has content below the current
/// viewport, replacing ComputedVerticalScrollBarVisibility so the overflow cue keeps
/// working when the scrollbar itself is hidden. Expects (VerticalOffset, ScrollableHeight).
/// </summary>
public sealed class ScrollHasMoreBelowConverter : IMultiValueConverter
{
    /// <summary>Sub-pixel slack so rounding at either end does not flicker the cue.</summary>
    private const double Epsilon = 0.5;

    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        if (values.Length < 2
            || values[0] is not double verticalOffset
            || values[1] is not double scrollableHeight)
        {
            return Visibility.Collapsed;
        }

        var hasMoreBelow = double.IsFinite(scrollableHeight)
            && double.IsFinite(verticalOffset)
            && scrollableHeight > Epsilon
            && verticalOffset < scrollableHeight - Epsilon;

        return hasMoreBelow ? Visibility.Visible : Visibility.Collapsed;
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture)
    {
        throw new NotSupportedException();
    }
}

using System.Globalization;
using System.Windows.Data;

namespace ZenlessWallpaper.Settings;

/// <summary>
/// Converts a height to its half, for the X/Y radius of a capsule-shaped
/// Rect element whose stroke straddles the edge.
/// </summary>
public sealed class HalfHeightConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        return value is double height && height > 0 ? height / 2.0 : 0.0;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        throw new NotSupportedException();
    }
}

using System.Globalization;
using System.Windows.Data;

namespace ZenlessWallpaper.Settings;

/// <summary>
/// Converts a height to the horizontal run of the count-pill divider slant, so the
/// diagonal between the completed and total character counts matches a 20° angle
/// from vertical at any height.
/// NOTE: the slanted buttons use a separate 30° constant in Controls/SlantedEdgeGeometry.cs.
/// </summary>
public sealed class SlantRunConverter : IValueConverter
{
    private const double SlantAngleDegrees = 20.0;

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is double height && height > 0)
        {
            return height * Math.Tan(SlantAngleDegrees * Math.PI / 180.0);
        }

        return 0.0;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        throw new NotSupportedException();
    }
}

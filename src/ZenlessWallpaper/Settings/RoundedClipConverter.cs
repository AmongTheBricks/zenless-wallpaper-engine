using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;

namespace ZenlessWallpaper.Settings;

/// <summary>
/// Builds a rounded-rectangle clip from (width, height) so a borderless window's
/// content is clipped to its rounded chrome. The radius comes from ConverterParameter.
/// </summary>
public sealed class RoundedClipConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        if (values.Length < 2
            || values[0] is not double width
            || values[1] is not double height
            || double.IsNaN(width) || double.IsNaN(height)
            || width <= 0 || height <= 0)
        {
            return null!;
        }

        var radius = 8.0;
        if (parameter is string text
            && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
            && parsed >= 0)
        {
            radius = parsed;
        }

        var geometry = new RectangleGeometry(new Rect(0, 0, width, height), radius, radius);
        geometry.Freeze();
        return geometry;
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture)
    {
        throw new NotSupportedException();
    }
}

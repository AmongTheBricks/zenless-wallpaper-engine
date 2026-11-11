using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace ZenlessWallpaper.Settings;

public sealed class PillRadiusConverter : IValueConverter
{
    /// <summary>True to round only the right corners (top-right, bottom-right).</summary>
    public bool RightOnly { get; set; }

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is double height && height > 0)
        {
            var radius = Math.Max(0.0, height / 2.0);
            return RightOnly ? new CornerRadius(0, radius, radius, 0) : new CornerRadius(radius);
        }

        return new CornerRadius(0);
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        throw new NotSupportedException();
    }
}

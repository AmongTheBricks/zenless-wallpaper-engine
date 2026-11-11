using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace ZenlessWallpaper.Settings;

public sealed class SlantOverlapConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is double height && height > 0)
        {
            var slant = height * Math.Tan(30.0 * Math.PI / 180.0);
            return new Thickness(8 - slant, 0, 0, 0);
        }

        return new Thickness(0);
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        throw new NotSupportedException();
    }
}

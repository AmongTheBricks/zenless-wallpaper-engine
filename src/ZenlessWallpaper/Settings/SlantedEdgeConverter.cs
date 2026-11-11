using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using ZenlessWallpaper.Controls;

namespace ZenlessWallpaper.Settings;

public sealed class SlantedEdgeConverter : IMultiValueConverter
{
    public double Inset { get; set; }

    public double OriginalInset { get; set; }

    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        if (values.Length < 3
            || values[0] is not double width
            || values[1] is not double height
            || double.IsNaN(width) || double.IsNaN(height)
            || width <= 0 || height <= 0)
        {
            return Geometry.Empty;
        }

        var side = values[2] as string ?? "Right";
        return SlantedEdgeGeometry.Create(width, height, side, Math.Max(0.0, Inset), OriginalInset);
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture)
    {
        throw new NotSupportedException();
    }
}

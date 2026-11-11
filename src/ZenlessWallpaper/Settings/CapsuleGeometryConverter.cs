using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;

namespace ZenlessWallpaper.Settings;

/// <summary>
/// Builds a capsule outline (radius = height / 2) sized to the supplied width
/// and height, used by the press pulse so its centred stroke expands outward.
/// </summary>
public sealed class CapsuleGeometryConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        if (values.Length < 2
            || values[0] is not double width
            || values[1] is not double height
            || double.IsNaN(width) || double.IsNaN(height)
            || width <= 0 || height <= 0)
        {
            return Geometry.Empty;
        }

        var radius = Math.Min(height / 2.0, width / 2.0);

        var figure = new PathFigure
        {
            StartPoint = new Point(radius, 0),
            IsClosed = true,
            IsFilled = true,
        };
        figure.Segments.Add(new LineSegment(new Point(width - radius, 0), true));
        figure.Segments.Add(new ArcSegment(
            new Point(width, radius), new Size(radius, radius), 0, false, SweepDirection.Clockwise, true));
        figure.Segments.Add(new LineSegment(new Point(width, height - radius), true));
        figure.Segments.Add(new ArcSegment(
            new Point(width - radius, height), new Size(radius, radius), 0, false, SweepDirection.Clockwise, true));
        figure.Segments.Add(new LineSegment(new Point(radius, height), true));
        figure.Segments.Add(new ArcSegment(
            new Point(0, height - radius), new Size(radius, radius), 0, false, SweepDirection.Clockwise, true));
        figure.Segments.Add(new LineSegment(new Point(0, radius), true));
        figure.Segments.Add(new ArcSegment(
            new Point(radius, 0), new Size(radius, radius), 0, false, SweepDirection.Clockwise, true));

        var geometry = new PathGeometry(new[] { figure });
        geometry.Freeze();
        return geometry;
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture)
    {
        throw new NotSupportedException();
    }
}

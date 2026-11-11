using System.Windows;
using System.Windows.Media;

namespace ZenlessWallpaper.Controls;

public static class SlantedEdgeGeometry
{
    public static Geometry Create(
        double width,
        double height,
        string? side,
        double inset,
        double originalInset)
    {
        if (double.IsNaN(width) || double.IsNaN(height)
            || double.IsInfinity(width) || double.IsInfinity(height)
            || width <= 0 || height <= 0)
        {
            return Geometry.Empty;
        }

        inset = Math.Max(0.0, inset);

        var slant = Math.Min(height * Math.Tan(30.0 * Math.PI / 180.0), width);
        var top = inset;
        var bottom = height - inset;

        var points = new List<Point>(4);

        if (string.Equals(side, "Left", StringComparison.OrdinalIgnoreCase))
        {
            // Slanted left edge from P0 top-left to P3 bottom-left. Inward normal:
            // (height, -slant) / hypotenuse.
            var hypotenuse = Math.Sqrt((height * height) + (slant * slant));
            var qx = (height / hypotenuse) * inset;
            var qy = (-slant / hypotenuse) * inset;
            var topT = (top - qy) / height;
            var bottomT = (bottom - qy) / height;
            var topLeftX = qx + (topT * slant);
            var bottomLeftX = qx + (bottomT * slant);

            points.Add(new Point(topLeftX, top));
            points.Add(new Point(width - inset, top));
            points.Add(new Point(width - inset, bottom));
            points.Add(new Point(bottomLeftX, bottom));
        }
        else if (string.Equals(side, "Both", StringComparison.OrdinalIgnoreCase))
        {
            // Left edge runs (0,0)->(slant,height) with inward normal (height,-slant)/hyp;
            // right edge runs (width-slant,0)->(width,height) with inward normal (-height,slant)/hyp.
            var hypotenuse = Math.Sqrt((height * height) + (slant * slant));

            var leftNx = (height / hypotenuse) * inset;
            var leftNy = (-slant / hypotenuse) * inset;
            var leftTopT = (top - leftNy) / height;
            var leftBottomT = (bottom - leftNy) / height;
            var leftTopX = leftNx + (leftTopT * slant);
            var leftBottomX = leftNx + (leftBottomT * slant);

            var rightNx = (width - slant) + ((-height / hypotenuse) * inset);
            var rightNy = (slant / hypotenuse) * inset;
            var rightTopT = (top - rightNy) / height;
            var rightBottomT = (bottom - rightNy) / height;
            var rightTopX = rightNx + (rightTopT * slant);
            var rightBottomX = rightNx + (rightBottomT * slant);

            points.Add(new Point(leftTopX, top));
            points.Add(new Point(rightTopX, top));
            points.Add(new Point(rightBottomX, bottom));
            points.Add(new Point(leftBottomX, bottom));
        }
        else
        {
            // Slanted right edge from P1 top-right to P2 bottom-right. Inward normal:
            // (-height, slant) / hypotenuse.
            var hypotenuse = Math.Sqrt((height * height) + (slant * slant));
            var qx = (width - slant) + ((-height / hypotenuse) * inset);
            var qy = (slant / hypotenuse) * inset;
            var topT = (top - qy) / height;
            var bottomT = (bottom - qy) / height;
            var topRightX = qx + (topT * slant);
            var bottomRightX = qx + (bottomT * slant);

            points.Add(new Point(inset, top));
            points.Add(new Point(topRightX, top));
            points.Add(new Point(bottomRightX, bottom));
            points.Add(new Point(inset, bottom));
        }

        var basePillRadius = Math.Max(0.0, (height / 2.0) - originalInset);
        var adjustment = originalInset - inset;

        double[] radii;
        if (string.Equals(side, "Left", StringComparison.OrdinalIgnoreCase))
        {
            radii = new[]
            {
                6.0 + adjustment,
                basePillRadius + adjustment,
                basePillRadius + adjustment,
                12.0 + adjustment,
            };
        }
        else if (string.Equals(side, "Both", StringComparison.OrdinalIgnoreCase))
        {
            radii = new[]
            {
                6.0 + adjustment,
                12.0 + adjustment,
                6.0 + adjustment,
                12.0 + adjustment,
            };
        }
        else
        {
            radii = new[]
            {
                basePillRadius + adjustment,
                12.0 + adjustment,
                6.0 + adjustment,
                basePillRadius + adjustment,
            };
        }

        for (var i = 0; i < radii.Length; i++)
        {
            radii[i] = Math.Max(0.0, radii[i]);
        }

        return CreateRoundedPolygon(points, radii);
    }

    private static Geometry CreateRoundedPolygon(IReadOnlyList<Point> points, IReadOnlyList<double> radii)
    {
        if (points.Count < 3 || radii.Count != points.Count)
        {
            return Geometry.Empty;
        }

        var count = points.Count;
        var entries = new Point[count];
        var exits = new Point[count];
        var cornerRadii = new double[count];

        for (var i = 0; i < count; i++)
        {
            var previous = points[(i - 1 + count) % count];
            var current = points[i];
            var next = points[(i + 1) % count];

            var toPrevious = previous - current;
            var previousEdge = toPrevious.Length;
            toPrevious.Normalize();

            var toNext = next - current;
            var nextEdge = toNext.Length;
            toNext.Normalize();

            var dot = Math.Clamp(
                toPrevious.X * toNext.X + toPrevious.Y * toNext.Y,
                -1.0,
                1.0);
            var halfTan = Math.Max(Math.Tan(Math.Acos(dot) / 2.0), 1e-6);
            var maxTangent = Math.Min(previousEdge, nextEdge) / 2.0;

            var tangent = Math.Min(radii[i] / halfTan, maxTangent);
            var radius = tangent * halfTan;

            if (radius > maxTangent)
            {
                radius = maxTangent;
                tangent = radius / halfTan;
            }

            cornerRadii[i] = radius;
            entries[i] = current + toPrevious * tangent;
            exits[i] = current + toNext * tangent;
        }

        var figure = new PathFigure
        {
            StartPoint = entries[0],
            IsClosed = true,
            IsFilled = true,
        };

        for (var i = 0; i < count; i++)
        {
            figure.Segments.Add(new ArcSegment(
                exits[i],
                new Size(cornerRadii[i], cornerRadii[i]),
                0,
                false,
                SweepDirection.Clockwise,
                true));

            figure.Segments.Add(new LineSegment(entries[(i + 1) % count], true));
        }

        var geometry = new PathGeometry();
        geometry.Figures.Add(figure);
        geometry.Freeze();
        return geometry;
    }
}

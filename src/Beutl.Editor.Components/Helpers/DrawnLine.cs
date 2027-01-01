using Avalonia;

namespace Beutl.Editor.Components.Helpers;

// A line as the points it is drawn through, which the pointer can be on.
internal static class DrawnLine
{
    // The place on the line that is nearest to a point: Progress of the way from the point at Index to the one after it.
    public readonly record struct Place(int Index, double Progress, Point Point, double Distance);

    public static Place FindNearest(IReadOnlyList<Point> line, Point point)
    {
        var nearest = new Place(0, 0, default, double.PositiveInfinity);
        for (int i = 0; i + 1 < line.Count; i++)
        {
            Vector part = line[i + 1] - line[i];
            double length = part.SquaredLength;
            double progress = length > 0 ? Math.Clamp(Vector.Dot(point - line[i], part) / length, 0, 1) : 0;
            Point place = line[i] + (part * progress);
            double distance = Point.Distance(place, point);
            if (distance < nearest.Distance) nearest = new Place(i, progress, place, distance);
        }

        return nearest;
    }

    // How much of the line is in an area.
    public static double MeasureInside(IReadOnlyList<Point> line, Rect area)
    {
        double inside = 0;
        for (int i = 0; i + 1 < line.Count; i++)
        {
            Point start = line[i];
            Vector part = line[i + 1] - start;
            double from = 0, to = 1;
            if (Clip(-part.X, start.X - area.X) && Clip(part.X, area.Right - start.X)
                && Clip(-part.Y, start.Y - area.Y) && Clip(part.Y, area.Bottom - start.Y))
            {
                inside += part.Length * (to - from);
            }

            bool Clip(double direction, double distance)
            {
                if (direction == 0) return distance >= 0;

                if (direction < 0) from = Math.Max(from, distance / direction);
                else to = Math.Min(to, distance / direction);
                return from < to;
            }
        }

        return inside;
    }
}

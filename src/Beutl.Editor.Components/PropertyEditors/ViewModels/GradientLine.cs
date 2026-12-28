using Beutl.Graphics;

namespace Beutl.Editor.Components.PropertyEditors.ViewModels;

// The line of a linear gradient as an angle in degrees: to the right at 0 and down at 90, as it lies on an object of a given
// size.
internal static class GradientLine
{
    // From 0 to below 360.
    public static float GetAngle(RelativePoint start, RelativePoint end, Size size)
    {
        float turns = TurnsOf(end.ToPixels(size) - start.ToPixels(size));
        return MathF.Round((turns < 0 ? turns + 1 : turns) * 360, 2) % 360;
    }

    // Turns the line around its middle, so that it covers as much of the object as before: one that reaches from edge to edge
    // still does when it is turned by 90 degrees, however much wider than high the object is.
    public static (RelativePoint Start, RelativePoint End) Turn(RelativePoint start, RelativePoint end, Size size, float angle)
    {
        Point from = start.ToPixels(size);
        Vector line = end.ToPixels(size) - from;
        Vector direction = DirectionOf(angle / 360);
        float covered = line.IsDefault ? 1 : line.Length / Reach(DirectionOf(TurnsOf(line)), size);
        Vector half = direction * (covered * Reach(direction, size) / 2);
        Point middle = from + (line / 2);
        return (ToRelative(middle - half, start.Unit, size), ToRelative(middle + half, end.Unit, size));
    }

    // Puts end in the nearest of the eight directions from start that are 45 degrees apart, when it is less than tolerance beside
    // it, in radians. It stays as far from start as it is.
    public static Point? Straighten(Point start, Point end, float tolerance)
    {
        Vector line = end - start;
        float turns = TurnsOf(line);
        float nearest = MathF.Round(turns * 8) / 8;
        return line.IsDefault || MathF.Abs(turns - nearest) * MathF.Tau > tolerance ? null : start + (DirectionOf(nearest) * line.Length);
    }

    public static float TurnsOf(Vector line) => line.IsDefault ? 0 : float.Atan2Pi(line.Y, line.X) / 2;

    // Exact for the quarters.
    public static Vector DirectionOf(float turns)
    {
        (float sin, float cos) = float.SinCosPi(turns * 2);
        return new Vector(cos, sin);
    }

    // How long the line in this direction is that gives the corners of the object the colors at its ends.
    private static float Reach(Vector direction, Size size) => MathF.Abs(direction.X * size.Width) + MathF.Abs(direction.Y * size.Height);

    public static RelativePoint ToRelative(Point point, RelativeUnit unit, Size size)
        => unit == RelativeUnit.Absolute
            ? new RelativePoint(point, unit)
            : new RelativePoint(Tidy(point.X / size.Width), Tidy(point.Y / size.Height), unit);

    // To a thousandth of a percent, as the numbers are read by people.
    private static float Tidy(float value) => MathF.Round(value, 5);
}

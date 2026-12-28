using Beutl.Graphics;

namespace Beutl.Editor.Services;

// Where an object that is dragged over the frame stops: with its center on the middle of the frame or on the center of another
// object, or with a side on an edge of the frame.
internal sealed class PlacementSnap
{
    private readonly Stop[] _horizontal;
    private readonly Stop[] _vertical;

    // How far the object has moved when it stops, and the line that it is on then.
    private readonly record struct Stop(float Movement, float Line);

    // The center and the box are where the object is before the drag. All of it is in the pixels of the frame.
    public PlacementSnap(Point center, Rect box, Size frame, IReadOnlyCollection<Point> others)
    {
        _horizontal = CreateStops(center.X, box.Left, box.Right, frame.Width, others.Select(other => other.X));
        _vertical = CreateStops(center.Y, box.Top, box.Bottom, frame.Height, others.Select(other => other.Y));
    }

    // The movement that puts the center in the middle of the frame.
    public PlacementSnapResult ToMiddle
        => new(new Vector(_horizontal[0].Movement, _vertical[0].Movement), _horizontal[0].Line, _vertical[0].Line);

    public PlacementSnapResult Apply(Vector movement, float distance)
    {
        Stop? x = FindNearest(_horizontal, movement.X, distance);
        Stop? y = FindNearest(_vertical, movement.Y, distance);
        return new PlacementSnapResult(
            new Vector(x?.Movement ?? movement.X, y?.Movement ?? movement.Y), x?.Line, y?.Line);
    }

    private static Stop[] CreateStops(float center, float start, float end, float length, IEnumerable<float> others)
        =>
        [
            new(length / 2 - center, length / 2),
            new(-start, 0),
            new(length - end, length),
            .. others.Select(other => new Stop(other - center, other)),
        ];

    // Of two that are as near, the first one listed.
    private static Stop? FindNearest(Stop[] stops, float movement, float distance)
    {
        Stop? nearest = null;
        foreach (Stop stop in stops)
        {
            float gap = MathF.Abs(stop.Movement - movement);
            if (gap < distance)
            {
                nearest = stop;
                distance = gap;
            }
        }

        return nearest;
    }
}

// The movement after it has been drawn to a stop, and the upright and the level line that the object is on, if any.
internal readonly record struct PlacementSnapResult(Vector Movement, float? X, float? Y);

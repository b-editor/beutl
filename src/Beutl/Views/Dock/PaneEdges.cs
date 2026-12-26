using Avalonia;
using Beutl.Controls;

namespace Beutl.Views.Dock;

// The four edges of a pane on their way to where the layout puts it. Panes that share an edge go on sharing it on every
// frame, whichever way the panes around them change: edges that set off together have gone the same share of their ways
// (see MotionSpring).
internal struct PaneEdges
{
    private MotionSpring _left;
    private MotionSpring _top;
    private MotionSpring _right;
    private MotionSpring _bottom;

    // Where the edges are, before they are rounded.
    public readonly Rect Rect =>
        new(_left.Value, _top.Value, Math.Max(0, _right.Value - _left.Value), Math.Max(0, _bottom.Value - _top.Value));

    public static PaneEdges At(Rect rect)
    {
        var edges = new PaneEdges();
        edges._left.Set(rect.Left);
        edges._top.Set(rect.Top);
        edges._right.Set(rect.Right);
        edges._bottom.Set(rect.Bottom);
        return edges;
    }

    // Those around both of two panes.
    public static PaneEdges Around(PaneEdges one, PaneEdges other) =>
        new()
        {
            _left = other._left.Value < one._left.Value ? other._left : one._left,
            _top = other._top.Value < one._top.Value ? other._top : one._top,
            _right = other._right.Value > one._right.Value ? other._right : one._right,
            _bottom = other._bottom.Value > one._bottom.Value ? other._bottom : one._bottom,
        };

    // Those of a pane that has no room yet, at the end of the one before it or at the start of the one after it. It goes
    // along with that edge.
    public static PaneEdges On(PaneEdges beside, bool isAfter, bool isSideways)
    {
        PaneEdges edges = beside;
        if (isSideways)
            edges._left = edges._right = isAfter ? beside._right : beside._left;
        else
            edges._top = edges._bottom = isAfter ? beside._bottom : beside._top;
        return edges;
    }

    // The part of the edge that a pane has of the split that opens on it: as much of its height, or its width, as the pane
    // has of the split's.
    public readonly PaneEdges Across(Rect pane, Rect split, bool isSideways)
    {
        PaneEdges edges = this;
        if (isSideways && split.Height > 0)
        {
            edges._top = Between(_top, _bottom, (pane.Top - split.Top) / split.Height);
            edges._bottom = Between(_top, _bottom, (pane.Bottom - split.Top) / split.Height);
        }
        else if (!isSideways && split.Width > 0)
        {
            edges._left = Between(_left, _right, (pane.Left - split.Left) / split.Width);
            edges._right = Between(_left, _right, (pane.Right - split.Left) / split.Width);
        }

        return edges;
    }

    public readonly bool IsAt(Rect rect) =>
        IsNear(_left.Value, rect.Left)
        && IsNear(_top.Value, rect.Top)
        && IsNear(_right.Value, rect.Right)
        && IsNear(_bottom.Value, rect.Bottom);

    // The dock around the pane is this many times as large now.
    public void Stretch(Vector factor)
    {
        Stretch(ref _left, factor.X);
        Stretch(ref _top, factor.Y);
        Stretch(ref _right, factor.X);
        Stretch(ref _bottom, factor.Y);
    }

    // Moves the edges on by the time since the last frame. Returns whether all of them have arrived.
    public bool Step(Rect goal, TimeSpan elapsed) =>
        _left.Step(goal.Left, elapsed)
        & _top.Step(goal.Top, elapsed)
        & _right.Step(goal.Right, elapsed)
        & _bottom.Step(goal.Bottom, elapsed);

    // The pane in whole device pixels. An edge that two panes share is rounded the same way in both.
    public readonly Rect ToPixels(double scale)
    {
        double left = Round(_left.Value, scale);
        double top = Round(_top.Value, scale);
        return new Rect(
            left,
            top,
            Math.Max(0, Round(_right.Value, scale) - left),
            Math.Max(0, Round(_bottom.Value, scale) - top)
        );
    }

    private static MotionSpring Between(MotionSpring one, MotionSpring other, double share)
    {
        var edge = new MotionSpring();
        edge.Set(
            one.Value + ((other.Value - one.Value) * share),
            one.Velocity + ((other.Velocity - one.Velocity) * share)
        );
        return edge;
    }

    private static void Stretch(ref MotionSpring edge, double factor) =>
        edge.Set(edge.Value * factor, edge.Velocity * factor);

    private static bool IsNear(double value, double goal) => Math.Abs(value - goal) < 0.01;

    // Two edges at one place can differ by a rounding error, which should not part them by a pixel.
    private static double Round(double value, double scale) =>
        Math.Round(Math.Round(value * scale, 3), MidpointRounding.AwayFromZero) / scale;
}

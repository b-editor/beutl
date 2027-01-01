using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Beutl.Controls;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Services;

namespace Beutl.Views;

// The way of the selected object over the frame: a line with a dot for each frame, whose gaps show how fast it goes, and a diamond for
// each keyframe. The points are those of the preview image, and the sizes stay the same at any zoom. It takes no pointer input itself:
// the player view hit-tests it.
internal sealed partial class MotionPathOverlay : Control
{
    // In pixels of the screen, which the drawing divides by the zoom.
    private const double KeyRadius = 6;
    private const double SmallKeyRadius = 4;
    private const double DotRadius = 2.3;
    private const double AxisLength = 9;
    // How much larger than a diamond the area is that a press takes.
    private const double KeyReach = 4;
    // How near the pointer is to the line that it is on.
    private const double LineReach = 6;
    // Dots closer than this become a second line, so some of them are left out.
    private const double DotDistance = 8;
    // With more keyframes than this the diamonds are smaller.
    private const int MaxLargeKeys = 12;

    private const double LockedOpacity = 0.42;

    // How many frames there can be from one dot to the next.
    private static readonly int[] s_dotSteps = [1, 2, 3, 5, 10, 15, 30, 60, 120, 300, 600];

    private static readonly IImmutableSolidColorBrush s_key = new ImmutableSolidColorBrush(Color.FromRgb(0xE8, 0xA3, 0x3D));
    private static readonly IImmutableSolidColorBrush s_keyEdge = new ImmutableSolidColorBrush(Color.FromRgb(0x1B, 0x12, 0x04));
    private static readonly IImmutableSolidColorBrush s_shade = new ImmutableSolidColorBrush(Color.FromArgb(0x73, 0, 0, 0));
    private static readonly IImmutableSolidColorBrush s_line = new ImmutableSolidColorBrush(Color.FromArgb(0xE6, 0xFF, 0xFF, 0xFF));

    private Content? _content;
    private IReadOnlyList<IReadOnlyList<Point>> _marks = [];

    static MotionPathOverlay()
    {
        AffectsRender<MotionPathOverlay>(ZoomProperty);
    }

    public MotionPathOverlay()
    {
        IsHitTestVisible = false;
    }

    // The preview's zoom.
    [GeneratedStyledProperty(DefaultValue = 1.0)]
    public partial double Zoom { get; set; }

    // A diamond. The directions are where X and Y take the object, as long as one pixel.
    internal sealed record Key(MotionPathKey Model, Point Position, Vector XDirection, Vector YDirection, bool IsCurrent)
    {
        // One of X and Y alone, whose name is then Axis.
        public string? Axis => Model.X is null ? "Y" : Model.Y is null ? "X" : null;
    }

    // FrameStep is how many frames are from one of Frames to the next.
    internal sealed record Content(
        IReadOnlyList<Point> Line, IReadOnlyList<Point> Frames, int FrameStep, IReadOnlyList<Key> Keys, bool CanEdit);

    internal Content? Shown => _content;

    public void Show(Content? content)
    {
        if (_content is null && content is null) return;

        _content = content;
        HdrOverlay.InvalidateVisual(this);
    }

    // The parts of the line that a choice of an easing would change.
    internal IReadOnlyList<IReadOnlyList<Point>> Marks
    {
        get => _marks;
        set
        {
            if (_marks.Count == 0 && value.Count == 0) return;

            _marks = value;
            HdrOverlay.InvalidateVisual(this);
        }
    }

    // Where the line is under the point, or null beside it.
    internal DrawnLine.Place? HitTestLine(Point point)
        => _content is { Line.Count: > 1 } content && DrawnLine.FindNearest(content.Line, point) is var place && place.Distance <= LineReach / Zoom
            ? place
            : null;

    // The diamond under the point, the one of the current time first where several are in one place.
    internal Key? HitTest(Point point)
    {
        if (_content is not { } content) return null;

        double reach = (GetRadius(content) + KeyReach) / Zoom;
        return content.Keys
            .Select(key => (Key: key, Distance: Point.Distance(key.Position, point)))
            .Where(item => item.Distance <= reach)
            .OrderBy(item => item.Key.IsCurrent ? 0 : 1)
            .ThenBy(item => item.Distance)
            .FirstOrDefault().Key;
    }

    // Every how many of the points of the frames there is a dot.
    internal int FindDotStep(Content content)
    {
        double length = 0;
        for (int i = 1; i < content.Frames.Count; i++)
            length += Point.Distance(content.Frames[i - 1], content.Frames[i]) * Zoom;
        double distance = length / Math.Max(1, content.Frames.Count - 1);
        return s_dotSteps.FirstOrDefault(step => distance * step >= DotDistance, s_dotSteps[^1]);
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (_content is not { Line.Count: > 0 } content) return;

        using (context.PushOpacity(content.CanEdit ? 1 : LockedOpacity))
        {
            var line = new PolylineGeometry(content.Line, isFilled: false);
            context.DrawGeometry(null, new ImmutablePen(s_shade, 3.5 / Zoom, lineJoin: PenLineJoin.Round), line);
            context.DrawGeometry(null, new ImmutablePen(s_line, 1.4 / Zoom, lineJoin: PenLineJoin.Round), line);
            foreach (IReadOnlyList<Point> mark in Marks)
            {
                var marked = new PolylineGeometry(mark, isFilled: false);
                context.DrawGeometry(null, new ImmutablePen(s_shade, 5.5 / Zoom, lineJoin: PenLineJoin.Round), marked);
                context.DrawGeometry(null, new ImmutablePen(s_key, 3.2 / Zoom, lineJoin: PenLineJoin.Round), marked);
            }

            int step = FindDotStep(content);
            var edge = new ImmutablePen(s_shade, 0.7 / Zoom);
            for (int i = 0; i < content.Frames.Count; i += step)
                context.DrawEllipse(Brushes.White, edge, content.Frames[i], DotRadius / Zoom, DotRadius / Zoom);

            double radius = GetRadius(content) / Zoom;
            foreach (Key key in content.Keys.OrderBy(key => key.IsCurrent)) DrawKey(context, key, radius);
        }
    }

    // One with X or Y alone is hollow, between two short lines in the direction that it has.
    private void DrawKey(DrawingContext context, Key key, double radius)
    {
        StreamGeometry diamond = CreateDiamond(key.Position, radius);
        if (key.Axis is { } axis)
        {
            Vector direction = axis == "X" ? key.XDirection : key.YDirection;
            foreach (int side in new[] { -1, 1 })
            {
                Point from = key.Position + (direction * (side * radius));
                Point to = from + (direction * (side * AxisLength / Zoom));
                context.DrawLine(new ImmutablePen(s_shade, 4 / Zoom), from, to);
                context.DrawLine(new ImmutablePen(s_key, 2 / Zoom), from, to);
            }

            context.DrawGeometry(key.IsCurrent ? Brushes.White : s_keyEdge, new ImmutablePen(s_key, 2 / Zoom), diamond);
            return;
        }

        context.DrawGeometry(
            key.IsCurrent ? Brushes.White : s_key,
            key.IsCurrent ? new ImmutablePen(s_key, 2 / Zoom) : new ImmutablePen(s_keyEdge, 1 / Zoom), diamond);
    }

    private static StreamGeometry CreateDiamond(Point center, double radius)
    {
        var geometry = new StreamGeometry();
        using StreamGeometryContext path = geometry.Open();
        path.BeginFigure(center + new Vector(0, -radius), isFilled: true);
        path.LineTo(center + new Vector(radius, 0));
        path.LineTo(center + new Vector(0, radius));
        path.LineTo(center + new Vector(-radius, 0));
        path.EndFigure(isClosed: true);
        return geometry;
    }

    private static double GetRadius(Content content) => content.Keys.Count > MaxLargeKeys ? SmallKeyRadius : KeyRadius;
}

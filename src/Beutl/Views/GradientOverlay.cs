using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Beutl.Controls;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using BtlMatrix = Beutl.Graphics.Matrix;
using BtlPoint = Beutl.Graphics.Point;
using BtlRect = Beutl.Graphics.Rect;

namespace Beutl.Views;

internal enum GradientHandle { From, To, Stop, Line }

internal enum GradientShape { Linear, Radial, Conic }

// The gradient whose window is open, over what it fills: its line or circle, with the colors beside it. The points are those of the
// preview image, and the sizes stay the same at any zoom. It takes no pointer input itself: the player view hit-tests it.
internal sealed partial class GradientOverlay : Control
{
    // In pixels of the screen, which the drawing divides by the zoom.
    private const double EndRadius = 6.5;
    private const double StopSize = 18;
    // Between the line and the middle of the colors.
    private const double StopDistance = 20;
    private const double ConicStopDistance = 16;
    private const double LineReach = 8;
    // How much larger than what is drawn the area is that a press takes.
    private const double EndReach = 5;
    private const double StopReach = 4;

    private static readonly IPen s_line = new ImmutablePen(Colors.White.ToUInt32(), 2, lineCap: PenLineCap.Round);
    private static readonly IPen s_shade = new ImmutablePen(Color.FromArgb(0x73, 0, 0, 0).ToUInt32(), 4, lineCap: PenLineCap.Round);
    private static readonly IPen s_circle = new ImmutablePen(
        Color.FromArgb(0xD9, 0xFF, 0xFF, 0xFF).ToUInt32(), 1.2, new ImmutableDashStyle([4 / 1.2, 4 / 1.2], 0));
    private static readonly IImmutableSolidColorBrush s_accent = new ImmutableSolidColorBrush(Color.FromRgb(0x1E, 0x90, 0xFF));
    private static readonly IImmutableSolidColorBrush s_outline = new ImmutableSolidColorBrush(Color.FromArgb(0x59, 0, 0, 0));

    private Content? _content;

    static GradientOverlay()
    {
        AffectsRender<GradientOverlay>(ZoomProperty);
    }

    public GradientOverlay()
    {
        IsHitTestVisible = false;
    }

    // The preview's zoom.
    [GeneratedStyledProperty(DefaultValue = 1.0)]
    public partial double Zoom { get; set; }

    // The one that goes when it is released.
    [GeneratedStyledProperty]
    public partial bool IsStopLeaving { get; set; }

    // What a drag starts from. ToImage takes the coordinates of the box that the brush fills into those of the preview image.
    internal sealed record Content(
        GradientShape Shape, GradientPlacement Placement, BtlRect Box, BtlMatrix ToImage, IReadOnlyList<ImmutableGradientStop> Stops, int Selected)
    {
        public Point From => Map(Placement.From);

        public Point To => Map(Placement.To);

        public Point Map(BtlPoint point) => ToImage.Transform(point).ToAvaPoint();
    }

    internal Content? Shown => _content;

    public void Show(Content? content)
    {
        if (Equals(_content, content)) return;

        _content = content;
        HdrOverlay.InvalidateVisual(this);
    }

    // The end of the line, or of the hand that shows where a conic gradient starts, which is as long on every object.
    internal Point GetEnd(Content content)
        => content.Shape == GradientShape.Conic
            ? content.From + (Direction(content.From, content.To) * MeasureConicRadius(content))
            : content.To;

    internal Point GetStop(Content content, double offset)
    {
        if (content.Shape != GradientShape.Conic)
        {
            Vector direction = Direction(content.From, content.To);
            return PointOnLine(content, offset) + (new Vector(direction.Y, -direction.X) * (StopDistance / Zoom));
        }

        // Clear of the hand, where the first and the last color meet.
        return GetGrip(content, Math.Clamp(offset, 0.045, 0.955));
    }

    // Where a drag of the color starts: on the circle that its swatch is on, so that the swatch stays under the pointer.
    internal Point GetGrip(Content content, double offset)
        => content.Shape == GradientShape.Conic
            ? content.From + (ConicDirection(content, offset) * (MeasureConicRadius(content) + (ConicStopDistance / Zoom)))
            : PointOnLine(content, offset);

    // Where the color has its place: the point of the line, or of the circle, that the swatch is beside.
    internal Point PointOnLine(Content content, double offset)
    {
        if (content.Shape == GradientShape.Conic)
            return content.From + (ConicDirection(content, offset) * MeasureConicRadius(content));

        BtlPoint from = content.Placement.From;
        return content.Map(from + ((content.Placement.To - from) * (float)offset));
    }

    // From 0 at the start to 1 at the end, for the point of the line that is the nearest, or in the same direction from the center.
    internal static double FindOffset(Content content, BtlPoint point)
    {
        (double x, double y) = (content.Placement.To.X - content.Placement.From.X, content.Placement.To.Y - content.Placement.From.Y);
        (double px, double py) = (point.X - content.Placement.From.X, point.Y - content.Placement.From.Y);
        if (content.Shape == GradientShape.Conic)
        {
            double turns = (Math.Atan2(py, px) - Math.Atan2(y, x)) / Math.Tau;
            return turns - Math.Floor(turns);
        }

        double length = (x * x) + (y * y);
        return length == 0 ? 0 : Math.Clamp(((px * x) + (py * y)) / length, 0, 1);
    }

    // In pixels of the screen.
    internal double MeasureDistance(Content content, Point point)
    {
        if (content.Shape == GradientShape.Conic)
            return Math.Abs(Point.Distance(content.From, point) - MeasureConicRadius(content)) * Zoom;

        Vector line = content.To - content.From;
        double along = line.SquaredLength == 0 ? 0 : Math.Clamp(Vector.Dot(point - content.From, line) / line.SquaredLength, 0, 1);
        return Point.Distance(content.From + (line * along), point) * Zoom;
    }

    // What is under the point, and which stop it is. The ones that are drawn over the others come first.
    internal (GradientHandle Handle, int Stop)? HitTest(Point point)
    {
        if (_content is not { } content) return null;

        foreach (int i in DrawingOrder(content).Reverse())
        {
            Vector beside = point - GetStop(content, content.Stops[i].Offset);
            if (Math.Max(Math.Abs(beside.X), Math.Abs(beside.Y)) * Zoom <= (StopSize / 2) + StopReach) return (GradientHandle.Stop, i);
        }

        if (IsOnEnd(GetEnd(content))) return (GradientHandle.To, 0);
        if (IsOnEnd(content.From)) return (GradientHandle.From, 0);
        return MeasureDistance(content, point) <= LineReach ? (GradientHandle.Line, 0) : null;

        bool IsOnEnd(Point end) => Point.Distance(end, point) * Zoom <= EndRadius + EndReach;
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (_content is not { } content) return;

        Point end = GetEnd(content);
        if (content.Shape != GradientShape.Linear) context.DrawGeometry(null, Scale(s_circle), CreateCircle(content));
        context.DrawLine(Scale(s_shade), content.From, end);
        context.DrawLine(Scale(s_line), content.From, end);
        DrawEnd(context, content.From);
        DrawEnd(context, end);
        foreach (int i in DrawingOrder(content))
        {
            using (context.PushOpacity(IsStopLeaving && i == content.Selected ? 0.35 : 1))
                DrawStop(context, GetStop(content, content.Stops[i].Offset), content.Stops[i].Color, i == content.Selected);
        }
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsStopLeavingProperty) HdrOverlay.InvalidateVisual(this);
    }

    private void DrawEnd(DrawingContext context, Point point)
    {
        Draw(s_outline, EndRadius + 1);
        Draw(s_accent, EndRadius);
        Draw(Brushes.White, EndRadius - 2);

        void Draw(IBrush brush, double radius) => context.DrawEllipse(brush, null, point, radius / Zoom, radius / Zoom);
    }

    private void DrawStop(DrawingContext context, Point point, Color color, bool selected)
    {
        Draw(selected ? s_accent : s_outline, selected ? 2 : 1);
        Draw(Brushes.White, 0);
        if (color.A < byte.MaxValue && this.TryFindResource("ColorControlCheckeredBackgroundBrush", out object? value) && value is IBrush checkers)
            Draw(checkers, -2);
        Draw(new ImmutableSolidColorBrush(color), -2);

        void Draw(IBrush brush, double wider)
        {
            double radius = ((StopSize / 2) + wider) / Zoom;
            context.DrawRectangle(brush, null, new RoundedRect(new Rect(point.X - radius, point.Y - radius, radius * 2, radius * 2), (6 + wider) / Zoom));
        }
    }

    // The selected one is over the others.
    private static IEnumerable<int> DrawingOrder(Content content)
        => Enumerable.Range(0, content.Stops.Count).OrderBy(i => i == content.Selected);

    // A circle of the brush can be seen from the side, or be stretched with the object.
    private Geometry CreateCircle(Content content)
    {
        const int Segments = 72;
        double conicRadius = MeasureConicRadius(content);
        BtlPoint center = content.Placement.Center;
        float radius = (float)Math.Sqrt(
            Math.Pow(content.Placement.To.X - center.X, 2) + Math.Pow(content.Placement.To.Y - center.Y, 2));
        return new PolylineGeometry(
            [.. Enumerable.Range(0, Segments).Select(i => i / (double)Segments).Select(turns => content.Shape == GradientShape.Conic
                ? content.From + (ConicDirection(content, turns) * conicRadius)
                : content.Map(center + (GradientLine.DirectionOf((float)turns) * radius)))],
            isFilled: true);
    }

    // As long on the screen as a hand has to be, whatever the size of the object is.
    private double MeasureConicRadius(Content content)
    {
        Point corner = content.Map(content.Box.TopLeft);
        double side = Math.Min(
            Point.Distance(corner, content.Map(content.Box.TopRight)), Point.Distance(corner, content.Map(content.Box.BottomLeft)));
        return Math.Clamp(side * Zoom * 0.32, 34, 70) / Zoom;
    }

    // A mirrored object turns the other way around.
    private static Vector ConicDirection(Content content, double offset)
    {
        BtlPoint from = content.Placement.From;
        BtlPoint to = content.Placement.To;
        (double sin, double cos) = Math.SinCos(offset * Math.Tau);
        (double x, double y) = (to.X - from.X, to.Y - from.Y);
        var turned = new BtlPoint((float)(from.X + (x * cos) - (y * sin)), (float)(from.Y + (x * sin) + (y * cos)));
        return Direction(content.From, content.Map(turned));
    }

    private static Vector Direction(Point from, Point to)
    {
        Vector line = to - from;
        return line.SquaredLength < 1e-9 ? new Vector(1, 0) : line / line.Length;
    }

    private ImmutablePen Scale(IPen pen)
        => new((IImmutableBrush)pen.Brush!, pen.Thickness / Zoom, (ImmutableDashStyle?)pen.DashStyle, pen.LineCap);
}

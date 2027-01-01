using Avalonia;
using Avalonia.Controls.Primitives;
using Avalonia.Media;

using Beutl.Animation.Easings;

namespace Beutl.Controls;

public sealed partial class EasingGraph : TemplatedControl
{
    private readonly Pen _pen = new()
    {
        LineJoin = PenLineJoin.Round,
        LineCap = PenLineCap.Round,
    };

    static EasingGraph()
    {
        AffectsRender<EasingGraph>(EasingProperty, StrokeThicknessProperty, BorderBrushProperty);
    }

    [GeneratedStyledProperty]
    public partial Easing? Easing { get; set; }

    [GeneratedStyledProperty(DefaultValue = 2.5)]
    public partial double StrokeThickness { get; set; }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        _pen.Brush = BorderBrush;
        _pen.Thickness = StrokeThickness;

        if (Easing is not { } easing) return;

        context.DrawGeometry(null, _pen, CreateCurve(easing, Bounds.Size));
    }

    // The curve as an area, for an icon that is filled, as that of a menu's item.
    internal static Geometry CreateIcon(Easing easing, double size, double strokeThickness)
    {
        var pen = new Pen(Brushes.Black, strokeThickness, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
        return CreateCurve(easing, new Size(size, size)).GetWidenedGeometry(pen);
    }

    private static StreamGeometry CreateCurve(Easing easing, Size size)
    {
        const int steps = 100;
        Span<double> values = stackalloc double[steps + 1];
        // The curve goes from the bottom to the top. One that overshoots gets the room for it.
        double least = 0;
        double most = 1;
        for (int i = 0; i <= steps; i++)
        {
            values[i] = easing.Ease(i / (float)steps);
            least = Math.Min(least, values[i]);
            most = Math.Max(most, values[i]);
        }

        // In one stroke: a color that is not opaque would add up where two lines meet.
        var curve = new StreamGeometry();
        using (StreamGeometryContext path = curve.Open())
        {
            path.BeginFigure(PointAt(values, 0), isFilled: false);
            for (int i = 1; i <= steps; i++)
                path.LineTo(PointAt(values, i));
            path.EndFigure(isClosed: false);
        }

        return curve;

        Point PointAt(ReadOnlySpan<double> values, int i)
            => new(i / (double)steps * size.Width, (most - values[i]) / (most - least) * size.Height);
    }
}

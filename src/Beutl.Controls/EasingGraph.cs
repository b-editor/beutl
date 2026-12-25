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
        AffectsRender<EasingGraph>(EasingProperty, StrokeThicknessProperty);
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

        Easing? easing = Easing;
        Size size = Bounds.Size;

        if (easing is null) return;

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

        for (int i = 0; i < steps; i++)
            context.DrawLine(_pen, PointAt(values, i), PointAt(values, i + 1));

        Point PointAt(ReadOnlySpan<double> values, int i)
            => new(i / (double)steps * size.Width, (most - values[i]) / (most - least) * size.Height);
    }
}

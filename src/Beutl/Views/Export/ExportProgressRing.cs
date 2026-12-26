using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace Beutl.Views.Export;

// How far the running export is, as a ring in the button of the title bar.
internal sealed class ExportProgressRing : Control
{
    public static readonly StyledProperty<double> RatioProperty = AvaloniaProperty.Register<ExportProgressRing, double>(nameof(Ratio));

    static ExportProgressRing() => AffectsRender<ExportProgressRing>(RatioProperty);

    public double Ratio
    {
        get => GetValue(RatioProperty);
        set => SetValue(RatioProperty, value);
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        const double Thickness = 2.4;
        double radius = (Math.Min(Bounds.Width, Bounds.Height) - Thickness) / 2;
        var center = new Point(Bounds.Width / 2, Bounds.Height / 2);
        context.DrawEllipse(null, new Pen(new SolidColorBrush(Colors.White, 0.3), Thickness), center, radius, radius);
        double ratio = Math.Clamp(Ratio, 0, 0.9999);
        if (ratio <= 0) return;

        double angle = 2 * Math.PI * ratio;
        var geometry = new StreamGeometry();
        using (StreamGeometryContext arc = geometry.Open())
        {
            arc.BeginFigure(center + new Vector(0, -radius), false);
            var end = center + new Vector(radius * Math.Sin(angle), -radius * Math.Cos(angle));
            arc.ArcTo(end, new Size(radius, radius), 0, angle > Math.PI, SweepDirection.Clockwise);
        }

        context.DrawGeometry(null, new Pen(Brushes.White, Thickness, lineCap: PenLineCap.Round), geometry);
    }
}

using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Rendering;

namespace Beutl.Editor.Components.TimelineTab.Views;

// The parts of an element that are outside the time of its group, hatched over what the element shows.
internal sealed class TimeOutsideHatching : Control, ICustomHitTest
{
    public static readonly StyledProperty<(double Start, double End)[]?> PartsProperty = AvaloniaProperty.Register<
        TimeOutsideHatching,
        (double Start, double End)[]?
    >(nameof(Parts));

    // Stripes of 4 px each, from the lower left to the upper right.
    private static readonly IBrush s_brush = CreateBrush();

    static TimeOutsideHatching() => AffectsRender<TimeOutsideHatching>(PartsProperty);

    public (double Start, double End)[]? Parts
    {
        get => GetValue(PartsProperty);
        set => SetValue(PartsProperty, value);
    }

    private static IBrush CreateBrush()
    {
        const double Period = 8;
        double step = Period / Math.Sqrt(2);
        Color dark = Color.FromArgb(0x8C, 9, 9, 10);
        Color light = Color.FromArgb(0x33, 9, 9, 10);
        return new ImmutableLinearGradientBrush(
            [new ImmutableGradientStop(0, dark), new(0.5, dark), new(0.5, light), new(1, light)],
            startPoint: new RelativePoint(0, 0, RelativeUnit.Absolute),
            endPoint: new RelativePoint(step, step, RelativeUnit.Absolute),
            spreadMethod: GradientSpreadMethod.Repeat
        );
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        foreach ((double start, double end) in Parts ?? [])
            context.FillRectangle(
                s_brush,
                new Rect(start * Bounds.Width, 0, (end - start) * Bounds.Width, Bounds.Height)
            );
    }

    // Its tooltip belongs to the hatched parts alone.
    public bool HitTest(Point point)
    {
        double at = Bounds.Width > 0 ? point.X / Bounds.Width : 0;
        return Parts?.Any(part => at >= part.Start && at < part.End) == true;
    }
}

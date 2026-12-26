using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace Beutl.Editor.Components.VersionControlTab.Views;

// One row's piece of the dashed frame the history list draws around the snapshots a combine puts
// together. The top row draws the top edge and the last row the bottom one; the rows between draw
// only the sides, so the pieces read as one frame however far the list scrolls.
internal sealed class CombineRangeFrame : Control
{
    public static readonly StyledProperty<bool> IsTopProperty = AvaloniaProperty.Register<CombineRangeFrame, bool>(
        nameof(IsTop)
    );

    public static readonly StyledProperty<bool> IsBottomProperty = AvaloniaProperty.Register<CombineRangeFrame, bool>(
        nameof(IsBottom)
    );

    public static readonly StyledProperty<IBrush?> StrokeProperty = AvaloniaProperty.Register<
        CombineRangeFrame,
        IBrush?
    >(nameof(Stroke));

    public static readonly StyledProperty<IBrush?> FillProperty = AvaloniaProperty.Register<CombineRangeFrame, IBrush?>(
        nameof(Fill)
    );

    // How far an open edge reaches past the row, to cover the gap the item template leaves between rows.
    public static readonly StyledProperty<double> BleedProperty = AvaloniaProperty.Register<CombineRangeFrame, double>(
        nameof(Bleed)
    );

    private const double Radius = 6;
    private static readonly DashStyle s_dash = new([4, 3], 0);

    static CombineRangeFrame()
    {
        AffectsRender<CombineRangeFrame>(IsTopProperty, IsBottomProperty, StrokeProperty, FillProperty, BleedProperty);
    }

    public bool IsTop
    {
        get => GetValue(IsTopProperty);
        set => SetValue(IsTopProperty, value);
    }

    public bool IsBottom
    {
        get => GetValue(IsBottomProperty);
        set => SetValue(IsBottomProperty, value);
    }

    public IBrush? Stroke
    {
        get => GetValue(StrokeProperty);
        set => SetValue(StrokeProperty, value);
    }

    public IBrush? Fill
    {
        get => GetValue(FillProperty);
        set => SetValue(FillProperty, value);
    }

    public double Bleed
    {
        get => GetValue(BleedProperty);
        set => SetValue(BleedProperty, value);
    }

    public override void Render(DrawingContext context)
    {
        Size size = Bounds.Size;
        if (size.Width < Radius * 2 || size.Height <= 0)
        {
            return;
        }

        double top = IsTop ? Radius : 0;
        double bottom = IsBottom ? Radius : 0;
        double start = IsTop ? 0 : -Bleed;
        double end = IsBottom ? size.Height : size.Height + Bleed;
        if (Fill is { } fill)
        {
            context.DrawRectangle(
                fill,
                null,
                new RoundedRect(
                    new Rect(0, start, size.Width, end - start),
                    new Vector(top, top),
                    new Vector(top, top),
                    new Vector(bottom, bottom),
                    new Vector(bottom, bottom)
                )
            );
        }

        if (Stroke is not { } stroke)
        {
            return;
        }

        const double Inset = 0.5;
        double left = Inset;
        double right = size.Width - Inset;
        double y0 = IsTop ? Inset : start;
        double y1 = IsBottom ? end - Inset : end;
        var geometry = new StreamGeometry();
        using (StreamGeometryContext path = geometry.Open())
        {
            path.BeginFigure(new Point(left, IsBottom ? y1 - Radius : y1), false);
            path.LineTo(new Point(left, IsTop ? y0 + Radius : y0));
            if (IsTop)
            {
                path.ArcTo(new Point(left + Radius, y0), new Size(Radius, Radius), 0, false, SweepDirection.Clockwise);
                path.LineTo(new Point(right - Radius, y0));
                path.ArcTo(new Point(right, y0 + Radius), new Size(Radius, Radius), 0, false, SweepDirection.Clockwise);
            }
            else
            {
                path.EndFigure(false);
                path.BeginFigure(new Point(right, y0), false);
            }

            path.LineTo(new Point(right, IsBottom ? y1 - Radius : y1));
            if (IsBottom)
            {
                path.ArcTo(new Point(right - Radius, y1), new Size(Radius, Radius), 0, false, SweepDirection.Clockwise);
                path.LineTo(new Point(left + Radius, y1));
                path.ArcTo(new Point(left, y1 - Radius), new Size(Radius, Radius), 0, false, SweepDirection.Clockwise);
            }

            path.EndFigure(false);
        }

        context.DrawGeometry(null, new Pen(stroke, 1, s_dash), geometry);
    }
}

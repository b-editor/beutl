using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Beutl.Editor.Components.TimelineTab.ViewModels;

namespace Beutl.Editor.Components.TimelineTab.Views;

// A bracket at each edge of an element that the chosen edit point moves, open towards the element, so that the two of a cut stand
// back to back. A faint one is where a click would choose.
internal sealed partial class ElementEdgeMarks : Control
{
    private const double Arm = 8;
    private const double Thickness = 1;
    private const double HoveredOpacity = 0.7;

    public static readonly DirectProperty<ElementEdgeMarks, ElementEdgeMark> MarkProperty =
        AvaloniaProperty.RegisterDirect<ElementEdgeMarks, ElementEdgeMark>(nameof(Mark), o => o.Mark, (o, v) => o.Mark = v);

    private ElementEdgeMark _mark;

    static ElementEdgeMarks()
    {
        AffectsRender<ElementEdgeMarks>(MarkProperty, BrushProperty, StopBrushProperty, CornerRadiusProperty);
    }

    public ElementEdgeMarks()
    {
        IsHitTestVisible = false;
    }

    public ElementEdgeMark Mark
    {
        get => _mark;
        set => SetAndRaise(MarkProperty, ref _mark, value);
    }

    [GeneratedStyledProperty]
    public partial IBrush? Brush { get; set; }

    [GeneratedStyledProperty]
    public partial CornerRadius CornerRadius { get; set; }

    [GeneratedStyledProperty]
    public partial IBrush? StopBrush { get; set; }

    public override void Render(DrawingContext context)
    {
        IBrush? brush = _mark.IsStopped ? StopBrush : Brush;
        ElementEdges hovered = _mark.Hovered & ~_mark.Chosen;
        if (hovered != ElementEdges.None)
        {
            using (context.PushOpacity(HoveredOpacity))
                DrawBrackets(context, hovered, Brush);
        }

        DrawBrackets(context, _mark.Chosen, brush);
    }

    private void DrawBrackets(DrawingContext context, ElementEdges edges, IBrush? brush)
    {
        if (edges.HasFlag(ElementEdges.Start)) DrawBracket(context, 0, 1, brush);
        if (edges.HasFlag(ElementEdges.End)) DrawBracket(context, Bounds.Width, -1, brush);
    }

    // On the element's own border, around its corners, as the outline of a selected element is.
    private void DrawBracket(DrawingContext context, double edge, int direction, IBrush? brush)
    {
        const double Middle = Thickness / 2;
        double height = Bounds.Height;
        double corner = Math.Min(CornerRadius.TopLeft, Math.Min(Bounds.Width, height) / 2);
        double arm = Math.Max(corner, Math.Min(Arm, Bounds.Width / 2));
        var radius = new Size(Math.Max(0, corner - Middle), Math.Max(0, corner - Middle));
        SweepDirection sweep = direction > 0 ? SweepDirection.CounterClockwise : SweepDirection.Clockwise;
        Point At(double x, double y) => new(edge + direction * x, y);

        var bracket = new StreamGeometry();
        using (StreamGeometryContext path = bracket.Open())
        {
            path.BeginFigure(At(arm, Middle), false);
            path.LineTo(At(corner, Middle));
            path.ArcTo(At(Middle, corner), radius, 0, false, sweep);
            path.LineTo(At(Middle, height - corner));
            path.ArcTo(At(corner, height - Middle), radius, 0, false, sweep);
            path.LineTo(At(arm, height - Middle));
            path.EndFigure(false);
        }

        context.DrawGeometry(null, new Pen(brush, Thickness), bracket);
    }
}

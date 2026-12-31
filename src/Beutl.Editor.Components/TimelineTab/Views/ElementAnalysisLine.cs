using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Immutable;

namespace Beutl.Editor.Components.TimelineTab.Views;

// A line along the bottom of an element whose pictures are not all analyzed for what it shows of them: the parts that are done in white
// over a dark track. It lies on the element's color or pictures, so its colors do not follow the theme.
public sealed class ElementAnalysisLine : Control
{
    internal const double LineHeight = 3;

    public static readonly StyledProperty<IReadOnlyList<(double Start, double End)>?> PartsProperty =
        AvaloniaProperty.Register<ElementAnalysisLine, IReadOnlyList<(double Start, double End)>?>(nameof(Parts));

    private static readonly IBrush s_track = new ImmutableSolidColorBrush(Color.FromArgb(115, 0, 0, 0));
    private static readonly IBrush s_done = Brushes.White;

    static ElementAnalysisLine()
    {
        AffectsRender<ElementAnalysisLine>(PartsProperty);
    }

    public ElementAnalysisLine()
    {
        IsHitTestVisible = false;
        Height = LineHeight;
    }

    // The parts that are done, as fractions of the width.
    public IReadOnlyList<(double Start, double End)>? Parts
    {
        get => GetValue(PartsProperty);
        set => SetValue(PartsProperty, value);
    }

    public override void Render(DrawingContext context)
    {
        if (Parts is not { } parts)
            return;

        double width = Bounds.Width;
        context.FillRectangle(s_track, new Rect(0, 0, width, Bounds.Height));
        foreach ((double start, double end) in parts)
            context.FillRectangle(s_done, new Rect(start * width, 0, (end - start) * width, Bounds.Height));
    }
}

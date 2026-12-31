using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Immutable;

namespace Beutl.Editor.Components.TimelineTab.Views;

// A dot at each frame of an element on which subjects were picked or mattes painted over, and a line as far as what was painted has been
// followed. The dots are round, unlike the marks of keyframes. All of it lies on the element's color or pictures, so its colors do not follow
// the theme.
public sealed class ElementPickMarks : Control
{
    internal const double Diameter = 8;

    public static readonly StyledProperty<IReadOnlyList<double>?> PositionsProperty =
        AvaloniaProperty.Register<ElementPickMarks, IReadOnlyList<double>?>(nameof(Positions));

    public static readonly StyledProperty<IReadOnlyList<(double Start, double End)>?> PartsProperty =
        AvaloniaProperty.Register<ElementPickMarks, IReadOnlyList<(double Start, double End)>?>(nameof(Parts));

    private const double LineThickness = 3;

    private static readonly IBrush s_dot = Brushes.White;
    private static readonly IPen s_ring = new ImmutablePen(new ImmutableSolidColorBrush(Color.FromArgb(153, 0, 0, 0)), 1);

    static ElementPickMarks()
    {
        AffectsRender<ElementPickMarks>(PositionsProperty, PartsProperty);
    }

    public ElementPickMarks()
    {
        IsHitTestVisible = false;
        Height = Diameter + 2;
    }

    // Where the marks are, as fractions of the width.
    public IReadOnlyList<double>? Positions
    {
        get => GetValue(PositionsProperty);
        set => SetValue(PositionsProperty, value);
    }

    // Where the line is, as fractions of the width.
    public IReadOnlyList<(double Start, double End)>? Parts
    {
        get => GetValue(PartsProperty);
        set => SetValue(PartsProperty, value);
    }

    // The middle of the mark at a fraction of the width, which stays whole at the ends.
    internal static double CenterAt(double position, double width)
        => Math.Clamp(position * width, Diameter / 2 + 1, Math.Max(Diameter / 2 + 1, width - (Diameter / 2) - 1));

    public override void Render(DrawingContext context)
    {
        foreach ((double start, double end) in Parts ?? [])
        {
            var line = new Rect(
                start * Bounds.Width, (Bounds.Height - LineThickness) / 2, Math.Max(LineThickness, (end - start) * Bounds.Width), LineThickness);
            context.DrawRectangle(s_dot, s_ring, line, LineThickness / 2, LineThickness / 2);
        }

        foreach (double position in Positions ?? [])
        {
            context.DrawEllipse(
                s_dot, s_ring, new Point(CenterAt(position, Bounds.Width), Bounds.Height / 2), Diameter / 2, Diameter / 2);
        }
    }
}

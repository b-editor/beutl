using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Immutable;

namespace Beutl.Editor.Components.TimelineTab.Views;

// A dot at each frame of an element that has clicks which pick subjects. It is round, unlike the marks of keyframes, and lies on the
// element's color or pictures, so its colors do not follow the theme.
public sealed class ElementPickMarks : Control
{
    internal const double Diameter = 8;

    public static readonly StyledProperty<IReadOnlyList<double>?> PositionsProperty =
        AvaloniaProperty.Register<ElementPickMarks, IReadOnlyList<double>?>(nameof(Positions));

    private static readonly IBrush s_dot = Brushes.White;
    private static readonly IPen s_ring = new ImmutablePen(new ImmutableSolidColorBrush(Color.FromArgb(153, 0, 0, 0)), 1);

    static ElementPickMarks()
    {
        AffectsRender<ElementPickMarks>(PositionsProperty);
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

    // The middle of the mark at a fraction of the width, which stays whole at the ends.
    internal static double CenterAt(double position, double width)
        => Math.Clamp(position * width, Diameter / 2 + 1, Math.Max(Diameter / 2 + 1, width - (Diameter / 2) - 1));

    public override void Render(DrawingContext context)
    {
        if (Positions is not { } positions)
            return;

        foreach (double position in positions)
        {
            context.DrawEllipse(
                s_dot, s_ring, new Point(CenterAt(position, Bounds.Width), Bounds.Height / 2), Diameter / 2, Diameter / 2);
        }
    }
}

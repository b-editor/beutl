using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace Beutl.Controls;

/// <summary>
/// Stacks settings rows and separates visible rows, including generated item containers.
/// </summary>
public sealed partial class OptionsGroupPanel : StackPanel
{
    private double[] _separatorPositions = [];
    private readonly SeparatorLayer _separatorLayer;

    public OptionsGroupPanel()
    {
        Spacing = 1;
        // Keep this visual after the item visuals and outside Children so it does not
        // participate in item generation, indexing, keyboard navigation or measurement.
        _separatorLayer = new SeparatorLayer(this) { IsHitTestVisible = false };
        VisualChildren.Add(_separatorLayer);
    }

    [GeneratedAttachedProperty(Inherits = true)]
    public static partial bool GetIsGrouped(Control control);

    [GeneratedAttachedProperty(Inherits = true)]
    public static partial bool GetIsFirstInGroup(Control control);

    [GeneratedAttachedProperty(Inherits = true)]
    public static partial bool GetIsLastInGroup(Control control);

    [GeneratedStyledProperty]
    public partial IBrush? SeparatorBrush { get; set; }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == SeparatorBrushProperty)
            _separatorLayer.InvalidateSeparators();
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        Size result = base.ArrangeOverride(finalSize);
        List<double> positions = [];
        List<(Control Row, double Y)> moving = [];
        List<Control> visible = [];
        Control? previous = null;
        foreach (Control child in Children)
        {
            if (!child.IsVisible || child.Bounds.Height <= 0)
            {
                SetIsFirstInGroup(child, false);
                SetIsLastInGroup(child, false);
                continue;
            }

            visible.Add(child);
            if (previous is not null)
            {
                double y = (previous.Bounds.Bottom + child.Bounds.Top) / 2;
                // The separator above a row that moves to its new place (ImplicitMotion) has to move with it.
                if (ImplicitMotion.GetAnimatesOffset(child))
                    moving.Add((child, y));
                else
                    positions.Add(y);
            }

            previous = child;
        }

        for (int i = 0; i < visible.Count; i++)
        {
            SetIsFirstInGroup(visible[i], i == 0);
            SetIsLastInGroup(visible[i], i == visible.Count - 1);
        }

        if (!_separatorPositions.SequenceEqual(positions))
        {
            _separatorPositions = positions.ToArray();
            _separatorLayer.InvalidateVisual();
        }
        _separatorLayer.UpdateLines(moving);
        _separatorLayer.Measure(finalSize);
        _separatorLayer.Arrange(new Rect(finalSize));
        return result;
    }

    // Draws the separators above rows that jump to their place, and holds a line of its own for each of the others,
    // which moves on the same curve as the row below it.
    private sealed class SeparatorLayer(OptionsGroupPanel owner) : Control
    {
        private readonly Dictionary<Control, SeparatorLine> _lines = [];

        public void UpdateLines(List<(Control Row, double Y)> moving)
        {
            bool changed = false;
            if (_lines.Count > 0)
            {
                HashSet<Control> rows = moving.Select(m => m.Row).ToHashSet();
                foreach (Control row in _lines.Keys.Where(row => !rows.Contains(row)).ToArray())
                {
                    VisualChildren.Remove(_lines[row]);
                    _lines.Remove(row);
                    changed = true;
                }
            }

            foreach ((Control row, double y) in moving)
            {
                // Keyed by the row, a line follows the row's own moves and starts where a new row appears.
                if (!_lines.TryGetValue(row, out SeparatorLine? line))
                {
                    line = new SeparatorLine(owner) { IsHitTestVisible = false };
                    ImplicitMotion.SetAnimatesOffset(line, true);
                    _lines.Add(row, line);
                    VisualChildren.Add(line);
                }

                ImplicitMotion.SetDuration(line, ImplicitMotion.GetDuration(row));
                if (line.Y != y)
                {
                    line.Y = y;
                    changed = true;
                }
            }

            if (changed)
            {
                InvalidateMeasure();
                InvalidateArrange();
            }
        }

        public void InvalidateSeparators()
        {
            InvalidateVisual();
            foreach (SeparatorLine line in _lines.Values)
                line.InvalidateVisual();
        }

        protected override Size ArrangeOverride(Size finalSize)
        {
            foreach (SeparatorLine line in _lines.Values)
                line.Arrange(new Rect(0, line.Y - 0.5, finalSize.Width, 1));
            return finalSize;
        }

        public override void Render(DrawingContext context)
        {
            base.Render(context);
            if (owner.SeparatorBrush is null || Bounds.Width <= 24)
                return;

            var pen = new Pen(owner.SeparatorBrush);
            foreach (double y in owner._separatorPositions)
                context.DrawLine(pen, new Point(12, y), new Point(Bounds.Width - 12, y));
        }
    }

    // A separator drawn through the middle of its one-pixel height.
    private sealed class SeparatorLine(OptionsGroupPanel owner) : Control
    {
        public double Y { get; set; }

        public override void Render(DrawingContext context)
        {
            base.Render(context);
            if (owner.SeparatorBrush is null || Bounds.Width <= 24)
                return;

            context.DrawLine(new Pen(owner.SeparatorBrush), new Point(12, 0.5), new Point(Bounds.Width - 12, 0.5));
        }
    }
}

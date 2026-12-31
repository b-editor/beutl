using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Rendering;
using Beutl.Editor.Services;
using Beutl.Media;

namespace Beutl.Editor.Components.Clipping;

// The places where a sound alone is over 0 dB, over its waveform. Only they take the pointer, for the tip that tells the peak.
public sealed partial class ClippingMarks : Control, ICustomHitTest
{
    // The waveform stays visible under a mark.
    private const double MarkOpacity = 0.82;
    private const double Reach = 3;

    private IReadOnlyList<ClippingRange> _ranges = [];
    private MediaTime _duration;
    private string _name = "";
    private ClippingRange? _told;

    static ClippingMarks()
    {
        AffectsRender<ClippingMarks>(ContentWidthProperty, ContentOffsetXProperty, MarkBrushProperty);
    }

    // The width of the whole sound and where it starts, as in the waveform while an edit is previewed. NaN is the width of the control.
    [GeneratedStyledProperty(DefaultValue = double.NaN)]
    public partial double ContentWidth { get; set; }

    [GeneratedStyledProperty]
    public partial double ContentOffsetX { get; set; }

    [GeneratedStyledProperty]
    public partial IBrush? MarkBrush { get; set; }

    internal IReadOnlyList<ClippingRange> Ranges => _ranges;

    // The ranges are from the start of a sound of that length and name.
    internal void Show(IReadOnlyList<ClippingRange> ranges, MediaTime duration, string name)
    {
        _name = name;
        if (_duration == duration && _ranges.SequenceEqual(ranges)) return;

        _ranges = ranges;
        _duration = duration;
        InvalidateVisual();
    }

    public bool HitTest(Point point) => Find(point.X) is not null;

    public override void Render(DrawingContext context)
    {
        if (_ranges.Count == 0 || MarkBrush is not { } brush) return;

        using (context.PushOpacity(MarkOpacity))
        {
            // Marks that share a pixel are drawn once.
            double drawnTo = double.NegativeInfinity;
            foreach (ClippingRange range in _ranges)
            {
                (double left, double right) = Place(range);
                left = Math.Max(left, drawnTo);
                if (right <= left || right <= 0) continue;
                if (left >= Bounds.Width) break;

                context.FillRectangle(brush, new Rect(left, 0, right - left, Bounds.Height));
                drawnTo = right;
            }
        }
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        ClippingRange? found = Find(e.GetPosition(this).X);
        if (found == _told) return;

        _told = found;
        ToolTip.SetTip(this, found is { } range
            ? ClippingText.CreateToolTip(
                ClippingText.Peak(range), string.Format(CultureInfo.CurrentCulture, Strings.Clipping_Alone, _name))
            : null);
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        _told = null;
        ToolTip.SetTip(this, null);
    }

    private ClippingRange? Find(double x)
    {
        foreach (ClippingRange range in _ranges)
        {
            (double left, double right) = Place(range);
            if (x >= left - Reach && x <= right + Reach) return range;
        }

        return null;
    }

    // A place is at least one pixel wide, so that it is seen at any zoom.
    private (double Left, double Right) Place(ClippingRange range)
    {
        double width = double.IsNaN(ContentWidth) ? Bounds.Width : ContentWidth;
        double length = _duration.ToSeconds();
        if (length <= 0) return (0, 0);

        double left = ContentOffsetX + range.Start.ToSeconds() / length * width;
        double right = ContentOffsetX + range.End.ToSeconds() / length * width;
        return (left, Math.Max(right, left + 1));
    }
}

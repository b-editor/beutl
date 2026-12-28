using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Beutl.Controls;

namespace Beutl.Views;

internal sealed partial class TransformHandlesOverlay
{
    private static readonly IBrush s_snapLine = new ImmutableSolidColorBrush(Color.FromRgb(0xFF, 0x5C, 0xA8));

    // The lines across the frame that what is dragged has stopped on, in the coordinates of the preview image.
    internal (double? X, double? Y) SnapLines { get; private set; }

    public void ShowSnapLines(double? x, double? y)
    {
        if (SnapLines == (x, y)) return;

        SnapLines = (x, y);
        HdrOverlay.InvalidateVisual(this);
    }

    private void RenderSnapLines(DrawingContext context)
    {
        // Every zoom has them one pixel wide.
        double width = 1 / _editingHandleZoom;
        if (SnapLines.X is { } x)
            context.FillRectangle(s_snapLine, new Rect(PlaceLine(x, Bounds.Width), 0, width, Bounds.Height));
        if (SnapLines.Y is { } y)
            context.FillRectangle(s_snapLine, new Rect(0, PlaceLine(y, Bounds.Height), Bounds.Width, width));

        // On an edge of the frame the whole line is in the frame.
        double PlaceLine(double place, double length) => Math.Clamp(place - (width / 2), 0, Math.Max(0, length - width));
    }
}

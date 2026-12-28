using Avalonia;
using Avalonia.Media;
using Beutl.Controls;

namespace Beutl.Views;

internal sealed partial class TransformHandlesOverlay
{
    // The corners of the boxes around several elements that are selected together, in the coordinates of the preview image. They
    // have no handles, as what a handle does is for one object.
    internal IReadOnlyList<Point[]> SelectionBoxes { get; private set; } = [];

    // What is selected, in the coordinates of the preview image: the box that has the handles, or all the boxes. Null while there is
    // nothing.
    internal Rect? SelectedBounds
    {
        get
        {
            Point[] corners = HasShape ? _imageCorners : [.. SelectionBoxes.SelectMany(box => box)];
            return corners.Length == 0
                ? null
                : new Rect(
                    new Point(corners.Min(corner => corner.X), corners.Min(corner => corner.Y)),
                    new Point(corners.Max(corner => corner.X), corners.Max(corner => corner.Y)));
        }
    }

    public void ShowSelectionBoxes(IReadOnlyList<Point[]> boxes)
    {
        if (boxes.Count == SelectionBoxes.Count && boxes.Zip(SelectionBoxes).All(pair => pair.First.SequenceEqual(pair.Second))) return;

        SelectionBoxes = boxes;
        HdrOverlay.InvalidateVisual(this);
    }

    private void RenderSelectionBoxes(DrawingContext context)
    {
        foreach (Point[] box in SelectionBoxes)
            DrawBox(context, box);
    }

    private static void DrawBox(DrawingContext context, Point[] corners)
    {
        var geometry = new StreamGeometry();
        using (StreamGeometryContext figure = geometry.Open())
        {
            figure.BeginFigure(corners[0], isFilled: false);
            foreach (Point corner in corners.AsSpan(1))
                figure.LineTo(corner);
            figure.EndFigure(isClosed: true);
        }

        context.DrawGeometry(null, s_boxStroke, geometry);
    }
}

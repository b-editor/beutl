using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;

namespace Beutl.Views.Dialogs;

/// <summary>
/// The corner marks of a viewfinder around a frame of the given shape, with a label in the middle: a picture of a
/// frame size, for a template that has no picture of its own.
/// </summary>
public sealed partial class AspectFrameView : Control
{
    private const double MarkLength = 10;
    private const double MarkThickness = 1.5;

    [GeneratedStyledProperty(DefaultValue = 16d)]
    public partial double FrameWidth { get; set; }

    [GeneratedStyledProperty(DefaultValue = 9d)]
    public partial double FrameHeight { get; set; }

    [GeneratedStyledProperty]
    public partial string? Label { get; set; }

    [GeneratedStyledProperty]
    public partial IBrush? Stroke { get; set; }

    [GeneratedStyledProperty]
    public partial IBrush? Fill { get; set; }

    [GeneratedStyledProperty]
    public partial IBrush? Foreground { get; set; }

    static AspectFrameView()
    {
        AffectsRender<AspectFrameView>(
            FrameWidthProperty,
            FrameHeightProperty,
            LabelProperty,
            StrokeProperty,
            FillProperty,
            ForegroundProperty
        );
    }

    public override void Render(DrawingContext context)
    {
        Size size = Bounds.Size;
        if (FrameWidth <= 0 || FrameHeight <= 0 || size.Width <= 0 || size.Height <= 0)
            return;

        // The frame fits two thirds of the width and three fifths of the height, so every shape keeps a margin.
        double aspect = FrameWidth / FrameHeight;
        double width = size.Width * 0.66;
        double height = width / aspect;
        if (height > size.Height * 0.6)
        {
            height = size.Height * 0.6;
            width = height * aspect;
        }

        var frame = new Rect((size.Width - width) / 2, (size.Height - height) / 2, width, height);
        if (Fill is { } fill)
            context.DrawRectangle(fill, null, frame);

        if (Stroke is { } stroke)
        {
            double length = Math.Min(MarkLength, Math.Min(width, height) * 0.32);
            var geometry = new StreamGeometry();
            using (StreamGeometryContext g = geometry.Open())
            {
                DrawCorner(g, frame.TopLeft, length, 1, 1);
                DrawCorner(g, frame.TopRight, length, -1, 1);
                DrawCorner(g, frame.BottomRight, length, -1, -1);
                DrawCorner(g, frame.BottomLeft, length, 1, -1);
            }

            context.DrawGeometry(null, new Pen(stroke, MarkThickness), geometry);
        }

        if (!string.IsNullOrEmpty(Label) && Foreground is { } foreground)
        {
            var text = new FormattedText(
                Label,
                CultureInfo.CurrentUICulture,
                FlowDirection.LeftToRight,
                new Typeface(TextElement.GetFontFamily(this)),
                12,
                foreground
            );
            context.DrawText(text, new Point((size.Width - text.Width) / 2, (size.Height - text.Height) / 2));
        }
    }

    // An L at corner, with arms reaching dx and dy into the frame.
    private static void DrawCorner(StreamGeometryContext g, Point corner, double length, int dx, int dy)
    {
        g.BeginFigure(new Point(corner.X, corner.Y + (dy * length)), false);
        g.LineTo(corner);
        g.LineTo(new Point(corner.X + (dx * length), corner.Y));
        g.EndFigure(false);
    }
}

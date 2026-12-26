using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Beutl.ViewModels.Dialogs;

namespace Beutl.Views.Dialogs;

/// <summary>
/// A small picture of a dock layout: its panes as boxes, the preview marked with a play sign, the timeline with clips
/// and a playhead, the agent with messages, the project list with its projects, and the other tools with lines of
/// text.
/// </summary>
public sealed partial class DockLayoutSketchView : Control
{
    private const double Gap = 2;
    private const double PaneRadius = 2;

    [GeneratedStyledProperty]
    public partial DockSketchNode? Sketch { get; set; }

    [GeneratedStyledProperty]
    public partial IBrush? PaneBrush { get; set; }

    [GeneratedStyledProperty]
    public partial IBrush? PreviewBrush { get; set; }

    [GeneratedStyledProperty]
    public partial IBrush? AccentBrush { get; set; }

    [GeneratedStyledProperty]
    public partial IBrush? DetailBrush { get; set; }

    static DockLayoutSketchView()
    {
        AffectsRender<DockLayoutSketchView>(
            SketchProperty,
            PaneBrushProperty,
            PreviewBrushProperty,
            AccentBrushProperty,
            DetailBrushProperty
        );
    }

    public override void Render(DrawingContext context)
    {
        if (Sketch is not { } sketch || Bounds.Width <= 0 || Bounds.Height <= 0)
            return;

        DrawNode(context, sketch, new Rect(Bounds.Size).Deflate(Gap));
    }

    private void DrawNode(DrawingContext context, DockSketchNode node, Rect rect)
    {
        switch (node)
        {
            case DockSketchPane pane:
                DrawPane(context, pane.Kind, rect);
                break;

            case DockSketchSplit split:
                double total = split.Children.Sum(child => child.Proportion);
                double room = (split.IsHorizontal ? rect.Width : rect.Height) - (Gap * (split.Children.Count - 1));
                double offset = 0;
                foreach (DockSketchNode child in split.Children)
                {
                    double length = total > 0 ? room * child.Proportion / total : 0;
                    Rect childRect = split.IsHorizontal
                        ? new Rect(rect.X + offset, rect.Y, length, rect.Height)
                        : new Rect(rect.X, rect.Y + offset, rect.Width, length);
                    DrawNode(context, child, childRect);
                    offset += length + Gap;
                }

                break;
        }
    }

    private void DrawPane(DrawingContext context, DockSketchPaneKind kind, Rect rect)
    {
        if (rect.Width <= 0 || rect.Height <= 0)
            return;

        context.DrawRectangle(
            kind == DockSketchPaneKind.Preview ? PreviewBrush : PaneBrush,
            null,
            rect,
            PaneRadius,
            PaneRadius
        );

        switch (kind)
        {
            case DockSketchPaneKind.Preview:
                DrawPlaySign(context, rect);
                break;
            case DockSketchPaneKind.Timeline:
                DrawClips(context, rect);
                break;
            case DockSketchPaneKind.Agent:
                DrawMessages(context, rect);
                break;
            case DockSketchPaneKind.ProjectList:
                DrawProjects(context, rect);
                break;
            default:
                DrawLines(context, rect);
                break;
        }
    }

    private void DrawPlaySign(DrawingContext context, Rect rect)
    {
        if (AccentBrush is not { } brush)
            return;

        double size = Math.Min(rect.Width, rect.Height) * 0.22;
        Point center = rect.Center;
        var geometry = new StreamGeometry();
        using (StreamGeometryContext g = geometry.Open())
        {
            g.BeginFigure(new Point(center.X - (size * 0.4), center.Y - (size * 0.55)), true);
            g.LineTo(new Point(center.X + (size * 0.6), center.Y));
            g.LineTo(new Point(center.X - (size * 0.4), center.Y + (size * 0.55)));
            g.EndFigure(true);
        }

        context.DrawGeometry(brush, null, geometry);
    }

    // Three tracks of clips, and the playhead across them.
    private void DrawClips(DrawingContext context, Rect rect)
    {
        if (DetailBrush is { } detail)
        {
            (double Top, double Start, double End)[] clips =
            [
                (0.24, 0.06, 0.38),
                (0.24, 0.42, 0.70),
                (0.48, 0.18, 0.55),
                (0.48, 0.60, 0.90),
                (0.72, 0.10, 0.80),
            ];
            double height = Math.Clamp(rect.Height * 0.1, 1.5, 3);
            foreach ((double top, double start, double end) in clips)
            {
                var clip = new Rect(
                    rect.X + (rect.Width * start),
                    rect.Y + (rect.Height * top) - (height / 2),
                    rect.Width * (end - start),
                    height
                );
                context.DrawRectangle(detail, null, clip, height / 2, height / 2);
            }
        }

        if (AccentBrush is { } accent)
        {
            double x = rect.X + (rect.Width * 0.45);
            context.DrawLine(new Pen(accent, 1), new Point(x, rect.Top + 2), new Point(x, rect.Bottom - 2));
        }
    }

    // Lines of text down the pane, as long as the pane has room for them.
    private void DrawLines(DrawingContext context, Rect rect)
    {
        if (DetailBrush is not { } brush)
            return;

        double[] lengths = [0.62, 0.44, 0.54, 0.36];
        const double height = 2;
        const double step = 4.5;
        for (int i = 0; i < lengths.Length; i++)
        {
            double y = rect.Y + 4 + (i * step);
            if (y + height > rect.Bottom - 3)
                break;

            context.DrawRectangle(
                brush,
                null,
                new Rect(rect.X + 4, y, Math.Max(0, (rect.Width - 8) * lengths[i]), height),
                1,
                1
            );
        }
    }

    // The projects one under another, each across the pane, with the open one marked.
    private void DrawProjects(DrawingContext context, Rect rect)
    {
        if (DetailBrush is not { } brush)
            return;

        const int count = 4;
        const double height = 3;
        const double step = 6;
        double width = rect.Width - 6;
        if (width <= 0)
            return;

        for (int i = 0; i < count; i++)
        {
            double y = rect.Y + 4 + (i * step);
            if (y + height > rect.Bottom - 3)
                break;

            context.DrawRectangle(
                i == 0 ? AccentBrush ?? brush : brush,
                null,
                new Rect(rect.X + 3, y, width, height),
                1,
                1
            );
        }
    }

    // Messages from both sides, as in a conversation.
    private void DrawMessages(DrawingContext context, Rect rect)
    {
        if (DetailBrush is not { } brush)
            return;

        (bool Right, double Length)[] messages = [(false, 0.7), (true, 0.5), (false, 0.6)];
        double height = Math.Clamp(rect.Height * 0.12, 3, 6);
        double y = rect.Y + 5;
        foreach ((bool right, double length) in messages)
        {
            if (y + height > rect.Bottom - 4)
                break;

            double width = (rect.Width - 10) * length;
            double x = right ? rect.Right - 5 - width : rect.X + 5;
            context.DrawRectangle(right ? AccentBrush ?? brush : brush, null, new Rect(x, y, width, height), 2, 2);
            y += height + 4;
        }
    }
}

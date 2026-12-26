using Avalonia;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;

namespace Beutl.Editor.Components.AgentTab.Views;

// Inline objects that stand in for hidden Markdown syntax in the composer's TextLayout. Each one covers
// all of the syntax's characters as a single run, so the caret steps over hidden syntax in one move, a
// click lands on one side of it and never inside, and Backspace removes it whole.
internal abstract class AgentComposerRun(int length, TextRunProperties properties) : DrawableTextRun
{
    public override int Length => length;

    // TextLine places a drawable run by its properties' baseline alignment and throws without them.
    public override TextRunProperties Properties => properties;

    // Whether another run takes the same room and draws the same, so a line laid out with either looks the
    // same. The composer keeps the lines it shaped before the first place its display changes, with the
    // runs they were shaped with.
    public abstract bool SameAs(AgentComposerRun other);
}

// Hidden syntax. It has no width unless it keeps a gap, such as the padding around inline code.
internal sealed class AgentComposerHiddenRun(int length, TextRunProperties properties, double width = 0)
    : AgentComposerRun(length, properties)
{
    public override Size Size => new(width, 0);

    public override double Baseline => 0;

    public override void Draw(DrawingContext drawingContext, Point origin) { }

    public override bool SameAs(AgentComposerRun other) =>
        other is AgentComposerHiddenRun
        && other.Length == Length
        && ReferenceEquals(other.Properties, Properties)
        && other.Size == Size;
}

// A run as tall as a line of the prompt's font, sitting on the same baseline, so it never changes the
// height of the line it is in.
internal abstract class AgentComposerGlyphRun(
    int length,
    TextRunProperties properties,
    double width,
    AgentComposerTypography typography
) : AgentComposerRun(length, properties)
{
    protected AgentComposerTypography Typography { get; } = typography;

    protected double Width { get; } = width;

    public override Size Size => new(Width, Typography.Ascent + Typography.Descent);

    public override double Baseline => Typography.Ascent;

    // The same kind of run in the same room and fonts; each kind compares what else it draws.
    protected bool SameGlyphRun(AgentComposerGlyphRun other) =>
        other.GetType() == GetType()
        && other.Length == Length
        && ReferenceEquals(other.Properties, Properties)
        && ReferenceEquals(other.Typography, Typography)
        && other.Width.Equals(Width);

    // The height of the middle of lowercase letters above the baseline, where bullets and boxes sit.
    protected double MiddleY(Point origin) => origin.Y + Typography.Ascent - Typography.FontSize * 0.32;
}

// A bullet in place of "- ", "* " or "+ " and the indentation before it. The bullet sits in the last of
// the list columns the run spans, shaped by nesting level like the renderer's list bullets.
internal sealed class AgentComposerBulletRun(
    int length,
    TextRunProperties properties,
    double width,
    AgentComposerTypography typography,
    int level,
    double column
) : AgentComposerGlyphRun(length, properties, width, typography)
{
    private int Level { get; } = level;

    private double Column { get; } = column;

    // How far into its list column a bullet's center sits. A task box that takes a bullet's place is
    // centered there too.
    public static double CenterInColumn(double column) => Math.Round(column * 0.42);

    public override bool SameAs(AgentComposerRun other) =>
        other is AgentComposerBulletRun bullet
        && SameGlyphRun(bullet)
        && bullet.Level == Level
        && bullet.Column.Equals(Column);

    public override void Draw(DrawingContext drawingContext, Point origin)
    {
        IBrush brush = Typography.Foreground ?? Brushes.Gray;
        double size = Math.Round(Typography.FontSize * 0.36);
        var center = new Point(origin.X + Width - Column + CenterInColumn(Column), MiddleY(origin));
        var square = new Rect(center.X - size / 2, center.Y - size / 2, size, size);
        var pen = new Pen(brush, 1);
        switch (Level % 4)
        {
            case 0:
                drawingContext.DrawEllipse(brush, null, center, size / 2, size / 2);
                break;
            case 1:
                drawingContext.DrawEllipse(null, pen, center, size / 2 - 0.5, size / 2 - 0.5);
                break;
            case 2:
                drawingContext.DrawRectangle(brush, null, square);
                break;
            default:
                drawingContext.DrawRectangle(null, pen, square.Deflate(0.5));
                break;
        }
    }
}

// An ordered list marker and the indentation before it, drawn as the number the renderer shows,
// right-aligned in the last list column like the renderer's number column.
internal sealed class AgentComposerNumberRun(
    int length,
    TextRunProperties properties,
    double width,
    AgentComposerTypography typography,
    string label,
    double gap
) : AgentComposerGlyphRun(length, properties, width, typography)
{
    private readonly TextLayout _number = new(
        label,
        typography.Typeface,
        typography.FontSize,
        typography.Foreground,
        fontFeatures: typography.FontFeatures
    );

    private string Label { get; } = label;

    private double Gap { get; } = gap;

    public override bool SameAs(AgentComposerRun other) =>
        other is AgentComposerNumberRun number
        && SameGlyphRun(number)
        && string.Equals(number.Label, Label, StringComparison.Ordinal)
        && number.Gap.Equals(Gap);

    public override void Draw(DrawingContext drawingContext, Point origin)
    {
        double x = origin.X + Width - Gap - _number.WidthIncludingTrailingWhitespace;
        _number.Draw(drawingContext, new Point(x, origin.Y + Typography.Ascent - _number.Baseline));
    }
}

// A check box in place of "[ ]" or "[x]", drawn boxX into the run: at the start of the space the box's
// syntax takes, or where the bullet would be when the box takes its item's bullet's place.
internal sealed class AgentComposerTaskRun(
    int length,
    TextRunProperties properties,
    double width,
    AgentComposerTypography typography,
    bool isChecked,
    double boxX
) : AgentComposerGlyphRun(length, properties, width, typography)
{
    public bool IsChecked { get; } = isChecked;

    private double BoxX { get; } = boxX;

    public static double BoxSize(AgentComposerTypography typography) => Math.Round(typography.FontSize * 0.86);

    public override bool SameAs(AgentComposerRun other) =>
        other is AgentComposerTaskRun task
        && SameGlyphRun(task)
        && task.IsChecked == IsChecked
        && task.BoxX.Equals(BoxX);

    public override void Draw(DrawingContext drawingContext, Point origin)
    {
        double size = BoxSize(Typography);
        double middle = MiddleY(origin);
        var box = new Rect(Math.Round(origin.X + BoxX) + 0.5, Math.Round(middle - size / 2) + 0.5, size - 1, size - 1);
        if (IsChecked)
        {
            drawingContext.DrawRectangle(Typography.TaskCheckedFill, null, box.Inflate(0.5), 3, 3);
            var pen = new Pen(Typography.TaskCheckMark, 1.6, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
            var geometry = new StreamGeometry();
            using (StreamGeometryContext context = geometry.Open())
            {
                context.BeginFigure(new Point(box.X + size * 0.24, box.Y + size * 0.52), false);
                context.LineTo(new Point(box.X + size * 0.42, box.Y + size * 0.7));
                context.LineTo(new Point(box.X + size * 0.76, box.Y + size * 0.3));
                context.EndFigure(false);
            }

            drawingContext.DrawGeometry(null, pen, geometry);
        }
        else
        {
            drawingContext.DrawRectangle(null, new Pen(Typography.TaskBorder, 1), box, 3, 3);
        }
    }
}

// The language of a fenced code block, drawn small in the hidden opening fence's line.
internal sealed class AgentComposerLabelRun(
    int length,
    TextRunProperties properties,
    string text,
    TextLayout label,
    AgentComposerTypography typography
) : AgentComposerGlyphRun(length, properties, Math.Ceiling(label.WidthIncludingTrailingWhitespace), typography)
{
    private string LabelText { get; } = text;

    private TextLayout Label { get; } = label;

    public override bool SameAs(AgentComposerRun other) =>
        other is AgentComposerLabelRun run
        && SameGlyphRun(run)
        && string.Equals(run.LabelText, LabelText, StringComparison.Ordinal)
        && run.Label.MaxWidth.Equals(Label.MaxWidth);

    public override void Draw(DrawingContext drawingContext, Point origin)
    {
        double lineHeight = Typography.Ascent + Typography.Descent;
        Label.Draw(drawingContext, new Point(origin.X, origin.Y + (lineHeight - Label.Height) / 2));
    }
}

// A pipe table drawn as a grid in place of its source, like the timeline renders it.
internal sealed class AgentComposerTableRun(
    int length,
    TextRunProperties properties,
    AgentComposerTableLayout table,
    AgentComposerTypography typography
) : AgentComposerRun(length, properties)
{
    public AgentComposerTableLayout Table { get; } = table;

    public override Size Size => Table.Size;

    // The grid's bottom sits on the line's descent, so the line is exactly as tall as the grid.
    public override double Baseline => Math.Max(0, Table.Size.Height - typography.Descent);

    public override void Draw(DrawingContext drawingContext, Point origin) => Table.Draw(drawingContext, origin);

    // A grid depends on every cell's text, so a table is laid out again whenever the display changes.
    public override bool SameAs(AgentComposerRun other) => false;
}

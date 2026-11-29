using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Media.TextFormatting;

namespace Beutl.Editor.Components.AgentTab.Views;

// Draws the parts of a block that a TextLayout run cannot: the card behind a fenced code block,
// the bar beside a quote, bullets for unordered lists and the line of a thematic break. The layer
// sits behind the text presenter in the composer template and uses the presenter's layout, so it
// scrolls and wraps with the text.
internal sealed class AgentMarkdownBlockLayer : Control
{
    public static readonly StyledProperty<AgentMarkdownTextPresenter?> PresenterProperty =
        AvaloniaProperty.Register<AgentMarkdownBlockLayer, AgentMarkdownTextPresenter?>(nameof(Presenter));

    private AgentMarkdownTextPresenter? _attached;

    static AgentMarkdownBlockLayer()
    {
        AffectsRender<AgentMarkdownBlockLayer>(PresenterProperty);
    }

    public AgentMarkdownTextPresenter? Presenter
    {
        get => GetValue(PresenterProperty);
        set => SetValue(PresenterProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        if (change.Property == PresenterProperty)
            Attach(change.GetNewValue<AgentMarkdownTextPresenter?>());

        base.OnPropertyChanged(change);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Attach(Presenter);
        ActualThemeVariantChanged += OnActualThemeVariantChanged;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        ActualThemeVariantChanged -= OnActualThemeVariantChanged;
        Attach(null);
        base.OnDetachedFromVisualTree(e);
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);

        if (Presenter is not { Blocks.Count: > 0 } presenter)
            return;

        TextLayout layout = presenter.TextLayout;
        if (layout.TextLines.Count == 0)
            return;

        Point origin = presenter.TranslatePoint(default, this) ?? default;
        double width = Math.Max(presenter.Bounds.Width, layout.WidthIncludingTrailingWhitespace);
        double[] lineTops = BuildLineTops(layout);

        IBrush secondary = ResolveBrush("TextFillColorSecondaryBrush", Color.FromRgb(115, 115, 115));
        IBrush divider = ResolveBrush("TextFillColorTertiaryBrush", Color.FromRgb(99, 101, 106));
        IBrush codeFill = ResolveBrush("SolidBackgroundFillColorTertiaryBrush", Color.FromArgb(36, 128, 128, 128));
        IBrush stroke = ResolveBrush("ControlStrokeColorDefaultBrush", Color.FromArgb(48, 128, 128, 128));
        var codePen = new Pen(stroke, 1);
        var dividerPen = new Pen(divider, 1);

        foreach (AgentMarkdownBlock block in presenter.Blocks)
        {
            switch (block.Kind)
            {
                case AgentMarkdownBlockKind.Code:
                    DrawCodeBlock(context, presenter, layout, lineTops, origin, width, block, secondary, codeFill, codePen);
                    break;
                case AgentMarkdownBlockKind.Quote:
                    DrawQuoteBar(context, presenter, layout, lineTops, origin, block, divider);
                    break;
                case AgentMarkdownBlockKind.ListItem:
                    DrawBullet(context, presenter, layout, lineTops, origin, block, secondary);
                    break;
                case AgentMarkdownBlockKind.Rule:
                    DrawRule(context, presenter, layout, lineTops, origin, width, block, dividerPen);
                    break;
                case AgentMarkdownBlockKind.Table:
                    DrawTable(context, presenter, layout, lineTops, origin, width, block, codeFill, stroke, dividerPen);
                    break;
                case AgentMarkdownBlockKind.Image:
                    DrawImagePlaceholder(context, presenter, layout, lineTops, origin, block, secondary, stroke);
                    break;
            }
        }
    }

    private static void DrawCodeBlock(
        DrawingContext context,
        AgentMarkdownTextPresenter presenter,
        TextLayout layout,
        double[] lineTops,
        Point origin,
        double width,
        AgentMarkdownBlock block,
        IBrush secondary,
        IBrush fill,
        IPen pen)
    {
        int first = LineIndexFor(layout, block.Start);
        int last = LineIndexFor(layout, Math.Max(block.Start, block.End - 1));
        double top = origin.Y + lineTops[first];
        double bottom = origin.Y + lineTops[last + 1];
        if (bottom <= top)
            return;

        // Code text is indented by the presenter, so the card can start at the text origin and the
        // glyphs keep a real left padding.
        var rect = new Rect(origin.X, top, width, bottom - top);
        context.DrawRectangle(fill, pen, rect, 6, 6, default);

        bool openingFenceIsActive = presenter.IsEditingActive && presenter.IsCharacterOnActiveLine(block.Start);
        if (!openingFenceIsActive && !string.IsNullOrWhiteSpace(block.Label))
        {
            var label = new TextLayout(
                block.Label.Trim(),
                new Typeface(presenter.FontFamily, presenter.FontStyle, presenter.FontWeight),
                10,
                secondary,
                maxWidth: Math.Max(0, width - 12));
            label.Draw(context, new Point(origin.X + 8, top + 1));
        }
    }

    private static void DrawQuoteBar(
        DrawingContext context,
        AgentMarkdownTextPresenter presenter,
        TextLayout layout,
        double[] lineTops,
        Point origin,
        AgentMarkdownBlock block,
        IBrush brush)
    {
        if (presenter.IsEditingActive && presenter.IsCharacterOnActiveLine(block.MarkerStart))
            return;

        int first = LineIndexFor(layout, block.Start);
        int last = LineIndexFor(layout, Math.Max(block.Start, block.End - 1));
        Rect marker = MarkerRect(layout, block.MarkerStart, 1);
        double x = origin.X + (marker.Width > 0 ? marker.X + 2 : 2);

        for (int line = first; line <= last; line++)
        {
            double top = origin.Y + lineTops[line] + 1;
            double bottom = origin.Y + lineTops[line + 1] - 1;
            if (bottom > top)
                context.FillRectangle(brush, new Rect(x, top, 3, bottom - top));
        }
    }

    private static void DrawBullet(
        DrawingContext context,
        AgentMarkdownTextPresenter presenter,
        TextLayout layout,
        double[] lineTops,
        Point origin,
        AgentMarkdownBlock block,
        IBrush brush)
    {
        string? label = block.Label;
        if (label is not { Length: > 0 } || label[0] is not ('-' or '*' or '+'))
            return;
        if (presenter.IsEditingActive && presenter.IsCharacterOnActiveLine(block.MarkerStart))
            return;

        int line = LineIndexFor(layout, block.MarkerStart);
        Rect marker = MarkerRect(layout, block.MarkerStart, 1);
        double centerX = origin.X + (marker.Width > 0 ? marker.X + marker.Width / 2 : 3);
        double centerY = origin.Y + (lineTops[line] + lineTops[line + 1]) / 2;
        context.DrawEllipse(brush, null, new Point(centerX, centerY), 2.2, 2.2);
    }

    private static void DrawImagePlaceholder(
        DrawingContext context,
        AgentMarkdownTextPresenter presenter,
        TextLayout layout,
        double[] lineTops,
        Point origin,
        AgentMarkdownBlock block,
        IBrush secondary,
        IBrush stroke)
    {
        if (presenter.IsEditingActive
            && presenter.CaretIndex >= block.Start && presenter.CaretIndex <= block.End)
        {
            return;
        }

        int line = LineIndexFor(layout, block.MarkerStart);
        Rect marker = MarkerRect(layout, block.MarkerStart, Math.Max(1, block.MarkerEnd - block.MarkerStart));
        double x = origin.X + (marker.Width > 0 ? marker.X + 1 : 1);
        double top = origin.Y + lineTops[line] + 2;
        double height = Math.Min(11, lineTops[line + 1] - lineTops[line] - 3);
        if (height <= 2)
            return;

        var rect = new Rect(x, top, 11, height);
        context.DrawRectangle(null, new Pen(stroke, 1), rect, 2, 2, default);
        context.DrawEllipse(secondary, null, new Point(x + 3, top + 3), 1.4, 1.4);
        context.DrawLine(new Pen(secondary, 1),
            new Point(x + 2, top + height - 2.5),
            new Point(x + 5, top + height - 5));
        context.DrawLine(new Pen(secondary, 1),
            new Point(x + 5, top + height - 5),
            new Point(x + 9, top + height - 2.5));
    }

    private static void DrawTable(
        DrawingContext context,
        AgentMarkdownTextPresenter presenter,
        TextLayout layout,
        double[] lineTops,
        Point origin,
        double width,
        AgentMarkdownBlock block,
        IBrush fill,
        IBrush stroke,
        IPen dividerPen)
    {
        if (block.Table is not { Rows.Count: > 0 } table || presenter.IsTableEditing(block))
            return;

        int first = LineIndexFor(layout, block.Start);
        int last = LineIndexFor(layout, Math.Max(block.Start, block.End - 1));
        double top = origin.Y + lineTops[first];
        double bottom = origin.Y + lineTops[last + 1];
        if (bottom <= top)
            return;

        int columns = Math.Max(1, Math.Max(table.Columns.Count, table.Rows.Max(row => row.Cells.Count)));
        double[] widths = MeasureColumns(presenter, table, columns, Math.Max(1, width - 2));
        double tableWidth = widths.Sum();
        var columnLefts = new double[columns];
        double running = 0;
        for (int i = 0; i < columns; i++)
        {
            columnLefts[i] = running;
            running += widths[i];
        }

        var tableRect = new Rect(origin.X, top, tableWidth, bottom - top);
        context.DrawRectangle(fill, new Pen(stroke, 1), tableRect, 4, 4, default);

        for (int rowIndex = 0; rowIndex < table.Rows.Count; rowIndex++)
        {
            AgentMarkdownTableRow row = table.Rows[rowIndex];
            int line = LineIndexFor(layout, row.Start);
            double rowTop = origin.Y + lineTops[line];
            double rowBottom = origin.Y + lineTops[line + 1];

            if (row.IsSeparator)
            {
                double y = rowTop + (rowBottom - rowTop) / 2;
                context.DrawLine(dividerPen, new Point(origin.X + 1, y), new Point(origin.X + tableWidth - 1, y));
                continue;
            }

            var typeface = new Typeface(
                presenter.FontFamily, FontStyle.Normal,
                row.IsHeader ? FontWeight.SemiBold : FontWeight.Normal);
            for (int column = 0; column < row.Cells.Count && column < columns; column++)
            {
                string cell = row.Cells[column];
                if (cell.Length == 0)
                    continue;

                double available = Math.Max(0, widths[column] - 8);
                var cellLayout = new TextLayout(
                    cell,
                    typeface,
                    12,
                    presenter.Foreground,
                    maxWidth: available,
                    textWrapping: TextWrapping.NoWrap,
                    textTrimming: TextTrimming.CharacterEllipsis);
                double textWidth = Math.Min(available, cellLayout.WidthIncludingTrailingWhitespace);
                double offset = column < table.Columns.Count
                    ? table.Columns[column] switch
                    {
                        AgentMarkdownTableAlignment.Right => available - textWidth,
                        AgentMarkdownTableAlignment.Center => (available - textWidth) / 2,
                        _ => 0,
                    }
                    : 0;
                cellLayout.Draw(context, new Point(
                    origin.X + columnLefts[column] + 4 + Math.Max(0, offset), rowTop + 1));
            }

            if (rowIndex + 1 < table.Rows.Count)
            {
                double y = rowBottom;
                context.DrawLine(dividerPen, new Point(origin.X + 1, y), new Point(origin.X + tableWidth - 1, y));
            }
        }

        for (int column = 1; column < columns; column++)
        {
            double x = origin.X + columnLefts[column];
            context.DrawLine(dividerPen, new Point(x, top + 1), new Point(x, bottom - 1));
        }
    }

    private static double[] MeasureColumns(
        AgentMarkdownTextPresenter presenter, AgentMarkdownTable table, int columns, double available)
    {
        var minimums = new double[columns];
        var desired = new double[columns];
        foreach (AgentMarkdownTableRow row in table.Rows)
        {
            if (row.IsSeparator)
                continue;

            var typeface = new Typeface(
                presenter.FontFamily, FontStyle.Normal,
                row.IsHeader ? FontWeight.SemiBold : FontWeight.Normal);
            for (int column = 0; column < row.Cells.Count && column < columns; column++)
            {
                string cell = row.Cells[column];
                if (cell.Length == 0)
                    continue;

                var cellLayout = new TextLayout(cell, typeface, 12, presenter.Foreground);
                double width = cellLayout.WidthIncludingTrailingWhitespace + 8;
                desired[column] = Math.Max(desired[column], width);
                if (row.IsHeader)
                    minimums[column] = Math.Max(minimums[column], width);
            }
        }

        for (int i = 0; i < columns; i++)
        {
            minimums[i] = Math.Max(24, minimums[i]);
            desired[i] = Math.Max(desired[i], minimums[i]);
        }

        double minimumTotal = minimums.Sum();
        double desiredTotal = desired.Sum();
        if (desiredTotal <= available)
            return desired;

        if (minimumTotal >= available)
        {
            double scale = available / minimumTotal;
            for (int i = 0; i < columns; i++)
                minimums[i] *= scale;
            return minimums;
        }

        // Headers stay readable; the remaining width is shared by how much longer the body cells
        // want to be. A very long cell therefore truncates instead of squeezing every header.
        double extra = available - minimumTotal;
        double weightTotal = 0;
        var weights = new double[columns];
        for (int i = 0; i < columns; i++)
        {
            weights[i] = Math.Sqrt(Math.Max(0, desired[i] - minimums[i]));
            weightTotal += weights[i];
        }

        for (int i = 0; i < columns; i++)
            minimums[i] += weightTotal > 0 ? extra * weights[i] / weightTotal : extra / columns;
        return minimums;
    }

    private static void DrawRule(
        DrawingContext context,
        AgentMarkdownTextPresenter presenter,
        TextLayout layout,
        double[] lineTops,
        Point origin,
        double width,
        AgentMarkdownBlock block,
        IPen pen)
    {
        if (presenter.IsEditingActive && presenter.IsCharacterOnActiveLine(block.MarkerStart))
            return;

        int line = LineIndexFor(layout, block.Start);
        double y = origin.Y + (lineTops[line] + lineTops[line + 1]) / 2;
        context.DrawLine(pen, new Point(origin.X, y), new Point(origin.X + width, y));
    }

    private static double[] BuildLineTops(TextLayout layout)
    {
        var tops = new double[layout.TextLines.Count + 1];
        for (int i = 0; i < layout.TextLines.Count; i++)
            tops[i + 1] = tops[i] + layout.TextLines[i].Height;
        return tops;
    }

    private static int LineIndexFor(TextLayout layout, int charIndex)
    {
        TextLine lastLine = layout.TextLines[^1];
        int textLength = lastLine.FirstTextSourceIndex + lastLine.Length;
        if (textLength <= 0)
            return 0;

        // Blocks use exclusive ends; a wrapped block should still include the last line it touches.
        int position = Math.Clamp(charIndex, 0, textLength - 1);
        int line = layout.GetLineIndexFromCharacterIndex(position, trailingEdge: false);
        return Math.Clamp(line, 0, layout.TextLines.Count - 1);
    }

    private static Rect MarkerRect(TextLayout layout, int start, int length)
    {
        if (length <= 0 || start < 0)
            return default;

        foreach (Rect rect in layout.HitTestTextRange(start, length))
            return rect;
        return default;
    }

    private IBrush ResolveBrush(string key, Color fallback)
    {
        if (this.TryFindResource(key, ActualThemeVariant, out object? value) && value is IBrush brush)
            return brush;
        return new ImmutableSolidColorBrush(fallback);
    }

    private void Attach(AgentMarkdownTextPresenter? presenter)
    {
        if (ReferenceEquals(_attached, presenter))
            return;

        if (_attached is not null)
        {
            _attached.LayoutUpdated -= OnPresenterLayoutUpdated;
            _attached.PropertyChanged -= OnPresenterPropertyChanged;
        }

        _attached = presenter;
        if (_attached is not null)
        {
            _attached.LayoutUpdated += OnPresenterLayoutUpdated;
            _attached.PropertyChanged += OnPresenterPropertyChanged;
        }

        InvalidateVisual();
    }

    private void OnPresenterLayoutUpdated(object? sender, EventArgs e) => InvalidateVisual();

    private void OnPresenterPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e) => InvalidateVisual();

    private void OnActualThemeVariantChanged(object? sender, EventArgs e) => InvalidateVisual();
}

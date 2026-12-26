using System.Text;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;

namespace Beutl.Editor.Components.AgentTab.Views;

internal enum AgentComposerRunRole : byte
{
    Text,

    // Syntax shown because the caret is at it: dimmed, otherwise styled like its surroundings.
    Marker,

    // IME composition text, underlined like TextPresenter underlines it.
    Preedit,
}

internal readonly record struct AgentComposerRunKey(
    AgentComposerStyle Style,
    byte Heading,
    AgentComposerRunRole Role,
    bool Selected,
    int Token
);

// How a syntax-highlighting token is painted, as the timeline's code blocks paint it.
internal readonly record struct AgentComposerTokenStyle(
    IBrush? Foreground,
    FontStyle? FontStyle,
    FontWeight? FontWeight
);

// The fonts and brushes of one layout, and the run properties built from them.
internal sealed class AgentComposerTypography
{
    // The timeline's heading sizes for its 14 px body text, scaled to the composer's font size.
    private static readonly double[] s_headingScale = [1, 24 / 14d, 20 / 14d, 18 / 14d, 16 / 14d, 16 / 14d, 16 / 14d];

    private readonly Dictionary<AgentComposerRunKey, TextRunProperties> _properties = [];
    private readonly Dictionary<string, double> _widths = new(StringComparer.Ordinal);
    private readonly List<AgentComposerTokenStyle> _tokens = [default];
    private readonly Dictionary<AgentComposerTokenStyle, int> _tokenIds = [];

    public AgentComposerTypography(Typeface typeface, double fontSize, FontFeatureCollection? fontFeatures)
    {
        Typeface = typeface;
        FontSize = fontSize;
        FontFeatures = fontFeatures;
        FontMetrics metrics = typeface.GlyphTypeface.Metrics;
        double scale = fontSize / Math.Max(1, (int)metrics.DesignEmHeight);
        Ascent = Math.Max(1, -metrics.Ascent * scale);
        Descent = Math.Max(0, metrics.Descent * scale);
    }

    public static FontFamily CodeFontFamily { get; } = new("Cascadia Mono, Consolas, Menlo, monospace");

    public Typeface Typeface { get; }

    public double FontSize { get; }

    public FontFeatureCollection? FontFeatures { get; }

    // The prompt font's ascent and descent in pixels.
    public double Ascent { get; }

    public double Descent { get; }

    public IBrush? Foreground { get; init; }

    public IBrush Muted { get; init; } = Brushes.Gray;

    public IBrush Link { get; init; } = Brushes.DodgerBlue;

    public IBrush? SelectionForeground { get; init; }

    public IBrush TaskBorder { get; init; } = Brushes.Gray;

    public IBrush TaskCheckedFill { get; init; } = Brushes.DodgerBlue;

    public IBrush TaskCheckMark { get; init; } = Brushes.White;

    public IBrush TableBackground { get; init; } = Brushes.Transparent;

    public IBrush TableBorder { get; init; } = Brushes.Gray;

    public IBrush CodeChip { get; init; } = Brushes.Transparent;

    public TextRunProperties Default => Get(default);

    // Whether another typography draws text the same: the same fonts and the same brushes.
    public bool LooksLike(AgentComposerTypography other) =>
        Typeface == other.Typeface
        && FontSize.Equals(other.FontSize)
        && ReferenceEquals(FontFeatures, other.FontFeatures)
        && Equals(Foreground, other.Foreground)
        && Equals(Muted, other.Muted)
        && Equals(Link, other.Link)
        && Equals(SelectionForeground, other.SelectionForeground)
        && Equals(TaskBorder, other.TaskBorder)
        && Equals(TaskCheckedFill, other.TaskCheckedFill)
        && Equals(TaskCheckMark, other.TaskCheckMark)
        && Equals(TableBackground, other.TableBackground)
        && Equals(TableBorder, other.TableBorder)
        && Equals(CodeChip, other.CodeChip);

    // The width of one list column: a bullet or number and the gap before the item's content.
    public double ListColumn => Math.Round(FontSize * 1.15);

    public int RegisterToken(AgentComposerTokenStyle style)
    {
        if (!_tokenIds.TryGetValue(style, out int id))
        {
            id = _tokens.Count;
            _tokens.Add(style);
            _tokenIds.Add(style, id);
        }

        return id;
    }

    public TextRunProperties Get(AgentComposerRunKey key)
    {
        if (_properties.TryGetValue(key, out TextRunProperties? properties))
            return properties;

        properties = Create(key);
        _properties.Add(key, properties);
        return properties;
    }

    // The width the given text takes in the prompt's own font.
    public double MeasureWidth(string text)
    {
        if (text.Length == 0)
            return 0;

        if (!_widths.TryGetValue(text, out double width))
        {
            using var layout = new TextLayout(text, Typeface, FontSize, Foreground, fontFeatures: FontFeatures);
            width = layout.WidthIncludingTrailingWhitespace;
            _widths.Add(text, width);
        }

        return width;
    }

    public static double HeadingSize(double fontSize, int level) =>
        fontSize * s_headingScale[Math.Clamp(level, 0, s_headingScale.Length - 1)];

    private TextRunProperties Create(AgentComposerRunKey key)
    {
        AgentComposerStyle style = key.Style;
        bool code =
            (style & (AgentComposerStyle.CodeBlock | AgentComposerStyle.InlineCode | AgentComposerStyle.TableSource))
            != 0;
        FontFamily family = code ? CodeFontFamily : Typeface.FontFamily;
        FontWeight weight = Typeface.Weight;
        FontStyle fontStyle = Typeface.Style;
        if ((style & AgentComposerStyle.Bold) != 0 || key.Heading is >= 1 and <= 4)
            weight = FontWeight.Bold;
        if ((style & AgentComposerStyle.Italic) != 0)
            fontStyle = FontStyle.Italic;

        IBrush? foreground = Foreground;
        if (key.Role == AgentComposerRunRole.Marker || (style & AgentComposerStyle.Muted) != 0)
        {
            foreground = Muted;
        }
        else if ((style & AgentComposerStyle.Link) != 0)
        {
            foreground = Link;
        }
        else if (key.Token > 0 && key.Token < _tokens.Count)
        {
            AgentComposerTokenStyle token = _tokens[key.Token];
            foreground = token.Foreground ?? foreground;
            fontStyle = token.FontStyle ?? fontStyle;
            weight = token.FontWeight ?? weight;
        }

        if (key.Selected && SelectionForeground is not null)
            foreground = SelectionForeground;

        TextDecorationCollection? decorations = null;
        bool underline =
            key.Role == AgentComposerRunRole.Preedit
            || ((style & AgentComposerStyle.Link) != 0 && key.Role == AgentComposerRunRole.Text);
        bool strikethrough = (style & AgentComposerStyle.Strikethrough) != 0 && key.Role != AgentComposerRunRole.Marker;
        if (underline && strikethrough)
        {
            decorations =
            [
                new TextDecoration { Location = TextDecorationLocation.Underline },
                new TextDecoration { Location = TextDecorationLocation.Strikethrough },
            ];
        }
        else if (underline)
        {
            decorations = TextDecorations.Underline;
        }
        else if (strikethrough)
        {
            decorations = TextDecorations.Strikethrough;
        }

        return new GenericTextRunProperties(
            new Typeface(family, fontStyle, weight, Typeface.Stretch, Typeface.FontVariations),
            HeadingSize(FontSize, key.Heading),
            decorations,
            foreground,
            fontFeatures: FontFeatures
        );
    }
}

// A hidden piece of syntax as it is laid out: Start is its position in the displayed text, which is
// the prompt with any IME composition inserted at the caret.
internal readonly record struct AgentComposerHiddenSyntax(AgentComposerMarker Marker, int Start, DrawableTextRun Run);

// What one layout of the composer shows: the displayed text, which syntax is hidden, and the blocks the
// decoration layer draws, all in displayed-text positions.
internal sealed class AgentComposerDisplay
{
    private readonly int _preeditStart;
    private readonly int _preeditLength;
    private readonly AgentComposerTypography _typography;
    private readonly AgentComposerTextSource _source;

    private AgentComposerDisplay(
        string text,
        AgentComposerMarkdownDocument document,
        int preeditStart,
        int preeditLength,
        IReadOnlyList<bool> revealed,
        IReadOnlyList<AgentComposerHiddenSyntax> hidden,
        AgentComposerTypography typography,
        AgentComposerTextSource source
    )
    {
        Text = text;
        Document = document;
        _preeditStart = preeditStart;
        _preeditLength = preeditLength;
        Revealed = revealed;
        Hidden = hidden;
        _typography = typography;
        _source = source;
        Blocks = document
            .Blocks.Select(block => block with { Start = ToDisplay(block.Start), End = ToDisplayEnd(block.End) })
            .ToArray();
    }

    public string Text { get; }

    public AgentComposerMarkdownDocument Document { get; }

    // Whether each of Document.Markers shows its raw syntax.
    public IReadOnlyList<bool> Revealed { get; }

    public IReadOnlyList<AgentComposerHiddenSyntax> Hidden { get; }

    public IReadOnlyList<AgentComposerBlock> Blocks { get; }

    public ITextSource Source => _source;

    // Shows the prompt from selectionStart to selectionEnd in the selection color, unless an IME composition
    // is open. Returns the first displayed position whose color changes, or -1 when none does.
    public int Select(int selectionStart, int selectionEnd)
    {
        int low = Math.Min(selectionStart, selectionEnd);
        int high = Math.Max(selectionStart, selectionEnd);
        (int Start, int End) selection =
            _preeditStart < 0 && _typography.SelectionForeground is not null && high > low ? (low, high) : default;
        (int Start, int End) shown = _source.Selection;
        _source.Selection = selection;
        return SelectionChange(shown, selection);
    }

    // The first displayed position where this display shows something other than an earlier one did: other
    // text, another style or selection color, or another inline object. -1 when they show the same. What
    // was shaped for the earlier display before that position looks the same in this one.
    public int FirstDifference(AgentComposerDisplay earlier)
    {
        int text = Text.AsSpan().CommonPrefixLength(earlier.Text);
        if (text == Text.Length && text == earlier.Text.Length)
            text = -1;

        return Earliest(
            Earliest(text, _source.FirstDifference(earlier._source)),
            SelectionChange(earlier._source.Selection, _source.Selection)
        );

        static int Earliest(int a, int b) =>
            a < 0 ? b
            : b < 0 ? a
            : Math.Min(a, b);
    }

    // Where the paragraph that TextFormatter lays out with the given displayed position starts: after the
    // last newline before it that is in the text rather than inside an inline object, such as a table.
    public int ParagraphStart(int position)
    {
        int index = Math.Clamp(position, 0, Text.Length);
        while (index > 0)
        {
            int newline = Text.LastIndexOf('\n', index - 1);
            if (newline < 0)
                return 0;
            if (!IsHidden(newline))
                return newline + 1;
            index = newline;
        }

        return 0;
    }

    private static int SelectionChange((int Start, int End) before, (int Start, int End) after)
    {
        if (before == after)
            return -1;
        if (before.End <= before.Start)
            return after.Start;
        if (after.End <= after.Start)
            return before.Start;
        return before.Start != after.Start ? Math.Min(before.Start, after.Start) : Math.Min(before.End, after.End);
    }

    private bool IsHidden(int position)
    {
        int low = 0;
        int high = Hidden.Count - 1;
        while (low <= high)
        {
            int middle = low + (high - low) / 2;
            AgentComposerHiddenSyntax hidden = Hidden[middle];
            if (position < hidden.Start)
                high = middle - 1;
            else if (position >= hidden.Start + hidden.Run.Length)
                low = middle + 1;
            else
                return true;
        }

        return false;
    }

    public int ToDisplay(int position) =>
        _preeditStart >= 0 && position >= _preeditStart ? position + _preeditLength : position;

    public int ToDisplayEnd(int position) =>
        _preeditStart >= 0 && position > _preeditStart ? position + _preeditLength : position;

    public int ToSource(int position)
    {
        if (_preeditStart < 0 || position < _preeditStart)
            return position;
        return position < _preeditStart + _preeditLength ? _preeditStart : position - _preeditLength;
    }

    // Where the content of the line starting at the given displayed position begins, or -1. A composition
    // typed at the content's first character is the start of that content, so it does not move it.
    public int HangingContentStart(int displayLineStart)
    {
        int source = ToSource(displayLineStart);
        return Document.HangingContentStarts.TryGetValue(source, out int content) ? ToDisplayEnd(content) : -1;
    }

    public static AgentComposerDisplay Create(
        AgentComposerMarkdownDocument document,
        IReadOnlyList<bool> revealed,
        AgentComposerTypography typography,
        int[]? tokens,
        string? preedit,
        int caret,
        double maxWidth
    )
    {
        string text = document.Text;
        bool composing = !string.IsNullOrEmpty(preedit);
        int insert = composing ? Math.Clamp(caret, 0, text.Length) : -1;
        int preeditLength = composing ? preedit!.Length : 0;
        string display = composing ? string.Concat(text.AsSpan(0, insert), preedit, text.AsSpan(insert)) : text;
        int Shift(int position) => composing && position >= insert ? position + preeditLength : position;

        // Numbers of one list share a column wide enough for the widest of them.
        var numberColumns = new Dictionary<int, double>();
        foreach (AgentComposerMarker marker in document.Markers)
        {
            if (marker.Kind == AgentComposerMarkerKind.Number && marker.Label is { } label)
            {
                double width = typography.MeasureWidth(label) + Math.Round(typography.FontSize * 0.35);
                numberColumns[marker.Group] = Math.Max(numberColumns.GetValueOrDefault(marker.Group), width);
            }
        }

        var revealedChars = new bool[text.Length];
        var hidden = new List<AgentComposerHiddenSyntax>();
        var shown = new bool[document.Markers.Count];
        int coveredUntil = 0;
        for (int i = 0; i < document.Markers.Count; i++)
        {
            AgentComposerMarker marker = document.Markers[i];
            bool reveal = i < revealed.Count && revealed[i];
            // A composition can only start where nothing is hidden; reveal anything it would split.
            if (composing && marker.Start < insert && insert < marker.End)
                reveal = true;

            if (reveal)
            {
                shown[i] = true;
                Array.Fill(revealedChars, true, marker.Start, marker.Length);
                continue;
            }

            if (marker.Start < coveredUntil)
                continue;

            DrawableTextRun run = CreateRun(marker, document, typography, maxWidth, numberColumns);
            hidden.Add(new AgentComposerHiddenSyntax(marker, Shift(marker.Start), run));
            coveredUntil = marker.End;
        }

        AgentComposerStyle preeditStyle = AgentComposerStyle.None;
        byte preeditHeading = 0;
        if (composing && insert > 0 && insert < text.Length)
        {
            preeditStyle =
                document.Styles[insert - 1]
                & document.Styles[insert]
                & ~(AgentComposerStyle.Muted | AgentComposerStyle.TableSource);
            if (document.HeadingLevels[insert - 1] == document.HeadingLevels[insert])
                preeditHeading = document.HeadingLevels[insert];
        }

        AgentComposerRunKey KeyAt(int position)
        {
            if (composing && position >= insert && position < insert + preeditLength)
                return new AgentComposerRunKey(preeditStyle, preeditHeading, AgentComposerRunRole.Preedit, false, 0);

            int source = composing && position >= insert ? position - preeditLength : position;
            return new AgentComposerRunKey(
                document.Styles[source],
                document.HeadingLevels[source],
                revealedChars[source] ? AgentComposerRunRole.Marker : AgentComposerRunRole.Text,
                false,
                tokens is not null && source < tokens.Length ? tokens[source] : 0
            );
        }

        var segments = new List<AgentComposerTextSource.Segment>();
        int hiddenIndex = 0;
        int position = 0;
        while (position < display.Length)
        {
            if (hiddenIndex < hidden.Count && hidden[hiddenIndex].Start == position)
            {
                DrawableTextRun run = hidden[hiddenIndex++].Run;
                segments.Add(new AgentComposerTextSource.Segment(position, run.Length, null, run));
                position += run.Length;
                continue;
            }

            int limit = hiddenIndex < hidden.Count ? hidden[hiddenIndex].Start : display.Length;
            AgentComposerRunKey key = KeyAt(position);
            int end = position + 1;
            while (end < limit && KeyAt(end) == key)
                end++;
            segments.Add(new AgentComposerTextSource.Segment(position, end - position, typography.Get(key), null, key));
            position = end;
        }

        // TextLayout puts the position after a line's last inline object at that object's left edge, so a
        // prompt that ends in a hidden marker, such as the bullet of an item just started, would show its
        // caret before the bullet. A zero-width space after the marker gives the end of the prompt an edge
        // to land on. It is only shown: every position of the prompt comes before it.
        if (segments is [.., { Run: not null }])
        {
            segments.Add(new AgentComposerTextSource.Segment(display.Length, 1, typography.Default, null));
            display += "\u200B";
        }

        return new AgentComposerDisplay(
            display,
            document,
            insert,
            preeditLength,
            shown,
            hidden,
            typography,
            new AgentComposerTextSource(display, segments.ToArray(), typography)
        );
    }

    private static DrawableTextRun CreateRun(
        AgentComposerMarker marker,
        AgentComposerMarkdownDocument document,
        AgentComposerTypography typography,
        double maxWidth,
        IReadOnlyDictionary<int, double> numberColumns
    )
    {
        TextRunProperties properties = typography.Default;
        string raw = document.Text.Substring(marker.Start, marker.Length);
        switch (marker.Kind)
        {
            case AgentComposerMarkerKind.CodeDelimiter:
                return new AgentComposerHiddenRun(marker.Length, properties, Math.Round(typography.FontSize * 0.22));
            case AgentComposerMarkerKind.Quote:
                return new AgentComposerHiddenRun(marker.Length, properties, typography.MeasureWidth(raw));
            case AgentComposerMarkerKind.Bullet:
            {
                double column = typography.ListColumn;
                double width = Math.Max(typography.MeasureWidth(raw), column * marker.Columns);
                // A task box that takes the bullet's place fills the bullet's column, so its item's text
                // starts where the other items' text does.
                return marker.IsTaskBullet
                    ? new AgentComposerHiddenRun(marker.Length, properties, width - column)
                    : new AgentComposerBulletRun(marker.Length, properties, width, typography, marker.Level, column);
            }
            case AgentComposerMarkerKind.Number when marker.Label is { } label:
            {
                double gap = Math.Round(typography.FontSize * 0.35);
                double last = Math.Max(typography.ListColumn, numberColumns.GetValueOrDefault(marker.Group));
                double width = Math.Max(
                    typography.MeasureWidth(raw),
                    typography.ListColumn * (marker.Columns - 1) + last
                );
                return new AgentComposerNumberRun(marker.Length, properties, width, typography, label, gap);
            }
            case AgentComposerMarkerKind.Task:
            {
                double size = AgentComposerTaskRun.BoxSize(typography);
                if (marker.IsTaskBullet)
                {
                    // In the bullet's column, centered where the bullet would be.
                    double column = typography.ListColumn;
                    double boxX = Math.Max(0, AgentComposerBulletRun.CenterInColumn(column) - size / 2);
                    return new AgentComposerTaskRun(
                        marker.Length,
                        properties,
                        column,
                        typography,
                        marker.IsChecked,
                        boxX
                    );
                }

                // Checked and unchecked boxes take the same width, so their items' text lines up.
                double width = Math.Max(
                    Math.Max(typography.MeasureWidth("[ ]"), typography.MeasureWidth("[x]")),
                    size + 2
                );
                return new AgentComposerTaskRun(marker.Length, properties, width, typography, marker.IsChecked, 0);
            }
            case AgentComposerMarkerKind.FenceOpen when marker.Label is { Length: > 0 } label:
                var labelLayout = new TextLayout(
                    label,
                    typography.Typeface,
                    Math.Max(1, typography.FontSize - 2),
                    typography.Muted,
                    maxWidth: double.IsFinite(maxWidth) ? Math.Max(1, maxWidth - 16) : double.PositiveInfinity,
                    textTrimming: TextTrimming.CharacterEllipsis
                );
                return new AgentComposerLabelRun(marker.Length, properties, label, labelLayout, typography);
            case AgentComposerMarkerKind.Table when marker.Table is { } table:
                double prefix = typography.MeasureWidth(LinePrefix(document.Text, marker.Start));
                double available = double.IsFinite(maxWidth) ? maxWidth - prefix - 1 : 100_000;
                var tableLayout = AgentComposerTableLayout.Create(table, document, typography, Math.Max(80, available));
                return new AgentComposerTableRun(marker.Length, properties, tableLayout, typography);
            default:
                return new AgentComposerHiddenRun(marker.Length, properties);
        }
    }

    private static string LinePrefix(string text, int position) =>
        text[AgentComposerListText.LineStart(text, position)..position];
}

// Hands a TextLayout the composer's runs: styled text between the hidden syntax, and one inline object
// for each piece of hidden syntax.
internal sealed class AgentComposerTextSource(
    string text,
    AgentComposerTextSource.Segment[] segments,
    AgentComposerTypography? typography = null
) : ITextSource
{
    // A stretch of text in one style, or an inline object. Key is the style the text's properties were
    // made from, so a selection can take the same style in the selection color.
    internal readonly record struct Segment(
        int Start,
        int Length,
        TextRunProperties? Properties,
        DrawableTextRun? Run,
        AgentComposerRunKey Key = default
    );

    // The text drawn in the selection color, from Start up to End.
    public (int Start, int End) Selection { get; set; }

    // The first position where these segments and another source's differ, or -1 when they are the same.
    // Inline objects that draw the same count as the same.
    public int FirstDifference(AgentComposerTextSource other)
    {
        Segment[] mine = segments;
        Segment[] theirs = other.Segments;
        int count = Math.Min(mine.Length, theirs.Length);
        for (int i = 0; i < count; i++)
        {
            Segment a = mine[i];
            Segment b = theirs[i];
            bool same =
                a.Start == b.Start
                && a.Key == b.Key
                && ReferenceEquals(a.Properties, b.Properties)
                && (a.Run, b.Run) switch
                {
                    (null, null) => true,
                    (AgentComposerRun run, AgentComposerRun earlier) => run.SameAs(earlier),
                    _ => false,
                };
            if (!same)
                return Math.Min(a.Start, b.Start);

            // Text in one style stays the same as far as the shorter stretch goes, as when typing at the end of
            // a plain prompt makes its one stretch longer. Inline objects that draw the same have one length.
            if (a.Length != b.Length)
                return Math.Min(a.Start + a.Length, b.Start + b.Length);
        }

        if (mine.Length == theirs.Length)
            return -1;
        return mine.Length > count ? mine[count].Start : theirs[count].Start;
    }

    private Segment[] Segments => segments;

    public TextRun? GetTextRun(int textSourceIndex)
    {
        if ((uint)textSourceIndex >= (uint)text.Length || segments.Length == 0)
            return null;

        int low = 0;
        int high = segments.Length - 1;
        while (low < high)
        {
            int middle = (low + high + 1) / 2;
            if (segments[middle].Start <= textSourceIndex)
                low = middle;
            else
                high = middle - 1;
        }

        Segment segment = segments[low];
        int end = segment.Start + segment.Length;
        if (segment.Run is { } run)
        {
            return textSourceIndex == segment.Start
                ? run
                : new AgentComposerHiddenRun(end - textSourceIndex, run.Properties!);
        }

        TextRunProperties properties = segment.Properties!;
        (int selectionStart, int selectionEnd) = Selection;
        if (typography is not null && selectionEnd > selectionStart)
        {
            if (textSourceIndex < selectionStart)
            {
                end = Math.Min(end, selectionStart);
            }
            else if (textSourceIndex < selectionEnd)
            {
                end = Math.Min(end, selectionEnd);
                properties = typography.Get(segment.Key with { Selected = true });
            }
        }

        return new TextCharacters(text.AsMemory(textSourceIndex, end - textSourceIndex), properties);
    }
}

// A pipe table laid out as the timeline renders it: a rounded card, column widths from the cells' text,
// a rule under every row and a heavier one under the header, and the column alignments from the
// delimiter row. Cells show their inline Markdown formatted, without its syntax.
internal sealed class AgentComposerTableLayout
{
    private const double PaddingX = 8;
    private const double PaddingY = 6;
    private const double CellPaddingRight = 10;
    private const double CellPaddingY = 3;
    private const double MinimumColumnWidth = 24;

    private readonly AgentComposerTypography _typography;
    private readonly Row[] _rows;
    private readonly double[] _columnLefts;
    private readonly double[] _columnWidths;
    private readonly IReadOnlyList<AgentComposerColumnAlignment> _alignments;

    private AgentComposerTableLayout(
        AgentComposerTypography typography,
        Row[] rows,
        double[] columnWidths,
        IReadOnlyList<AgentComposerColumnAlignment> alignments
    )
    {
        _typography = typography;
        _rows = rows;
        _columnWidths = columnWidths;
        _alignments = alignments;
        _columnLefts = new double[columnWidths.Length];
        double x = PaddingX;
        for (int i = 0; i < columnWidths.Length; i++)
        {
            _columnLefts[i] = x;
            x += columnWidths[i] + CellPaddingRight;
        }

        double y = PaddingY;
        foreach (Row row in rows)
        {
            row.Top = y;
            y += row.Height;
        }

        Size = new Size(Math.Ceiling(x + PaddingX), Math.Ceiling(y + PaddingY));
    }

    public Size Size { get; }

    public static AgentComposerTableLayout Create(
        AgentComposerTable table,
        AgentComposerMarkdownDocument document,
        AgentComposerTypography typography,
        double availableWidth
    )
    {
        int columns = Math.Max(table.Columns.Count, table.Rows.Max(row => row.Cells.Count));
        var cells = table
            .Rows.Select(row => row.Cells.Select(cell => CellContent.Create(document, cell, row.IsHeader)).ToArray())
            .ToArray();

        var natural = new double[columns];
        var header = new double[columns];
        for (int r = 0; r < cells.Length; r++)
        {
            for (int c = 0; c < cells[r].Length && c < columns; c++)
            {
                double width = cells[r][c].Measure(typography);
                natural[c] = Math.Max(natural[c], width);
                if (table.Rows[r].IsHeader)
                    header[c] = Math.Max(header[c], width);
            }
        }

        double content = Math.Max(
            columns * MinimumColumnWidth,
            availableWidth - PaddingX * 2 - CellPaddingRight * columns
        );
        double[] widths = FitColumns(natural, header, content);

        var rows = new Row[cells.Length];
        for (int r = 0; r < cells.Length; r++)
        {
            var layouts = new TextLayout?[columns];
            var cellsOfRow = new CellContent?[columns];
            double height = typography.Ascent + typography.Descent;
            for (int c = 0; c < cells[r].Length && c < columns; c++)
            {
                TextLayout layout = cells[r][c].Layout(typography, widths[c]);
                layouts[c] = layout;
                cellsOfRow[c] = cells[r][c];
                height = Math.Max(height, layout.Height);
            }

            bool isHeader = table.Rows[r].IsHeader;
            rows[r] = new Row(isHeader, layouts, cellsOfRow, height + CellPaddingY * 2 + (isHeader ? 2 : 1));
        }

        return new AgentComposerTableLayout(typography, rows, widths, table.Columns);
    }

    // Column widths: the cells' own widths when they fit; otherwise headers keep their width and the
    // rest is shared by how much more the body cells want, so one long cell wraps instead of squeezing
    // every column.
    private static double[] FitColumns(double[] natural, double[] header, double available)
    {
        int count = natural.Length;
        var widths = new double[count];
        double total = 0;
        for (int i = 0; i < count; i++)
        {
            widths[i] = Math.Max(MinimumColumnWidth, Math.Ceiling(natural[i]));
            total += widths[i];
        }

        if (total <= available)
            return widths;

        var minimums = new double[count];
        double minimumTotal = 0;
        for (int i = 0; i < count; i++)
        {
            minimums[i] = Math.Clamp(Math.Ceiling(header[i]), MinimumColumnWidth, widths[i]);
            minimumTotal += minimums[i];
        }

        if (minimumTotal >= available)
        {
            double scale = available / minimumTotal;
            for (int i = 0; i < count; i++)
                widths[i] = Math.Max(MinimumColumnWidth, Math.Floor(minimums[i] * scale));
            return widths;
        }

        double extra = available - minimumTotal;
        double weightTotal = 0;
        var weights = new double[count];
        for (int i = 0; i < count; i++)
        {
            weights[i] = Math.Sqrt(Math.Max(0, widths[i] - minimums[i]));
            weightTotal += weights[i];
        }

        for (int i = 0; i < count; i++)
        {
            double share = weightTotal > 0 ? extra * weights[i] / weightTotal : extra / count;
            widths[i] = Math.Floor(Math.Min(widths[i], minimums[i] + share));
        }

        return widths;
    }

    public void Draw(DrawingContext context, Point origin)
    {
        var bounds = new Rect(origin, Size);
        context.DrawRectangle(
            _typography.TableBackground,
            new Pen(_typography.TableBorder, 1),
            bounds.Deflate(0.5),
            6,
            6
        );

        foreach (Row row in _rows)
        {
            double top = origin.Y + row.Top;
            for (int c = 0; c < row.Layouts.Length; c++)
            {
                if (row.Layouts[c] is not { } layout || row.Cells[c] is not { } cell)
                    continue;

                double free = Math.Max(0, _columnWidths[c] - layout.WidthIncludingTrailingWhitespace);
                double offset = (c < _alignments.Count ? _alignments[c] : AgentComposerColumnAlignment.Default) switch
                {
                    AgentComposerColumnAlignment.Center => free / 2,
                    AgentComposerColumnAlignment.Right => free,
                    _ => 0,
                };
                double rule = row.IsHeader ? 2 : 1;
                var textOrigin = new Point(
                    origin.X + _columnLefts[c] + offset,
                    top + row.Height - rule - CellPaddingY - layout.Height
                );
                cell.DrawChips(context, layout, textOrigin, _typography.CodeChip);
                layout.Draw(context, textOrigin);
            }

            double thickness = row.IsHeader ? 2 : 1;
            double y = top + row.Height - thickness / 2;
            context.DrawLine(
                new Pen(_typography.TableBorder, thickness),
                new Point(origin.X + PaddingX, y),
                new Point(origin.X + Size.Width - PaddingX, y)
            );
        }
    }

    // The source position of the cell under a point given relative to the table's top left.
    public bool TryHitCell(Point point, out int position)
    {
        position = -1;
        foreach (Row row in _rows)
        {
            if (point.Y < row.Top || point.Y >= row.Top + row.Height)
                continue;

            int column = 0;
            for (int c = 0; c < _columnLefts.Length; c++)
            {
                if (point.X >= _columnLefts[c] - CellPaddingRight / 2)
                    column = c;
            }

            for (int c = column; c >= 0; c--)
            {
                if (row.Cells[c] is { } cell)
                {
                    position = cell.SourceStart;
                    return true;
                }
            }
        }

        return false;
    }

    private sealed class Row(bool isHeader, TextLayout?[] layouts, CellContent?[] cells, double height)
    {
        public bool IsHeader { get; } = isHeader;

        public TextLayout?[] Layouts { get; } = layouts;

        public CellContent?[] Cells { get; } = cells;

        public double Height { get; } = height;

        public double Top { get; set; }
    }

    // A cell's text without its inline syntax, with each character's style.
    private sealed class CellContent
    {
        private readonly string _text;
        private readonly AgentComposerStyle[] _styles;
        private readonly bool _isHeader;

        private CellContent(string text, AgentComposerStyle[] styles, bool isHeader, int sourceStart)
        {
            _text = text;
            _styles = styles;
            _isHeader = isHeader;
            SourceStart = sourceStart;
        }

        public int SourceStart { get; }

        public static CellContent Create(
            AgentComposerMarkdownDocument document,
            AgentComposerTableCell cell,
            bool isHeader
        )
        {
            var text = new StringBuilder(cell.End - cell.Start);
            var styles = new List<AgentComposerStyle>(cell.End - cell.Start);
            // The cell's syntax is the markers that start in it. Markers are sorted by start, so the scan
            // starts at the first of them, past the table's own marker and the earlier cells' markers.
            IReadOnlyList<AgentComposerMarker> markers = document.Markers;
            int markerIndex = FirstMarkerFrom(markers, cell.Start);
            int hiddenEnd = cell.Start;
            for (int i = cell.Start; i < cell.End; i++)
            {
                for (; markerIndex < markers.Count && markers[markerIndex].Start <= i; markerIndex++)
                {
                    if (markers[markerIndex].Kind != AgentComposerMarkerKind.Table)
                        hiddenEnd = Math.Max(hiddenEnd, markers[markerIndex].End);
                }

                if (i < hiddenEnd)
                    continue;

                text.Append(document.Text[i]);
                styles.Add(document.Styles[i] & ~(AgentComposerStyle.TableSource | AgentComposerStyle.Muted));
            }

            return new CellContent(text.ToString(), styles.ToArray(), isHeader, cell.Start);
        }

        private static int FirstMarkerFrom(IReadOnlyList<AgentComposerMarker> markers, int position)
        {
            int low = 0;
            int high = markers.Count;
            while (low < high)
            {
                int middle = low + (high - low) / 2;
                if (markers[middle].Start < position)
                    low = middle + 1;
                else
                    high = middle;
            }

            return low;
        }

        public double Measure(AgentComposerTypography typography)
        {
            using TextLayout layout = Layout(typography, double.PositiveInfinity);
            return layout.WidthIncludingTrailingWhitespace;
        }

        public TextLayout Layout(AgentComposerTypography typography, double width)
        {
            var segments = new List<AgentComposerTextSource.Segment>();
            int start = 0;
            while (start < _text.Length)
            {
                AgentComposerStyle style =
                    _styles[start] | (_isHeader ? AgentComposerStyle.Bold : AgentComposerStyle.None);
                int end = start + 1;
                while (
                    end < _text.Length
                    && (_styles[end] | (_isHeader ? AgentComposerStyle.Bold : AgentComposerStyle.None)) == style
                )
                    end++;
                segments.Add(
                    new AgentComposerTextSource.Segment(
                        start,
                        end - start,
                        typography.Get(new AgentComposerRunKey(style, 0, AgentComposerRunRole.Text, false, 0)),
                        null
                    )
                );
                start = end;
            }

            var paragraph = new GenericTextParagraphProperties(
                typography.Get(
                    new AgentComposerRunKey(
                        _isHeader ? AgentComposerStyle.Bold : AgentComposerStyle.None,
                        0,
                        AgentComposerRunRole.Text,
                        false,
                        0
                    )
                ),
                TextAlignment.Left,
                double.IsFinite(width) ? TextWrapping.Wrap : TextWrapping.NoWrap
            );
            return new TextLayout(
                new AgentComposerTextSource(_text, segments.ToArray()),
                paragraph,
                null,
                double.IsFinite(width) ? Math.Max(1, width) : double.PositiveInfinity
            );
        }

        public void DrawChips(DrawingContext context, TextLayout layout, Point origin, IBrush brush)
        {
            int start = 0;
            while (start < _styles.Length)
            {
                if ((_styles[start] & AgentComposerStyle.InlineCode) == 0)
                {
                    start++;
                    continue;
                }

                int end = start;
                while (end < _styles.Length && (_styles[end] & AgentComposerStyle.InlineCode) != 0)
                    end++;
                foreach (Rect rect in layout.HitTestTextRange(start, end - start))
                    context.DrawRectangle(brush, null, rect.Translate(origin).Inflate(new Thickness(3, 0)), 4, 4);
                start = end;
            }
        }
    }
}

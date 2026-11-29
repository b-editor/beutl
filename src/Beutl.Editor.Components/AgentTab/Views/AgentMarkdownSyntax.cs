using System;
using System.Collections.Generic;

namespace Beutl.Editor.Components.AgentTab.Views;

// The character ranges the composer paints: syntax characters to hide, the emphasis, code,
// heading and link runs they surround, and the line-level blocks the block layer decorates.
// A composer prompt is small and line-oriented, so the parser is a deliberately small subset of
// CommonMark rather than a full document parse.
[Flags]
internal enum AgentMarkdownStyle : uint
{
    None = 0,
    Bold = 1 << 0,
    Italic = 1 << 1,
    Strikethrough = 1 << 2,
    Code = 1 << 3,
    Link = 1 << 4,
    Heading1 = 1 << 5,
    Heading2 = 1 << 6,
    Heading3 = 1 << 7,
    Heading4 = 1 << 8,
    Heading5 = 1 << 9,
    Heading6 = 1 << 10,
    Quote = 1 << 11,
    Marker = 1 << 12,
    Fence = 1 << 13,
    FenceLine = 1 << 14,
    ListMarker = 1 << 15,
    Rule = 1 << 16,
    Preedit = 1 << 17,
    // Block markers keep the width of the characters they hide so the block layer can draw a
    // bullet, quote bar or rule in the same gutter the raw syntax would have occupied.
    InvisibleMarker = 1 << 18,
    // Inline syntax is shown only around the caret so a one-line prompt still reads as formatted.
    InlineMarker = 1 << 19,
    BlockSpacing = 1 << 20,
    ReferenceDefinition = 1 << 21,
    TableText = 1 << 22,
    Image = 1 << 23,
}

internal enum AgentMarkdownBlockKind
{
    Code,
    Quote,
    ListItem,
    Rule,
    Table,
    Image,
}

internal enum AgentMarkdownTableAlignment
{
    Left,
    Center,
    Right,
}

internal sealed class AgentMarkdownTable
{
    public AgentMarkdownTable(
        IReadOnlyList<AgentMarkdownTableRow> rows,
        IReadOnlyList<AgentMarkdownTableAlignment> columns)
    {
        Rows = rows;
        Columns = columns;
    }

    public IReadOnlyList<AgentMarkdownTableRow> Rows { get; }
    public IReadOnlyList<AgentMarkdownTableAlignment> Columns { get; }
}

internal sealed class AgentMarkdownTableRow
{
    public AgentMarkdownTableRow(int start, IReadOnlyList<string> cells, bool isHeader, bool isSeparator)
    {
        Start = start;
        Cells = cells;
        IsHeader = isHeader;
        IsSeparator = isSeparator;
    }

    public int Start { get; }
    public IReadOnlyList<string> Cells { get; }
    public bool IsHeader { get; }
    public bool IsSeparator { get; }
}

internal readonly record struct AgentMarkdownBlock(
    AgentMarkdownBlockKind Kind,
    int Start,
    int End,
    int MarkerStart,
    int MarkerEnd,
    string? Label = null,
    AgentMarkdownTable? Table = null)
{
    public int MarkerLength => MarkerEnd - MarkerStart;
}

internal readonly record struct AgentMarkdownDocument(
    AgentMarkdownStyle[] Styles,
    IReadOnlyList<AgentMarkdownBlock> Blocks);

internal static class AgentMarkdownSyntax
{
    public static AgentMarkdownStyle[] Parse(string text) => ParseDocument(text).Styles;

    public static AgentMarkdownDocument ParseDocument(string text)
    {
        var styles = new AgentMarkdownStyle[text.Length];
        var blocks = new List<AgentMarkdownBlock>();
        bool inFence = false;
        char fenceChar = '`';
        int fenceLength = 0;
        int fenceStart = 0;
        string? fenceLabel = null;
        bool previousCanBeSetext = false;
        int previousContentStart = 0;
        int previousContentEnd = 0;

        int position = 0;
        while (position < text.Length)
        {
            int lineEnd = text.IndexOf('\n', position);
            if (lineEnd < 0)
                lineEnd = text.Length;

            int contentEnd = lineEnd;
            if (contentEnd > position && text[contentEnd - 1] == '\r')
                contentEnd--;

            if (inFence)
            {
                previousCanBeSetext = false;
                if (IsFenceLine(text, position, contentEnd, fenceChar, fenceLength))
                {
                    Mark(styles, position, Math.Min(lineEnd + 1, text.Length) - position,
                        AgentMarkdownStyle.FenceLine | AgentMarkdownStyle.Marker);
                    blocks.Add(new AgentMarkdownBlock(
                        AgentMarkdownBlockKind.Code,
                        fenceStart,
                        Math.Min(lineEnd + 1, text.Length),
                        fenceStart,
                        fenceStart,
                        fenceLabel));
                    inFence = false;
                }
                else
                {
                    Mark(styles, position, contentEnd - position, AgentMarkdownStyle.Fence);
                }
            }
            else if (TryFenceStart(text, position, contentEnd, out char startChar, out int startLength)
                     && HasFenceClose(text, lineEnd + 1, startChar, startLength))
            {
                previousCanBeSetext = false;
                Mark(styles, position, Math.Min(lineEnd + 1, text.Length) - position,
                    AgentMarkdownStyle.FenceLine | AgentMarkdownStyle.Marker);
                inFence = true;
                fenceChar = startChar;
                fenceLength = startLength;
                fenceStart = position;
                fenceLabel = text[(position + startLength)..contentEnd].Trim();
            }
            else
            {
                int contentStart = SkipIndent(text, position, contentEnd);
                if (TryParseTable(text, position, contentEnd, lineEnd, styles, blocks, out int tableEnd))
                {
                    previousCanBeSetext = false;
                    position = tableEnd;
                    continue;
                }
                if (previousCanBeSetext
                    && TrySetextLevel(text, contentStart, contentEnd, out int level))
                {
                    Mark(styles, previousContentStart, previousContentEnd - previousContentStart,
                        HeadingFor(level));
                    Mark(styles, contentStart, contentEnd - contentStart,
                        AgentMarkdownStyle.Rule | AgentMarkdownStyle.Marker | AgentMarkdownStyle.InvisibleMarker);
                    blocks.Add(new AgentMarkdownBlock(
                        AgentMarkdownBlockKind.Rule, contentStart, contentEnd, contentStart, contentEnd));
                    previousCanBeSetext = false;
                }
                else
                {
                    previousCanBeSetext = ParseBlock(text, position, contentEnd, styles, blocks);
                    previousContentStart = contentStart;
                    previousContentEnd = contentEnd;
                }
            }

            position = lineEnd + 1;
        }

        AddImageBlocks(styles, blocks);
        blocks.Sort((left, right) => left.Start.CompareTo(right.Start));
        return new AgentMarkdownDocument(styles, blocks);
    }

    private static void AddImageBlocks(AgentMarkdownStyle[] styles, List<AgentMarkdownBlock> blocks)
    {
        int i = 0;
        while (i < styles.Length)
        {
            if ((styles[i] & AgentMarkdownStyle.Image) == 0)
            {
                i++;
                continue;
            }

            int start = i;
            while (i < styles.Length && (styles[i] & AgentMarkdownStyle.Image) != 0)
                i++;

            int markerStart = start;
            while (markerStart > 0 && (styles[markerStart - 1] & AgentMarkdownStyle.InvisibleMarker) != 0)
                markerStart--;

            blocks.Add(new AgentMarkdownBlock(
                AgentMarkdownBlockKind.Image, start, i, markerStart, start));
        }
    }

    private static bool ParseBlock(
        string text, int start, int end, AgentMarkdownStyle[] styles, List<AgentMarkdownBlock> blocks)
    {
        int contentStart = SkipIndent(text, start, end);
        if (contentStart >= end)
            return false;

        if (IsReferenceDefinition(text, contentStart, end))
        {
            Mark(styles, contentStart, end - contentStart,
                AgentMarkdownStyle.ReferenceDefinition | AgentMarkdownStyle.Marker | AgentMarkdownStyle.InvisibleMarker);
            return false;
        }

        if (IsRule(text, contentStart, end))
        {
            Mark(styles, contentStart, end - contentStart,
                AgentMarkdownStyle.Rule | AgentMarkdownStyle.Marker | AgentMarkdownStyle.InvisibleMarker);
            blocks.Add(new AgentMarkdownBlock(
                AgentMarkdownBlockKind.Rule, contentStart, end, contentStart, end));
            return false;
        }

        int quoteStart = contentStart;
        contentStart = SkipBlockQuote(text, contentStart, end);
        bool quote = contentStart > quoteStart;
        if (quote)
        {
            Mark(styles, quoteStart, contentStart - quoteStart,
                AgentMarkdownStyle.Quote | AgentMarkdownStyle.Marker | AgentMarkdownStyle.InvisibleMarker);
            Mark(styles, contentStart, end - contentStart, AgentMarkdownStyle.Quote);
            blocks.Add(new AgentMarkdownBlock(
                AgentMarkdownBlockKind.Quote, quoteStart, end, quoteStart, contentStart));
        }

        if (contentStart < end && text[contentStart] == '#')
        {
            int hashes = 0;
            while (contentStart + hashes < end && text[contentStart + hashes] == '#')
                hashes++;

            int content = contentStart + hashes;
            if (hashes is >= 1 and <= 6 && content < end && text[content] is ' ' or '\t')
            {
                while (content < end && text[content] is ' ' or '\t')
                    content++;

                Mark(styles, contentStart, content - contentStart, AgentMarkdownStyle.Marker);
                Mark(styles, content, end - content, HeadingFor(hashes));
                ParseInline(text, content, end, AgentMarkdownStyle.None, styles);
                return false;
            }
        }

        if (TrySkipListMarker(text, contentStart, end, out int listContent))
        {
            bool bullet = text[contentStart] is '-' or '*' or '+';
            AgentMarkdownStyle marker = bullet
                ? AgentMarkdownStyle.ListMarker | AgentMarkdownStyle.Marker | AgentMarkdownStyle.InvisibleMarker
                : AgentMarkdownStyle.ListMarker;
            Mark(styles, contentStart, listContent - contentStart, marker);
            blocks.Add(new AgentMarkdownBlock(
                AgentMarkdownBlockKind.ListItem, contentStart, end, contentStart, listContent,
                text[contentStart..listContent].TrimEnd()));
            ParseInline(text, listContent, end, AgentMarkdownStyle.None, styles);
            return false;
        }

        ParseInline(text, contentStart, end, AgentMarkdownStyle.None, styles);
        return !quote;
    }

    private static bool TryParseTable(
        string text, int headerStart, int headerEnd, int lineEnd,
        AgentMarkdownStyle[] styles, List<AgentMarkdownBlock> blocks, out int tableEnd)
    {
        tableEnd = 0;
        if (headerEnd <= headerStart || !text.AsSpan(headerStart, headerEnd - headerStart).Contains('|'))
            return false;

        int separatorStart = lineEnd + 1;
        if (separatorStart >= text.Length)
            return false;

        int separatorEnd = text.IndexOf('\n', separatorStart);
        if (separatorEnd < 0)
            separatorEnd = text.Length;
        if (separatorEnd > separatorStart && text[separatorEnd - 1] == '\r')
            separatorEnd--;

        if (!text.AsSpan(separatorStart, separatorEnd - separatorStart).Contains('|'))
            return false;

        IReadOnlyList<string>? separatorCells = SplitTableRow(text, separatorStart, separatorEnd);
        if (separatorCells is null || separatorCells.Count == 0
            || separatorCells.Any(cell => !IsTableSeparator(cell)))
        {
            return false;
        }

        IReadOnlyList<string>? headerCells = SplitTableRow(text, headerStart, headerEnd);
        if (headerCells is null || headerCells.Count != separatorCells.Count)
            return false;

        var alignments = separatorCells.Select(ParseTableAlignment).ToArray();

        var rows = new List<AgentMarkdownTableRow>
        {
            new(headerStart, headerCells, isHeader: true, isSeparator: false),
            new(separatorStart, separatorCells, isHeader: false, isSeparator: true),
        };
        Mark(styles, headerStart, Math.Min(separatorEnd + 1, text.Length) - headerStart, AgentMarkdownStyle.TableText);

        int position = separatorEnd + 1;
        int lastEnd = separatorEnd;
        while (position < text.Length)
        {
            int rowEnd = text.IndexOf('\n', position);
            if (rowEnd < 0)
                rowEnd = text.Length;
            int contentEnd = rowEnd > position && text[rowEnd - 1] == '\r' ? rowEnd - 1 : rowEnd;
            if (!text.AsSpan(position, contentEnd - position).Contains('|'))
                break;

            IReadOnlyList<string>? cells = SplitTableRow(text, position, contentEnd);
            if (cells is null || cells.Count == 0)
                break;

            rows.Add(new AgentMarkdownTableRow(position, cells, isHeader: false, isSeparator: false));
            Mark(styles, position, Math.Min(rowEnd + 1, text.Length) - position, AgentMarkdownStyle.TableText);
            lastEnd = rowEnd;
            position = rowEnd + 1;
        }

        blocks.Add(new AgentMarkdownBlock(
            AgentMarkdownBlockKind.Table,
            headerStart,
            Math.Min(lastEnd, text.Length),
            headerStart,
            headerEnd,
            Table: new AgentMarkdownTable(rows, alignments)));
        tableEnd = position;
        return true;
    }

    private static IReadOnlyList<string>? SplitTableRow(string text, int start, int end)
    {
        if (end <= start)
            return null;

        var cells = new List<string>();
        int cellStart = start;
        int i = start;
        if (text[i] == '|')
        {
            cellStart = ++i;
        }

        while (i <= end)
        {
            if (i == end || text[i] == '|')
            {
                string cell = text[cellStart..i].Trim();
                if (i == end && cell.Length == 0 && cells.Count > 0)
                    break;
                cells.Add(cell);
                cellStart = i + 1;
            }
            else if (text[i] == '\\')
            {
                i++;
            }
            i++;
        }

        return cells.Count == 0 ? null : cells;
    }

    private static AgentMarkdownTableAlignment ParseTableAlignment(string cell)
    {
        bool left = cell.Length > 0 && cell[0] == ':';
        bool right = cell.Length > 0 && cell[^1] == ':';
        return (left, right) switch
        {
            (true, true) => AgentMarkdownTableAlignment.Center,
            (false, true) => AgentMarkdownTableAlignment.Right,
            _ => AgentMarkdownTableAlignment.Left,
        };
    }

    private static bool IsTableSeparator(string cell)
    {
        if (cell.Length == 0)
            return false;

        int start = 0;
        int end = cell.Length;
        if (cell[start] == ':')
            start++;
        if (end > start && cell[end - 1] == ':')
            end--;
        if (end <= start)
            return false;

        for (int i = start; i < end; i++)
        {
            if (cell[i] != '-')
                return false;
        }
        return true;
    }

    private static int SkipIndent(string text, int start, int end)
    {
        int position = start;
        int indent = 0;
        while (position < end && indent < 3 && text[position] == ' ')
        {
            position++;
            indent++;
        }
        return position;
    }

    private static bool TrySetextLevel(string text, int start, int end, out int level)
    {
        level = 0;
        if (start >= end)
            return false;

        char kind = text[start];
        if (kind is not ('=' or '-'))
            return false;

        int i = start;
        while (i < end && text[i] == kind)
            i++;
        while (i < end && text[i] is ' ' or '\t')
            i++;
        if (i != end)
            return false;

        level = kind == '=' ? 1 : 2;
        return true;
    }

    private static bool IsReferenceDefinition(string text, int start, int end)
    {
        if (start >= end || text[start] != '[')
            return false;

        int close = FindUnescaped(text, start + 1, end, ']');
        if (close < 0 || close + 1 >= end || text[close + 1] != ':')
            return false;

        for (int i = close + 2; i < end; i++)
        {
            if (text[i] is not (' ' or '\t'))
                return true;
        }
        return false;
    }

    private static AgentMarkdownStyle HeadingFor(int level)
        => (AgentMarkdownStyle)((uint)AgentMarkdownStyle.Heading1 << (level - 1));

    private static int SkipBlockQuote(string text, int start, int end)
    {
        int position = start;
        while (position < end && text[position] == '>')
        {
            position++;
            if (position < end && text[position] == ' ')
                position++;
        }
        return position;
    }

    private static bool TrySkipListMarker(string text, int start, int end, out int content)
    {
        content = start;
        if (start >= end)
            return false;

        char c = text[start];
        int markerLength = 0;
        if (c is '-' or '*' or '+')
        {
            markerLength = 1;
        }
        else if (char.IsAsciiDigit(c))
        {
            int digits = 0;
            while (start + digits < end && digits < 9 && char.IsAsciiDigit(text[start + digits]))
                digits++;
            if (start + digits < end && text[start + digits] is '.' or ')')
                markerLength = digits + 1;
            else
                return false;
        }

        if (markerLength == 0)
            return false;

        int after = start + markerLength;
        if (after >= end || text[after] is not (' ' or '\t'))
            return false;

        while (after < end && text[after] is ' ' or '\t')
            after++;

        content = after;
        return true;
    }

    private static bool IsRule(string text, int start, int end)
    {
        char kind = '\0';
        int count = 0;
        for (int i = start; i < end; i++)
        {
            char c = text[i];
            if (c == ' ')
                continue;
            if (c is not ('-' or '*' or '_'))
                return false;
            if (kind == '\0')
                kind = c;
            else if (c != kind)
                return false;
            count++;
        }
        return count >= 3;
    }

    private static bool TryFenceStart(string text, int start, int end, out char fenceChar, out int length)
    {
        fenceChar = default;
        length = 0;
        if (start >= end || text[start] is not ('`' or '~'))
            return false;

        fenceChar = text[start];
        while (start + length < end && text[start + length] == fenceChar)
            length++;
        return length >= 3;
    }

    private static bool HasFenceClose(string text, int position, char fenceChar, int minimum)
    {
        while (position < text.Length)
        {
            int lineEnd = text.IndexOf('\n', position);
            if (lineEnd < 0)
                lineEnd = text.Length;
            int contentEnd = lineEnd > position && text[lineEnd - 1] == '\r' ? lineEnd - 1 : lineEnd;
            if (IsFenceLine(text, position, contentEnd, fenceChar, minimum))
                return true;
            position = lineEnd + 1;
        }
        return false;
    }

    private static bool IsFenceLine(string text, int start, int end, char fenceChar, int minimum)
    {
        int length = 0;
        while (start + length < end && text[start + length] == fenceChar)
            length++;
        if (length < minimum)
            return false;

        for (int i = start + length; i < end; i++)
        {
            if (text[i] is not (' ' or '\t' or '\r'))
                return false;
        }
        return true;
    }

    private static void ParseInline(string text, int start, int end, AgentMarkdownStyle inherited, AgentMarkdownStyle[] styles)
    {
        if (inherited != AgentMarkdownStyle.None)
            Mark(styles, start, end - start, inherited);

        int i = start;
        while (i < end)
        {
            char c = text[i];
            if (c == '\\' && i + 1 < end)
            {
                i += 2;
                continue;
            }

            if (c == '`')
            {
                int run = CountRun(text, i, end, '`');
                int close = FindClosingRun(text, i + run, end, '`', run);
                if (close >= 0)
                {
                    Mark(styles, i, run, AgentMarkdownStyle.Marker | AgentMarkdownStyle.InlineMarker);
                    Mark(styles, i + run, close - (i + run), inherited | AgentMarkdownStyle.Code);
                    Mark(styles, close, run, AgentMarkdownStyle.Marker | AgentMarkdownStyle.InlineMarker);
                    i = close + run;
                }
                else
                {
                    i += run;
                }
                continue;
            }

            if (c is '*' or '_')
            {
                if (TryEmphasis(text, i, end, c, inherited, styles, out int next))
                {
                    i = next;
                    continue;
                }
                i += CountRun(text, i, end, c);
                continue;
            }

            if (c == '~' && i + 1 < end && text[i + 1] == '~')
            {
                int close = FindClosingRun(text, i + 2, end, '~', 2);
                if (close >= 0)
                {
                    Mark(styles, i, 2, AgentMarkdownStyle.Marker | AgentMarkdownStyle.InlineMarker);
                    Mark(styles, i + 2, close - (i + 2), inherited | AgentMarkdownStyle.Strikethrough);
                    ParseInline(text, i + 2, close, inherited | AgentMarkdownStyle.Strikethrough, styles);
                    Mark(styles, close, 2, AgentMarkdownStyle.Marker | AgentMarkdownStyle.InlineMarker);
                    i = close + 2;
                }
                else
                {
                    i += 2;
                }
                continue;
            }

            if (c == '<')
            {
                int close = FindUnescaped(text, i + 1, end, '>');
                if (close > i + 1 && IsAutolink(text[(i + 1)..close]))
                {
                    Mark(styles, i, 1, AgentMarkdownStyle.Marker | AgentMarkdownStyle.InlineMarker);
                    Mark(styles, i + 1, close - (i + 1), inherited | AgentMarkdownStyle.Link);
                    Mark(styles, close, 1, AgentMarkdownStyle.Marker | AgentMarkdownStyle.InlineMarker);
                    i = close + 1;
                    continue;
                }
            }

            if (c == '[' || (c == '!' && i + 1 < end && text[i + 1] == '['))
            {
                if (TryLink(text, i, end, c == '!', inherited, styles, out int next))
                {
                    i = next;
                    continue;
                }
            }

            i++;
        }
    }

    private static bool TryEmphasis(string text, int start, int end, char delimiter, AgentMarkdownStyle inherited,
        AgentMarkdownStyle[] styles, out int next)
    {
        next = start;
        int run = Math.Min(CountRun(text, start, end, delimiter), 3);
        int contentStart = start + run;
        if (contentStart >= end || char.IsWhiteSpace(text[contentStart]))
            return false;
        if (delimiter == '_' && start > 0 && char.IsLetterOrDigit(text[start - 1]))
            return false;

        int close = FindClosingRun(text, contentStart, end, delimiter, run);
        while (close > contentStart && char.IsWhiteSpace(text[close - 1]))
        {
            close = FindClosingRun(text, close + 1, end, delimiter, run);
        }
        if (close < 0)
            return false;

        int closeRun = CountRun(text, close, end, delimiter);
        int extra = Math.Max(0, closeRun - run);
        int contentEnd = close + extra;
        if (delimiter == '_' && close + closeRun < end && char.IsLetterOrDigit(text[close + closeRun]))
            return false;

        AgentMarkdownStyle emphasis = run switch
        {
            1 => AgentMarkdownStyle.Italic,
            2 => AgentMarkdownStyle.Bold,
            _ => AgentMarkdownStyle.Bold | AgentMarkdownStyle.Italic,
        };

        Mark(styles, start, run, AgentMarkdownStyle.Marker | AgentMarkdownStyle.InlineMarker);
        Mark(styles, contentStart, contentEnd - contentStart, inherited | emphasis);
        ParseInline(text, contentStart, contentEnd, inherited | emphasis, styles);
        Mark(styles, close + extra, run, AgentMarkdownStyle.Marker | AgentMarkdownStyle.InlineMarker);
        next = close + closeRun;
        return true;
    }

    private static bool TryLink(string text, int start, int end, bool image, AgentMarkdownStyle inherited,
        AgentMarkdownStyle[] styles, out int next)
    {
        next = start;
        int bracket = image ? start + 1 : start;
        int labelStart = bracket + 1;

        int closeBracket = FindUnescaped(text, labelStart, end, ']');
        if (closeBracket < 0)
            return false;

        if (closeBracket + 1 < end && text[closeBracket + 1] == '[')
        {
            int referenceClose = FindUnescaped(text, closeBracket + 2, end, ']');
            if (referenceClose < 0)
                return false;

            Mark(styles, start, labelStart - start, image
                ? AgentMarkdownStyle.Marker | AgentMarkdownStyle.InlineMarker | AgentMarkdownStyle.InvisibleMarker
                : AgentMarkdownStyle.Marker | AgentMarkdownStyle.InlineMarker);
            Mark(styles, labelStart, closeBracket - labelStart,
                AgentMarkdownStyle.Link | (image ? AgentMarkdownStyle.Image : AgentMarkdownStyle.None));
            ParseInline(text, labelStart, closeBracket,
                inherited | AgentMarkdownStyle.Link | (image ? AgentMarkdownStyle.Image : AgentMarkdownStyle.None), styles);
            Mark(styles, closeBracket, referenceClose + 1 - closeBracket,
                AgentMarkdownStyle.Marker | AgentMarkdownStyle.InlineMarker);
            next = referenceClose + 1;
            return true;
        }

        if (closeBracket + 1 >= end || text[closeBracket + 1] != '(')
            return false;

        int closeParen = FindUnescaped(text, closeBracket + 2, end, ')');
        if (closeParen < 0)
            return false;

        string destination = text[(closeBracket + 2)..closeParen];
        if (destination.Contains('\n', StringComparison.Ordinal))
            return false;

        Mark(styles, start, labelStart - start, image
            ? AgentMarkdownStyle.Marker | AgentMarkdownStyle.InlineMarker | AgentMarkdownStyle.InvisibleMarker
            : AgentMarkdownStyle.Marker | AgentMarkdownStyle.InlineMarker);
        Mark(styles, closeBracket, closeParen + 1 - closeBracket,
            AgentMarkdownStyle.Marker | AgentMarkdownStyle.InlineMarker);
        Mark(styles, labelStart, closeBracket - labelStart,
            AgentMarkdownStyle.Link | (image ? AgentMarkdownStyle.Image : AgentMarkdownStyle.None));
        ParseInline(text, labelStart, closeBracket,
            inherited | AgentMarkdownStyle.Link | (image ? AgentMarkdownStyle.Image : AgentMarkdownStyle.None), styles);
        next = closeParen + 1;
        return true;
    }

    private static bool IsAutolink(string value)
        => Uri.TryCreate(value, UriKind.Absolute, out Uri? uri)
            && uri.Scheme is "http" or "https" or "mailto";

    private static int FindUnescaped(string text, int start, int end, char target)
    {
        for (int i = start; i < end; i++)
        {
            if (text[i] == '\\')
            {
                i++;
                continue;
            }
            if (text[i] == target)
                return i;
        }
        return -1;
    }

    private static int FindClosingRun(string text, int start, int end, char delimiter, int length)
    {
        for (int i = start; i < end; i++)
        {
            if (text[i] == '\\')
            {
                i++;
                continue;
            }
            if (text[i] == '`' && delimiter != '`')
            {
                int codeRun = CountRun(text, i, end, '`');
                int codeClose = FindClosingRun(text, i + codeRun, end, '`', codeRun);
                if (codeClose >= 0)
                {
                    i = codeClose + codeRun - 1;
                    continue;
                }
            }
            if (text[i] == delimiter && CountRun(text, i, end, delimiter) >= length)
                return i;
        }
        return -1;
    }

    private static int CountRun(string text, int start, int end, char c)
    {
        int length = 0;
        while (start + length < end && text[start + length] == c)
            length++;
        return length;
    }

    private static void Mark(AgentMarkdownStyle[] styles, int start, int length, AgentMarkdownStyle style)
    {
        if (length <= 0 || start < 0)
            return;
        int end = Math.Min(styles.Length, start + length);
        for (int i = start; i < end; i++)
            styles[i] |= style;
    }
}

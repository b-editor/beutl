using System.Globalization;
using System.Text;
using Beutl.Media;
using Beutl.Media.TextFormatting;
using SkiaSharp;

namespace Beutl.Graphics.Shapes;

// Where the characters of a text are drawn, for editing it in the picture. It is in the coordinates of the text block and keeps
// nothing of the layout, so that it can leave the render thread. An index is one of the text without its tags, where a line break is
// one character however it is written, and one before a character unless something else is said.
internal sealed class TextCharacterMap
{
    // A character that is drawn, or the part of one that several characters are drawn as. Along a row Before is to the right in a
    // text that is written from right to left.
    private readonly record struct Cell(int Line, float Before, float After, float From, float To, int Next)
    {
        public float Start => MathF.Min(Before, After);

        public float End => MathF.Max(Before, After);
    }

    // End is where the last character of the line ends. From and To are what the line takes across, or the size of its font where
    // the line has none.
    private readonly record struct Row(float Start, float End, float From, float To)
    {
        public float Middle => (From + To) / 2;
    }

    // How much of the line's height a selected line break is long.
    private const float LineBreakLength = 0.25f;

    private readonly Cell?[] _cells;
    // For each index the line of the caret before it, and for one that has no cell of its own, how far along.
    private readonly (int Line, float Along)[] _places;
    // The index after the last character of each line, which a line that was full shares with the start of the next one.
    private readonly int[] _ends;
    private readonly Row[] _rows;

    private TextCharacterMap(
        TextPartLayout parts, bool isVertical, Size size, Size editedSize, Cell?[] cells, (int Line, float Along)[] places, int[] ends, Row[] rows)
    {
        IsVertical = isVertical;
        Size = size;
        EditedSize = editedSize;
        Outlines = [JoinPaths(parts, text => text.GetFillPath()), JoinPaths(parts, text => text.GetStrokeCover())];
        Pictures = [.. parts.Runs.SelectMany(run => run.Text.GetNonOutlineBounds().Select(box => box.TransformToAABB(run.Transform)))];
        _cells = cells;
        _places = places;
        _ends = ends;
        _rows = rows;
    }

    public bool IsVertical { get; }

    // What the text takes. An empty one is as large as its caret.
    public Size Size { get; }

    // The same with a row after the last line break, which is not drawn.
    public Size EditedSize { get; }

    // The data of the paths that the letters and their strokes cover, each of which is filled on its own. Readings are in them too.
    public IReadOnlyList<string> Outlines { get; }

    // The boxes of the letters without an outline, such as emoji.
    public IReadOnlyList<Rect> Pictures { get; }

    // The number of characters.
    public int Length => _places.Length - 1;

    public int LineCount => _rows.Length;

    // Where a line starts and where it is too long are the same index. The caret is at the end of the full line only when it was put
    // there.
    public int FindLine(int index, bool atLineEnd = false)
    {
        int line = _places[Math.Clamp(index, 0, Length)].Line;
        return atLineEnd && line > 0 && _ends[line - 1] == index ? line - 1 : line;
    }

    // The caret before the character. It has no width.
    public Rect GetCaret(int index, bool atLineEnd = false)
    {
        index = Math.Clamp(index, 0, Length);
        int line = FindLine(index, atLineEnd);
        float along = line != _places[index].Line ? _rows[line].End : _places[index].Along;
        // As high as the letter before it, which is what the next one will be like.
        Cell? neighbor = index > 0 && _cells[index - 1] is { } before && before.Line == line ? before
            : index < Length && _cells[index] is { } after && after.Line == line ? after : null;
        (float from, float to) = neighbor is { } cell ? (cell.From, cell.To) : (_rows[line].From, _rows[line].To);
        return ToRect(along, along, from, to);
    }

    // One box for each line that has a part of the selection.
    public IReadOnlyList<Rect> GetBoxes(int start, int end)
    {
        var boxes = new List<Rect>();
        for (int line = 0; line < _rows.Length; line++)
        {
            Row row = _rows[line];
            float? from = null, to = null;
            for (int i = Math.Max(start, 0); i < Math.Min(end, Length); i++)
            {
                if (_cells[i] is not { } cell || cell.Line != line) continue;

                from = MathF.Min(from ?? cell.Start, cell.Start);
                to = MathF.Max(to ?? cell.End, cell.End);
            }

            // A selected line break shows after the last letter.
            if (_ends[line] is var last && last >= start && last < end && last < Length && _cells[last] is null && _places[last].Line == line)
            {
                from ??= row.End;
                to = MathF.Max(to ?? row.End, row.End) + ((row.To - row.From) * LineBreakLength);
            }

            if (from is { } a && to is { } b) boxes.Add(ToRect(a, b, row.From, row.To));
        }

        return boxes;
    }

    // The place of the caret for a press on the point, which can be beside the text.
    public (int Index, bool AtLineEnd) HitTest(Point point)
    {
        (float along, float across) = IsVertical ? (point.Y, point.X) : (point.X, point.Y);
        int line = 0;
        for (int i = 1; i < _rows.Length; i++)
        {
            if (Distance(_rows[i]) < Distance(_rows[line])) line = i;
        }

        return HitTestLine(line, along);

        float Distance(Row row) => across < row.From ? row.From - across : across > row.To ? across - row.To : 0;
    }

    // The place on the line above or below that is as far along, or null beyond the first and the last line.
    public (int Index, bool AtLineEnd)? MoveLine(int index, bool atLineEnd, int lines, float along)
    {
        int line = FindLine(index, atLineEnd) + lines;
        return line >= 0 && line < _rows.Length ? HitTestLine(line, along) : null;
    }

    // How far along its line the caret is.
    public float GetAlong(int index, bool atLineEnd)
    {
        Rect caret = GetCaret(index, atLineEnd);
        return IsVertical ? caret.Y : caret.X;
    }

    public (int Index, bool AtLineEnd) GetLineStart(int index, bool atLineEnd)
    {
        int line = FindLine(index, atLineEnd);
        return (Array.FindIndex(_places, place => place.Line == line), false);
    }

    public (int Index, bool AtLineEnd) GetLineEnd(int index, bool atLineEnd)
    {
        int line = FindLine(index, atLineEnd);
        int end = _ends[line];
        return (end, _places[end].Line != line);
    }

    private (int Index, bool AtLineEnd) HitTestLine(int line, float along)
    {
        int nearest = -1;
        float distance = float.PositiveInfinity;
        for (int i = 0; i < Length; i++)
        {
            if (_cells[i] is not { } cell || cell.Line != line) continue;

            float beside = along < cell.Start ? cell.Start - along : along > cell.End ? along - cell.End : 0;
            if (beside >= distance) continue;

            nearest = i;
            distance = beside;
        }

        if (nearest < 0) return (Array.FindIndex(_places, place => place.Line == line), false);

        // The nearer edge of the letter.
        Cell found = _cells[nearest]!.Value;
        if (MathF.Abs(along - found.Before) <= MathF.Abs(along - found.After)) return (nearest, false);
        return (found.Next, _places[found.Next].Line != line);
    }

    private Rect ToRect(float start, float end, float from, float to)
        => IsVertical ? new Rect(from, start, to - from, end - start) : new Rect(start, from, end - start, to - from);

    // source is the text without its tags, and map leads from the characters of elements, which are laid out, to those of source, or
    // is null when they are the same. font is that of the end of the text, and nextRow where the baseline of a row after the last one is.
    public static TextCharacterMap Create(
        TextPartLayout parts, IReadOnlyList<TextElement> elements, IReadOnlyList<TextElement> source, int[]? map, FormattedText font,
        float nextRow, Size size)
    {
        bool isVertical = parts.WritingMode == WritingMode.VerticalRl;
        int[] indexes = IndexCharacters(source);
        int length = indexes[^1];
        var cells = new Cell?[length];
        var rows = new List<Row>();
        var places = new (int Line, float Along)[length + 1];
        var ends = new List<int>();
        var isPlaced = new bool[length + 1];
        string laidOut = string.Concat(elements.Select(element => element.Text));
        int[] breaks = FindBreaks(elements, laidOut.Length);

        int next = 0;
        for (int line = 0; line < parts.Lines.Count; line++)
        {
            TextPartLayout.Line place = parts.Lines[line];
            float end = place.Offset;
            int endOfRuns = line + 1 < parts.Lines.Count ? parts.Lines[line + 1].FirstRun : parts.Runs.Count;
            int last = -1;
            for (int i = place.FirstRun; i < endOfRuns; i++)
            {
                TextPartLayout.Run run = parts.Runs[i];
                if (run.IsReading) continue;

                // Line breaks that are ignored, as in <single-line>, are not in a run.
                while (next < laidOut.Length && laidOut[next] is '\n' or '\r' && breaks[next] == 0) next++;
                end = AddRun(run, line, next, place.Base);
                next += run.Text.Text.Length;
                last = ToSource(next - 1);
            }

            // The last letter ends to the left in a text that is written from right to left.
            if (last >= 0 && cells[last] is { } letter) end = letter.After;
            while (next < laidOut.Length && laidOut[next] is '\n' or '\r' && breaks[next] == 0) next++;
            (float from, float to) = place.To > place.From ? (place.From, place.To) : MeasureBlank(place, font, isVertical);
            rows.Add(new Row(place.Offset, end, from, to));
            if (next < laidOut.Length)
            {
                int lineBreak = ToSource(next);
                next += breaks[next];
                if (lineBreak >= 0)
                {
                    Place(lineBreak, line, end);
                    ends.Add(lineBreak);
                    continue;
                }
            }

            ends.Add(last + 1);
        }

        // A row after the last line break is not laid out, but it is where the next letter goes.
        bool endsWithBreak = source is [.., { IgnoreLineBreaks: false, Text: [.., '\n' or '\r'] }];
        if (rows.Count == 0 || (endsWithBreak && !isVertical))
        {
            float top = nextRow + font.Metrics.Ascent;
            var blank = new TextPartLayout.Line(TextBlock.GetLineOffset(parts.Positions.Alignment, size.Width, 0), top, top, nextRow, 0);
            (float from, float to) = isVertical ? (0, font.Size) : MeasureBlank(blank, font, isVertical);
            rows.Add(new Row(blank.Offset, blank.Offset, from, to));
            ends.Add(length);
        }

        if (endsWithBreak || length == 0)
        {
            Place(length, rows.Count - 1, rows[^1].End);
            ends[^1] = length;
        }

        // What is not drawn, such as the spaces at the end of a full line, is where the letter before it ends.
        for (int i = 0; i <= length; i++)
        {
            if (isPlaced[i]) continue;

            Place(i, i == 0 ? 0 : places[i - 1].Line, i == 0 ? rows[0].Start : cells[i - 1]?.After ?? places[i - 1].Along);
        }

        if (length == 0) size = isVertical ? size.WithWidth(rows[0].To) : size.WithHeight(rows[0].To);
        Size editedSize = isVertical ? size : size.WithHeight(MathF.Max(size.Height, rows[^1].To));
        return new TextCharacterMap(parts, isVertical, size, editedSize, cells, places, [.. ends], [.. rows]);

        int ToSource(int index) => (map is null ? index : map[index]) is >= 0 and var character ? indexes[character] : -1;

        void Place(int index, int line, float along)
        {
            places[index] = (line, along);
            isPlaced[index] = true;
        }

        float AddRun(TextPartLayout.Run run, int line, int offset, float middle)
        {
            string text = run.Text.Text.ToString();
            float origin = isVertical ? run.Transform.M32 : run.Transform.M31;
            float spacing = run.Text.Spacing / 2;
            (float from, float to) = isVertical
                ? (middle - (run.Text.Size / 2), middle + (run.Text.Size / 2))
                : (middle + run.Text.Metrics.Ascent, middle + run.Text.Metrics.Descent);

            // What a character is made of, such as a letter and its accent, can be several glyphs, in the order they are seen in.
            int[] characters = StringInfo.ParseCombiningCharacters(text);
            var drawn = new (float Start, float End)?[characters.Length];
            ReadOnlySpan<FormattedText.GlyphPart> glyphs = run.Text.GetGlyphParts();
            foreach (FormattedText.GlyphPart glyph in glyphs)
            {
                int character = Array.BinarySearch(characters, glyph.Cluster);
                ref (float Start, float End)? known = ref drawn[character < 0 ? ~character - 1 : character];
                (float a, float b) = (MathF.Min(glyph.AdvanceStart, glyph.AdvanceEnd), MathF.Max(glyph.AdvanceStart, glyph.AdvanceEnd));
                known = known is { } wider ? (MathF.Min(wider.Start, a), MathF.Max(wider.End, b)) : (a, b);
            }

            bool isRightToLeft = run.Text.IsRightToLeft();
            float right = origin;
            for (int i = 0; i < characters.Length;)
            {
                // Characters without glyphs of their own are drawn as one with the one before them, and share what it takes.
                int count = 1;
                while (i + count < characters.Length && drawn[i + count] is null) count++;
                (float start, float end) = drawn[i] ?? (right - origin, right - origin);
                start += origin - spacing;
                end += origin + spacing;
                float part = (end - start) / count;
                for (int j = 0; j < count; j++)
                {
                    int first = characters[i + j];
                    int after = i + j + 1 < characters.Length ? characters[i + j + 1] : text.Length;
                    (float before, float behind) = isRightToLeft
                        ? (end - (part * j), end - (part * (j + 1)))
                        : (start + (part * j), start + (part * (j + 1)));
                    int next = ToSource(offset + after - 1) + 1;
                    for (int k = first; k < after; k++)
                    {
                        int index = ToSource(offset + k);
                        cells[index] = new Cell(line, before, behind, from, to, next);
                        Place(index, line, before);
                    }
                }

                right = MathF.Max(right, end);
                i += count;
            }

            return right;
        }
    }

    // The index of each character, and of the end. Both characters of a pair have that of their line break.
    private static int[] IndexCharacters(IReadOnlyList<TextElement> source)
    {
        var indexes = new List<int>();
        int index = 0;
        foreach (TextElement element in source)
        {
            for (int i = 0; i < element.Text.Length; i++)
            {
                indexes.Add(index);
                if (!IsPair(element.Text, i)) index++;
            }
        }

        return [.. indexes, index];
    }

    // Whether a line break of two characters starts there. Those of two elements are two line breaks.
    private static bool IsPair(string text, int index) => text.AsSpan(index).StartsWith("\r\n");

    private static string JoinPaths(TextPartLayout parts, Func<FormattedText, SKPath?> find)
    {
        var data = new StringBuilder();
        foreach (TextPartLayout.Run run in parts.Runs)
        {
            if (find(run.Text) is not { IsEmpty: false } path) continue;

            using var placed = new SKPath(path);
            placed.Transform(run.Transform.ToSKMatrix());
            data.Append(placed.ToSvgPathData());
        }

        return data.ToString();
    }

    // How many characters of the laid out text the line break that starts there has, or 0 where no new line starts.
    private static int[] FindBreaks(IReadOnlyList<TextElement> elements, int length)
    {
        var breaks = new int[length];
        int offset = 0;
        foreach (TextElement element in elements)
        {
            string text = element.Text;
            for (int i = 0; i < text.Length && !element.IgnoreLineBreaks; i++)
            {
                if (text[i] is not ('\n' or '\r')) continue;

                breaks[offset + i] = IsPair(text, i) ? 2 : 1;
                i += breaks[offset + i] - 1;
            }

            offset += text.Length;
        }

        return breaks;
    }

    private static (float From, float To) MeasureBlank(TextPartLayout.Line line, FormattedText font, bool isVertical)
        => isVertical
            ? (line.Base - (font.Size / 2), line.Base + (font.Size / 2))
            : (line.From, line.From + font.Metrics.Descent - font.Metrics.Ascent);
}

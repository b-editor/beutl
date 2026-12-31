using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Beutl.Media;
using Beutl.Media.TextFormatting;
using SkiaSharp;

namespace Beutl.Graphics.Shapes;

// What the lines of a text have to stay within: their length, the room for all of them side by side, which are Spacing times the
// distance apart that they need, and their number. A text that shrinks takes the largest letters that do, up to its own size.
internal readonly record struct TextLimits(float LineLength, float Extent, float Spacing, int Lines, bool Shrinks);

// A text measured once, at its own size, as the clusters that it is put on lines by. Advances grow with the size of the letters,
// so the lines for any length and any smaller size follow from these numbers, without shaping the text again.
internal sealed class TextFlow
{
    // Whether a line can end before a cluster: always, or only to split a word that is longer than a line, and there first where
    // no closing mark or small kana comes to the start of a line.
    private enum LineEnd { Never, LastResort, InLongWord, Always }

    // Characters that are drawn as one, or their part in one element where a tag stands within them. A run is what is shaped,
    // and drawn, as one text.
    private readonly record struct Cluster(int Element, int Run, int Start, int Length, float Advance, FontExtent Extent, LineEnd Before, bool IsSpace)
    {
        // How far a reading reaches from the baseline or the middle of the column.
        public float Reading { get; init; }

        // The room that a reading takes at the start or the end of a line, where it has no letter to go over.
        public float RoomAtStart { get; init; }

        public float RoomAtEnd { get; init; }
    }

    // The text up to a line break, which stands in Element, at Break from the start of the text. EmptyExtent is the width that a
    // column has for the line break alone.
    private sealed record Paragraph(Cluster[] Clusters, int Element, float EmptyExtent, int Break);

    internal readonly record struct Line(int Paragraph, int Start, int End);

    internal sealed record Layout(IReadOnlyList<Line> Lines, float Scale)
    {
        public bool Matches(Layout other) => Scale == other.Scale && Lines.SequenceEqual(other.Lines);
    }

    // Lengths are sums of rounded advances.
    private const float Tolerance = 1.0001f;

    private readonly TextElement[] _elements;
    private readonly bool _vertical;
    private readonly List<Paragraph> _paragraphs = [];

    private TextFlow(TextElement[] elements, bool vertical)
    {
        _elements = elements;
        _vertical = vertical;
    }

    public static TextFlow Create(FontManager fonts, TextElement[] elements, bool vertical,
        Dictionary<(SKTypeface Typeface, string Cluster), bool> alternates)
    {
        var flow = new TextFlow(elements, vertical);
        var shapers = new Dictionary<SKTypeface, TextShaper>();
        try
        {
            var paragraph = new ParagraphBuilder(fonts, elements, vertical, alternates, shapers);
            int offset = 0;
            for (int i = 0; i < elements.Length; i++)
            {
                TextElement element = elements[i];
                string text = element.Text;
                int start = 0;
                for (int end = 0; end < text.Length; end++)
                {
                    if (text[end] is not ('\n' or '\r')) continue;

                    int length = end - start;
                    int lineBreak = offset + end;
                    paragraph.Append(i, start, length);
                    if (text[end] == '\r' && end + 1 < text.Length && text[end + 1] == '\n') end++;
                    start = end + 1;
                    if (!element.IgnoreLineBreaks) flow._paragraphs.Add(paragraph.Build(i, isBreakAlone: length == 0, lineBreak));
                }

                paragraph.Append(i, start, text.Length - start);
                offset += text.Length;
            }

            // A row after the last line break has no height, but a column has its width.
            if (!paragraph.IsEmpty || vertical || flow._paragraphs.Count == 0)
                flow._paragraphs.Add(paragraph.Build(elements.Length - 1, isBreakAlone: paragraph.IsEmpty, offset));
        }
        finally
        {
            foreach (TextShaper shaper in shapers.Values)
                shaper.Dispose();
        }

        return flow;
    }

    public Layout Lay(TextLimits limits)
    {
        var lines = new List<Line>();
        if (!limits.Shrinks)
        {
            Break(limits.LineLength, splitsWords: true, lines);
            return new Layout(lines, 1);
        }

        if (Fits(limits, 1, lines)) return new Layout(lines, 1);

        // At the lower end each paragraph is on one line, which always fits.
        float longest = _paragraphs.Select(paragraph => Measure(paragraph.Clusters, isStart: true)).Max(line => MathF.Max(line.Letters, line.All));
        float low = MathF.Min(1, limits.LineLength / longest);
        low = MathF.Min(low, limits.Extent / MeasureRoom([.. _paragraphs.Select((paragraph, i) => new Line(i, 0, paragraph.Clusters.Length))], limits.Spacing));
        float high = 1;
        for (int i = 0; i < 16; i++)
        {
            float middle = (low + high) / 2;
            if (Fits(limits, middle, lines)) low = middle;
            else high = middle;
        }

        Break(limits.LineLength / low, splitsWords: false, lines);
        return new Layout(lines, low);
    }

    // The elements of the text with a line break at the end of each line. They are the ones that were given if nothing changes.
    public TextElement[] CreateElements(Layout layout)
    {
        if (IsUnchanged(layout)) return _elements;

        var elements = new List<TextElement>();
        var text = new StringBuilder();
        int element = _paragraphs[0].Clusters is [var first, ..] ? first.Element : _paragraphs[0].Element;
        for (int i = 0; i < layout.Lines.Count; i++)
        {
            Line line = layout.Lines[i];
            if (i > 0)
            {
                // A line break of the text keeps its font and size, which a blank column is as wide as.
                int previous = layout.Lines[i - 1].Paragraph;
                if (previous != line.Paragraph) Continue(_paragraphs[previous].Element);
                text.Append('\n');
            }

            foreach (Cluster cluster in _paragraphs[line.Paragraph].Clusters.AsSpan(line.Start..line.End))
            {
                Continue(cluster.Element);
                text.Append(_elements[element].Text, cluster.Start, cluster.Length);
            }
        }

        Flush();
        return [.. elements];

        void Continue(int next)
        {
            if (next != element) Flush();
            element = next;
        }

        void Flush()
        {
            if (text.Length > 0) elements.Add(_elements[element].CopyWith(text.ToString(), layout.Scale));
            text.Clear();
        }
    }

    private bool IsUnchanged(Layout layout) => layout.Scale == 1 && layout.Lines.Count == _paragraphs.Count;

    // For each character of the text that CreateElements gives, the one of the text that was given, or -1 for a line break that is
    // only there because the line was full. Null if nothing changes.
    public int[]? MapToSource(Layout layout)
    {
        if (IsUnchanged(layout)) return null;

        var starts = new int[_elements.Length];
        for (int i = 1; i < starts.Length; i++) starts[i] = starts[i - 1] + _elements[i - 1].Text.Length;

        var map = new List<int>();
        for (int i = 0; i < layout.Lines.Count; i++)
        {
            Line line = layout.Lines[i];
            if (i > 0)
                map.Add(layout.Lines[i - 1].Paragraph is var previous && previous != line.Paragraph ? _paragraphs[previous].Break : -1);
            foreach (Cluster cluster in _paragraphs[line.Paragraph].Clusters.AsSpan(line.Start..line.End))
                map.AddRange(Enumerable.Range(starts[cluster.Element] + cluster.Start, cluster.Length));
        }

        return [.. map];
    }

    // A text with more line breaks than it may have lines keeps those it has.
    private bool Fits(TextLimits limits, float scale, List<Line> lines)
        => Break(limits.LineLength / scale, splitsWords: false, lines)
            && lines.Count <= Math.Max(limits.Lines, _paragraphs.Count)
            && (float.IsPositiveInfinity(limits.Extent) || MeasureRoom(lines, limits.Spacing) * scale <= limits.Extent * Tolerance);

    // Fills each line with as many words as it takes. False if a word is longer than a line and may not be split.
    private bool Break(float length, bool splitsWords, List<Line> lines)
    {
        lines.Clear();
        length *= Tolerance;
        for (int paragraph = 0; paragraph < _paragraphs.Count; paragraph++)
        {
            Cluster[] clusters = _paragraphs[paragraph].Clusters;
            int start = 0;
            float used = 0;
            if (!Fill(0, clusters.Length, LineEnd.Always)) return false;

            lines.Add(new Line(paragraph, start, clusters.Length));

            // What is too long for a line of its own is filled in by smaller parts, and what follows goes on after the last one.
            bool Fill(int from, int to, LineEnd ends)
            {
                for (int part = from; part < to;)
                {
                    int next = Math.Min(FindEnd(clusters, part, ends), to);
                    (float letters, float all) = Measure(clusters.AsSpan(part..next), isStart: part == start);
                    if (used + letters > length && part > start)
                    {
                        lines.Add(EndLine(paragraph, start, part));
                        start = part;
                        used = 0;
                        (letters, all) = Measure(clusters.AsSpan(part..next), isStart: true);
                    }

                    if (letters <= length || ends == LineEnd.LastResort)
                        used += all;
                    else if (!splitsWords)
                        return false;
                    else
                        Fill(part, next, ends - 1);

                    part = next;
                }

                return true;
            }
        }

        return true;
    }

    private static int FindEnd(Cluster[] clusters, int start, LineEnd end)
    {
        int next = start + 1;
        while (next < clusters.Length && clusters[next].Before < end) next++;
        return next;
    }

    // The length without the spaces at the end, which a line can end before, and with them.
    private static (float Letters, float All) Measure(ReadOnlySpan<Cluster> clusters, bool isStart)
    {
        float letters = 0;
        float all = isStart && clusters.Length > 0 ? clusters[0].RoomAtStart : 0;
        foreach (Cluster cluster in clusters)
        {
            all += cluster.Advance;
            if (!cluster.IsSpace) letters = all + cluster.RoomAtEnd;
        }

        return (letters, all);
    }

    // The spaces between two words go where a line ends between them.
    private Line EndLine(int paragraph, int start, int end)
    {
        Cluster[] clusters = _paragraphs[paragraph].Clusters;
        while (end > start + 1 && clusters[end - 1].IsSpace) end--;
        return new Line(paragraph, start, end);
    }

    private float MeasureRoom(List<Line> lines, float spacing) => LineExtent.Place([.. lines.Select(MeasureExtent)], spacing, []);

    // The height of a row or the width of a column, as they are drawn.
    private LineExtent MeasureExtent(Line line)
    {
        Paragraph paragraph = _paragraphs[line.Paragraph];
        float height = line.End == paragraph.Clusters.Length ? paragraph.EmptyExtent : 0;
        float ascent = 0;
        float readings = 0;
        int run = -1;
        FontExtent extent = default;
        foreach (Cluster cluster in paragraph.Clusters.AsSpan(line.Start..line.End))
        {
            extent = cluster.Run == run ? extent.Union(cluster.Extent) : cluster.Extent;
            run = cluster.Run;
            ascent = MathF.Max(ascent, -extent.Ascent);
            readings = MathF.Max(readings, cluster.Reading);
            height = MathF.Max(height, _vertical
                ? VerticalText.MeasureColumnWidth(_elements[cluster.Element].Size, extent)
                : extent.Height);
        }

        return new LineExtent(_vertical ? height / 2 : ascent, height, readings);
    }

    private sealed class ParagraphBuilder(FontManager fonts, TextElement[] elements, bool vertical,
        Dictionary<(SKTypeface Typeface, string Cluster), bool> alternates, Dictionary<SKTypeface, TextShaper> shapers)
    {
        // For each character of the text: where it is from, and what it was measured as.
        private readonly List<(int Element, int Start, int Run)> _sources = [];
        private readonly List<float> _advances = [];
        private readonly List<FontExtent> _extents = [];
        private readonly StringBuilder _text = new();
        private int _runs;

        public bool IsEmpty => _text.Length == 0;

        public void Append(int element, int start, int length)
        {
            if (length == 0) return;

            _text.Append(elements[element].Text, start, length);
            using FormattedText source = elements[element].CreateFormattedText(fonts, start, length);
            if (!vertical)
            {
                Measure(source);
                return;
            }

            foreach (FormattedText run in VerticalText.CreateRuns(source, alternates, shapers))
            {
                using (run) Measure(run);
            }

            void Measure(FormattedText run)
            {
                int offset = _advances.Count;
                CollectionsMarshal.SetCount(_advances, offset + run.Text.Length);
                CollectionsMarshal.SetCount(_extents, offset + run.Text.Length);
                run.MeasureAdvances(CollectionsMarshal.AsSpan(_advances)[offset..], CollectionsMarshal.AsSpan(_extents)[offset..]);
                for (int i = 0; i < run.Text.Length; i++)
                    _sources.Add((element, run.Text.Start + i, _runs));
                _runs++;
            }
        }

        public Paragraph Build(int element, bool isBreakAlone, int lineBreak)
        {
            string text = _text.ToString();
            var clusters = new List<Cluster>(text.Length);
            bool[] breaks = LineBreaker.FindBreaks(text);
            int[] characters = StringInfo.ParseCombiningCharacters(text);
            for (int i = 0; i < characters.Length; i++)
            {
                int end = i + 1 < characters.Length ? characters[i + 1] : text.Length;
                for (int start = characters[i]; start < end;)
                {
                    int next = start + 1;
                    while (next < end && _sources[next].Element == _sources[start].Element) next++;
                    clusters.Add(CreateCluster(text, start, next, FindLineEnd(text, breaks, start, start == characters[i])));
                    start = next;
                }
            }

            AddReadings(CollectionsMarshal.AsSpan(clusters));

            float emptyExtent = 0;
            if (isBreakAlone && vertical)
            {
                using FormattedText source = elements[element].CreateFormattedText(fonts, 0, 0);
                emptyExtent = VerticalText.MeasureEmptyColumn(source);
            }

            _text.Clear();
            _sources.Clear();
            _advances.Clear();
            _extents.Clear();
            return new Paragraph([.. clusters], element, emptyExtent, lineBreak);
        }

        private Cluster CreateCluster(string text, int start, int end, LineEnd before)
        {
            float advance = 0;
            FontExtent extent = _extents[start];
            for (int i = start; i < end; i++)
            {
                advance += _advances[i];
                extent = extent.Union(_extents[i]);
            }

            int element = _sources[start].Element;
            // A space under a reading does not go where a line ends.
            bool isSpace = char.IsWhiteSpace(text[start]) && text[start] is not ('\u00A0' or '\u2007' or '\u202F') && elements[element].Ruby is null;
            return new Cluster(element, _sources[start].Run, _sources[start].Start, end - start, advance, extent, before, isSpace);
        }

        // Gives the clusters under a reading the room that it takes.
        private void AddReadings(Span<Cluster> clusters)
        {
            for (int start = 0; start < clusters.Length;)
            {
                TextRuby? ruby = elements[clusters[start].Element].Ruby;
                int end = start + 1;
                while (ruby is not null && end < clusters.Length && elements[clusters[end].Element].Ruby == ruby) end++;
                if (ruby is not null)
                {
                    float length = 0;
                    float size = 0;
                    foreach (ref Cluster cluster in clusters[start..end])
                    {
                        length += cluster.Advance;
                        size = MathF.Max(size, elements[cluster.Element].Size);
                    }

                    foreach (ref Cluster cluster in clusters[start..end])
                        cluster = cluster with { Reading = TextRuby.GetReach(size, vertical) };

                    float excess = MeasureReading(elements[clusters[start].Element], ruby, size) - length;
                    if (excess > 0)
                    {
                        float before = start > 0 ? MeasureRoom(excess, clusters[start - 1], size) : excess / 2;
                        float after = end < clusters.Length ? MeasureRoom(excess, clusters[end], size) : excess / 2;
                        clusters[start] = clusters[start] with { Advance = clusters[start].Advance + before, RoomAtStart = excess / 2 - before };
                        clusters[end - 1] = clusters[end - 1] with { Advance = clusters[end - 1].Advance + after, RoomAtEnd = excess / 2 - after };
                    }
                }

                start = end;
            }
        }

        private float MeasureRoom(float excess, Cluster beside, float size)
        {
            TextElement element = elements[beside.Element];
            return element.Ruby is not null || element.Size > size
                ? excess / 2
                : TextRuby.GetRoom(excess, element.Text[beside.Start], beside.Advance);
        }

        private float MeasureReading(TextElement element, TextRuby ruby, float size)
        {
            using FormattedText source = element.CreateFormattedText(fonts, 0, 0);
            source.Text = ruby.Reading;
            source.Size = size;
            if (!vertical) return Measure(source) * TextRuby.Scale;

            float length = 0;
            foreach (FormattedText run in VerticalText.CreateRuns(source, alternates, shapers))
            {
                using (run) length += Measure(run);
            }

            return length * TextRuby.Scale;

            static float Measure(FormattedText run)
            {
                var advances = new float[run.Text.Length];
                run.MeasureAdvances(advances, new FontExtent[advances.Length]);
                return advances.Sum();
            }
        }

        private LineEnd FindLineEnd(string text, bool[] breaks, int index, bool startsCharacter)
            => index == 0 || !startsCharacter || StaysTogether(elements[_sources[index - 1].Element], elements[_sources[index].Element]) ? LineEnd.Never
                : breaks[index] ? LineEnd.Always
                : LineBreaker.CanSplit(text, index) ? LineEnd.InLongWord
                : LineEnd.LastResort;

        // What <single-line> encloses stays on one line, and so does what is under one reading.
        private static bool StaysTogether(TextElement previous, TextElement next)
            => (previous.IgnoreLineBreaks && next.IgnoreLineBreaks) || (previous.Ruby is not null && previous.Ruby == next.Ruby);
    }
}

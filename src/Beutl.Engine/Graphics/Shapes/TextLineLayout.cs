using System.Globalization;
using Beutl.Media;
using Beutl.Media.TextFormatting;
using SkiaSharp;

namespace Beutl.Graphics.Shapes;

// Where a text is drawn: its lines, which are the columns of vertical text, and the runs on them. Both measurement and drawing
// use it.
internal sealed class TextLineLayout : IDisposable
{
    // Offset is along the line from its start. Shift is across it, from its baseline or from the middle of a column, towards the
    // line before it.
    internal readonly record struct Run(FormattedText Text, float Offset, float Shift = 0, float Scale = 1)
    {
        public bool Sideways => Text.Orientation == TextRunOrientation.Sideways;
    }

    internal sealed record Line(List<Run> Runs, float Length, LineExtent Extent)
    {
        // Where the baseline is, or the middle of a column, from the edge at which the first line is.
        public float Position { get; internal set; }
    }

    // The runs that no one else holds: those of vertical text, and the readings.
    private readonly List<FormattedText> _owned = [];
    private readonly List<Line> _lines = [];
    private readonly bool _vertical;
    private readonly Dictionary<(SKTypeface Typeface, string Cluster), bool> _alternates;
    private float _spacing = float.NaN;
    private float _extent;

    public TextLineLayout(TextElements elements, WritingMode writingMode,
        Dictionary<(SKTypeface Typeface, string Cluster), bool> alternates)
    {
        WritingMode = writingMode;
        _vertical = writingMode == WritingMode.VerticalRl;
        _alternates = alternates;
        var shapers = new Dictionary<SKTypeface, TextShaper>();
        try
        {
            FormattedText? last = null;
            foreach (Span<FormattedText> line in elements.Lines)
            {
                _lines.Add(CreateLine(line, shapers));
                last = line[^1];
            }

            // The shared line enumerator omits the final empty line after a trailing newline.
            if (_vertical && last is not null && elements[^1] is { IgnoreLineBreaks: false } lastElement
                && (lastElement.Text.EndsWith('\n') || lastElement.Text.EndsWith('\r')))
            {
                float width = VerticalText.MeasureEmptyColumn(last);
                _lines.Add(new Line([], 0, new LineExtent(width / 2, width, 0)));
            }

            Length = _lines.Count == 0 ? 0 : _lines.Max(line => line.Length);
        }
        catch
        {
            Dispose();
            throw;
        }
        finally
        {
            foreach (TextShaper shaper in shapers.Values)
                shaper.Dispose();
        }

        Place(1);
    }

    public WritingMode WritingMode { get; }

    public IReadOnlyList<Line> Lines => _lines;

    // The length of the longest line.
    public float Length { get; }

    public Size Size => _vertical ? new Size(_extent, Length) : new Size(Length, _extent);

    // Puts the lines spacing times the distance apart that they need.
    public void Place(float spacing)
    {
        if (_spacing == spacing) return;

        _spacing = spacing;
        Span<float> positions = new float[_lines.Count];
        _extent = LineExtent.Place([.. _lines.Select(line => line.Extent)], spacing, positions);
        for (int i = 0; i < positions.Length; i++)
            _lines[i].Position = positions[i];
    }

    // What the line takes across the text, without its readings, and where its baseline is, or the middle of its column.
    public (float From, float To, float Base) GetPlace(Line line)
    {
        float position = _vertical ? _extent - line.Position : line.Position;
        float from = position - line.Extent.Before;
        return (from, from + line.Extent.Height, position);
    }

    // Where the baseline of a row of the extent would be below the others.
    public float GetNextPosition(LineExtent extent)
    {
        Span<float> positions = new float[_lines.Count + 1];
        LineExtent.Place([.. _lines.Select(line => line.Extent), extent], _spacing, positions);
        return positions[^1] + (_lines.Count > 0 ? _lines[0].Position - positions[0] : 0);
    }

    // start is where the line begins in a longer one.
    public Matrix GetTransform(Line line, in Run run, float start)
    {
        if (!_vertical)
            return Scale(run, Matrix.CreateTranslation(start + run.Offset, line.Position - run.Shift));

        float center = _extent - line.Position + run.Shift;
        if (!run.Sideways)
            return Scale(run, Matrix.CreateTranslation(center, start + run.Offset));

        FontMetrics metrics = run.Text.Metrics;
        return Scale(run, Matrix.CreateRotation(MathF.PI / 2))
            * Matrix.CreateTranslation(center + run.Scale * (metrics.Ascent + metrics.Descent) / 2, start + run.Offset);

        static Matrix Scale(in Run run, Matrix matrix) => run.Scale == 1 ? matrix : Matrix.CreateScale(run.Scale, run.Scale) * matrix;
    }

    public void Dispose()
    {
        foreach (FormattedText text in _owned)
            text.Dispose();
        _owned.Clear();
        _lines.Clear();
    }

    private Line CreateLine(ReadOnlySpan<FormattedText> sources, Dictionary<SKTypeface, TextShaper> shapers)
    {
        var runs = new List<Run>(sources.Length);
        float length = 0;
        float readings = 0;
        for (int i = 0; i < sources.Length;)
        {
            TextRuby? ruby = sources[i].Ruby;
            FormattedText? previous = i > 0 ? sources[i - 1] : null;
            int first = runs.Count;
            float start = length;
            float size = 0;
            do
            {
                length = AddRuns(sources[i], length, 0, 1);
                size = MathF.Max(size, sources[i].Size);
                i++;
            } while (ruby is not null && i < sources.Length && sources[i].Ruby == ruby);

            if (ruby is null || runs.Count == first) continue;

            length = AddReading(ruby, first, start, length, size, previous, i < sources.Length ? sources[i] : null);
            readings = MathF.Max(readings, TextRuby.GetReach(size, _vertical));
        }

        return new Line(runs, length, MeasureExtent(sources, runs, readings));

        // Returns where the next run begins.
        float AddRuns(FormattedText source, float offset, float shift, float scale)
        {
            if (!_vertical)
                return source.Text.Length == 0 ? offset : AddRun(source);

            foreach (FormattedText run in VerticalText.CreateRuns(source, _alternates, shapers))
            {
                _owned.Add(run);
                offset = AddRun(run);
            }

            return offset;

            float AddRun(FormattedText run)
            {
                runs.Add(new Run(run, offset + run.Spacing / 2 * scale, shift, scale));
                return offset + MeasureLength(run) * scale;
            }
        }

        // The base and its reading are centered on each other.
        float AddReading(TextRuby ruby, int first, float start, float end, float size, FormattedText? previous, FormattedText? next)
        {
            FormattedText source = runs[first].Text.CopyWith(ruby.Reading);
            source.Size = size;
            _owned.Add(source);
            int reading = runs.Count;
            float readingLength = AddRuns(source, 0, TextRuby.GetShift(size, _vertical), TextRuby.Scale);
            float excess = readingLength - (end - start);
            float before = excess > 0 ? MeasureRoom(excess, previous, size, isBefore: true, shapers) : 0;
            float after = excess > 0 ? MeasureRoom(excess, next, size, isBefore: false, shapers) : 0;
            Move(first, reading, before);
            Move(reading, runs.Count, start + before - excess / 2);
            return end + before + after;
        }

        void Move(int from, int to, float distance)
        {
            for (int i = from; i < to; i++)
                runs[i] = runs[i] with { Offset = runs[i].Offset + distance };
        }
    }

    // The room between a base and the text beside it, or the end of the line.
    private float MeasureRoom(float excess, FormattedText? beside, float size, bool isBefore, Dictionary<SKTypeface, TextShaper> shapers)
    {
        if (beside is null || beside.Ruby is not null || beside.Size > size || beside.Text.Length == 0) return excess / 2;

        string text = beside.Text.ToString();
        StringSpan letter = isBefore
            ? beside.Text.Slice(StringInfo.ParseCombiningCharacters(text)[^1])
            : beside.Text.Slice(0, StringInfo.GetNextTextElementLength(text));
        using FormattedText source = beside.CopyWith(letter);
        float length = 0;
        if (!_vertical) length = MeasureLength(source);
        else
        {
            foreach (FormattedText run in VerticalText.CreateRuns(source, _alternates, shapers))
            {
                using (run) length += MeasureLength(run);
            }
        }

        return TextRuby.GetRoom(excess, letter.AsSpan()[0], length);
    }

    private static float MeasureLength(FormattedText run)
        => (run.Orientation == TextRunOrientation.Upright ? run.Bounds.Height : run.Bounds.Width) + run.Spacing;

    private LineExtent MeasureExtent(ReadOnlySpan<FormattedText> sources, List<Run> runs, float readings)
    {
        float before = 0;
        float height = 0;
        if (!_vertical)
        {
            foreach (FormattedText source in sources)
            {
                FontExtent extent = FontExtent.Of(source.Metrics);
                before = MathF.Max(before, -extent.Ascent);
                if (source.Text.Length > 0) height = MathF.Max(height, extent.Height);
            }

            return new LineExtent(before, height, readings);
        }

        foreach (FormattedText source in sources)
        {
            if (source.Text.Length == 0) height = MathF.Max(height, VerticalText.MeasureEmptyColumn(source));
        }

        foreach (Run run in runs)
        {
            if (run.Scale == 1) height = MathF.Max(height, VerticalText.MeasureColumnWidth(run.Text.Size, FontExtent.Of(run.Text.Metrics)));
        }

        return new LineExtent(height / 2, height, readings);
    }
}

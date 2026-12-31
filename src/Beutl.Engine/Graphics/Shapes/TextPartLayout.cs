using Beutl.Media;
using Beutl.Media.TextFormatting;

namespace Beutl.Graphics.Shapes;

internal readonly record struct TextPartIndices(int Character, int Word, int Line);

internal readonly record struct TextPartCounts(int Characters, int Words, int Lines);

internal readonly record struct TextPartPlacement(
    TextPartIndices Indices, Point Anchor, float Distance, float LineLength, float LineOffset, bool Sideways);

// Retained by render fragments. It must not hold the disposable runs or their glyph geometry.
internal sealed class TextPartPositions(TextPartPlacement[] characters, string[] texts, TextAlignment alignment)
{
    public ReadOnlySpan<TextPartPlacement> Characters => characters;

    // What each of Characters is.
    public ReadOnlySpan<string> Texts => texts;

    public TextAlignment Alignment { get; } = alignment;
}

internal sealed class TextPartLayout
{
    internal readonly record struct Run(FormattedText Text, Matrix Transform, TextPartIndices[] Glyphs)
    {
        // Whether it is drawn over the text, and is no part of it.
        public bool IsReading { get; init; }
    }

    // A row or a column: where it starts, what it takes across without its readings, and its place in the middle of a column or on
    // the baseline of a row. Runs from the one of FirstRun to that of the next line are on it.
    internal readonly record struct Line(float Offset, float From, float To, float Base, int FirstRun);

    private TextPartLayout(
        List<Run> runs, List<Line> lines, TextPartPositions positions, TextPartCounts counts, WritingMode writingMode, int revision)
    {
        Runs = runs;
        Lines = lines;
        Positions = positions;
        Counts = counts;
        WritingMode = writingMode;
        Revision = revision;
    }

    public IReadOnlyList<Run> Runs { get; }

    public IReadOnlyList<Line> Lines { get; }

    public TextPartPositions Positions { get; }

    public TextPartCounts Counts { get; }

    public WritingMode WritingMode { get; }

    public int Revision { get; }

    public TextPartTag CreateTag(long occurrence, TextPartIndices indices)
        => new(occurrence, Revision, indices, Counts, WritingMode) { Positions = Positions };

    public static TextPartLayout Create(TextLineLayout layout, TextAlignment alignment, float lineLength, int revision)
    {
        var runs = new List<Run>();
        var places = new List<Line>();
        var characters = new List<TextPartPlacement>();
        var texts = new List<string>();
        int words = 0;
        int lines = 0;

        foreach (TextLineLayout.Line line in layout.Lines)
        {
            float start = TextBlock.GetLineOffset(alignment, lineLength, line.Length);
            (float from, float to, float middle) = layout.GetPlace(line);
            places.Add(new Line(start, from, to, middle, runs.Count));
            int word = -1;
            int firstOfBase = characters.Count;
            TextRuby? ruby = null;
            foreach (TextLineLayout.Run run in line.Runs)
            {
                if (run.Text.Ruby != ruby)
                    (ruby, firstOfBase) = (run.Text.Ruby, characters.Count);

                Matrix transform = layout.GetTransform(line, run, start);
                if (run.Scale == 1)
                    AddRun(run.Text, transform, run.Offset, line.Length, line.Position - layout.Lines[0].Position, ref word);
                else
                    AddReading(run, transform, firstOfBase);
            }

            lines++;
        }

        return new TextPartLayout(runs, places, new TextPartPositions(characters.ToArray(), texts.ToArray(), alignment),
            new TextPartCounts(characters.Count, words, lines), layout.WritingMode, revision);

        void AddRun(FormattedText run, Matrix transform, float advance, float lineLength, float lineOffset, ref int word)
        {
            ReadOnlySpan<char> text = run.Text.AsSpan();
            ReadOnlySpan<FormattedText.GlyphPart> glyphs = run.GetGlyphParts();
            var clusters = new (bool HasGlyph, bool HasInk, float Start, float End)[text.Length];
            foreach (FormattedText.GlyphPart glyph in glyphs)
            {
                ref var cluster = ref clusters[glyph.Cluster];
                float start = MathF.Min(glyph.AdvanceStart, glyph.AdvanceEnd);
                float end = MathF.Max(glyph.AdvanceStart, glyph.AdvanceEnd);
                cluster = cluster.HasGlyph
                    ? (true, cluster.HasInk || glyph.HasInk, MathF.Min(cluster.Start, start), MathF.Max(cluster.End, end))
                    : (true, glyph.HasInk, start, end);
            }

            // Shaping can emit clusters in visual order and emit several glyphs for one cluster.
            var sourceIndices = new TextPartIndices[text.Length];
            for (int offset = 0; offset < text.Length; offset++)
            {
                if (char.IsWhiteSpace(text[offset]))
                    word = -1;
                else if (word < 0)
                    word = words++;

                var cluster = clusters[offset];
                int character = word >= 0 && cluster.HasInk ? characters.Count : -1;
                sourceIndices[offset] = new TextPartIndices(character, word, lines);
                if (character >= 0)
                {
                    float middle = cluster.Start + (cluster.End - cluster.Start) / 2;
                    Point anchor = run.Orientation == TextRunOrientation.Upright ? new(0, middle) : new(middle, 0);
                    characters.Add(new TextPartPlacement(sourceIndices[offset], anchor * transform,
                        advance + middle, lineLength, lineOffset, run.Orientation == TextRunOrientation.Sideways));
                    // A cluster goes on to the next one, as a ligature or a letter with a mark does.
                    int end = offset + 1;
                    while (end < text.Length && !clusters[end].HasGlyph)
                        end++;
                    texts.Add(text[offset..end].ToString());
                }
            }

            var glyphIndices = new TextPartIndices[glyphs.Length];
            for (int i = 0; i < glyphs.Length; i++)
                glyphIndices[i] = sourceIndices[glyphs[i].Cluster];
            runs.Add(new Run(run, transform, glyphIndices));
        }

        // Each letter of a reading moves with the character of its base that it is nearest to.
        void AddReading(TextLineLayout.Run run, Matrix transform, int firstOfBase)
        {
            ReadOnlySpan<FormattedText.GlyphPart> glyphs = run.Text.GetGlyphParts();
            var glyphIndices = new TextPartIndices[glyphs.Length];
            for (int i = 0; i < glyphs.Length; i++)
            {
                float middle = run.Offset + run.Scale * (glyphs[i].AdvanceStart + glyphs[i].AdvanceEnd) / 2;
                glyphIndices[i] = characters.Count == firstOfBase
                    ? new TextPartIndices(-1, -1, lines)
                    : characters.Skip(firstOfBase).MinBy(character => MathF.Abs(character.Distance - middle)).Indices;
            }

            runs.Add(new Run(run.Text, transform, glyphIndices) { IsReading = true });
        }
    }
}

using System.Globalization;
using Beutl.Graphics;
using Beutl.Media;
using Beutl.Media.TextFormatting;

namespace Beutl.Graphics.Shapes;

// Word/character wrapping and shrink-to-fit for TextBlock. The result is a new TextElement[]
// whose explicit line breaks (appended '\n' characters) reproduce the wrapped lines through the
// usual TextElements.Lines enumeration, so measurement, grouped drawing, vertical layout and
// split-by-characters layout all consume the same wrapped lines unchanged. When neither wrapping
// nor fitting is active the caller keeps the original elements untouched.
internal static class TextWrapLayout
{
    internal sealed record LayoutResult(TextElement[] Elements, float Scale);

    private sealed record RunDesc(
        FontFamily Font,
        FontStyle Style,
        FontWeight Weight,
        string? FontFeatures,
        string? FontVariationSettings,
        float FontWeightValue,
        float FontWidthValue,
        float Size,
        float Spacing,
        Brush.Resource? Brush,
        Pen.Resource? Pen,
        string Text,
        string? RubyText);

    private readonly record struct Segment(int Run, int Start, int End);

    private readonly record struct Atom(int Run, int Start, int Length, bool IsSpace);

    public static LayoutResult WrapAndFit(
        FontManager fonts, TextElement[] raw, float maxWidth, float maxHeight, int maxLines,
        TextWrapping wrapping, TextAutoFit autoFit, float lineHeight = 0)
    {
        List<List<RunDesc>> paragraphs = ExtractParagraphs(fonts, raw, out bool trailingNewline);
        if (paragraphs.Count == 0)
            return new LayoutResult(raw, 1f);

        // Wrapping needs a positive width; without one (or with NoWrap) each paragraph stays one
        // line and only AutoFit can change the effective size.
        TextWrapping effectiveMode = maxWidth > 0 ? wrapping : TextWrapping.NoWrap;
        float effectiveWidth = maxWidth > 0 ? maxWidth : float.PositiveInfinity;
        bool hasBounds = maxWidth > 0 || maxHeight > 0 || maxLines > 0;

        Trial Evaluate(float scale)
        {
            var trial = new Trial(fonts, paragraphs, scale, effectiveWidth, effectiveMode, lineHeight);
            trial.Compute();
            return trial;
        }

        bool Fits(Trial trial) =>
            (maxWidth <= 0 || trial.Size.Width <= maxWidth)
            && (maxHeight <= 0 || trial.Size.Height <= maxHeight)
            && (maxLines <= 0 || trial.LineCount <= maxLines);

        Trial chosen = Evaluate(1f);
        float scale = 1f;
        if (autoFit == TextAutoFit.ShrinkToFit && hasBounds && !Fits(chosen))
        {
            // The largest run never goes below 1 px, which bounds the scale from below.
            float maxRunSize = paragraphs.SelectMany(p => p).Select(r => r.Size).DefaultIfEmpty(0f).Max();
            float minScale = maxRunSize > 0 ? Math.Min(1f, 1f / maxRunSize) : 1f;
            Trial smallest = Evaluate(minScale);
            scale = minScale;
            chosen = smallest;
            if (Fits(smallest))
            {
                // Feasibility is monotonic in the scale: a smaller size wraps to no more lines
                // and no wider lines, so binary-search the largest feasible scale.
                float lo = minScale;
                float hi = 1f;
                for (int i = 0; i < 18; i++)
                {
                    float mid = (lo + hi) / 2;
                    Trial trial = Evaluate(mid);
                    if (Fits(trial))
                    {
                        lo = mid;
                        chosen = trial;
                    }
                    else
                    {
                        hi = mid;
                    }
                }

                scale = lo;
            }
        }

        return new LayoutResult(BuildElements(paragraphs, chosen, scale, trailingNewline), scale);
    }

    private static List<List<RunDesc>> ExtractParagraphs(FontManager fonts, TextElement[] raw, out bool trailingNewline)
    {
        trailingNewline = raw.Length > 0
            && raw[^1] is { IgnoreLineBreaks: false } last
            && (last.Text.EndsWith('\n') || last.Text.EndsWith('\r'));

        var paragraphs = new List<List<RunDesc>>();
        using var temp = new TextElements(fonts, raw);
        foreach (Span<FormattedText> line in temp.Lines)
        {
            var paragraph = new List<RunDesc>(line.Length);
            foreach (FormattedText item in line)
            {
                paragraph.Add(new RunDesc(
                    item.Font, item.Style, item.Weight, item.FontFeatures, item.FontVariationSettings,
                    item.FontWeightValue, item.FontWidthValue, item.Size, item.Spacing, item.Brush, item.Pen,
                    item.Text.ToString(), item.RubyText));
            }

            paragraphs.Add(paragraph);
        }

        return paragraphs;
    }

    private static TextElement[] BuildElements(
        List<List<RunDesc>> paragraphs, Trial trial, float scale, bool trailingNewline)
    {
        var elements = new List<TextElement>();
        for (int p = 0; p < paragraphs.Count; p++)
        {
            List<List<Segment>> lines = trial.Lines[p];
            for (int l = 0; l < lines.Count; l++)
            {
                bool lastOverall = p == paragraphs.Count - 1 && l == lines.Count - 1;
                bool breakAfter = !lastOverall || trailingNewline;
                List<Segment> line = lines[l];
                if (line.Count == 0)
                {
                    elements.Add(CreateElement(paragraphs[p][0], scale, breakAfter ? "\n" : string.Empty, includeRuby: false));
                    continue;
                }

                for (int s = 0; s < line.Count; s++)
                {
                    Segment segment = line[s];
                    RunDesc desc = paragraphs[p][segment.Run];
                    string text = desc.Text.Substring(segment.Start, segment.End - segment.Start);
                    if (s == line.Count - 1 && breakAfter)
                        text += "\n";
                    // The annotation belongs to the whole basis run, so only its first segment
                    // (the one starting at the run's first character) carries it after a break.
                    elements.Add(CreateElement(desc, scale, text, includeRuby: segment.Start == 0));
                }
            }
        }

        return elements.ToArray();
    }

    private static TextElement CreateElement(RunDesc desc, float scale, string text, bool includeRuby)
    {
        return new TextElement
        {
            Text = text,
            FontFamily = desc.Font,
            FontStyle = desc.Style,
            FontWeight = desc.Weight,
            FontFeatures = desc.FontFeatures,
            FontVariationSettings = desc.FontVariationSettings,
            FontWeightValue = desc.FontWeightValue,
            FontWidthValue = desc.FontWidthValue,
            Size = desc.Size * scale,
            Spacing = desc.Spacing * scale,
            Brush = desc.Brush,
            Pen = desc.Pen,
            IgnoreLineBreaks = false,
            RubyText = includeRuby ? desc.RubyText : null,
        };
    }

    private sealed class Trial(
        FontManager fonts, List<List<RunDesc>> paragraphs, float scale, float maxWidth, TextWrapping mode, float lineHeight)
    {
        private readonly Dictionary<(int Paragraph, int Run, int Start, int Length), (float Width, float Height, float RubyExtra)> _cache = [];

        public List<List<List<Segment>>> Lines { get; } = [];

        public Size Size { get; private set; }

        public int LineCount { get; private set; }

        public void Compute()
        {
            float width = 0;
            float height = 0;
            for (int p = 0; p < paragraphs.Count; p++)
            {
                List<List<Segment>> lines = WrapParagraph(p);
                Lines.Add(lines);
                foreach (List<Segment> line in lines)
                {
                    LineCount++;
                    width = MathF.Max(width, SegmentsWidth(p, line));
                    (float baseHeight, float rubyExtra) = SegmentsHeight(p, line);
                    height += TextBlock.GetEffectiveLineHeight(baseHeight, rubyExtra, lineHeight);
                }
            }

            Size = new Size(width, height);
        }

        // Bounds.Width and the metrics do not depend on paint, so measuring runs carry neither
        // brush nor pen. Width matches TextBlock.MeasureLine: the wider of basis and annotation
        // (the annotation only on the segment starting the run, mirroring BuildElements) plus
        // one spacing per run.
        private (float Width, float Height, float RubyExtra) Measure(int paragraph, int run, int start, int length)
        {
            if (length <= 0)
                return (0, 0, 0);

            var key = (paragraph, run, start, length);
            if (_cache.TryGetValue(key, out var cached))
                return cached;

            RunDesc desc = paragraphs[paragraph][run];
            bool includeRuby = start == 0 && !string.IsNullOrEmpty(desc.RubyText);
            using var text = new FormattedText(fonts)
            {
                Font = desc.Font,
                Style = desc.Style,
                Weight = desc.Weight,
                FontFeatures = desc.FontFeatures,
                FontVariationSettings = desc.FontVariationSettings,
                FontWeightValue = desc.FontWeightValue,
                FontWidthValue = desc.FontWidthValue,
                Size = desc.Size * scale,
                Spacing = desc.Spacing * scale,
                Text = desc.Text.Substring(start, length),
                RubyText = includeRuby ? desc.RubyText : null,
            };
            float rubyWidth = 0;
            float rubyExtra = 0;
            if (includeRuby && text.GetRubyText() is { } ruby)
            {
                rubyWidth = ruby.Bounds.Width;
                FontMetrics rubyMetrics = ruby.Metrics;
                rubyExtra = rubyMetrics.Leading + rubyMetrics.Descent - rubyMetrics.Ascent
                    + TextBlock.GetRubyGap(desc.Size * scale);
            }

            var result = (
                MathF.Max(text.Bounds.Width, rubyWidth) + desc.Spacing * scale,
                text.Metrics.Leading + text.Metrics.Descent - text.Metrics.Ascent,
                rubyExtra);
            _cache[key] = result;
            return result;
        }

        private float SegmentsWidth(int paragraph, List<Segment> segments)
        {
            float width = 0;
            foreach (Segment segment in segments)
                width += Measure(paragraph, segment.Run, segment.Start, segment.End - segment.Start).Width;
            return width;
        }

        private (float Height, float RubyExtra) SegmentsHeight(int paragraph, List<Segment> segments)
        {
            float height = 0;
            float rubyExtra = 0;
            foreach (Segment segment in segments)
            {
                if (segment.End > segment.Start)
                {
                    var measured = Measure(paragraph, segment.Run, segment.Start, segment.End - segment.Start);
                    height = MathF.Max(height, measured.Height);
                    rubyExtra = MathF.Max(rubyExtra, measured.RubyExtra);
                }
            }

            return (height, rubyExtra);
        }

        private List<Atom> BuildAtoms(int paragraph)
        {
            var atoms = new List<Atom>();
            List<RunDesc> runs = paragraphs[paragraph];
            for (int r = 0; r < runs.Count; r++)
            {
                var enumerator = StringInfo.GetTextElementEnumerator(runs[r].Text);
                while (enumerator.MoveNext())
                {
                    string cluster = enumerator.GetTextElement();
                    atoms.Add(new Atom(r, enumerator.ElementIndex, cluster.Length,
                        cluster.All(IsBreakableSpace)));
                }
            }

            return atoms;
        }

        private List<List<Segment>> WrapParagraph(int paragraph)
        {
            List<Atom> atoms = BuildAtoms(paragraph);
            if (mode == TextWrapping.NoWrap || !float.IsFinite(maxWidth))
            {
                var line = new List<Segment>(paragraphs[paragraph].Count);
                for (int r = 0; r < paragraphs[paragraph].Count; r++)
                    line.Add(new Segment(r, 0, paragraphs[paragraph][r].Text.Length));
                return [line];
            }

            return mode == TextWrapping.CharacterWrap
                ? WrapByCharacter(paragraph, atoms)
                : WrapByWord(paragraph, atoms);
        }

        private List<List<Segment>> WrapByCharacter(int paragraph, List<Atom> atoms)
        {
            var lines = new List<List<Segment>>();
            var current = new List<Segment>();
            bool afterBreak = false;
            foreach (Atom atom in atoms)
            {
                if (afterBreak && atom.IsSpace)
                    continue;

                if (HasAtoms(current) && WidthWith(paragraph, current, atom) > maxWidth)
                {
                    TrimTrailingSpace(paragraph, current);
                    if (HasAtoms(current))
                        lines.Add(current);
                    current = [];
                    afterBreak = true;
                    if (atom.IsSpace)
                        continue;
                }

                AppendAtom(current, atom);
                afterBreak = false;
            }

            if (HasAtoms(current) || lines.Count == 0)
                lines.Add(current);
            return lines;
        }

        private List<List<Segment>> WrapByWord(int paragraph, List<Atom> atoms)
        {
            var lines = new List<List<Segment>>();
            var current = new List<Segment>();
            List<Atom>? pendingSep = null;
            bool seenWord = false;
            int i = 0;
            while (i < atoms.Count)
            {
                int j = i;
                bool isSpace = atoms[i].IsSpace;
                while (j < atoms.Count && atoms[j].IsSpace == isSpace)
                    j++;
                List<Atom> group = atoms.GetRange(i, j - i);
                i = j;

                if (isSpace)
                {
                    if (!seenWord)
                    {
                        // Leading spaces of the paragraph are kept, broken by character if needed.
                        foreach (Atom atom in group)
                            AppendAtomFitting(paragraph, lines, ref current, atom);
                    }
                    else
                    {
                        pendingSep = group;
                    }

                    continue;
                }

                seenWord = true;
                if (pendingSep is not null && HasAtoms(current)
                    && WidthWith(paragraph, current, [.. pendingSep, .. group]) <= maxWidth)
                {
                    foreach (Atom atom in pendingSep)
                        AppendAtom(current, atom);
                    foreach (Atom atom in group)
                        AppendAtom(current, atom);
                }
                else
                {
                    if (pendingSep is not null && HasAtoms(current))
                    {
                        // The separator is consumed by the break.
                        lines.Add(current);
                        current = [];
                    }

                    PlaceWord(paragraph, lines, ref current, group);
                }

                pendingSep = null;
            }

            if (pendingSep is not null && HasAtoms(current)
                && WidthWith(paragraph, current, pendingSep) <= maxWidth)
            {
                foreach (Atom atom in pendingSep)
                    AppendAtom(current, atom);
            }

            if (HasAtoms(current) || lines.Count == 0)
                lines.Add(current);
            return lines;
        }

        private void PlaceWord(int paragraph, List<List<Segment>> lines, ref List<Segment> current, List<Atom> word)
        {
            if (WidthWith(paragraph, current, word) <= maxWidth || mode == TextWrapping.WrapWithOverflow)
            {
                foreach (Atom atom in word)
                    AppendAtom(current, atom);
                return;
            }

            // Wrap: a word longer than the line is broken between characters (CJK fallback).
            foreach (Atom atom in word)
                AppendAtomFitting(paragraph, lines, ref current, atom);
        }

        private void AppendAtomFitting(
            int paragraph, List<List<Segment>> lines, ref List<Segment> current, Atom atom)
        {
            if (HasAtoms(current) && WidthWith(paragraph, current, atom) > maxWidth)
            {
                lines.Add(current);
                current = [];
            }

            AppendAtom(current, atom);
        }

        private float WidthWith(int paragraph, List<Segment> current, Atom atom)
        {
            var probe = new List<Segment>(current);
            AppendAtom(probe, atom);
            return SegmentsWidth(paragraph, probe);
        }

        private float WidthWith(int paragraph, List<Segment> current, List<Atom> extra)
        {
            var probe = new List<Segment>(current);
            foreach (Atom atom in extra)
                AppendAtom(probe, atom);
            return SegmentsWidth(paragraph, probe);
        }

        private void TrimTrailingSpace(int paragraph, List<Segment> segments)
        {
            while (segments.Count > 0)
            {
                Segment last = segments[^1];
                string text = paragraphs[paragraph][last.Run].Text;
                int end = last.End;
                while (end > last.Start && IsBreakableSpace(text[end - 1]))
                    end--;
                if (end == last.Start)
                {
                    segments.RemoveAt(segments.Count - 1);
                    continue;
                }

                if (end != last.End)
                    segments[^1] = new Segment(last.Run, last.Start, end);
                return;
            }
        }

        private static bool HasAtoms(List<Segment> segments)
            => segments.Any(s => s.End > s.Start);

        private static void AppendAtom(List<Segment> segments, Atom atom)
        {
            int end = atom.Start + atom.Length;
            if (segments.Count > 0)
            {
                Segment last = segments[^1];
                if (last.Run == atom.Run && last.End == atom.Start)
                {
                    segments[^1] = new Segment(last.Run, last.Start, end);
                    return;
                }
            }

            segments.Add(new Segment(atom.Run, atom.Start, end));
        }

        // Non-breaking spaces are word characters, not break opportunities.
        private static bool IsBreakableSpace(char c)
            => char.IsWhiteSpace(c) && c is not ('\u00A0' or '\u202F' or '\u2007');
    }
}

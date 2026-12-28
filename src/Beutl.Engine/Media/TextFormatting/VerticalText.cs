using System.Globalization;
using Beutl.Graphics;
using SkiaSharp;

namespace Beutl.Media.TextFormatting;

internal static class VerticalText
{
    // The parts of source that are drawn upright or turned as a whole, each with its slice of the original text. The caller
    // owns them.
    internal static IEnumerable<FormattedText> CreateRuns(FormattedText source,
        Dictionary<(SKTypeface Typeface, string Cluster), bool> alternates, Dictionary<SKTypeface, TextShaper> shapers)
    {
        int start = 0;
        bool? previousSideways = null;
        using SKFont font = source.ToSKFont();
        var enumerator = StringInfo.GetTextElementEnumerator(source.Text.ToString());
        while (enumerator.MoveNext())
        {
            string cluster = enumerator.GetTextElement();
            int orientation = VerticalOrientation.Get(cluster);
            bool sideways = orientation == 0
                || (orientation == 2 && !HasVerticalAlternate(source, font, cluster, alternates, shapers));
            if (previousSideways is { } previous && previous != sideways)
            {
                yield return CreateRun(source.Text.Slice(start, enumerator.ElementIndex - start), previous);
                start = enumerator.ElementIndex;
            }
            previousSideways = sideways;
        }
        if (previousSideways is { } last)
            yield return CreateRun(source.Text.Slice(start), last);

        FormattedText CreateRun(StringSpan text, bool sideways)
        {
            FormattedText run = source.CopyWith(text);
            run.Orientation = sideways ? TextRunOrientation.Sideways : TextRunOrientation.Upright;
            return run;
        }
    }

    internal static float MeasureColumnWidth(float size, FontExtent extent) => MathF.Max(size, extent.Height);

    internal static float MeasureEmptyColumn(FormattedText source)
    {
        // An empty column uses the active font without shaping the preceding occupied text.
        using var font = source.ToSKFont();
        return MeasureColumnWidth(source.Size, FontExtent.Of(font.Metrics.ToFontMetrics()));
    }

    private static bool HasVerticalAlternate(FormattedText source, SKFont font, string cluster,
        Dictionary<(SKTypeface Typeface, string Cluster), bool> alternates, Dictionary<SKTypeface, TextShaper> shapers)
    {
        foreach (TextFontFallback.Run run in TextFontFallback.GetRuns(source.Fonts, cluster.AsSpan(), font, source.Style, source.Weight, source.Axes))
        {
            var key = (run.Typeface, cluster);
            if (alternates.TryGetValue(key, out bool hasAlternate))
            {
                if (hasAlternate)
                    return true;
                continue;
            }
            if (!shapers.TryGetValue(run.Typeface, out TextShaper? shaper))
            {
                // Opening the same font data per cluster dominates text with many rotatable clusters.
                shaper = new TextShaper(run.Typeface);
                shapers.Add(run.Typeface, shaper);
            }
            using var horizontal = new HarfBuzzSharp.Buffer();
            horizontal.AddUtf16(cluster.AsSpan(), run.Start, run.Length);
            horizontal.GuessSegmentProperties();
            var h = shaper.ShapeWithAdvance(horizontal, font);
            using var vertical = new HarfBuzzSharp.Buffer();
            vertical.AddUtf16(cluster.AsSpan(), run.Start, run.Length);
            vertical.GuessSegmentProperties();
            vertical.Direction = HarfBuzzSharp.Direction.TopToBottom;
            var v = shaper.ShapeWithAdvance(vertical, font);
            hasAlternate = !h.Codepoints.AsSpan().SequenceEqual(v.Codepoints);
            alternates.Add(key, hasAlternate);
            if (hasAlternate)
                return true;
        }
        return false;
    }
}

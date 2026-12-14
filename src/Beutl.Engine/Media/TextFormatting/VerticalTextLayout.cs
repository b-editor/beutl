using System.Globalization;
using Beutl.Graphics;
using Beutl.Graphics.Shapes;
using SkiaSharp;

namespace Beutl.Media.TextFormatting;

// Owns the oriented runs; both measurement and rendering consume this layout.
internal sealed class VerticalTextLayout : IDisposable
{
    // Lateral shifts the run right from the column's reserved centre: a column carrying ruby
    // reserves a strip to the right of its basis strip, so the basis runs shift left by half the
    // strip and the ruby runs (drawn from the basis run's annotation) sit at BaseWidth / 2.
    internal sealed record Run(FormattedText Text, float Offset, float Lateral = 0)
    {
        public bool Sideways => Text.Orientation == TextRunOrientation.Sideways;
    }

    // Width is the full reserved advance (basis strip scaled by the line-height multiplier, plus
    // any ruby strip); BaseWidth is the basis strip alone, so callers can place the ruby strip.
    internal sealed record Column(List<Run> Runs, float Width, float Height, float BaseWidth);
    public List<Column> Columns { get; } = [];
    public Size Size { get; private set; }

    public VerticalTextLayout(TextElements elements, Dictionary<(SKTypeface Typeface, string Cluster), bool> alternates, float lineHeight = 0)
    {
        var shapers = new Dictionary<SKTypeface, TextShaper>();
        try
        {
            // LineHeight is a multiplier on the natural column advance (which is the font's line
            // height): 0 (the default) is auto, so columns keep their natural width exactly.
            float columnMultiplier = lineHeight > 0 && float.IsFinite(lineHeight) ? lineHeight : 1f;
            FormattedText? lastSource = null;
            foreach (Span<FormattedText> line in elements.Lines)
            {
                var runs = new List<Run>();
                // Register ownership before shaping so a failed measurement releases all runs.
                Columns.Add(new Column(runs, 0, 0, 0));
                float height = 0;
                float width = 0;
                float rubyStrip = 0;
                float rubyBottom = 0;
                foreach (FormattedText source in line)
                {
                    lastSource = source;
                    string text = source.Text.ToString();
                    if (text.Length == 0)
                        width = MathF.Max(width, MeasureEmptyColumn(source));
                    int start = 0;
                    bool? previousSideways = null;
                    using SKFont font = source.ToSKFont();
                    var enumerator = StringInfo.GetTextElementEnumerator(text);
                    while (enumerator.MoveNext())
                    {
                        string cluster = enumerator.GetTextElement();
                        int orientation = VerticalOrientation.Get(cluster);
                        bool sideways = orientation == 0
                            || (orientation == 2 && !HasVerticalAlternate(source, font, cluster, alternates, shapers));
                        if (previousSideways is { } previous && previous != sideways)
                        {
                            AddRun(source, source.Text.Slice(start, enumerator.ElementIndex - start), previous, start == 0);
                            start = enumerator.ElementIndex;
                        }
                        previousSideways = sideways;
                    }
                    if (previousSideways is { } last)
                        AddRun(source, source.Text.Slice(start), last, start == 0);
                }

                // The basis strip advances by the line-height multiplier; the ruby strip (to the
                // right of the basis) is reserved in full on top of it. Basis runs shift left by
                // half the strip so the reserved column stays centred on both strips.
                float baseWidth = width * columnMultiplier;
                float totalWidth = baseWidth + rubyStrip;
                float columnHeight = MathF.Max(height, rubyBottom);
                if (rubyStrip > 0)
                {
                    for (int i = 0; i < runs.Count; i++)
                        runs[i] = runs[i] with { Lateral = -rubyStrip / 2 };
                }

                Columns[^1] = new Column(runs, totalWidth, columnHeight, baseWidth);
                Size = new Size(Size.Width + totalWidth, MathF.Max(Size.Height, columnHeight));

                // Keep each oriented run's slice of the original text.
                void AddRun(FormattedText source, StringSpan text, bool sideways, bool includeRuby)
                {
                    var formatted = new FormattedText(source.Fonts)
                    {
                        Text = text,
                        Font = source.Font,
                        Style = source.Style,
                        Weight = source.Weight,
                        FontFeatures = source.FontFeatures,
                        FontVariationSettings = source.FontVariationSettings,
                        FontWeightValue = source.FontWeightValue,
                        FontWidthValue = source.FontWidthValue,
                        Size = source.Size,
                        Spacing = source.Spacing,
                        Brush = source.Brush,
                        Pen = source.Pen,
                        RubyText = includeRuby ? source.RubyText : null,
                        Orientation = sideways ? TextRunOrientation.Sideways : TextRunOrientation.Upright,
                    };
                    float runOffset = height + source.Spacing / 2;
                    runs.Add(new Run(formatted, runOffset));
                    Rect bounds = formatted.Bounds;
                    float along = sideways ? bounds.Width : bounds.Height;
                    height += along + source.Spacing;
                    width = MathF.Max(width, MeasureColumnWidth(formatted.Size, formatted.Metrics));

                    // The annotation rides only on the source run's first oriented slice; it is
                    // centred along that slice in a strip reserved to the right of the column.
                    if (formatted.GetRubyText() is { } ruby)
                    {
                        float rubyAlong = sideways ? ruby.Bounds.Width : ruby.Bounds.Height;
                        float rubyOffset = runOffset + MathF.Max(0, (along - rubyAlong) / 2);
                        rubyBottom = MathF.Max(rubyBottom, rubyOffset + rubyAlong);
                        rubyStrip = MathF.Max(rubyStrip,
                            MeasureColumnWidth(ruby.Size, ruby.Metrics) + formatted.Size * 0.1f);
                    }
                }
            }
            // The shared line enumerator omits the final empty line after a trailing newline.
            if (lastSource is not null && elements[^1] is { IgnoreLineBreaks: false } lastElement
                && (lastElement.Text.EndsWith('\n') || lastElement.Text.EndsWith('\r')))
            {
                float width = MeasureEmptyColumn(lastSource) * columnMultiplier;
                Columns.Add(new Column([], width, 0, width));
                Size = new Size(Size.Width + width, Size.Height);
            }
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
    }

    private static float MeasureColumnWidth(float size, FontMetrics metrics)
        => MathF.Max(size, metrics.Descent - metrics.Ascent + metrics.Leading);

    private static float MeasureEmptyColumn(FormattedText source)
    {
        // An empty column uses the active font without shaping the preceding occupied text.
        using var font = source.ToSKFont();
        return MeasureColumnWidth(source.Size, font.Metrics.ToFontMetrics());
    }

    internal static Matrix GetTransform(Run run, float center, float top)
    {
        if (!run.Sideways)
            return Matrix.CreateTranslation(center + run.Lateral, top + run.Offset);
        FontMetrics metrics = run.Text.Metrics;
        return Matrix.CreateRotation(MathF.PI / 2)
            * Matrix.CreateTranslation(center + run.Lateral + (metrics.Ascent + metrics.Descent) / 2, top + run.Offset);
    }

    private static bool HasVerticalAlternate(FormattedText source, SKFont font, string cluster,
        Dictionary<(SKTypeface Typeface, string Cluster), bool> alternates, Dictionary<SKTypeface, TextShaper> shapers)
    {
        foreach (TextFontFallback.Run run in TextFontFallback.GetRuns(source.Fonts, cluster.AsSpan(), font, source.Style, source.Weight, source.Variations, source.Features))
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
                shaper = new TextShaper(run.Typeface, source.Variations);
                shapers.Add(run.Typeface, shaper);
            }
            using var horizontal = new HarfBuzzSharp.Buffer();
            horizontal.AddUtf16(cluster.AsSpan(), run.Start, run.Length);
            horizontal.GuessSegmentProperties();
            var h = shaper.ShapeWithAdvance(horizontal, font, features: source.Features);
            using var vertical = new HarfBuzzSharp.Buffer();
            vertical.AddUtf16(cluster.AsSpan(), run.Start, run.Length);
            vertical.GuessSegmentProperties();
            vertical.Direction = HarfBuzzSharp.Direction.TopToBottom;
            var v = shaper.ShapeWithAdvance(vertical, font, features: source.Features);
            hasAlternate = !h.Codepoints.AsSpan().SequenceEqual(v.Codepoints);
            alternates.Add(key, hasAlternate);
            if (hasAlternate)
                return true;
        }
        return false;
    }

    public void Dispose()
    {
        foreach (Column column in Columns)
            foreach (Run run in column.Runs)
                run.Text.Dispose();
        Columns.Clear();
    }
}

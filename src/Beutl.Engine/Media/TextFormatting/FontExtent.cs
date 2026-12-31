namespace Beutl.Media.TextFormatting;

// The room that a font takes across a line.
internal readonly record struct FontExtent(float Ascent, float Descent, float Leading)
{
    public float Height => Leading + Descent - Ascent;

    public static FontExtent Of(FontMetrics metrics) => new(metrics.Ascent, metrics.Descent, metrics.Leading);

    public FontExtent Union(FontExtent other)
        => new(MathF.Min(Ascent, other.Ascent), MathF.Max(Descent, other.Descent), MathF.Max(Leading, other.Leading));
}

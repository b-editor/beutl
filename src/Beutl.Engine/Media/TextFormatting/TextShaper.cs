using System.Runtime.CompilerServices;
using HarfBuzzSharp;
using SkiaSharp;
using SkiaSharp.HarfBuzz;

namespace Beutl.Media.TextFormatting;

/// <summary>
/// Shapes text with HarfBuzz at the variation position of the typeface it was created for.
/// </summary>
/// <remarks>
/// <see cref="SKShaper"/> builds its HarfBuzz font from the typeface's font data, which holds the default
/// instance of a variable font, so it lays out an instance at another weight with the default instance's
/// advances. Apart from applying the variation position this shapes exactly as <see cref="SKShaper"/> does,
/// so text in a static font is laid out identically.
/// </remarks>
internal sealed class TextShaper : IDisposable
{
    // SKShaper's scale: HarfBuzz reports positions in 1/512 em.
    private const int FontSizeScale = 512;
    private static readonly Feature[] s_letterSpacingFeatures = [Feature.Parse("liga=0"), Feature.Parse("clig=0")];

    // The features for a row of letters, and those that do the same for a column.
    private static readonly (string Horizontal, string Vertical)[] s_directionFeatures =
        [("palt", "vpal"), ("halt", "vhal"), ("kern", "vkrn"), ("hkna", "vkna")];

    // Making a face reads the font data, which copies all of it for a font loaded from a stream (1 ms for the bundled
    // Noto Sans JP), and a new face checks the font's tables the first time it shapes (up to 0.2 ms for an installed
    // CJK font), so the shapers of a typeface share one face, and so do the instances of a variable font. An entry lives as
    // long as its typeface does, so the faces of fonts nothing draws with any more, such as a closed project's, go with
    // them.
    private static readonly ConditionalWeakTable<SKTypeface, SharedFace> s_faces = new();

    private readonly SharedFace _face;
    private readonly HarfBuzzSharp.Font _font;

    public TextShaper(SKTypeface typeface)
    {
        // The face is immutable, so shapers on several threads can share it. The font holds the scale and the
        // variation position, so each shaper makes its own.
        _face = s_faces.GetValue(FontInstances.SourceOf(typeface), static typeface => SharedFace.Create(typeface));
        _font = new HarfBuzzSharp.Font(_face.Face);

        _font.SetScale(FontSizeScale, FontSizeScale);
        _font.SetFunctionsOpenType();

        SKFontVariationPositionCoordinate[] position = typeface.VariationDesignPosition;
        if (position.Length > 0)
        {
            var variations = new Variation[position.Length];
            for (int i = 0; i < position.Length; i++)
            {
                variations[i] = new Variation { Tag = position[i].Axis, Value = position[i].Value };
            }

            _font.SetVariations(variations);
        }
    }

    internal readonly record struct Result(
        uint[] Codepoints, uint[] Clusters, SKPoint[] Points, SKPoint Advance, SKPoint[]? PenPositions = null);

    public SKShaper.Result Shape(HarfBuzzSharp.Buffer buffer, SKFont font)
    {
        Result result = ShapeWithAdvance(buffer, font);
        return new SKShaper.Result(result.Codepoints, result.Clusters, result.Points, result.Advance.X);
    }

    public Result ShapeWithAdvance(HarfBuzzSharp.Buffer buffer, SKFont font, bool letterSpacing = false,
        bool capturePenPositions = false, FontFeatures? features = null)
    {
        // Of two settings of a feature HarfBuzz takes the last, so a text that asks for ligatures keeps them.
        bool vertical = buffer.Direction is Direction.TopToBottom or Direction.BottomToTop;
        _font.Shape(buffer, [.. letterSpacing ? s_letterSpacingFeatures : [], .. ToHarfBuzz(features, vertical)]);

        int length = buffer.Length;
        ReadOnlySpan<GlyphInfo> infos = buffer.GetGlyphInfoSpan();
        ReadOnlySpan<GlyphPosition> positions = buffer.GetGlyphPositionSpan();

        float textSizeY = font.Size / FontSizeScale;
        float textSizeX = textSizeY * font.ScaleX;

        var codepoints = new uint[length];
        var clusters = new uint[length];
        var points = new SKPoint[length];
        SKPoint[]? pens = capturePenPositions ? new SKPoint[length + 1] : null;
        float x = 0;
        float y = 0;
        for (int i = 0; i < length; i++)
        {
            codepoints[i] = infos[i].Codepoint;
            clusters[i] = infos[i].Cluster;
            points[i] = new SKPoint(x + positions[i].XOffset * textSizeX, y - positions[i].YOffset * textSizeY);

            x += positions[i].XAdvance * textSizeX;
            y -= positions[i].YAdvance * textSizeY;
            if (pens is not null)
                pens[i + 1] = new SKPoint(x, y);
        }

        return new Result(codepoints, clusters, points, new SKPoint(x, y), pens);
    }

    // HarfBuzz sets a feature in either direction, and one for the other direction moves the letters off their line. What
    // sets the text closer in a row has a feature of its own for a column, so the one for a row stands for both.
    private static IEnumerable<Feature> ToHarfBuzz(FontFeatures? features, bool vertical)
    {
        if (features is null) yield break;

        foreach (FontFeature item in features.Items)
        {
            string? tag = item.Tag;
            foreach ((string horizontal, string other) in s_directionFeatures)
            {
                if (tag == horizontal && vertical)
                    tag = features.Find(other) is null ? other : null;
                else if (tag == other && !vertical)
                    tag = null;
            }

            if (tag is not null) yield return new Feature(Tag.Parse(tag), (uint)item.Value);
        }
    }

    public bool HasVariationGlyph(int unicode, uint selector) =>
        _font.TryGetVariationGlyph(unicode, selector, out uint glyph) && glyph != 0;

    public bool HasGlyphs(HarfBuzzSharp.Buffer buffer, bool requireSingleGlyph = false)
    {
        _font.Shape(buffer);
        if (requireSingleGlyph && buffer.Length != 1)
            return false;
        foreach (GlyphInfo info in buffer.GetGlyphInfoSpan())
        {
            if (info.Codepoint == 0)
                return false;
        }
        return true;
    }

    internal Face Face => _face.Face;

    public void Dispose()
    {
        _font.Dispose();
    }

    // The HarfBuzz face of a typeface, which its shapers share. HarfBuzzSharp's finalizers release nothing, so this
    // destroys the face once the typeface that keeps it has gone; a font still made from it keeps it alive until then.
    private sealed class SharedFace
    {
        private SharedFace(Face face)
        {
            face.MakeImmutable();
            // The face's own finalizer would mark it disposed without releasing it, after which Dispose does nothing.
            GC.SuppressFinalize(face);
            Face = face;
        }

        public Face Face { get; }

        ~SharedFace() => Face.Dispose();

        public static SharedFace Create(SKTypeface typeface)
        {
            // ToHarfBuzzBlob hands the stream to the blob, whose release callback disposes it once destroying the face
            // frees the blob. Disposing it here instead could free data the blob still points at, because a
            // memory-backed stream lends the blob its own memory.
            using Blob blob = typeface.OpenStream(out int index).ToHarfBuzzBlob();
            return new SharedFace(new Face(blob, index) { Index = index, UnitsPerEm = typeface.UnitsPerEm });
        }
    }
}

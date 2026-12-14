using System.Globalization;
using System.Runtime.CompilerServices;
using HarfBuzzSharp;
using SkiaSharp;
using SkiaSharp.HarfBuzz;

namespace Beutl.Media.TextFormatting;

/// <summary>
/// Shapes text with HarfBuzz at the variation position of the typeface it was created for.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="SKShaper"/> builds its HarfBuzz font from the typeface's font data, which holds the default
/// instance of a variable font, so it lays out an instance at another weight with the default instance's
/// advances. Apart from applying the variation position this shapes exactly as <see cref="SKShaper"/> does,
/// so text in a static font is laid out identically.
/// </para>
/// <para>
/// Explicit variation coordinates passed to the constructor are merged over the typeface's own position
/// (clamped to the axes the typeface provides, and ignored on static fonts), and OpenType features passed to
/// the shaping methods are applied on top of HarfBuzz's defaults, except that letter spacing keeps disabling
/// ligatures so spaced clusters stay separate.
/// </para>
/// </remarks>
internal sealed class TextShaper : IDisposable
{
    // SKShaper's scale: HarfBuzz reports positions in 1/512 em.
    private const int FontSizeScale = 512;
    private static readonly Feature[] s_letterSpacingFeatures = [Feature.Parse("liga=0"), Feature.Parse("clig=0")];

    // Making a face reads the font data, which copies all of it for a font loaded from a stream (1 ms for the bundled
    // Noto Sans JP), and a new face checks the font's tables the first time it shapes (up to 0.2 ms for an installed
    // CJK font), so the shapers of a typeface share one face. An entry lives as long as its typeface does, so the faces
    // of fonts nothing draws with any more, such as a closed project's, go with them.
    private static readonly ConditionalWeakTable<SKTypeface, SharedFace> s_faces = new();

    private readonly SharedFace _face;
    private readonly HarfBuzzSharp.Font _font;

    public TextShaper(SKTypeface typeface, ReadOnlySpan<FontVariationCoordinate> variations = default)
    {
        // The face is immutable, so shapers on several threads can share it. The font holds the scale and the
        // variation position, so each shaper makes its own.
        _face = s_faces.GetValue(typeface, static typeface => SharedFace.Create(typeface));
        _font = new HarfBuzzSharp.Font(_face.Face);

        _font.SetScale(FontSizeScale, FontSizeScale);
        _font.SetFunctionsOpenType();

        SKFontVariationPositionCoordinate[] position = typeface.VariationDesignPosition;
        if (variations.IsEmpty)
        {
            if (position.Length > 0)
            {
                var typefaceVariations = new Variation[position.Length];
                for (int i = 0; i < position.Length; i++)
                {
                    typefaceVariations[i] = new Variation { Tag = position[i].Axis, Value = position[i].Value };
                }

                _font.SetVariations(typefaceVariations);
            }
        }
        else
        {
            // Explicit coordinates win over the typeface's position, clamped to the axes it actually has; a
            // static typeface has no axes, so the request is dropped and shaping is unchanged.
            var byTag = new Dictionary<SKFourByteTag, Variation>();
            foreach (SKFontVariationPositionCoordinate coordinate in position)
            {
                byTag[coordinate.Axis] = new Variation { Tag = coordinate.Axis, Value = coordinate.Value };
            }

            foreach (SKFontVariationAxis axis in typeface.VariationDesignParameters)
            {
                foreach (FontVariationCoordinate requested in variations)
                {
                    if (FontTag.TryToFourByteTag(requested.Tag, out SKFourByteTag tag) && tag.Equals(axis.Tag)
                        && float.IsFinite(requested.Value))
                    {
                        byTag[tag] = new Variation
                        {
                            Tag = axis.Tag,
                            Value = Math.Clamp(requested.Value, axis.Min, axis.Max),
                        };
                    }
                }
            }

            if (byTag.Count > 0)
                _font.SetVariations([.. byTag.Values]);
        }
    }

    internal readonly record struct Result(
        uint[] Codepoints, uint[] Clusters, SKPoint[] Points, SKPoint Advance, SKPoint[]? PenPositions = null);

    public SKShaper.Result Shape(HarfBuzzSharp.Buffer buffer, SKFont font,
        ReadOnlySpan<OpenTypeFeature> features = default)
    {
        Result result = ShapeWithAdvance(buffer, font, features: features);
        return new SKShaper.Result(result.Codepoints, result.Clusters, result.Points, result.Advance.X);
    }

    public Result ShapeWithAdvance(HarfBuzzSharp.Buffer buffer, SKFont font, bool letterSpacing = false,
        bool capturePenPositions = false, ReadOnlySpan<OpenTypeFeature> features = default)
    {
        _font.Shape(buffer, CombineFeatures(features, letterSpacing));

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

    public bool HasVariationGlyph(int unicode, uint selector) =>
        _font.TryGetVariationGlyph(unicode, selector, out uint glyph) && glyph != 0;

    public bool HasGlyphs(HarfBuzzSharp.Buffer buffer, bool requireSingleGlyph = false,
        ReadOnlySpan<OpenTypeFeature> features = default)
    {
        _font.Shape(buffer, ToHarfBuzzFeatures(features));
        if (requireSingleGlyph && buffer.Length != 1)
            return false;
        foreach (GlyphInfo info in buffer.GetGlyphInfoSpan())
        {
            if (info.Codepoint == 0)
                return false;
        }
        return true;
    }

    // The caller's features come first and the letter-spacing ligature switches last, so spacing a run keeps
    // its glyphs separate even when the caller enabled ligatures. With neither, the empty list HarfBuzz was
    // given before feature settings existed.
    private static Feature[] CombineFeatures(ReadOnlySpan<OpenTypeFeature> features, bool letterSpacing)
    {
        if (features.IsEmpty)
            return letterSpacing ? s_letterSpacingFeatures : [];

        Feature[] combined = new Feature[features.Length + (letterSpacing ? s_letterSpacingFeatures.Length : 0)];
        for (int i = 0; i < features.Length; i++)
        {
            combined[i] = ToHarfBuzzFeature(features[i]);
        }

        if (letterSpacing)
            s_letterSpacingFeatures.CopyTo(combined, features.Length);

        return combined;
    }

    private static Feature[] ToHarfBuzzFeatures(ReadOnlySpan<OpenTypeFeature> features)
    {
        if (features.IsEmpty)
            return [];

        var result = new Feature[features.Length];
        for (int i = 0; i < features.Length; i++)
        {
            result[i] = ToHarfBuzzFeature(features[i]);
        }

        return result;
    }

    private static Feature ToHarfBuzzFeature(OpenTypeFeature feature)
        => Feature.Parse($"{feature.Tag}={feature.Value.ToString(CultureInfo.InvariantCulture)}");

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

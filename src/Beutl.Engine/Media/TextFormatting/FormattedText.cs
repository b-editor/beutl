using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Beutl.Composition;
using Beutl.Graphics;
using Beutl.Graphics.Rendering;
using Beutl.Reactive;
using SkiaSharp;

namespace Beutl.Media.TextFormatting;

internal enum TextRunOrientation
{
    Horizontal,
    Upright,
    Sideways,
}

[DebuggerDisplay("{Text}")]
public class FormattedText : IEquatable<FormattedText>, IDisposable
{
    private FontWeight _weight = FontWeight.Regular;
    private FontStyle _style = FontStyle.Normal;
    private FontFamily _font = FontFamily.Default;
    private string? _fontFeatures;
    private OpenTypeFeature[] _features = [];
    private string? _fontVariationSettings;
    private FontVariationCoordinate[] _variations = [];
    private float _fontWeightValue;
    private float _fontWidthValue;
    private float _size = 11;
    private float _spacing = 0;
    private TextRunOrientation _orientation;
    private StringSpan _text = StringSpan.Empty;
    private string? _rubyText;
    private FormattedText? _ruby;
    private FontMetrics _metrics = default;
    private Rect _bounds = default;
    private Rect _actualBounds;
    private Rect _rasterBounds;
    private bool _isDirty = false;
    private Pen.Resource? _pen;
    private SKTextBlob? _textBlob;
    private SKPath? _fillPath;
    private SKPath? _strokePath;
    // How _strokePath has yet to be cut, or null when it is the stroke as it is drawn.
    private StrokeAlignment? _pendingCut;
    private List<Geometry.Resource> _pathList = [];
    // The glyphs whose outlines ToGeometries puts in _pathList, and whether it has to since the last measure.
    private GlyphOutline[] _glyphOutlines = [];
    private bool _geometriesStale;
    private GlyphPart[] _glyphParts = [];
    private readonly ScaledTextCache _scaledCache;
    private readonly Dictionary<int, (ShapedGlyph Glyph, FormattedText? Text)> _nonOutlineGlyphs = [];
    private readonly List<Rect> _nonOutlineBounds = [];
    private ShapedGlyph? _shapedGlyph;
    private long _fontRevision;
    private List<TextFontFallback.Run>? _fontRuns;
    private SKTypeface? _fontRunsPrimary;
    private long _fontRunsRevision;

    public FormattedText(FontManager fonts)
    {
        Fonts = fonts ?? throw new ArgumentNullException(nameof(fonts));
        _scaledCache = new ScaledTextCache(MeasureScaledText);
    }

    public FontManager Fonts { get; }

    public bool IsDisposed { get; private set; }

    /// <remarks>
    /// Disposal is idempotent and one-shot; the instance must not be used afterwards. Measuring members
    /// (e.g. <see cref="Bounds"/> or the density-scaled blob/stroke accessors) throw
    /// <see cref="ObjectDisposedException"/> rather than re-allocating Skia handles that a later
    /// <see cref="Dispose"/> call could not release.
    /// </remarks>
    // No finalizer: every owned field (SKTextBlob / SKPath / SKPathGeometry.Resource) is itself
    // finalizable via SkiaSharp, so deterministic Dispose only speeds up release. If a non-SkiaSharp
    // unmanaged field is ever added, add ~FormattedText() here.
    public void Dispose()
    {
        if (IsDisposed) return;

        _scaledCache.Dispose();
        _ruby?.Dispose();
        _ruby = null;
        ClearNonOutlineGlyphs();
        (_textBlob, _fillPath, _strokePath).DisposeAll();
        foreach (Geometry.Resource? resource in _pathList)
        {
            resource?.Dispose();
        }

        _pathList = [];
        _glyphOutlines = [];
        _glyphParts = [];
        _textBlob = null;
        _fillPath = null;
        _strokePath = null;
        _fontRuns = null;
        _fontRunsPrimary = null;
        IsDisposed = true;
    }

    public FontWeight Weight
    {
        get => _weight;
        set => SetProperty(ref _weight, value, invalidateFontRuns: true);
    }

    public FontStyle Style
    {
        get => _style;
        set => SetProperty(ref _style, value, invalidateFontRuns: true);
    }

    public FontFamily Font
    {
        get => _font;
        set => SetProperty(ref _font, value, invalidateFontRuns: true);
    }

    /// <summary>
    /// Gets or sets the OpenType feature settings (such as <c>tnum=1</c> for tabular figures or <c>liga=0</c>)
    /// in CSS <c>font-feature-settings</c> syntax; see <see cref="OpenTypeFeatureSettings.Parse(string?)"/>.
    /// Null or empty (the default) enables no features beyond the font's own defaults.
    /// </summary>
    public string? FontFeatures
    {
        get => _fontFeatures;
        set
        {
            if (SetProperty(ref _fontFeatures, value, invalidateFontRuns: true))
                _features = OpenTypeFeatureSettings.Parse(value);
        }
    }

    /// <summary>
    /// Gets or sets the variable font axis positions in CSS <c>font-variation-settings</c> syntax, such as
    /// <c>'wght' 700, 'wdth' 125</c>; see <see cref="FontVariationSettingsParser.Parse(string?)"/>. Null or
    /// empty (the default) positions every axis at the font's default instance, apart from <see cref="Weight"/>
    /// and the animatable axis values below.
    /// </summary>
    public string? FontVariationSettings
    {
        get => _fontVariationSettings;
        set
        {
            if (SetProperty(ref _fontVariationSettings, value, invalidateFontRuns: true))
                RefreshVariations();
        }
    }

    /// <summary>
    /// Gets or sets the continuous <c>wght</c> axis value for variable fonts, overriding both
    /// <see cref="Weight"/> and any <c>wght</c> entry in <see cref="FontVariationSettings"/>. Zero or negative
    /// (the default) means unset; non-finite values are treated as unset as well. Values are clamped to the
    /// font's axis range, and static fonts ignore the value entirely.
    /// </summary>
    public float FontWeightValue
    {
        get => _fontWeightValue;
        set
        {
            if (SetProperty(ref _fontWeightValue, value, invalidateFontRuns: true))
                RefreshVariations();
        }
    }

    /// <summary>
    /// Gets or sets the continuous <c>wdth</c> axis value for variable fonts, overriding any <c>wdth</c> entry
    /// in <see cref="FontVariationSettings"/>. Zero or negative (the default) means unset; non-finite values are
    /// treated as unset as well. Values are clamped to the font's axis range, and static fonts ignore them.
    /// </summary>
    public float FontWidthValue
    {
        get => _fontWidthValue;
        set
        {
            if (SetProperty(ref _fontWidthValue, value, invalidateFontRuns: true))
                RefreshVariations();
        }
    }

    internal ReadOnlySpan<OpenTypeFeature> Features => _features;

    // The effective variation position: the settings string with the animatable weight/width values merged over it.
    internal ReadOnlySpan<FontVariationCoordinate> Variations => _variations;

    private void RefreshVariations()
    {
        _variations = FontVariationSettingsParser.Merge(
            FontVariationSettingsParser.Parse(_fontVariationSettings), _fontWeightValue, _fontWidthValue);
    }

    // > 0
    public float Size
    {
        get => _size;
        set => SetProperty(ref _size, value);
    }

    // >= 0
    public float Spacing
    {
        get => _spacing;
        set => SetProperty(ref _spacing, value);
    }

    // Both vertical orientations space whole clusters; only upright runs shape top to bottom.
    internal TextRunOrientation Orientation
    {
        get => _orientation;
        set => SetProperty(ref _orientation, value);
    }

    // 改行コードは含まない
    public StringSpan Text
    {
        get => _text;
        set
        {
            ReadOnlySpan<char> span = value.AsSpan();
            if (span.Contains('\n') || span.Contains('\r'))
            {
                throw new Exception("Cannot contain newline codes.");
            }

            SetProperty(ref _text, value, invalidateFontRuns: true);
        }
    }

    /// <summary>
    /// Furigana (ruby) annotation for <see cref="Text"/>, rendered by the text layout at half
    /// <see cref="Size"/> — centered above the run horizontally, or to its right in vertical text.
    /// Null or empty (the default) means no annotation; layout and bounds are then exactly the
    /// unannotated run's. Read the owned annotation run through <see cref="GetRubyText"/> rather
    /// than measuring this run's own <see cref="Bounds"/>, which always describe the basis text only.
    /// </summary>
    public string? RubyText
    {
        get => _rubyText;
        set
        {
            // An annotation is a single strip of small text; a newline inside it would break the
            // line it annotates, so it degrades to a space instead of throwing like Text does.
            string? sanitized = value?.Replace('\r', ' ').Replace('\n', ' ');
            if (SetProperty(ref _rubyText, sanitized))
            {
                _ruby?.Dispose();
                _ruby = null;
            }
        }
    }

    /// <summary>
    /// The annotation run owned by this text (at half <see cref="Size"/> and half <see cref="Spacing"/>,
    /// with this run's font, paint and orientation), or null when <see cref="RubyText"/> is empty.
    /// The returned run stays valid until this run is disposed or its font, size, paint or annotation
    /// changes; callers must not dispose it.
    /// </summary>
    internal FormattedText? GetRubyText()
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        if (string.IsNullOrEmpty(_rubyText))
            return null;

        _ruby ??= new FormattedText(Fonts);
        _ruby.Weight = Weight;
        _ruby.Style = Style;
        _ruby.Font = Font;
        _ruby.FontFeatures = FontFeatures;
        _ruby.FontVariationSettings = FontVariationSettings;
        _ruby.FontWeightValue = FontWeightValue;
        _ruby.FontWidthValue = FontWidthValue;
        _ruby.Size = Size * 0.5f;
        _ruby.Spacing = Spacing * 0.5f;
        _ruby.Orientation = Orientation;
        _ruby.Text = new StringSpan(_rubyText, 0, _rubyText.Length);
        _ruby.Brush = Brush;
        _ruby.Pen = Pen;

        return _ruby;
    }

    public bool BeginOnNewLine { get; set; } = false;

    public Brush.Resource? Brush { get; set; }

    public Pen.Resource? Pen
    {
        get => _pen;
        set => SetProperty(ref _pen, value);
    }

    public FontMetrics Metrics
    {
        get
        {
            MeasureAndSetField();
            return _metrics;
        }
    }

    public Rect Bounds
    {
        get
        {
            MeasureAndSetField();
            return _bounds;
        }
    }

    // Strokeを含めた境界線
    public Rect ActualBounds
    {
        get
        {
            MeasureAndSetField();
            return _actualBounds;
        }
    }

    /// <summary>
    /// Bounds of the glyph masks this text rasterizes, which contain <see cref="ActualBounds"/>.
    /// </summary>
    /// <remarks>
    /// Full hinting moves a mask off its unhinted outline, so a renderer must allocate this rather than
    /// <see cref="ActualBounds"/> or it clips what it draws. Only the allocated footprint may use it:
    /// brush mapping and layout stay on the semantic bounds.
    /// </remarks>
    public Rect RasterBounds
    {
        get
        {
            MeasureAndSetField();
            return _rasterBounds;
        }
    }

    /// <summary>
    /// <see cref="RasterBounds"/> widened so that its device footprint at <paramref name="scale"/> still
    /// clears the glyph masks by a whole device pixel.
    /// </summary>
    /// <remarks>
    /// <see cref="RasterBounds"/> measures the masks hinted for scale 1, and hinting at another scale
    /// moves them by more than rescaling that rectangle accounts for, so the footprint has to come from
    /// a measurement at the scale that will actually be drawn. The result never narrows
    /// <see cref="RasterBounds"/>, so a footprint can only gain room by asking for a scale.
    /// </remarks>
    public Rect GetRasterBounds(float scale)
    {
        MeasureAndSetField();
        scale = NormalizeDensity(scale);
        if (scale == 1f)
            return _rasterBounds;

        Rect scaled = _scaledCache.Get(scale).RasterBounds;
        return scaled.IsEmpty ? _rasterBounds : _rasterBounds.Union(scaled);
    }

    internal SKPath GetFillPath()
    {
        MeasureAndSetField();
        return _fillPath!;
    }

    // The stroke as it is drawn. Cutting it to its alignment takes far longer than everything else about a text, and a
    // text that is drawn at another density or letter by letter is only measured here, so it waits until this is asked.
    internal SKPath? GetStrokePath()
    {
        MeasureAndSetField();
        if (_pendingCut is { } alignment)
        {
            _strokePath = PenHelper.CutStrokeByClipper(_strokePath!, _fillPath!, alignment);
            _pendingCut = null;
        }

        return _strokePath;
    }

    internal SKPath? GetStrokePath(float density)
    {
        density = NormalizeDensity(density);
        if (density == 1f)
        {
            return GetStrokePath();
        }

        MeasureAndSetField();
        return _scaledCache.Get(density).StrokePath;
    }

    internal SKTextBlob? GetTextBlob()
    {
        MeasureAndSetField();
        return _textBlob;
    }

    internal SKTextBlob? GetTextBlob(float density)
    {
        density = NormalizeDensity(density);
        if (density == 1f)
        {
            return GetTextBlob();
        }

        MeasureAndSetField();
        return _scaledCache.Get(density).TextBlob;
    }

    internal SKFont ToSKFont(float density = 1f)
    {
        density = NormalizeDensity(density);
        var typeface = new Typeface(Font, Style, Weight);
        return CreateSKFont(_shapedGlyph?.Typeface ?? Fonts.ResolveSkia(typeface, _variations), density);
    }

    private SKFont CreateSKFont(SKTypeface typeface, float density)
    {
        var font = new SKFont(typeface, Size * density)
        {
            Edging = SKFontEdging.Antialias,
            Subpixel = true,
            // Hinting refits outlines to the pixel grid at every size, so text that scales changes
            // shape from frame to frame under FreeType and DirectWrite. CoreText ignores it anyway.
            Hinting = SKFontHinting.None,
            // Baseline snapping quantizes vertical placement to whole device pixels, which makes an
            // animated transform advance the text in 1 px jumps.
            BaselineSnap = false
        };

        return font;
    }

    /// <summary>
    /// Gets the outline of every shaped glyph of <see cref="Text"/>, each already positioned relative to
    /// this run's origin, so a caller can draw the glyphs one by one instead of as a single blob.
    /// </summary>
    /// <returns>
    /// A borrowed span with one entry per shaped glyph, in visual order. Shaping is not a character
    /// mapping: a surrogate pair or a ligature collapses into a single glyph, so the entries do not line
    /// up index-for-index with <see cref="Text"/>. A glyph that has no outline, such as a space, still
    /// occupies an entry.
    /// </returns>
    /// <remarks>
    /// The span is valid only until the next measure of this <see cref="FormattedText"/> — assigning
    /// <see cref="Text"/>, <see cref="Size"/> or any other measured property re-measures the run — or
    /// until <see cref="Dispose"/>. The entries are engine-owned and must not be disposed by the caller.
    /// To keep a geometry beyond the span, replay it into your own geometry with
    /// <see cref="Geometry.Resource.ApplyTo(IGeometryContext)"/>.
    /// </remarks>
    /// <exception cref="ObjectDisposedException">This instance has been disposed.</exception>
    public ReadOnlySpan<Geometry.Resource> ToGeometries()
    {
        MeasureAndSetField();
        if (_geometriesStale)
            BuildGeometries();

        return CollectionsMarshal.AsSpan(_pathList);
    }

    // Most text is drawn as one blob and never asks for its glyphs one by one, so their geometries are made here
    // rather than with every measure. A glyph's outline is the one the measure added to the fill path.
    private void BuildGeometries()
    {
        Span<Geometry.Resource> pathList = PreparePathList(_glyphOutlines.Length);
        SKTypeface? typeface = null;
        SKFont? font = null;
        try
        {
            for (int i = 0; i < _glyphOutlines.Length; i++)
            {
                GlyphOutline glyph = _glyphOutlines[i];
                if (!ReferenceEquals(glyph.Typeface, typeface))
                {
                    font?.Dispose();
                    typeface = glyph.Typeface;
                    font = CreateSKFont(typeface, 1f);
                }

                SKPath? path = font!.GetGlyphPath(glyph.Id);
                path?.Transform(SKMatrix.CreateTranslation(glyph.Position.X, glyph.Position.Y));
                AssignGlyphGeometry(pathList, i, path);
            }
        }
        finally
        {
            font?.Dispose();
        }

        _geometriesStale = false;
    }

    internal readonly record struct GlyphPart(int Cluster, bool HasInk, float AdvanceStart, float AdvanceEnd);

    internal ReadOnlySpan<GlyphPart> GetGlyphParts()
    {
        MeasureAndSetField();
        return _glyphParts;
    }

    // A borrowed, already-shaped single-glyph run, owned by this text just like ToGeometries().
    // Keeping the glyph ID and position preserves ligatures, surrogate pairs and character spacing.
    internal FormattedText? GetNonOutlineGlyph(int index)
    {
        MeasureAndSetField();
        if (!_nonOutlineGlyphs.TryGetValue(index, out var entry))
            return null;

        if (entry.Text is null)
        {
            entry.Text = new FormattedText(Fonts)
            {
                Font = Font,
                Style = Style,
                Weight = Weight,
                FontFeatures = FontFeatures,
                FontVariationSettings = FontVariationSettings,
                FontWeightValue = FontWeightValue,
                FontWidthValue = FontWidthValue,
                Size = Size,
                Text = Text,
                RubyText = _rubyText,
                Brush = Brush,
                Pen = Pen,
                _shapedGlyph = entry.Glyph,
            };
            _nonOutlineGlyphs[index] = entry;
        }

        return entry.Text;
    }

    internal bool NonOutlineContains(Point point)
    {
        // Bitmap glyphs use their ink rectangles, matching image hit testing without pixel readback.
        MeasureAndSetField();
        foreach (Rect bounds in _nonOutlineBounds)
        {
            if (bounds.Contains(point))
                return true;
        }

        return false;
    }

    private void ClearNonOutlineGlyphs()
    {
        foreach (var entry in _nonOutlineGlyphs.Values)
            entry.Text?.Dispose();
        _nonOutlineGlyphs.Clear();
        _nonOutlineBounds.Clear();
    }

    private List<ShapedRun> Shape(SKFont font, float density, bool capturePenPositions, out bool rightToLeft)
    {
        rightToLeft = false;
        if (_shapedGlyph is { } glyph)
        {
            return [new ShapedRun(glyph.Typeface, new TextShaper.Result(
                [glyph.Id], [0],
                [new SKPoint(glyph.Position.X * density, glyph.Position.Y * density)],
                new SKPoint(glyph.Width * density, 0)))];
        }

        using var buffer = new HarfBuzzSharp.Buffer();
        buffer.AddUtf16(Text.AsSpan());
        buffer.GuessSegmentProperties();
        if (Orientation == TextRunOrientation.Upright)
            buffer.Direction = HarfBuzzSharp.Direction.TopToBottom;
        rightToLeft = buffer.Direction == HarfBuzzSharp.Direction.RightToLeft;
        bool letterSpacing = Orientation != TextRunOrientation.Horizontal && Spacing != 0;
        long revision = Fonts.Revision;
        if (_fontRuns is null || _fontRunsRevision != revision || !ReferenceEquals(_fontRunsPrimary, font.Typeface))
        {
            _fontRuns = TextFontFallback.GetRuns(Fonts, Text.AsSpan(), font, Style, Weight, _variations, _features);
            _fontRunsPrimary = font.Typeface;
            _fontRunsRevision = revision;
        }
        List<TextFontFallback.Run> runs = _fontRuns;
        if (runs.Count == 1)
        {
            using SKFont runFont = CreateSKFont(runs[0].Typeface, density);
            using var shaper = new TextShaper(runs[0].Typeface, _variations);
            return [new ShapedRun(runs[0].Typeface, shaper.ShapeWithAdvance(buffer, runFont, letterSpacing, capturePenPositions, _features))];
        }

        var shapedRuns = new List<ShapedRun>(runs.Count);
        var shapers = new Dictionary<SKTypeface, TextShaper>();
        try
        {
            for (int i = 0; i < runs.Count; i++)
            {
                TextFontFallback.Run run = runs[rightToLeft ? runs.Count - 1 - i : i];
                using SKFont runFont = CreateSKFont(run.Typeface, density);
                if (!shapers.TryGetValue(run.Typeface, out TextShaper? shaper))
                {
                    // Opening the same font data per run dominates alternating-font text.
                    shaper = new TextShaper(run.Typeface, _variations);
                    shapers.Add(run.Typeface, shaper);
                }
                using var runBuffer = new HarfBuzzSharp.Buffer();
                // Retain the surrounding text as HarfBuzz context at a font boundary.
                runBuffer.AddUtf16(Text.AsSpan(), run.Start, run.Length);
                runBuffer.Direction = buffer.Direction;
                runBuffer.Language = buffer.Language;
                runBuffer.GuessSegmentProperties();
                shapedRuns.Add(new ShapedRun(run.Typeface, shaper.ShapeWithAdvance(runBuffer, runFont, letterSpacing, capturePenPositions, _features)));
            }
        }
        finally
        {
            foreach (TextShaper shaper in shapers.Values)
                shaper.Dispose();
        }

        return shapedRuns;
    }

    private readonly record struct ShapedRun(SKTypeface Typeface, TextShaper.Result Result);

    private readonly record struct ShapedGlyph(SKTypeface Typeface, ushort Id, SKPoint Position, float Width);

    private readonly record struct GlyphOutline(SKTypeface Typeface, ushort Id, SKPoint Position);

    // The caller owns TextBlob, FillPath and StrokePath, and cuts StrokePath to PendingCut before it is drawn. Measured at
    // another density without a stroke, FillPath can be left empty, and then only TextBlob and RasterBounds hold.
    private readonly record struct MeasuredText(
        SKTextBlob? TextBlob,
        SKPath FillPath,
        SKPath? StrokePath,
        StrokeAlignment? PendingCut,
        FontMetrics Metrics,
        Rect Bounds,
        Rect ActualBounds,
        Rect RasterBounds);

    private void Measure()
    {
        MeasuredText measured = MeasureCore(1f, updatePathList: true);

        (_metrics, _bounds, _actualBounds, _rasterBounds) =
            (measured.Metrics, measured.Bounds, measured.ActualBounds, measured.RasterBounds);

        (_textBlob, _fillPath, _strokePath).DisposeAll();
        (_textBlob, _fillPath, _strokePath) = (measured.TextBlob, measured.FillPath, measured.StrokePath);
        _pendingCut = measured.PendingCut;
        _scaledCache.Clear();
    }

    private MeasuredText MeasureCore(float density, bool updatePathList)
    {
        density = NormalizeDensity(density);
        float spacing = Spacing * density;

        using SKFont font = ToSKFont(density);

        List<ShapedRun> shapedRuns = Shape(font, density, updatePathList, out bool rightToLeft);
        int glyphCount = shapedRuns.Sum(run => run.Result.Codepoints.Length);
        int[]? graphemes = Orientation != TextRunOrientation.Horizontal && Spacing != 0 && _shapedGlyph is null
            ? StringInfo.ParseCombiningCharacters(Text.ToString()) : null;

        using var builder = new SKTextBlobBuilder();
        using var fillBuilder = new SKPathBuilder();
        if (updatePathList)
        {
            ClearNonOutlineGlyphs();
            if (_glyphParts.Length != glyphCount)
                _glyphParts = new GlyphPart[glyphCount];
            if (_glyphOutlines.Length != glyphCount)
                _glyphOutlines = new GlyphOutline[glyphCount];
            _geometriesStale = true;
        }

        // A text measured at another density is only drawn there, so it needs a fill path just for its stroke and for
        // what its outlines add to RasterBounds. Without a stroke, outlines that lie inside their glyphs' masks add
        // nothing, so they are only collected here, and joined into a fill path when one of them does not.
        (SKPath Path, SKPoint Point)[]? outlines =
            !updatePathList && Pen is not { Thickness: > 0 } ? new (SKPath, SKPoint)[glyphCount] : null;
        bool outlinesInsideMasks = outlines is not null;

        Rect nonOutlineBounds = default;
        Rect rasterBounds = default;
        FontMetrics metrics = font.Metrics.ToFontMetrics();
        int glyphOffset = 0;
        int previousGrapheme = graphemes?.Length ?? 0;
        int graphemeSpacingIndex = 0;
        float advance = 0;
        bool upright = Orientation == TextRunOrientation.Upright;
        Span<SKRect> glyphBounds = stackalloc SKRect[1];
        Span<float> glyphWidth = stackalloc float[1];
        foreach (ShapedRun shapedRun in shapedRuns)
        {
            using SKFont runFont = CreateSKFont(shapedRun.Typeface, density);
            TextShaper.Result result = shapedRun.Result;
            SKPositionedRunBuffer run = builder.AllocatePositionedRun(runFont, result.Codepoints.Length);
            Span<ushort> glyphs = run.Glyphs;
            Span<SKPoint> positions = run.Positions;
            for (int i = 0; i < result.Codepoints.Length; i++)
            {
                glyphs[i] = (ushort)result.Codepoints[i];

                int glyphIndex = glyphOffset + i;
                SKPoint point = result.Points[i];
                int spacingIndex = glyphIndex;
                if (graphemes is not null)
                {
                    int grapheme = Array.BinarySearch(graphemes, (int)result.Clusters[i]);
                    if (grapheme < 0)
                        grapheme = ~grapheme - 1;
                    if (!rightToLeft)
                        graphemeSpacingIndex = grapheme;
                    else if (grapheme != previousGrapheme)
                    {
                        // In RTL output a required ligature consumes all graphemes up to the previous cluster.
                        graphemeSpacingIndex = graphemes.Length - previousGrapheme;
                        previousGrapheme = grapheme;
                    }
                    spacingIndex = graphemeSpacingIndex;
                }
                float penOffset = advance + spacingIndex * spacing;
                if (upright)
                    point.Y += penOffset;
                else
                    point.X += penOffset;
                positions[i] = point;

                SKPath? tmp = runFont.GetGlyphPath(glyphs[i]);
                bool hasInk = tmp is { IsEmpty: false };
                if (!hasInk)
                {
                    runFont.GetGlyphWidths(glyphs.Slice(i, 1), glyphWidth, glyphBounds);
                    if (!glyphBounds[0].IsEmpty)
                    {
                        hasInk = true;
                        glyphBounds[0].Offset(point);
                        Rect inkBounds = glyphBounds[0].ToGraphicsRect();
                        nonOutlineBounds = nonOutlineBounds.Union(inkBounds);
                        if (updatePathList)
                        {
                            _nonOutlineBounds.Add(inkBounds);
                            if (_shapedGlyph is null)
                            {
                                _nonOutlineGlyphs.Add(glyphIndex,
                                    (new ShapedGlyph(shapedRun.Typeface, glyphs[i], point, glyphWidth[0]), null));
                            }
                        }
                    }
                }

                if (updatePathList)
                {
                    SKPoint start = result.PenPositions?[i] ?? default;
                    SKPoint end = result.PenPositions?[i + 1] ?? result.Advance;
                    _glyphParts[glyphIndex] = new GlyphPart((int)result.Clusters[i], hasInk,
                        penOffset + (upright ? start.Y : start.X), penOffset + (upright ? end.Y : end.X));
                    _glyphOutlines[glyphIndex] = new GlyphOutline(shapedRun.Typeface, glyphs[i], point);
                }

                if (tmp != null && outlines is not null)
                {
                    outlines[glyphIndex] = (tmp, point);
                }
                else if (tmp != null)
                {
                    fillBuilder.AddPath(tmp, point.X, point.Y);
                    tmp.Dispose();
                }
            }

            rasterBounds = rasterBounds.Union(MeasureGlyphMaskBounds(runFont, glyphs, positions,
                outlines is null ? default : outlines.AsSpan(glyphOffset, glyphs.Length), ref outlinesInsideMasks));
            FontMetrics runMetrics = runFont.Metrics.ToFontMetrics();
            metrics = metrics with
            {
                Ascent = MathF.Min(metrics.Ascent, runMetrics.Ascent),
                Descent = MathF.Max(metrics.Descent, runMetrics.Descent),
                Leading = MathF.Max(metrics.Leading, runMetrics.Leading),
                Top = MathF.Min(metrics.Top, runMetrics.Top),
                Bottom = MathF.Max(metrics.Bottom, runMetrics.Bottom),
            };
            advance += upright ? result.Advance.Y : result.Advance.X;
            glyphOffset += glyphs.Length;
        }

        // The masks decide RasterBounds alone only when they hold every outline; otherwise the fill path is made as ever.
        bool fillOmitted = outlinesInsideMasks && !rasterBounds.IsEmpty;
        bool hasOutline = false;
        if (outlines is not null)
        {
            foreach ((SKPath? path, SKPoint point) in outlines)
            {
                if (path is null)
                    continue;

                hasOutline |= !path.IsEmpty;
                if (!fillOmitted)
                    fillBuilder.AddPath(path, point.X, point.Y);
                path.Dispose();
            }
        }

        SKPath fillPath = fillBuilder.Detach();
        SKPath? strokePath = null;
        StrokeAlignment? pendingCut = null;
        // Measure from the advance and the letter spacing so leading and trailing spaces count toward the width.
        int spacingCount = graphemes?.Length ?? glyphCount;
        float width = MathF.Max(0, (Math.Max(0, spacingCount - 1) * spacing) + advance);
        Rect actualBounds = fillPath.TightBounds.ToGraphicsRect();
        Rect fillBounds = actualBounds.Union(nonOutlineBounds);
        // A split glyph is already positioned, just like the neighboring geometries. Its brush must
        // follow that ink rectangle; complete runs use layout bounds along their writing axis.
        var bounds = _shapedGlyph is not null ? fillBounds
            : Orientation == TextRunOrientation.Upright ? new Rect(-Size * density / 2, 0, Size * density, width)
            : new Rect(0, 0, width, fillBounds.Height);
        SKTextBlob? textBlob = builder.Build();

        if (glyphCount > 0)
        {
            if (Pen != null && Pen.Thickness > 0)
            {
                SKRect strokeBounds;
                if (CanMeasureWithoutCut(Pen))
                {
                    // The farthest points of the band lie outside the letters, where an outside stroke keeps them. An
                    // inside one reaches as far as the letters do.
                    strokePath = PenHelper.CreateUncutStrokePath(fillPath, Pen, actualBounds, density);
                    pendingCut = Pen.StrokeAlignment;
                    strokeBounds = pendingCut == StrokeAlignment.Outside ? strokePath.TightBounds : fillPath.TightBounds;
                }
                else
                {
                    strokePath = PenHelper.CreateStrokePathCutByClipper(fillPath, Pen, actualBounds, density);
                    strokeBounds = strokePath.TightBounds;
                }

                actualBounds = strokeBounds.ToGraphicsRect();
                rasterBounds = rasterBounds.Union(InflateToRaster(strokeBounds).ToGraphicsRect());
            }
        }

        actualBounds = actualBounds.Union(nonOutlineBounds);
        // An omitted fill path lies inside the masks, where uniting it with them would only rebuild their rectangle.
        rasterBounds = rasterBounds.IsEmpty ? actualBounds
            : fillOmitted ? (hasOutline || !nonOutlineBounds.IsEmpty ? rasterBounds.Union(rasterBounds) : rasterBounds)
            : rasterBounds.Union(actualBounds);

        return new MeasuredText(
            textBlob, fillPath, strokePath, pendingCut, metrics, bounds, actualBounds, rasterBounds);
    }

    // Whether the bounds of the stroke follow from what is there before it is cut. A dashed or trimmed band can reach
    // farthest with a part that is cut away, and an offset cuts it along another edge than the letters'.
    private static bool CanMeasureWithoutCut(Pen.Resource pen)
    {
        return pen.StrokeAlignment is StrokeAlignment.Outside or StrokeAlignment.Inside
            && pen.Offset == 0
            && pen.DashArray is not { Count: > 0 }
            && pen is { TrimStart: 0f, TrimEnd: 100f };
    }

    // Sizes the glyph geometry list to one entry per glyph and returns it for filling in place.
    private Span<Geometry.Resource> PreparePathList(int glyphCount)
    {
        // SetCount truncates trailing entries without disposing them; release them first so their
        // owned glyph SKPaths don't leak to finalizers.
        for (int i = glyphCount; i < _pathList.Count; i++)
        {
            _pathList[i]?.Dispose();
        }

        CollectionsMarshal.SetCount(_pathList, glyphCount);
        return CollectionsMarshal.AsSpan(_pathList);
    }

    // The list is typed as Geometry.Resource so ToGeometries can hand out a well-typed
    // span; every entry is minted right here, so it is always an SKPathGeometry.Resource.
    private static void AssignGlyphGeometry(Span<Geometry.Resource> pathList, int index, SKPath? path)
    {
        ref Geometry.Resource? exist = ref pathList[index]!;
        exist ??= new SKPathGeometry().ToResource(CompositionContext.Default);
        ((SKPathGeometry.Resource)exist).SetSKPath(path, false);
    }

    // outlines holds each glyph's outline, if it has one, when the fill path is to be left out; a glyph whose outline does
    // not lie inside its mask clears outlinesInsideMasks.
    private static Rect MeasureGlyphMaskBounds(SKFont font, ReadOnlySpan<ushort> glyphs, ReadOnlySpan<SKPoint> positions,
        ReadOnlySpan<(SKPath Path, SKPoint Point)> outlines, ref bool outlinesInsideMasks)
    {
        if (glyphs.Length == 0)
            return default;

        float[] widths = ArrayPool<float>.Shared.Rent(glyphs.Length);
        SKRect[] glyphBounds = ArrayPool<SKRect>.Shared.Rent(glyphs.Length);
        try
        {
            font.GetGlyphWidths(glyphs, widths.AsSpan(0, glyphs.Length), glyphBounds.AsSpan(0, glyphs.Length), null);

            var union = SKRect.Empty;
            bool any = false;
            for (int i = 0; i < glyphs.Length; i++)
            {
                SKRect glyph = glyphBounds[i];
                if (!outlines.IsEmpty && outlines[i].Path is { IsEmpty: false } outline && !LiesInside(outline.Bounds, glyph))
                    outlinesInsideMasks = false;

                if (glyph.IsEmpty)
                    continue;

                glyph.Offset(positions[i]);
                union = any ? SKRect.Union(union, glyph) : glyph;
                any = true;
            }

            return any ? InflateToRaster(union).ToGraphicsRect() : default;
        }
        finally
        {
            ArrayPool<float>.Shared.Return(widths);
            ArrayPool<SKRect>.Shared.Return(glyphBounds);
        }
    }

    // Whether the control points of an outline lie inside its glyph's mask, both at the glyph's origin, by enough that
    // the pixel the masks are widened by still holds the outline wherever rounding places it. An outline too thin to tell
    // its tight bounds from a point is never taken to, nor is one whose glyph has no mask.
    internal static bool LiesInside(SKRect outline, SKRect mask)
    {
        const float Margin = 0.5f;
        return !mask.IsEmpty
            && outline.Width >= 0.25f && outline.Height >= 0.25f
            && outline.Left >= mask.Left - Margin && outline.Top >= mask.Top - Margin
            && outline.Right <= mask.Right + Margin && outline.Bottom <= mask.Bottom + Margin;
    }

    // A glyph strike is measured at subpixel phase zero but drawn at the phase its position falls in,
    // and antialiasing samples the pixel an edge touches, so coverage reaches one pixel past the mask.
    private static SKRect InflateToRaster(SKRect bounds)
    {
        bounds.Inflate(1f, 1f);
        return bounds;
    }

    private bool SetProperty<T>(ref T field, T value, bool invalidateFontRuns = false)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
            return false;

        field = value;
        _isDirty = true;
        if (invalidateFontRuns)
            _fontRuns = null;
        return true;
    }

    private void MeasureAndSetField()
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        long revision = Fonts.Revision;
        if (_isDirty || _fontRevision != revision)
        {
            Measure();
            _isDirty = false;
            _fontRevision = revision;
        }
    }

    private (SKTextBlob? TextBlob, SKPath? StrokePath, Rect RasterBounds) MeasureScaledText(float density)
    {
        MeasuredText measured = MeasureCore(density, updatePathList: false);
        // A text is measured at another density to be drawn at it.
        SKPath? strokePath = measured.PendingCut is { } alignment
            ? PenHelper.CutStrokeByClipper(measured.StrokePath!, measured.FillPath, alignment)
            : measured.StrokePath;
        measured.FillPath.Dispose();
        Rect rasterBounds = measured.RasterBounds;
        return (
            measured.TextBlob,
            strokePath,
            new Rect(
                rasterBounds.X / density,
                rasterBounds.Y / density,
                rasterBounds.Width / density,
                rasterBounds.Height / density));
    }

    private static float NormalizeDensity(float density)
    {
        if (!float.IsFinite(density) || density <= 0f)
        {
            return 1f;
        }

        return MathF.Abs(density - 1f) < 1e-6f ? 1f : density;
    }

    public override bool Equals(object? obj)
    {
        return obj is FormattedText text && Equals(text);
    }

    public bool Equals(FormattedText? other)
    {
        return ReferenceEquals(Fonts, other?.Fonts)
               && Weight == other?.Weight
               && Style == other?.Style
               && Font.Equals(other?.Font)
               && _fontFeatures == other?._fontFeatures
               && _fontVariationSettings == other?._fontVariationSettings
               && _fontWeightValue.Equals(other?._fontWeightValue ?? 0f)
               && _fontWidthValue.Equals(other?._fontWidthValue ?? 0f)
               && Size == other?.Size
               && Orientation == other?.Orientation
               && Spacing == other?.Spacing
               && Text.Equals(other?.Text)
               && _rubyText == other?._rubyText
               && BeginOnNewLine == other?.BeginOnNewLine
               && _shapedGlyph == other?._shapedGlyph
               && EqualityComparer<Brush.Resource>.Default.Equals(Brush, other?.Brush)
               && EqualityComparer<Pen.Resource>.Default.Equals(Pen, other?.Pen);
    }

    public override int GetHashCode()
    {
        HashCode hash = new();
        hash.Add(Fonts);
        hash.Add(Weight);
        hash.Add(Style);
        hash.Add(Font);
        hash.Add(_fontFeatures);
        hash.Add(_fontVariationSettings);
        hash.Add(_fontWeightValue);
        hash.Add(_fontWidthValue);
        hash.Add(Size);
        hash.Add(Spacing);
        hash.Add(Orientation);
        hash.Add(Text);
        hash.Add(_rubyText);
        hash.Add(BeginOnNewLine);
        hash.Add(_shapedGlyph);
        hash.Add(Brush);
        hash.Add(Pen);
        return hash.ToHashCode();
    }

    public static bool operator ==(FormattedText left, FormattedText right) => left.Equals(right);

    public static bool operator !=(FormattedText left, FormattedText right) => !(left == right);
}

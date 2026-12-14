using System.ComponentModel.DataAnnotations;
using System.Runtime.InteropServices;
using Beutl.Composition;
using Beutl.Engine;
using Beutl.Graphics.Rendering;
using Beutl.Language;
using Beutl.Media;
using Beutl.Media.TextFormatting;
using SkiaSharp;

namespace Beutl.Graphics.Shapes;

[Display(Name = nameof(GraphicsStrings.TextBlock), ResourceType = typeof(GraphicsStrings))]
public partial class TextBlock : Drawable
{
    public TextBlock()
    {
        ScanProperties<TextBlock>();
        Fill.Value = new SolidColorBrush(Colors.White);
    }

    [SuppressResourceClassGeneration]
    [Display(Name = nameof(GraphicsStrings.TextBlock_Size), ResourceType = typeof(GraphicsStrings))]
    [Range(0, float.MaxValue)]
    public IExpressionProperty<float> Size { get; } = Property.CreateAnimatable<float>(72);

    [SuppressResourceClassGeneration]
    [Display(Name = nameof(GraphicsStrings.TextBlock_FontFamily), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<FontFamily?> FontFamily { get; } = Property.CreateExpression<FontFamily?>(Media.FontFamily.Default);

    [SuppressResourceClassGeneration]
    [Display(Name = nameof(GraphicsStrings.TextBlock_FontStyle), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<FontStyle> FontStyle { get; } = Property.CreateExpression(Media.FontStyle.Normal);

    [SuppressResourceClassGeneration]
    [Display(Name = nameof(GraphicsStrings.TextBlock_FontWeight), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<FontWeight> FontWeight { get; } = Property.CreateExpression(Media.FontWeight.Regular);

    /// <summary>
    /// Enables tabular figures (<c>tnum=1</c>) so digits advance by a uniform width. An explicit <c>tnum</c>
    /// entry in <see cref="FontFeatures"/> takes precedence over this shortcut.
    /// </summary>
    [SuppressResourceClassGeneration]
    [Display(Name = nameof(GraphicsStrings.TextBlock_TabularNumbers), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<bool> TabularNumbers { get; } = Property.CreateAnimatable<bool>(false);

    /// <summary>
    /// OpenType feature settings in CSS <c>font-feature-settings</c> syntax, such as
    /// <c>tnum=1, liga=0, smcp</c>. Empty (the default) uses the font's own feature defaults.
    /// </summary>
    [SuppressResourceClassGeneration]
    [Display(Name = nameof(GraphicsStrings.TextBlock_FontFeatures), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<string?> FontFeatures { get; } = Property.CreateExpression<string?>(string.Empty);

    /// <summary>
    /// Variable font axis positions in CSS <c>font-variation-settings</c> syntax, such as
    /// <c>'wght' 700, 'wdth' 125</c>. Empty (the default) and static fonts use the default instance.
    /// </summary>
    [SuppressResourceClassGeneration]
    [Display(Name = nameof(GraphicsStrings.TextBlock_FontVariationSettings), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<string?> FontVariationSettings { get; } = Property.CreateExpression<string?>(string.Empty);

    /// <summary>
    /// Continuous <c>wght</c> axis value for variable fonts; animate between values for smooth weight motion.
    /// Overrides <see cref="FontWeight"/> and any <c>wght</c> entry in <see cref="FontVariationSettings"/>.
    /// Zero (the default) means unset. Values are clamped to the font's axis range.
    /// </summary>
    [SuppressResourceClassGeneration]
    [Display(Name = nameof(GraphicsStrings.TextBlock_FontWeightValue), ResourceType = typeof(GraphicsStrings))]
    [Range(0, 1000)]
    public IExpressionProperty<float> FontWeightValue { get; } = Property.CreateAnimatable<float>(0);

    /// <summary>
    /// Continuous <c>wdth</c> axis value for variable fonts; animate between values for smooth width motion.
    /// Overrides any <c>wdth</c> entry in <see cref="FontVariationSettings"/>. Zero (the default) means unset.
    /// Values are clamped to the font's axis range.
    /// </summary>
    [SuppressResourceClassGeneration]
    [Display(Name = nameof(GraphicsStrings.TextBlock_FontWidthValue), ResourceType = typeof(GraphicsStrings))]
    [Range(0, 1000)]
    public IExpressionProperty<float> FontWidthValue { get; } = Property.CreateAnimatable<float>(0);

    /// <summary>
    /// Maximum line width in pixels for <see cref="TextWrapping"/> and <see cref="AutoFit"/>.
    /// Zero (the default) means unbounded: lines are never wrapped and keep their natural width,
    /// so existing scenes render exactly as before.
    /// </summary>
    [SuppressResourceClassGeneration]
    [Display(Name = nameof(GraphicsStrings.TextBlock_MaxWidth), ResourceType = typeof(GraphicsStrings))]
    [Range(0, float.MaxValue)]
    public IExpressionProperty<float> MaxWidth { get; } = Property.CreateAnimatable<float>(0);

    /// <summary>
    /// Maximum total height in pixels, used only by <see cref="AutoFit"/> shrink-to-fit.
    /// Zero (the default) means unbounded.
    /// </summary>
    [SuppressResourceClassGeneration]
    [Display(Name = nameof(GraphicsStrings.TextBlock_MaxHeight), ResourceType = typeof(GraphicsStrings))]
    [Range(0, float.MaxValue)]
    public IExpressionProperty<float> MaxHeight { get; } = Property.CreateAnimatable<float>(0);

    /// <summary>
    /// Maximum number of laid-out lines, used only by <see cref="AutoFit"/> shrink-to-fit.
    /// Zero (the default) means unbounded.
    /// </summary>
    [SuppressResourceClassGeneration]
    [Display(Name = nameof(GraphicsStrings.TextBlock_MaxLines), ResourceType = typeof(GraphicsStrings))]
    [Range(0, int.MaxValue)]
    public IExpressionProperty<int> MaxLines { get; } = Property.CreateAnimatable<int>(0);

    /// <summary>
    /// How lines longer than <see cref="MaxWidth"/> are broken. <see cref="Media.TextWrapping.NoWrap"/>
    /// (the default) never wraps, so a positive <see cref="MaxWidth"/> alone changes nothing
    /// unless <see cref="AutoFit"/> shrinks the text to fit it.
    /// </summary>
    [SuppressResourceClassGeneration]
    [Display(Name = nameof(GraphicsStrings.TextBlock_TextWrapping), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<Media.TextWrapping> TextWrapping { get; } = Property.CreateExpression(Media.TextWrapping.NoWrap);

    /// <summary>
    /// Scales the effective font size down so the laid-out text fits the positive bounds among
    /// <see cref="MaxWidth"/>, <see cref="MaxHeight"/> and <see cref="MaxLines"/>.
    /// <see cref="Media.TextAutoFit.None"/> (the default) never scales.
    /// </summary>
    [SuppressResourceClassGeneration]
    [Display(Name = nameof(GraphicsStrings.TextBlock_AutoFit), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<Media.TextAutoFit> AutoFit { get; } = Property.CreateExpression(Media.TextAutoFit.None);

    /// <summary>
    /// Line height as a multiplier of each line's natural height (the font's
    /// leading + descent − ascent): <c>1.5</c> puts 150% of the natural spacing between
    /// baselines, <c>0.8</c> tightens lines to 80%. Zero (the default) means auto — the natural
    /// height itself — so existing scenes lay out exactly as before, and <c>1.0</c> is equivalent
    /// to auto for plain lines. In vertical writing the multiplier scales the advance between
    /// columns instead. A ruby annotation's strip is always reserved in full inside its line on
    /// top of the multiplied basis height, so a multiplier below 1 can still make annotations of
    /// neighbouring lines approach each other. Animatable.
    /// </summary>
    [SuppressResourceClassGeneration]
    [Display(Name = nameof(GraphicsStrings.TextBlock_LineHeight), ResourceType = typeof(GraphicsStrings))]
    [Range(0, float.MaxValue)]
    public IExpressionProperty<float> LineHeight { get; } = Property.CreateAnimatable<float>(0);

    [SuppressResourceClassGeneration]
    [Display(Name = nameof(GraphicsStrings.TextBlock_Spacing), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<float> Spacing { get; } = Property.CreateAnimatable<float>(0);

    [Display(Name = nameof(GraphicsStrings.TextBlock_TextAlignment), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<TextAlignment> TextAlignment { get; } = Property.CreateAnimatable(Media.TextAlignment.Start);

    [Display(Name = nameof(GraphicsStrings.TextBlock_WritingMode), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<WritingMode> WritingMode { get; } = Property.CreateExpression(Media.WritingMode.HorizontalTb);

    [Display(Name = nameof(GraphicsStrings.TextBlock_SplitByCharacters), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<bool> SplitByCharacters { get; } = Property.CreateAnimatable<bool>(false);

    /// <summary>
    /// The text to draw, with rich-text tags such as <c>&lt;b&gt;</c>, <c>&lt;size=48&gt;</c> and
    /// furigana <c>&lt;ruby=ふりがな&gt;漢字&lt;/ruby&gt;</c>: the annotation renders centered above
    /// (horizontal) or to the right of (vertical) its basis text at half the basis size. Quotes
    /// around the annotation (<c>&lt;ruby="ふりがな"&gt;</c>) are optional, and a malformed or
    /// unclosed ruby tag degrades to plain basis text instead of failing.
    /// </summary>
    [SuppressResourceClassGeneration]
    [Display(Name = nameof(GraphicsStrings.TextBlock_Text), ResourceType = typeof(GraphicsStrings))]
    [DataType(DataType.MultilineText)]
    public IExpressionProperty<string?> Text { get; } = Property.CreateExpression<string?>(string.Empty);

    [SuppressResourceClassGeneration]
    [Display(Name = nameof(GraphicsStrings.Stroke), GroupName = nameof(GraphicsStrings.Stroke), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<Pen?> Pen { get; } = Property.CreateExpression<Pen?>();

    [Display(Name = nameof(GraphicsStrings.Fill), ResourceType = typeof(GraphicsStrings), GroupName = nameof(GraphicsStrings.Fill))]
    public IExpressionProperty<Brush?> Fill { get; } = Property.CreateExpression<Brush?>();

    private static void DrawVertical(GraphicsContext2D context, Resource resource, bool strokesBelowFill)
    {
        VerticalTextLayout layout = resource.GetVerticalLayout();
        float right = layout.Size.Width;
        foreach (var column in layout.Columns)
        {
            float center = right - column.Width / 2;
            float top = GetLineOffset(resource.TextAlignment, layout.Size.Height, column.Height);
            foreach (var run in column.Runs)
            {
                FormattedText text = run.Text;
                if (!TrySelectPaint(strokesBelowFill, text.Brush ?? resource.Fill, text.Pen ?? resource.Pen,
                        out Brush.Resource? fill, out Pen.Resource? pen))
                {
                    continue;
                }

                using (context.PushTransform(VerticalTextLayout.GetTransform(run, center, top)))
                {
                    context.DrawText(text, fill, pen);
                }

                // The ruby strip is reserved to the right of the basis strip (see
                // VerticalTextLayout); the annotation is centred along its basis run there.
                if (text.GetRubyText() is { } ruby)
                {
                    float baseAlong = run.Sideways ? text.Bounds.Width : text.Bounds.Height;
                    float rubyAlong = run.Sideways ? ruby.Bounds.Width : ruby.Bounds.Height;
                    var rubyRun = new VerticalTextLayout.Run(ruby,
                        run.Offset + MathF.Max(0, (baseAlong - rubyAlong) / 2), column.BaseWidth / 2);
                    using var transform = context.PushTransform(VerticalTextLayout.GetTransform(rubyRun, center, top));
                    context.DrawText(ruby, fill, pen);
                }
            }
            right -= column.Width;
        }
    }

    private static void DrawGrouped(GraphicsContext2D context, Resource resource, float width, bool strokesBelowFill)
    {
        var elements = resource.GetTextElements();
        using (context.Push())
        {
            float prevBottom = 0;
            foreach (Span<FormattedText> line in elements.Lines)
            {
                Size lineBounds = MeasureLine(line, resource.LineHeight);
                float ascent = MinAscent(line);
                float rubyExtra = GetLineRubyExtra(line);
                float x = GetLineOffset(resource.TextAlignment, width, lineBounds.Width);

                using (context.PushTransform(Matrix.CreateTranslation(x, prevBottom + rubyExtra - ascent)))
                {
                    float prevRight = 0;
                    foreach (FormattedText item in line)
                    {
                        if (item.Text.Length > 0)
                        {
                            float elementWidth = item.Bounds.Width;
                            float segmentWidth = GetSegmentWidth(item);
                            // A wider annotation widens the segment; the basis stays centred in it.
                            float baseShift = (segmentWidth - elementWidth) / 2;

                            if (TrySelectPaint(strokesBelowFill, item.Brush ?? resource.Fill, item.Pen ?? resource.Pen,
                                    out Brush.Resource? fill, out Pen.Resource? pen))
                            {
                                using (context.PushTransform(Matrix.CreateTranslation(prevRight + item.Spacing / 2 + baseShift, 0)))
                                {
                                    context.DrawText(item, fill, pen);
                                }

                                if (item.GetRubyText() is { } ruby)
                                {
                                    float rubyX = prevRight + item.Spacing / 2 + (segmentWidth - ruby.Bounds.Width) / 2;
                                    float rubyY = item.Metrics.Ascent - GetRubyGap(item.Size) - ruby.Metrics.Descent;
                                    using (context.PushTransform(Matrix.CreateTranslation(rubyX, rubyY)))
                                    {
                                        context.DrawText(ruby, fill, pen);
                                    }
                                }
                            }

                            prevRight += segmentWidth + item.Spacing;
                        }
                    }
                }

                prevBottom += lineBounds.Height;
            }
        }
    }

    private static void DrawSplit(GraphicsContext2D context, Resource resource, bool strokesBelowFill,
        TextPartLayout parts, long occurrence)
    {
        foreach (TextPartLayout.Run run in parts.Runs)
        {
            FormattedText text = run.Text;
            if (!TrySelectPaint(strokesBelowFill, text.Brush ?? resource.Fill, text.Pen ?? resource.Pen,
                    out Brush.Resource? fill, out Pen.Resource? pen))
            {
                continue;
            }

            using (context.PushTransform(run.Transform))
            {
                ReadOnlySpan<Geometry.Resource> geometries = text.ToGeometries();
                for (int i = 0; i < geometries.Length; i++)
                {
                    DrawSplitGlyph(context, text, geometries[i], i, fill, pen, parts.CreateTag(occurrence, run.Glyphs[i]));
                }
            }

            // The annotation is not a split character itself; it is drawn whole at the absolute
            // transform the layout reserved for it, in the same paint pass as its basis run.
            if (run.RubyTransform is { } rubyTransform && text.GetRubyText() is { } ruby)
            {
                using var rubyTransformScope = context.PushTransform(rubyTransform);
                context.DrawText(ruby, fill, pen);
            }
        }
    }

    private static void DrawSplitGlyph(GraphicsContext2D context, FormattedText text, Geometry.Resource geometry,
        int index, Brush.Resource? fill, Pen.Resource? pen, TextPartTag tag)
    {
        if (text.GetNonOutlineGlyph(index) is { } glyph)
            context.DrawText(glyph, fill, pen, tag);
        else
            context.DrawGeometry(geometry, fill, pen, tag);
    }

    private static bool IsStrokeBelowFill(Pen.Resource? pen)
    {
        return pen != null && PenHelper.DrawsBeneathFill(pen);
    }

    // The pass that draws the strokes placed below the fill paints only those strokes; the other pass paints every
    // fill and the strokes placed above it. Returns false when the run has nothing to paint in this pass.
    private static bool TrySelectPaint(
        bool strokesBelowFill,
        Brush.Resource? fill,
        Pen.Resource? pen,
        out Brush.Resource? passFill,
        out Pen.Resource? passPen)
    {
        bool below = IsStrokeBelowFill(pen);
        passFill = strokesBelowFill ? null : fill;
        passPen = strokesBelowFill == below ? pen : null;
        return !strokesBelowFill || below;
    }

    internal static float GetLineOffset(TextAlignment alignment, float width, float lineWidth)
    {
        return alignment switch
        {
            Media.TextAlignment.Center => (width - lineWidth) / 2,
            Media.TextAlignment.End => width - lineWidth,
            _ => 0,
        };
    }

    // A positive LineHeight multiplies the natural line height; 0 (and any non-finite value) is
    // auto, i.e. a multiplier of 1, so default layouts are unchanged. The ruby strip reserved
    // above the basis text is not multiplied: it is the annotation's own height plus a gap.
    internal static float GetLineHeightMultiplier(float lineHeight)
        => lineHeight > 0 && float.IsFinite(lineHeight) ? lineHeight : 1f;

    internal static float GetEffectiveLineHeight(float naturalHeight, float rubyExtra, float lineHeight)
        => naturalHeight * GetLineHeightMultiplier(lineHeight) + rubyExtra;

    internal static float GetRubyGap(float baseSize) => baseSize * 0.1f;

    // The extra height a run's annotation reserves above its basis text: the annotation's natural
    // height at half size plus a small gap below it. Zero for runs without an annotation.
    internal static float GetRubyExtra(FormattedText item)
    {
        if (item.GetRubyText() is not { } ruby)
            return 0;

        FontMetrics metrics = ruby.Metrics;
        return metrics.Leading + metrics.Descent - metrics.Ascent + GetRubyGap(item.Size);
    }

    internal static float GetLineRubyExtra(Span<FormattedText> items)
    {
        float extra = 0;
        foreach (FormattedText item in items)
        {
            if (item.Text.Length > 0)
                extra = MathF.Max(extra, GetRubyExtra(item));
        }

        return extra;
    }

    // The width a run reserves in its line: its basis width, widened to the annotation's width
    // when the annotation is wider (the basis then stays centred under it).
    internal static float GetSegmentWidth(FormattedText item)
        => MathF.Max(item.Bounds.Width, item.GetRubyText()?.Bounds.Width ?? 0);

    internal static Size MeasureLine(Span<FormattedText> items) => MeasureLine(items, 0);

    internal static Size MeasureLine(Span<FormattedText> items, float lineHeight)
    {
        float width = 0;
        float height = 0;

        foreach (FormattedText item in items)
        {
            if (item.Text.Length > 0)
            {
                width += GetSegmentWidth(item);
                width += item.Spacing;

                height = MathF.Max(item.Metrics.Leading + item.Metrics.Descent - item.Metrics.Ascent, height);
            }
        }

        return new Size(width, GetEffectiveLineHeight(height, GetLineRubyExtra(items), lineHeight));
    }

    internal static float MinAscent(Span<FormattedText> items)
    {
        float ascent = 0;
        foreach (FormattedText item in items)
        {
            ascent = MathF.Min(item.Metrics.Ascent, ascent);
        }

        return ascent;
    }

    public partial class Resource
    {
        private Pen.Resource? _pen;
        private (Brush.Resource Resource, int Version)? _fillCache;
        private TextElements? _elements;
        private VerticalTextLayout? _verticalLayout;
        private TextPartLayout? _textPartLayout;
        private float _textPartLayoutLineHeight;
        private int _textPartLayoutRevision;
        private long _textPartFontRevision;
        private Dictionary<(SKTypeface Typeface, string Cluster), bool>? _verticalAlternates;
        private bool _isDirty = true;
        private long _fontRevision;
        private FontManager? _fonts;

        internal VerticalTextLayout GetVerticalLayout()
        {
            ObjectDisposedException.ThrowIf(IsDisposed, this);
            return _verticalLayout ??= new VerticalTextLayout(GetTextElements(), _verticalAlternates ??= [], LineHeight);
        }

        internal TextPartLayout GetTextPartLayout()
        {
            ObjectDisposedException.ThrowIf(IsDisposed, this);
            long fontRevision = _fonts?.Revision ?? 0;
            // FormattedText can reshape on a font revision before the drawable reconciles again.
            if (_textPartLayout is { } layout && layout.WritingMode == WritingMode
                && layout.Positions.Alignment == TextAlignment && _textPartFontRevision == fontRevision
                && _textPartLayoutLineHeight.Equals(LineHeight))
                return layout;

            VerticalTextLayout? vertical = WritingMode == Media.WritingMode.VerticalRl ? GetVerticalLayout() : null;
            float width = vertical is null && TextAlignment != Media.TextAlignment.Start
                ? MeasureCore(Graphics.Size.Infinity).Width
                : 0;
            layout = TextPartLayout.Create(
                GetTextElements(), vertical, WritingMode, TextAlignment, width, ++_textPartLayoutRevision, LineHeight);
            _textPartLayoutLineHeight = LineHeight;
            _textPartFontRevision = fontRevision;
            return _textPartLayout = layout;
        }

        public FontStyle FontStyle { get; private set; }

        public FontFamily? FontFamily { get; private set; }

        public FontWeight FontWeight { get; private set; }

        public bool TabularNumbers { get; private set; }

        public string? FontFeatures { get; private set; }

        public string? FontVariationSettings { get; private set; }

        public float FontWeightValue { get; private set; }

        public float FontWidthValue { get; private set; }

        public float MaxWidth { get; private set; }

        public float MaxHeight { get; private set; }

        public int MaxLines { get; private set; }

        public Media.TextWrapping TextWrapping { get; private set; }

        public Media.TextAutoFit AutoFit { get; private set; }

        public float LineHeight { get; private set; }

        // The scale applied by AutoFit to the most recent layout; 1 when no fitting ran. The
        // laid-out runs already carry the scaled sizes, so this only reports the fit result.
        internal float EffectiveScale { get; private set; } = 1f;

        public string? Text { get; private set; }

        public float Size { get; private set; }

        public float Spacing { get; private set; }

        public Pen.Resource? Pen => _pen;

        protected override Size MeasureCore(Size availableSize)
        {
            if (WritingMode == Media.WritingMode.VerticalRl)
                return GetVerticalLayout().Size;
            float width = 0;
            float height = 0;
            var elements = GetTextElements();

            foreach (Span<FormattedText> line in elements.Lines)
            {
                Size bounds = MeasureLine(line, LineHeight);
                width = MathF.Max(bounds.Width, width);
                height += bounds.Height;
            }

            return new Size(width, height);
        }

        protected override void OnDraw(GraphicsContext2D context)
        {
            TextPartLayout? parts = SplitByCharacters ? GetTextPartLayout() : null;
            long occurrence = parts is null ? 0 : context.GetTextPartOccurrence();
            // A stroke placed below the fill goes below every fill in the block, not only its own, so all those
            // strokes are drawn in a pass of their own before any fill.
            if (HasStrokeBelowFill())
                DrawText(context, strokesBelowFill: true, parts, occurrence);

            DrawText(context, strokesBelowFill: false, parts, occurrence);
        }

        private void DrawText(GraphicsContext2D context, bool strokesBelowFill, TextPartLayout? parts, long occurrence)
        {
            if (parts is not null)
            {
                DrawSplit(context, this, strokesBelowFill, parts, occurrence);
            }
            else if (WritingMode == Media.WritingMode.VerticalRl)
            {
                DrawVertical(context, this, strokesBelowFill);
            }
            else
            {
                float width = TextAlignment == Media.TextAlignment.Start ? 0 : MeasureCore(context.Size).Width;
                DrawGrouped(context, this, width, strokesBelowFill);
            }
        }

        private bool HasStrokeBelowFill()
        {
            foreach (TextElement element in GetTextElements())
            {
                if (IsStrokeBelowFill(element.Pen ?? Pen))
                    return true;
            }

            return false;
        }

        public TextElements GetTextElements()
        {
            ObjectDisposedException.ThrowIf(IsDisposed, this);
            if (_elements == null)
            {
                FontManager fonts = _fonts ?? throw new InvalidOperationException("Text layout requires CompositionContext.Fonts.");
                if (string.IsNullOrEmpty(Text))
                {
                    EffectiveScale = 1f;
                    _elements = new TextElements(fonts, []);
                }
                else
                {
                    var tokenizer = new FormattedTextTokenizer(Text);
                    tokenizer.Tokenize();
                    var options = new FormattedTextInfo(
                        Typeface: new Typeface(FontFamily ?? fonts.DefaultTypeface.FontFamily, FontStyle, FontWeight),
                        Size: Size,
                        Brush: Fill,
                        Space: Spacing,
                        Pen: Pen,
                        FontFeatures: OpenTypeFeatureSettings.WithTabularNumbers(FontFeatures, TabularNumbers),
                        FontVariationSettings: FontVariationSettings,
                        FontWeightValue: FontWeightValue,
                        FontWidthValue: FontWidthValue);

                    var builder = new TextElementsBuilder(fonts, options);
                    builder.AppendTokens(CollectionsMarshal.AsSpan(tokenizer.Result));
                    TextElement[] rawElements = builder.Items.ToArray();
                    // Wrapping turns into explicit breaks in the elements so every layout path
                    // (measure, grouped draw, vertical, split-by-characters) sees the same lines.
                    bool wrapOrFit = (MaxWidth > 0 && TextWrapping != Media.TextWrapping.NoWrap)
                        || (AutoFit == Media.TextAutoFit.ShrinkToFit
                            && (MaxWidth > 0 || MaxHeight > 0 || MaxLines > 0));
                    if (wrapOrFit)
                    {
                        TextWrapLayout.LayoutResult layout = TextWrapLayout.WrapAndFit(
                            fonts, rawElements, MaxWidth, MaxHeight, MaxLines, TextWrapping, AutoFit, LineHeight);
                        EffectiveScale = layout.Scale;
                        rawElements = layout.Elements;
                    }
                    else
                    {
                        EffectiveScale = 1f;
                    }

                    _elements = new TextElements(fonts, rawElements);
                }
            }

            return _elements;
        }

        partial void PostDispose(bool disposing)
        {
            _textPartLayout = null;
            _pen?.Dispose();
            _verticalLayout?.Dispose();
            _verticalLayout = null;
            _verticalAlternates = null;
            _elements?.Dispose();
            _elements = null;
        }

        partial void PreReconcile(TextBlock obj, CompositionContext context)
        {
            FontManager? fonts = context.Fonts;
            long revision = fonts?.Revision ?? 0;
            if (!ReferenceEquals(_fonts, fonts) || _fontRevision != revision)
            {
                _fonts = fonts;
                _fontRevision = revision;
                _isDirty = true;
            }
            var fontStyle = context.Get(obj.FontStyle);
            if (FontStyle != fontStyle)
            {
                FontStyle = fontStyle;
                _isDirty = true;
            }

            var fontFamily = context.Get(obj.FontFamily);
            if (!Equals(FontFamily, fontFamily))
            {
                FontFamily = fontFamily;
                _isDirty = true;
            }

            var fontWeight = context.Get(obj.FontWeight);
            if (FontWeight != fontWeight)
            {
                FontWeight = fontWeight;
                _isDirty = true;
            }

            var tabularNumbers = context.Get(obj.TabularNumbers);
            if (TabularNumbers != tabularNumbers)
            {
                TabularNumbers = tabularNumbers;
                _isDirty = true;
            }

            var fontFeatures = context.Get(obj.FontFeatures);
            if (FontFeatures != fontFeatures)
            {
                FontFeatures = fontFeatures;
                _isDirty = true;
            }

            var fontVariationSettings = context.Get(obj.FontVariationSettings);
            if (FontVariationSettings != fontVariationSettings)
            {
                FontVariationSettings = fontVariationSettings;
                _isDirty = true;
            }

            var fontWeightValue = context.Get(obj.FontWeightValue);
            if (!FontWeightValue.Equals(fontWeightValue))
            {
                FontWeightValue = fontWeightValue;
                _isDirty = true;
            }

            var fontWidthValue = context.Get(obj.FontWidthValue);
            if (!FontWidthValue.Equals(fontWidthValue))
            {
                FontWidthValue = fontWidthValue;
                _isDirty = true;
            }

            var maxWidth = context.Get(obj.MaxWidth);
            if (!MaxWidth.Equals(maxWidth))
            {
                MaxWidth = maxWidth;
                _isDirty = true;
            }

            var maxHeight = context.Get(obj.MaxHeight);
            if (!MaxHeight.Equals(maxHeight))
            {
                MaxHeight = maxHeight;
                _isDirty = true;
            }

            var maxLines = context.Get(obj.MaxLines);
            if (MaxLines != maxLines)
            {
                MaxLines = maxLines;
                _isDirty = true;
            }

            var textWrapping = context.Get(obj.TextWrapping);
            if (TextWrapping != textWrapping)
            {
                TextWrapping = textWrapping;
                _isDirty = true;
            }

            var autoFit = context.Get(obj.AutoFit);
            if (AutoFit != autoFit)
            {
                AutoFit = autoFit;
                _isDirty = true;
            }

            var lineHeight = context.Get(obj.LineHeight);
            if (!LineHeight.Equals(lineHeight))
            {
                LineHeight = lineHeight;
                _isDirty = true;
            }

            // Alternates are keyed by typeface and cluster, so only font selection invalidates them; text, size,
            // spacing and paint do not.
            if (_isDirty)
                _verticalAlternates?.Clear();

            var text = context.Get(obj.Text);
            if (Text != text)
            {
                Text = text;
                _isDirty = true;
            }

            var size = context.Get(obj.Size);
            if (Size != size)
            {
                Size = size;
                _isDirty = true;
            }

            var spacing = context.Get(obj.Spacing);
            if (Spacing != spacing)
            {
                Spacing = spacing;
                _isDirty = true;
            }

            var updated = false;
            ResourceReconciler.ReconcileChild(this, context, obj.Pen, ref _pen, ref updated);
            if (updated)
            {
                _isDirty = true;
            }

            _fillCache = Fill.Capture();
        }

        partial void PostReconcile(TextBlock obj, CompositionContext context)
        {
            var fill = Fill.Capture();
            bool fillChanged = fill != _fillCache;
            // The runs paint with the fill resource they were laid out with, so a fill changed in place, such as an
            // animated color, needs only a redraw. A fill replaced by another lays the text out again.
            if (fillChanged && !ReferenceEquals(fill?.Resource, _fillCache?.Resource))
            {
                _isDirty = true;
            }

            if (_isDirty || fillChanged)
            {
                Version++;
            }

            if (_isDirty)
            {
                _textPartLayout = null;
                _verticalLayout?.Dispose();
                _verticalLayout = null;
                _elements?.Dispose();
                _elements = null;
                _isDirty = false;
            }
        }
    }
}

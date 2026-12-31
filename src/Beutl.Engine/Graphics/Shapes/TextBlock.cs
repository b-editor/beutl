using System.ComponentModel.DataAnnotations;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Beutl.Animation;
using Beutl.Composition;
using Beutl.Engine;
using Beutl.Graphics.Rendering;
using Beutl.Language;
using Beutl.Media;
using Beutl.Media.TextFormatting;
using Beutl.Serialization;
using SkiaSharp;

namespace Beutl.Graphics.Shapes;

[Display(Name = nameof(GraphicsStrings.TextBlock), ResourceType = typeof(GraphicsStrings))]
[SettingKind(SettingKind.Text)]
public partial class TextBlock : Drawable
{
    // The space between letters in pixels, which preview.24 and earlier wrote.
    private const string FormerSpacingName = "Spacing";

    public TextBlock()
    {
        ScanProperties<TextBlock>();
        ReorderProperties(Text, FontFamily, FontWeight, Size, FontStyle, LetterSpacing, LineSpacing, TextAlignment);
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
    public IExpressionProperty<FontWeight> FontWeight { get; } = Property.CreateAnimatable(Media.FontWeight.Regular);

    /// <summary>
    /// Gets the space between letters, as a percentage of their size.
    /// </summary>
    [SuppressResourceClassGeneration]
    [Display(Name = nameof(GraphicsStrings.TextBlock_LetterSpacing), Description = nameof(GraphicsStrings.TextBlock_LetterSpacing_Description), ResourceType = typeof(GraphicsStrings))]
    [Unit(PropertyUnit.Percent)]
    [FormerPersistedName(FormerSpacingName)]
    public IExpressionProperty<float> LetterSpacing { get; } = Property.CreateAnimatable<float>(0);

    /// <summary>
    /// Gets the distance from line to line, as a percentage of the one that the lines need. It is the distance of the columns in
    /// vertical text, and changes nothing about a single line.
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.TextBlock_LineSpacing), Description = nameof(GraphicsStrings.TextBlock_LineSpacing_Description), ResourceType = typeof(GraphicsStrings))]
    [Unit(PropertyUnit.Percent)]
    [Range(0, float.MaxValue)]
    public IExpressionProperty<float> LineSpacing { get; } = Property.CreateAnimatable<float>(100);

    [Display(Name = nameof(GraphicsStrings.TextBlock_TextAlignment), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<TextAlignment> TextAlignment { get; } = Property.CreateAnimatable(Media.TextAlignment.Start);

    [Display(Name = nameof(GraphicsStrings.TextBlock_WritingMode), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<WritingMode> WritingMode { get; } = Property.CreateExpression(Media.WritingMode.HorizontalTb);

    [Display(Name = nameof(GraphicsStrings.TextBlock_SplitByCharacters), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<bool> SplitByCharacters { get; } = Property.CreateAnimatable<bool>(false);

    /// <summary>
    /// Gets how the text is kept within a box. The length of its lines is <see cref="BoxWidth"/>, or <see cref="BoxHeight"/> in
    /// vertical text, and the text block is as long in that direction.
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.TextBlock_Wrapping), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<TextWrapping> Wrapping { get; } = Property.CreateExpression(TextWrapping.None);

    /// <summary>
    /// Gets the width of the box, which <see cref="Wrapping"/> uses.
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.Width), ResourceType = typeof(GraphicsStrings))]
    [Range(1, float.MaxValue)]
    public IExpressionProperty<float> BoxWidth { get; } = Property.CreateAnimatable<float>(1728);

    /// <summary>
    /// Gets the height of the box, which <see cref="Wrapping"/> uses when it shrinks the text to the box and for vertical text.
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.Height), ResourceType = typeof(GraphicsStrings))]
    [Range(1, float.MaxValue)]
    public IExpressionProperty<float> BoxHeight { get; } = Property.CreateAnimatable<float>(972);

    /// <summary>
    /// Gets the number of lines that <see cref="TextWrapping.ShrinkToLines"/> allows. A text with more line breaks keeps them.
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.TextBlock_MaxLines), ResourceType = typeof(GraphicsStrings))]
    [Range(1, int.MaxValue)]
    public IExpressionProperty<int> MaxLines { get; } = Property.CreateExpression(2);

    /// <summary>
    /// Gets the places on the axes of a variable font, other than the weight, which follows <see cref="FontWeight"/>. An axis
    /// that is not listed stays where the font has it, and one that the font lacks changes nothing.
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.TextBlock_FontVariations), ResourceType = typeof(GraphicsStrings))]
    [SettingKind(SettingKind.Text)]
    public IListProperty<FontVariation> FontVariations { get; } = Property.CreateList<FontVariation>();

    /// <summary>
    /// Gets the OpenType features of the text, such as figures of one width for a counter.
    /// </summary>
    [SuppressResourceClassGeneration]
    [Display(Name = nameof(GraphicsStrings.TextBlock_FontFeatures), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<FontFeatures> FontFeatures { get; } = Property.CreateExpression(Media.FontFeatures.Empty);

    [SuppressResourceClassGeneration]
    [Display(Name = nameof(GraphicsStrings.TextBlock_Text), ResourceType = typeof(GraphicsStrings))]
    [DataType(DataType.MultilineText)]
    public IExpressionProperty<string?> Text { get; } = Property.CreateExpression<string?>(string.Empty);

    [SuppressResourceClassGeneration]
    [Display(Name = nameof(GraphicsStrings.Stroke), GroupName = nameof(GraphicsStrings.Stroke), ResourceType = typeof(GraphicsStrings))]
    [SettingKind(SettingKind.Text)]
    public IExpressionProperty<Pen?> Pen { get; } = Property.CreateExpression<Pen?>();

    [Display(Name = nameof(GraphicsStrings.Fill), ResourceType = typeof(GraphicsStrings), GroupName = nameof(GraphicsStrings.Fill))]
    [SettingKind(SettingKind.Text)]
    public IExpressionProperty<Brush?> Fill { get; } = Property.CreateExpression<Brush?>();

    public override void Deserialize(ICoreSerializationContext context)
    {
        base.Deserialize(context);

        if (!context.Contains(nameof(LetterSpacing)) && context.Contains(FormerSpacingName))
            LetterSpacing.Value = ToPercentOfSize(LetterSpacing.Value);

        if (context is IJsonSerializationContext json
            && json.GetNode("Animations") is JsonObject animations
            && !animations.ContainsKey(nameof(LetterSpacing)) && animations.ContainsKey(FormerSpacingName)
            && LetterSpacing.GetKeyFrameAnimation() is { } animation)
        {
            foreach (KeyFrame<float> keyFrame in animation.KeyFrames.OfType<KeyFrame<float>>())
                keyFrame.Value.Value = ToPercentOfSize(keyFrame.Value.Value);
        }

        // Letters that change their size as well had the same space at each size, which one percentage cannot give. It is right for
        // the size that they stay at after they came in.
        float ToPercentOfSize(float pixels)
        {
            float size = Size.GetKeyFrameAnimation()?.KeyFrames.OfType<KeyFrame<float>>()
                .LastOrDefault(keyFrame => keyFrame.Value.Value > 0)?.Value.Value ?? Size.Value;
            return size > 0 ? pixels * 100 / size : 0;
        }
    }

    private static void DrawWhole(GraphicsContext2D context, Resource resource, TextLineLayout layout, float lineLength, bool strokesBelowFill)
    {
        foreach (TextLineLayout.Line line in layout.Lines)
        {
            float start = GetLineOffset(resource.TextAlignment, lineLength, line.Length);
            foreach (TextLineLayout.Run run in line.Runs)
            {
                FormattedText text = run.Text;
                if (!TrySelectPaint(strokesBelowFill, text.Brush ?? resource.Fill, text.Pen ?? resource.Pen,
                        out Brush.Resource? fill, out Pen.Resource? pen))
                {
                    continue;
                }

                using var transform = context.PushTransform(layout.GetTransform(line, run, start));
                context.DrawText(text, fill, pen);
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

            using var transform = context.PushTransform(run.Transform);
            ReadOnlySpan<Geometry.Resource> geometries = text.ToGeometries();
            for (int i = 0; i < geometries.Length; i++)
            {
                DrawSplitGlyph(context, text, geometries[i], i, fill, pen, parts.CreateTag(occurrence, run.Glyphs[i]));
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

    public partial class Resource
    {
        private Pen.Resource? _pen;
        private (Brush.Resource Resource, int Version)? _fillCache;
        private TextElements? _elements;
        private TextElement[]? _sourceElements;
        private TextFlow? _flow;
        private TextFlow.Layout? _flowLayout;
        // What _elements was laid out for, or null if the text is not kept in a box.
        private TextLimits? _limits;
        private bool _laidOutVertically;
        private TextLineLayout? _layout;
        private long _layoutFontRevision;
        private TextPartLayout? _textPartLayout;
        private int _textPartLayoutRevision;
        private TextLineLayout? _textPartLines;
        private float _textPartSpacing;
        private Dictionary<(SKTypeface Typeface, string Cluster), bool>? _verticalAlternates;
        private bool _isDirty = true;
        private long _fontRevision;
        private FontManager? _fonts;
        private FontAxisValues _axes = FontAxisValues.Empty;

        internal TextLineLayout GetLayout()
        {
            TextElements elements = GetTextElements();
            // FormattedText can reshape on a font revision before the drawable reconciles again.
            long fontRevision = _fonts?.Revision ?? 0;
            if (_layout?.WritingMode != WritingMode || _layoutFontRevision != fontRevision)
            {
                _layout?.Dispose();
                _layout = null;
                _layout = new TextLineLayout(elements, WritingMode, _verticalAlternates ??= []);
                _layoutFontRevision = fontRevision;
            }

            _layout.Place(LineDistance);
            return _layout;
        }

        internal TextPartLayout GetTextPartLayout()
        {
            TextLineLayout lines = GetLayout();
            if (_textPartLayout is { } layout && _textPartLines == lines && _textPartSpacing == LineDistance
                && layout.Positions.Alignment == TextAlignment)
            {
                return layout;
            }

            (_textPartLines, _textPartSpacing) = (lines, LineDistance);
            return _textPartLayout = TextPartLayout.Create(
                lines, TextAlignment, _limits?.LineLength ?? lines.Length, ++_textPartLayoutRevision);
        }

        // An expression can give a value that is not a number.
        private float LineDistance => float.IsFinite(LineSpacing) ? MathF.Max(LineSpacing, 0) / 100 : 1;

        public FontStyle FontStyle { get; private set; }

        public FontFamily? FontFamily { get; private set; }

        public FontWeight FontWeight { get; private set; }

        public FontFeatures FontFeatures { get; private set; } = FontFeatures.Empty;

        public string? Text { get; private set; }

        public float Size { get; private set; }

        public float LetterSpacing { get; private set; }

        public Pen.Resource? Pen => _pen;

        protected override Size MeasureCore(Size availableSize)
        {
            Size size = GetLayout().Size;
            if (_limits is not { } box) return size;

            return WritingMode == Media.WritingMode.VerticalRl ? size.WithHeight(box.LineLength) : size.WithWidth(box.LineLength);
        }

        // How long the lines can be, or null for a text that is not wrapped.
        internal float? LineLength => CreateLimits()?.LineLength;

        // How much smaller than their own size the letters are drawn, to keep the text in its box.
        internal float ShrinkScale
        {
            get
            {
                GetTextElements();
                return _flowLayout?.Scale ?? 1;
            }
        }

        // The length of the longest line. Text that may not be split can be longer than LineLength.
        internal float MeasureLongestLine() => GetLayout().Length;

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
            else
            {
                TextLineLayout layout = GetLayout();
                DrawWhole(context, this, layout, _limits?.LineLength ?? layout.Length, strokesBelowFill);
            }
        }

        // A tag can give letters a fill or a stroke that is not the text's own.
        internal override bool IsHitByBox => true;

        internal override (Rect Box, Matrix Transform)? FindBrushBox(bool ofStroke)
        {
            foreach (TextPartLayout.Run run in GetTextPartLayout().Runs)
            {
                if (run.IsReading || (ofStroke ? !ReferenceEquals(run.Text.Pen, Pen) : run.Text.Brush is { } brush && !ReferenceEquals(brush, Fill)))
                    continue;
                if (!SplitByCharacters)
                {
                    // Spaces before the first letter have no box.
                    if (run.Text.ActualBounds is { Width: > 0, Height: > 0 } letters) return (letters, run.Transform);
                    continue;
                }

                foreach (Geometry.Resource letter in run.Text.ToGeometries())
                {
                    if (letter.Bounds is { Width: > 0, Height: > 0 } box) return (box, run.Transform);
                }
            }

            return null;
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

        /// <summary>
        /// Gets the text as it is drawn. A text that is kept in a box has a line break at the end of each line, and the size
        /// that it has shrunk to.
        /// </summary>
        public TextElements GetTextElements()
        {
            ObjectDisposedException.ThrowIf(IsDisposed, this);
            TextLimits? limits = CreateLimits();
            bool vertical = WritingMode == Media.WritingMode.VerticalRl;
            if (_elements is not null && _limits == limits && (limits is null || _laidOutVertically == vertical))
                return _elements;

            FontManager fonts = _fonts ?? throw new InvalidOperationException("Text layout requires CompositionContext.Fonts.");
            _sourceElements ??= CreateSourceElements(fonts);
            TextFlow.Layout? layout = null;
            if (limits is { } box && _sourceElements.Length > 0)
            {
                if (_flow is null || _laidOutVertically != vertical)
                    _flow = TextFlow.Create(fonts, _sourceElements, vertical, _verticalAlternates ??= []);
                layout = _flow.Lay(box);
            }
            else
            {
                // The direction can change before the text is wrapped again.
                _flow = null;
            }

            bool sameLines = _elements is not null && layout is not null && _flowLayout is not null
                && _laidOutVertically == vertical && layout.Matches(_flowLayout);
            (_limits, _laidOutVertically, _flowLayout) = (limits, vertical, layout);
            // The alignment follows the length of the lines, also where they stay the same.
            _textPartLayout = null;
            if (sameLines) return _elements!;

            DisposeLayout();
            return _elements = new TextElements(fonts, layout is null ? _sourceElements : _flow!.CreateElements(layout));
        }

        private void DisposeLayout()
        {
            _textPartLayout = null;
            _layout?.Dispose();
            _layout = null;
            _elements?.Dispose();
            _elements = null;
        }

        private TextLimits? CreateLimits()
        {
            if (Wrapping == TextWrapping.None) return null;

            (float length, float extent) = WritingMode == Media.WritingMode.VerticalRl ? (BoxHeight, BoxWidth) : (BoxWidth, BoxHeight);
            if (float.IsNaN(length)) return null;

            bool isBox = Wrapping == TextWrapping.ShrinkToBox && !float.IsNaN(extent);
            return new TextLimits(
                MathF.Max(length, 1),
                isBox ? MathF.Max(extent, 1) : float.PositiveInfinity,
                isBox ? LineDistance : 1,
                Wrapping == TextWrapping.ShrinkToLines ? Math.Max(MaxLines, 1) : int.MaxValue,
                Wrapping != TextWrapping.Wrap);
        }

        // Where the characters of the text are drawn, without its tags. For the render thread.
        internal TextCharacterMap CreateCharacterMap()
        {
            TextPartLayout parts = GetTextPartLayout();
            TextElements elements = GetTextElements();
            FontManager fonts = _fonts!;
            TextElement[] source = _sourceElements ?? [];
            TextElement end = elements is [.., var last] ? last : CreateBuilder(fonts).Create(string.Empty);
            using FormattedText font = end.CreateFormattedText(fonts, 0, 0);
            FontExtent extent = FontExtent.Of(font.Metrics);
            return TextCharacterMap.Create(
                parts, elements, source,
                _flowLayout is { } layout ? _flow!.MapToSource(layout) : null, font,
                GetLayout().GetNextPosition(new LineExtent(-extent.Ascent, extent.Height, 0)), MeasureCore(Graphics.Size.Infinity));
        }

        private TextElementsBuilder CreateBuilder(FontManager fonts)
            => new(fonts, new FormattedTextInfo(
                Typeface: new Typeface(FontFamily ?? fonts.DefaultTypeface.FontFamily, FontStyle, FontWeight),
                Size: Size,
                Brush: Fill,
                Space: 0,
                Pen: Pen)
            {
                LetterSpacing = LetterSpacing,
                Axes = _axes,
                Features = FontFeatures,
            });

        private TextElement[] CreateSourceElements(FontManager fonts)
        {
            if (string.IsNullOrEmpty(Text)) return [];

            var tokenizer = new FormattedTextTokenizer(Text);
            tokenizer.Tokenize();
            TextElementsBuilder builder = CreateBuilder(fonts);
            builder.AppendTokens(CollectionsMarshal.AsSpan(tokenizer.Result));
            return builder.Items.ToArray();
        }

        private FontAxisValues CollectAxes()
            => FontVariations.Count == 0
                ? FontAxisValues.Empty
                : new FontAxisValues(FontVariations
                    .Where(item => item.IsEnabled && OpenTypeTag.IsValid(item.Axis) && float.IsFinite(item.Value))
                    .Select(item => new FontAxisValue(item.Axis, item.Value)));

        partial void PostDispose(bool disposing)
        {
            _pen?.Dispose();
            DisposeLayout();
            _verticalAlternates = null;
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

            // Alternates are keyed by typeface and cluster, so only font selection invalidates them; text, size,
            // spacing and paint do not.
            if (_isDirty)
                _verticalAlternates?.Clear();

            // An expression can give null.
            FontFeatures features = context.Get(obj.FontFeatures) ?? FontFeatures.Empty;
            if (!FontFeatures.Equals(features))
            {
                FontFeatures = features;
                _isDirty = true;
            }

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

            var letterSpacing = context.Get(obj.LetterSpacing);
            if (LetterSpacing != letterSpacing)
            {
                LetterSpacing = letterSpacing;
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
            FontAxisValues axes = CollectAxes();
            if (!_axes.Equals(axes))
            {
                _axes = axes;
                _verticalAlternates?.Clear();
                _isDirty = true;
            }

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
                DisposeLayout();
                _sourceElements = null;
                _flow = null;
                _isDirty = false;
            }
        }
    }
}

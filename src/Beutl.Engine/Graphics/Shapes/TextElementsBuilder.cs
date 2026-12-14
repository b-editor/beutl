using System.Runtime.InteropServices;
using Beutl.Media;
using Beutl.Media.TextFormatting;
using static Beutl.Media.TextFormatting.FormattedTextParser;
using static Beutl.Media.TextFormatting.FormattedTextTokenizer;

namespace Beutl.Graphics.Shapes;

public class TextElementsBuilder(FontManager fonts, FormattedTextInfo initialOptions)
{
    private readonly List<TextElement> _elements = [];
    private readonly Stack<FontFamily> _fontFamily = [];
    private readonly Stack<FontWeight> _fontWeight = [];
    private readonly Stack<FontStyle> _fontStyle = [];
    private readonly Stack<float> _size = [];
    private readonly Stack<Brush.Resource?> _brush = [];
    private readonly Stack<Pen.Resource?> _pen = [];
    private readonly Stack<float> _spacing = [];
    private FontFamily _curFontFamily = initialOptions.Typeface.FontFamily;
    private FontWeight _curFontWeight = initialOptions.Typeface.Weight;
    private FontStyle _curFontStyle = initialOptions.Typeface.Style;
    private float _curSize = initialOptions.Size;
    private Brush.Resource? _curBrush = initialOptions.Brush;
    private Pen.Resource? _curPen = initialOptions.Pen;
    private float _curSpacing = initialOptions.Space;
    private string? _curFontFeatures = initialOptions.FontFeatures;
    private string? _curFontVariationSettings = initialOptions.FontVariationSettings;
    private float _curFontWeightValue = initialOptions.FontWeightValue;
    private float _curFontWidthValue = initialOptions.FontWidthValue;
    private bool _singleLine;
    private string? _rubyAnnotation;
    private List<(string Text, StyleState Style)>? _rubyChunks;

    public ReadOnlySpan<TextElement> Items => CollectionsMarshal.AsSpan(_elements);

    public void PushFontFamily(FontFamily? font)
    {
        if (font != null)
        {
            _fontFamily.Push(_curFontFamily);
            _curFontFamily = font;
        }
    }

    public void PushFontWeight(FontWeight weight)
    {
        _fontWeight.Push(_curFontWeight);
        _curFontWeight = weight;
    }

    public void PushFontStyle(FontStyle style)
    {
        _fontStyle.Push(_curFontStyle);
        _curFontStyle = style;
    }

    public void PushSize(float size)
    {
        _size.Push(_curSize);
        _curSize = size;
    }

    public void PushBrush(Brush.Resource brush)
    {
        _brush.Push(_curBrush);
        _curBrush = brush;
    }

    public void PushPen(Pen.Resource pen)
    {
        _pen.Push(_curPen);
        _curPen = pen;
    }

    public void PushSpacing(float value)
    {
        _spacing.Push(_curSpacing);
        _curSpacing = value;
    }

    public void PushSingleLine()
    {
        _singleLine = true;
    }

    public void Pop(Options options)
    {
        switch (options)
        {
            case Options.FontFamily:
                _curFontFamily = _fontFamily.PopOrDefault(initialOptions.Typeface.FontFamily);
                break;
            case Options.FontWeight:
                _curFontWeight = _fontWeight.PopOrDefault(initialOptions.Typeface.Weight);
                break;
            case Options.FontStyle:
                _curFontStyle = _fontStyle.PopOrDefault(initialOptions.Typeface.Style);
                break;
            case Options.Size:
                _curSize = _size.PopOrDefault(initialOptions.Size);
                break;
            case Options.Brush:
                _curBrush = _brush.PopOrDefault(initialOptions.Brush);
                break;
            case Options.Pen:
                _curPen = _pen.PopOrDefault(initialOptions.Pen);
                break;
            case Options.Spacing:
                _curSpacing = _spacing.PopOrDefault(initialOptions.Space);
                break;
            case Options.SingleLine:
                _singleLine = false;
                break;
            default:
                break;
        }
    }

    public void Append(string text)
    {
        _elements.Add(new TextElement()
        {
            Text = text,
            FontFamily = _curFontFamily,
            FontStyle = _curFontStyle,
            FontWeight = _curFontWeight,
            FontFeatures = _curFontFeatures,
            FontVariationSettings = _curFontVariationSettings,
            FontWeightValue = _curFontWeightValue,
            FontWidthValue = _curFontWidthValue,
            Size = _curSize,
            Brush = _curBrush,
            Spacing = _curSpacing,
            IgnoreLineBreaks = _singleLine,
            Pen = _curPen,
        });
    }

    public void AppendTokens(Span<Token> tokens)
    {
        bool noParse = false;

        foreach (Token token in tokens)
        {
            if (!noParse && token.Type == TokenType.TagStart &&
                TryParseTag(token.Text, out TagInfo tag))
            {
                if (tag.TryGetFont(fonts, out FontFamily? font1))
                    PushFontFamily(font1);
                else if (tag.TryGetSize(out float size1))
                    PushSize(size1);
                else if (tag.TryGetColor(out Color color1))
                    PushBrush(color1.ToBrushResource());
                else if (tag.TryGetStroke(out Pen.Resource? pen1))
                    PushPen(pen1);
                else if (tag.TryGetCharSpace(out float space1))
                    PushSpacing(space1);
                else if (tag.TryGetFontStyle(out FontStyle fontStyle1))
                    PushFontStyle(fontStyle1);
                else if (tag.TryGetFontWeight(out FontWeight fontWeight1))
                    PushFontWeight(fontWeight1);
                else if (tag.Type == TagType.Ruby)
                {
                    // A ruby annotation attaches to the basis text that follows, so that text is
                    // buffered (with the style in effect for each chunk) until </ruby> instead of
                    // being appended directly. A nested or empty annotation degrades gracefully:
                    // the buffered basis is flushed plain as it stands.
                    if (tag.TryGetRuby(out string? annotation))
                        BeginRuby(annotation);
                }
                else if (tag.Type == TagType.NoParse)
                    noParse = true;
                else if (tag.Type == TagType.SingleLine)
                    PushSingleLine();

                continue;
            }
            else if (token.Type == TokenType.TagClose)
            {
                TagType closeTagType = GetCloseTagType(token.Text);
                if (!noParse && closeTagType == TagType.Ruby)
                {
                    FlushRuby();
                }
                else if (closeTagType == TagType.NoParse)
                {
                    noParse = false;
                }
                else if (!noParse)
                {
                    Options options = ToOptions(closeTagType);
                    Pop(options);
                }
            }

            if (token.Type == TokenType.Content || noParse)
            {
                AppendContent(token.Text.AsSpan().ToString());
            }
        }

        // An unclosed <ruby> at the end of the text still annotates the buffered basis text.
        FlushRuby();
    }

    private readonly record struct StyleState(
        FontFamily FontFamily,
        FontStyle FontStyle,
        FontWeight FontWeight,
        string? FontFeatures,
        string? FontVariationSettings,
        float FontWeightValue,
        float FontWidthValue,
        float Size,
        Brush.Resource? Brush,
        float Spacing,
        bool IgnoreLineBreaks,
        Pen.Resource? Pen);

    private StyleState CaptureStyle() => new(
        _curFontFamily, _curFontStyle, _curFontWeight, _curFontFeatures, _curFontVariationSettings,
        _curFontWeightValue, _curFontWidthValue, _curSize, _curBrush, _curSpacing, _singleLine, _curPen);

    private void AppendContent(string text)
    {
        if (_rubyChunks is { } chunks)
            chunks.Add((text, CaptureStyle()));
        else
            Append(text);
    }

    private void BeginRuby(string annotation)
    {
        FlushRuby();
        _rubyAnnotation = annotation;
        _rubyChunks = [];
    }

    private void FlushRuby()
    {
        if (_rubyChunks is not { } chunks)
            return;

        string? annotation = _rubyAnnotation;
        _rubyChunks = null;
        _rubyAnnotation = null;
        foreach ((string text, StyleState style) in chunks)
        {
            if (text.Length == 0)
                continue;

            _elements.Add(new TextElement
            {
                Text = text,
                FontFamily = style.FontFamily,
                FontStyle = style.FontStyle,
                FontWeight = style.FontWeight,
                FontFeatures = style.FontFeatures,
                FontVariationSettings = style.FontVariationSettings,
                FontWeightValue = style.FontWeightValue,
                FontWidthValue = style.FontWidthValue,
                Size = style.Size,
                Brush = style.Brush,
                Spacing = style.Spacing,
                IgnoreLineBreaks = style.IgnoreLineBreaks,
                Pen = style.Pen,
                RubyText = annotation,
            });
        }
    }

    private static Options ToOptions(TagType tagType)
    {
        return tagType switch
        {
            TagType.Font => Options.FontFamily,
            TagType.Size => Options.Size,
            TagType.Color or TagType.ColorHash => Options.Brush,
            TagType.Stroke => Options.Pen,
            TagType.CharSpace => Options.Spacing,
            TagType.FontWeightBold or TagType.FontWeight => Options.FontWeight,
            TagType.FontStyle or TagType.FontStyleItalic => Options.FontStyle,
            TagType.SingleLine => Options.SingleLine,
            _ => Options.Unknown
        };
    }

    public enum Options
    {
        FontFamily,
        FontWeight,
        FontStyle,
        Size,
        Brush,
        Pen,
        Spacing,
        SingleLine,
        Unknown
    }
}

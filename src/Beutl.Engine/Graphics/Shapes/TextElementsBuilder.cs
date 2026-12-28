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
    private readonly Stack<(float Pixels, float Percent)> _spacing = [];
    private readonly Stack<TextRuby?> _ruby = [];
    private FontFamily _curFontFamily = initialOptions.Typeface.FontFamily;
    private FontWeight _curFontWeight = initialOptions.Typeface.Weight;
    private FontStyle _curFontStyle = initialOptions.Typeface.Style;
    private float _curSize = initialOptions.Size;
    private Brush.Resource? _curBrush = initialOptions.Brush;
    private Pen.Resource? _curPen = initialOptions.Pen;
    private (float Pixels, float Percent) _curSpacing = (initialOptions.Space, initialOptions.LetterSpacing);
    private TextRuby? _curRuby;
    private bool _singleLine;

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

    public void PushSpacing(float value) => PushSpacing((value, 0));

    /// <summary>Sets the space between letters to a percentage of their size.</summary>
    public void PushLetterSpacing(float percent) => PushSpacing((0, percent));

    private void PushSpacing((float Pixels, float Percent) spacing)
    {
        _spacing.Push(_curSpacing);
        _curSpacing = spacing;
    }

    // A reading within the base of another one is not drawn.
    private void PushRuby(string reading)
    {
        _ruby.Push(_curRuby);
        _curRuby ??= new TextRuby(reading);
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
                _curSpacing = _spacing.PopOrDefault((initialOptions.Space, initialOptions.LetterSpacing));
                break;
            case Options.Ruby:
                _curRuby = _ruby.PopOrDefault(null);
                break;
            case Options.SingleLine:
                _singleLine = false;
                break;
            default:
                break;
        }
    }

    public void Append(string text) => _elements.Add(Create(text));

    // The text with what the tags around it give it.
    internal TextElement Create(string text)
        => new()
        {
            Text = text,
            FontFamily = _curFontFamily,
            FontStyle = _curFontStyle,
            FontWeight = _curFontWeight,
            FontAxes = initialOptions.Axes ?? FontAxisValues.Empty,
            FontFeatures = initialOptions.Features ?? FontFeatures.Empty,
            Size = _curSize,
            Brush = _curBrush,
            Spacing = _curSpacing.Pixels + _curSize * _curSpacing.Percent / 100,
            IgnoreLineBreaks = _singleLine,
            Pen = _curPen,
            Ruby = _curRuby,
        };

    public void AppendTokens(Span<Token> tokens)
    {
        bool noParse = false;

        for (int i = 0; i < tokens.Length; i++)
        {
            Token token = tokens[i];
            if (!noParse && token.Type == TokenType.TagStart &&
                TryParseTag(token.Text, out TagInfo tag))
            {
                // The closing tag of a font that is not installed belongs to it, and not to the one around it.
                if (tag.TryGetFont(fonts, out FontFamily? font1))
                    PushFontFamily(font1 ?? _curFontFamily);
                else if (tag.TryGetSize(out float size1))
                    PushSize(size1);
                else if (tag.TryGetColor(out Color color1))
                    PushBrush(color1.ToBrushResource());
                else if (tag.TryGetStroke(out Pen.Resource? pen1))
                    PushPen(pen1);
                else if (tag.TryGetCharSpace(out float space1))
                    PushSpacing(space1);
                else if (tag.TryGetLetterSpacing(out float letterSpacing1))
                    PushLetterSpacing(letterSpacing1);
                else if (tag.TryGetRuby(out string? reading1) && RubyTag.FindEnd(tokens[(i + 1)..]) >= 0)
                    PushRuby(reading1);
                else if (tag.TryGetFontStyle(out FontStyle fontStyle1))
                    PushFontStyle(fontStyle1);
                else if (tag.TryGetFontWeight(out FontWeight fontWeight1))
                    PushFontWeight(fontWeight1);
                else if (tag.Type == TagType.NoParse)
                    noParse = true;
                else if (tag.Type == TagType.SingleLine)
                    PushSingleLine();

                continue;
            }
            else if (token.Type == TokenType.TagClose)
            {
                TagType closeTagType = GetCloseTagType(token.Text);
                if (closeTagType == TagType.NoParse)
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
                Append(token.Text.AsSpan().ToString());
            }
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
            TagType.Ruby => Options.Ruby,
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
        Unknown,
        Ruby
    }
}

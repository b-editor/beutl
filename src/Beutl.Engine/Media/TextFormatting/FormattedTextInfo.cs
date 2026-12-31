namespace Beutl.Media.TextFormatting;

public record struct FormattedTextInfo(
    Typeface Typeface,
    float Size,
    Brush.Resource? Brush,
    float Space,
    Pen.Resource? Pen)
{
    /// <summary>Gets or sets the space between letters as a percentage of their size, which is added to <see cref="Space"/>.</summary>
    public float LetterSpacing { get; set; }

    /// <summary>Gets or sets the places on the axes of a variable font, other than the weight.</summary>
    public FontAxisValues? Axes { get; set; }

    /// <summary>Gets or sets the OpenType features.</summary>
    public FontFeatures? Features { get; set; }
}

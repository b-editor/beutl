namespace Beutl.Media.TextFormatting;

public record struct FormattedTextInfo(
    Typeface Typeface,
    float Size,
    Brush.Resource? Brush,
    float Space,
    Pen.Resource? Pen,
    string? FontFeatures = null,
    string? FontVariationSettings = null,
    float FontWeightValue = 0f,
    float FontWidthValue = 0f);

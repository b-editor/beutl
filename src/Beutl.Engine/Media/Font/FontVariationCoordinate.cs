using System.Globalization;

namespace Beutl.Media;

/// <summary>
/// One variable-font axis position, such as <c>wght 700</c> or <c>wdth 125</c>.
/// </summary>
/// <remarks>
/// This is the parsed form of a CSS <c>font-variation-settings</c>-style entry; see
/// <see cref="FontVariationSettingsParser.Parse(string?)"/>. Axes a font does not provide are ignored when the
/// position is applied, and values are clamped to each axis's range, so static fonts shape exactly as they did
/// without variation settings.
/// </remarks>
public readonly record struct FontVariationCoordinate(string Tag, float Value)
{
    public override string ToString() => $"{Tag} {Value.ToString("R", CultureInfo.InvariantCulture)}";
}

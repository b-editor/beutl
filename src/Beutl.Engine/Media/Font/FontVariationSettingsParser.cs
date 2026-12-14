using System.Globalization;

namespace Beutl.Media;

/// <summary>
/// Parses CSS <c>font-variation-settings</c>-style variable font axis lists, and merges the animatable
/// weight/width axis properties over them.
/// </summary>
/// <remarks>
/// <para>
/// Entries are separated by commas or semicolons. Each entry is a four-character axis tag followed by a numeric
/// value, with the tag optionally quoted and the separator written as whitespace or <c>=</c>:
/// <c>'wght' 700, 'wdth' 125</c>. A later entry for the same tag replaces an earlier one. Entries that do not
/// parse, and non-finite values, are skipped so a malformed list degrades to the font's default instance instead
/// of failing the text layout.
/// </para>
/// <para>
/// <see cref="Merge"/> folds a finite, positive animatable weight value into the <c>wght</c> axis and width
/// value into <c>wdth</c>, replacing any entry from the settings string. Zero, negative and non-finite values
/// mean "unset" and leave the settings string (and ultimately <see cref="FontWeight"/>) in charge.
/// </para>
/// </remarks>
public static class FontVariationSettingsParser
{
    public const string WeightAxisTag = "wght";

    public const string WidthAxisTag = "wdth";

    public static FontVariationCoordinate[] Parse(string? settings)
    {
        if (string.IsNullOrWhiteSpace(settings))
            return [];

        var coordinates = new List<FontVariationCoordinate>();
        foreach (string rawEntry in settings.Split([',', ';']))
        {
            if (TryParseEntry(rawEntry.Trim(), out FontVariationCoordinate coordinate))
            {
                int existing = coordinates.FindIndex(item => item.Tag == coordinate.Tag);
                if (existing >= 0)
                    coordinates[existing] = coordinate;
                else
                    coordinates.Add(coordinate);
            }
        }

        return [.. coordinates];
    }

    public static FontVariationCoordinate[] Merge(
        ReadOnlySpan<FontVariationCoordinate> settings, float weightValue, float widthValue)
    {
        FontVariationCoordinate[] merged = [.. settings];
        merged = ReplaceOrAdd(merged, WeightAxisTag, weightValue);
        merged = ReplaceOrAdd(merged, WidthAxisTag, widthValue);
        return merged;
    }

    // A positive finite value replaces the axis entry; anything else leaves the settings untouched.
    private static FontVariationCoordinate[] ReplaceOrAdd(
        FontVariationCoordinate[] coordinates, string tag, float value)
    {
        if (!float.IsFinite(value) || value <= 0)
            return coordinates;

        var coordinate = new FontVariationCoordinate(tag, value);
        int existing = Array.FindIndex(coordinates, item => item.Tag == tag);
        if (existing >= 0)
            coordinates[existing] = coordinate;
        else
            coordinates = [.. coordinates, coordinate];

        return coordinates;
    }

    private static bool TryParseEntry(string entry, out FontVariationCoordinate coordinate)
    {
        coordinate = default;
        if (entry.Length == 0)
            return false;

        string tag;
        string valueText;
        int equals = entry.IndexOf('=');
        if (equals >= 0)
        {
            tag = entry[..equals].Trim();
            valueText = entry[(equals + 1)..].Trim();
        }
        else if (entry[0] is '"' or '\'')
        {
            int close = entry.IndexOf(entry[0], 1);
            if (close < 0)
                return false;

            tag = entry[1..close];
            valueText = entry[(close + 1)..].Trim();
        }
        else
        {
            int separator = entry.IndexOfAny([' ', '\t']);
            if (separator < 0)
                return false;

            tag = entry[..separator];
            valueText = entry[(separator + 1)..].Trim();
        }

        tag = OpenTypeFeatureSettings.TrimQuotes(tag);
        if (!FontTag.IsValid(tag))
            return false;

        int valueEnd = valueText.IndexOfAny([' ', '\t']);
        if (valueEnd >= 0)
            valueText = valueText[..valueEnd];

        if (!float.TryParse(valueText, NumberStyles.Float, CultureInfo.InvariantCulture, out float value)
            || !float.IsFinite(value))
            return false;

        coordinate = new FontVariationCoordinate(tag, value);
        return true;
    }
}

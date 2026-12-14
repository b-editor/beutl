using System.Globalization;

namespace Beutl.Media;

/// <summary>
/// Parses CSS <c>font-feature-settings</c>-style OpenType feature lists for text shaping.
/// </summary>
/// <remarks>
/// <para>
/// Entries are separated by commas or semicolons. Each entry is a four-character feature tag with an optional
/// value: <c>tnum</c> and <c>tnum=1</c> enable the feature, <c>tnum=0</c>, <c>-tnum</c> and <c>tnum off</c>
/// disable it, and numeric values above 1 select variants such as <c>ss01=2</c>. The tag may be quoted
/// (<c>"tnum" 1</c>) and the value may be written with <c>=</c> or with whitespace. A later entry for the same
/// tag replaces an earlier one. Entries that do not parse are skipped, so a malformed list degrades to shaping
/// without the affected features instead of failing the text layout.
/// </para>
/// <para>
/// Applying the parsed features is left to the shaper (HarfBuzz), which ignores features a font does not provide.
/// A null or empty list parses to no features, which shapes exactly as text without feature settings did before.
/// </para>
/// </remarks>
public static class OpenTypeFeatureSettings
{
    public static OpenTypeFeature[] Parse(string? settings)
    {
        if (string.IsNullOrWhiteSpace(settings))
            return [];

        var features = new List<OpenTypeFeature>();
        foreach (string rawEntry in settings.Split([',', ';']))
        {
            if (TryParseEntry(rawEntry.Trim(), out OpenTypeFeature feature))
            {
                int existing = features.FindIndex(item => item.Tag == feature.Tag);
                if (existing >= 0)
                    features[existing] = feature;
                else
                    features.Add(feature);
            }
        }

        return [.. features];
    }

    /// <summary>
    /// Returns <paramref name="fontFeatures"/> with tabular figures enabled when <paramref name="tabularNumbers"/>
    /// is set and the list has no explicit <c>tnum</c> entry; an explicit entry always wins over the shortcut.
    /// </summary>
    public static string? WithTabularNumbers(string? fontFeatures, bool tabularNumbers)
    {
        if (!tabularNumbers)
            return fontFeatures;

        foreach (OpenTypeFeature feature in Parse(fontFeatures))
        {
            if (feature.Tag == "tnum")
                return fontFeatures;
        }

        return string.IsNullOrWhiteSpace(fontFeatures) ? "tnum=1" : $"tnum=1, {fontFeatures.Trim()}";
    }

    private static bool TryParseEntry(string entry, out OpenTypeFeature feature)
    {
        feature = default;
        if (entry.Length == 0)
            return false;

        uint value = 1;
        if (entry[0] is '+' or '-')
        {
            value = entry[0] == '-' ? 0u : 1u;
            entry = entry[1..].Trim();
            if (entry.Length == 0)
                return false;
        }

        string tag;
        string? valueText = null;
        int equals = entry.IndexOf('=');
        if (equals >= 0)
        {
            tag = entry[..equals].Trim();
            valueText = entry[(equals + 1)..].Trim();
        }
        else if (TryReadQuotedToken(entry, out tag, out string rest))
        {
            valueText = rest.Trim();
        }
        else
        {
            int separator = entry.IndexOfAny([' ', '\t']);
            if (separator < 0)
            {
                tag = entry;
            }
            else
            {
                tag = entry[..separator];
                valueText = entry[(separator + 1)..].Trim();
            }
        }

        tag = TrimQuotes(tag);
        if (!FontTag.IsValid(tag))
            return false;

        if (!string.IsNullOrEmpty(valueText) && !TryParseValue(valueText, out value))
            return false;

        feature = new OpenTypeFeature(tag, value);
        return true;
    }

    private static bool TryParseValue(string valueText, out uint value)
    {
        valueText = valueText.Trim();
        int separator = valueText.IndexOfAny([' ', '\t']);
        if (separator >= 0)
            valueText = valueText[..separator];
        valueText = TrimQuotes(valueText);

        if (valueText.Equals("on", StringComparison.OrdinalIgnoreCase)
            || valueText.Equals("true", StringComparison.OrdinalIgnoreCase))
        {
            value = 1;
            return true;
        }

        if (valueText.Equals("off", StringComparison.OrdinalIgnoreCase)
            || valueText.Equals("false", StringComparison.OrdinalIgnoreCase))
        {
            value = 0;
            return true;
        }

        if (uint.TryParse(valueText, NumberStyles.Integer, CultureInfo.InvariantCulture, out value))
            return true;

        // A signed value parses but feature values are unsigned; clamp instead of dropping the entry.
        if (long.TryParse(valueText, NumberStyles.Integer, CultureInfo.InvariantCulture, out long signed))
        {
            value = signed < 0 ? 0u : uint.MaxValue;
            return true;
        }

        value = 0;
        return false;
    }

    // Reads a leading quoted token ("tnum" or 'tnum') and returns the remainder after the closing quote.
    private static bool TryReadQuotedToken(string entry, out string token, out string rest)
    {
        token = string.Empty;
        rest = string.Empty;
        if (entry.Length < 2 || entry[0] is not ('"' or '\''))
            return false;

        int close = entry.IndexOf(entry[0], 1);
        if (close < 0)
            return false;

        token = entry[1..close];
        rest = entry[(close + 1)..];
        return true;
    }

    internal static string TrimQuotes(string value)
    {
        return value.Length >= 2
            && ((value[0] == '"' && value[^1] == '"') || (value[0] == '\'' && value[^1] == '\''))
                ? value[1..^1]
                : value;
    }
}

internal static class FontTag
{
    // OpenType tags are four printable ASCII characters. Separators and quotes are excluded so a parsed tag can
    // be handed back to a parser (or HarfBuzz) without changing meaning.
    public static bool IsValid(string? tag)
    {
        if (tag is not { Length: 4 } || tag[0] is '+' or '-')
            return false;

        foreach (char c in tag)
        {
            if (c is < (char)0x20 or > (char)0x7E or '"' or '\'' or ',' or ';' or '=')
                return false;
        }

        return true;
    }

    public static bool TryToFourByteTag(string? tag, out SkiaSharp.SKFourByteTag result)
    {
        if (tag is { Length: 4 })
        {
            result = new SkiaSharp.SKFourByteTag(tag[0], tag[1], tag[2], tag[3]);
            return true;
        }

        result = default;
        return false;
    }
}

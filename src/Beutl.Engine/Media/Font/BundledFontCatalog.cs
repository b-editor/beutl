using System.Globalization;

namespace Beutl.Media;

internal static class BundledFontCatalog
{
    internal const string AssemblyName = "Beutl.BundledFonts";

    private const string DefaultFamilyName = "Noto Sans";
    private const string JapaneseFamilyName = "Noto Sans JP";
    private const string SimplifiedChineseFamilyName = "Noto Sans SC";
    private const string KoreanFamilyName = "Noto Sans KR";

    // Noto Sans 2.015 has a file for each weight, and each Noto Sans CJK family is one variable font.
    internal static IReadOnlyList<string> UiFamilyNames { get; } =
    [
        DefaultFamilyName,
        JapaneseFamilyName,
        SimplifiedChineseFamilyName,
        KoreanFamilyName,
    ];

    internal static IEnumerable<string> GetOrderedUiFamilyNames(CultureInfo culture)
    {
        string primaryFamily = culture.TwoLetterISOLanguageName switch
        {
            "ja" => JapaneseFamilyName,
            "zh" => SimplifiedChineseFamilyName,
            "ko" => KoreanFamilyName,
            _ => DefaultFamilyName,
        };

        return UiFamilyNames.Prepend(primaryFamily).Distinct();
    }

    // The trailing slash keeps the "Fonts/NotoSans" prefix from matching the CJK folders.
    internal static string GetResourcePrefix(string familyName) => $"Fonts/{familyName.Replace(" ", "")}/";

    // The resource of a family that is one variable font, which goes from Regular to Bold; null for the others.
    internal static string? GetVariableFontResource(string familyName)
        => familyName is JapaneseFamilyName or SimplifiedChineseFamilyName or KoreanFamilyName
            ? $"{GetResourcePrefix(familyName)}{familyName.Replace(" ", "")}-Variable.ttf"
            : null;
}

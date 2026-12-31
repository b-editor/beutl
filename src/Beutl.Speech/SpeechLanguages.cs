using System.Collections.Immutable;
using System.Globalization;

namespace Beutl.Speech;

/// <summary>The languages that can be written down, by their codes, such as "ja".</summary>
public static class SpeechLanguages
{
    /// <summary>The one that has models of its own.</summary>
    public const string Japanese = "ja";

    private const string English = "en";

    /// <summary>All of them, rather those first that many videos are in.</summary>
    public static ImmutableArray<string> All { get; } = [Japanese, English, "zh", "ko", "fr", "de", "es", "it", "pt", "nl", "pl", "el", "vi", "ar"];

    /// <summary>The language of Beutl itself, or English where that cannot be written down.</summary>
    public static string Default => CultureInfo.CurrentUICulture.TwoLetterISOLanguageName is var own && All.Contains(own) ? own : English;

    /// <summary>All of them as they are offered: the language of Beutl itself first, then English.</summary>
    public static IEnumerable<string> Offered => new[] { Default, English }.Concat(All).Distinct();

    /// <summary>What a language is called in the language of Beutl itself.</summary>
    public static string GetName(string language)
    {
        string name = CultureInfo.GetCultureInfo(language).DisplayName;
        return name.Length > 0 ? char.ToUpper(name[0], CultureInfo.CurrentUICulture) + name[1..] : language;
    }
}

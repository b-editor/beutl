using System.Text.RegularExpressions;
using Beutl.Controls.PropertyEditors;

namespace Beutl.Editor.Components.Helpers;

public static partial class RegexHelper
{
    public static Regex[] CreateRegexes(string pattern)
    {
        return SearchWords
            .Parse(pattern)
            .Words.Select(i =>
                MyRegex()
                    .Replace(i, m =>
                    {
                        string s = m.Value;
                        if (s.Equals("?"))
                        {
                            return ".";
                        }
                        else if (s.Equals("*"))
                        {
                            return ".*";
                        }
                        else
                        {
                            return Regex.Escape(s);
                        }
                    })
            )
            .Select(i => new Regex(i))
            .ToArray();
    }

    // Whether every word occurs in one of the texts.
    public static bool MatchesAll(Regex[] regices, params ReadOnlySpan<string?> texts)
    {
        var folded = new string[texts.Length];
        for (int i = 0; i < folded.Length; i++)
            folded[i] = SearchWords.Fold(texts[i]);

        return Array.TrueForAll(regices, regex => Array.Exists(folded, regex.IsMatch));
    }

    public static bool IsMatch(Regex[] regices, string str)
    {
        string upper = SearchWords.Fold(str);
        bool result = false;

        foreach (Regex item in regices)
        {
            result |= item.IsMatch(upper);
        }

        return result;
    }

    [GeneratedRegex(".")]
    private static partial Regex MyRegex();
}

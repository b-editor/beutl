using System.Text;
using Beutl.Agents;

namespace Beutl.Editor.Components.AgentTab;

// The '@' words that stand for mentions in the text of a composer, which finds a mention by its token.
internal static class AgentMentionTokens
{
    // Where each '@' word of text starts and ends.
    public static IEnumerable<(int Start, int End)> Find(string text)
    {
        for (int index = 0; index < text.Length; index++)
        {
            if (text[index] != '@' || (index > 0 && !char.IsWhiteSpace(text[index - 1]))
                || !AgentComposerToken.TryFind(text, index + 1, out var token))
                continue;
            yield return (index, token.End);
            index = token.End - 1;
        }
    }

    // The part of word that is a token of byToken, as punctuation may follow one; null when none is.
    public static string? Match<T>(IReadOnlyDictionary<string, T> byToken, string word)
    {
        if (byToken.ContainsKey(word))
            return word;
        string trimmed = word.TrimEnd('.', ':');
        return byToken.ContainsKey(trimmed) ? trimmed : null;
    }

    // baseToken, or else the first of baseToken-2, baseToken-3 and so on, under which taken has no other target
    // through the same spelling, also when a period or colon that Match trims off follows it.
    public static string Unused(
        IReadOnlyDictionary<string, AgentContextMention> taken, AgentContextMention mention, string baseToken)
    {
        string token = baseToken;
        for (int suffix = 2; ConflictsWith(taken, mention, token); suffix++)
            token = FormattableString.Invariant($"{baseToken}-{suffix}");
        return token;
    }

    private static bool ConflictsWith(
        IReadOnlyDictionary<string, AgentContextMention> taken, AgentContextMention mention, string token)
    {
        string normalized = token.TrimEnd('.', ':');
        foreach (var (name, existing) in taken)
        {
            if (HaveSameTarget(existing, mention))
                continue;
            if (string.Equals(name.TrimEnd('.', ':'), normalized, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    // text with the tokens that names gives another name under that name.
    public static string Rename(string text, IReadOnlyDictionary<string, string> names)
    {
        var result = new StringBuilder(text);
        // From the end, so that the words before the one that changes stay where they are.
        foreach (var (start, end) in Find(text).Reverse())
        {
            if (Match(names, text[start..end]) is { } token && !string.Equals(names[token], token, StringComparison.OrdinalIgnoreCase))
                result.Remove(start, token.Length).Insert(start, names[token]);
        }
        return result.ToString();
    }

    // The same mention of the same target, with its saved context, ignores only the name it has in the text.
    private static bool HaveSameTarget(AgentContextMention first, AgentContextMention second)
        => (first with { Token = null }) == (second with { Token = null });
}

using System.Text.RegularExpressions;

namespace Beutl.Editor.Components.AgentTab.ViewModels;

internal static partial class AgentThreadTitleGenerator
{
    public static string ForkTitle(string title) =>
        string.Format(CultureInfo.CurrentCulture, AgentStrings.ForkedThreadTitle, title);

    public static string? MakeTitle(string text)
    {
        bool inFence = false;
        foreach (string raw in text.ReplaceLineEndings("\n").Split('\n'))
        {
            string line = raw.Trim();
            if (line.StartsWith("```", StringComparison.Ordinal) || line.StartsWith("~~~", StringComparison.Ordinal))
            {
                inFence = !inFence;
                continue;
            }
            if (inFence || line.StartsWith('/') || line.StartsWith('$') || line.StartsWith('@') && !line.Contains(' '))
                continue;
            line = LeadingMarkdownPrefixRegex().Replace(line, "");
            line = MarkdownLinkRegex().Replace(line, "$1");
            line = InlineReferenceRegex().Replace(line, "");
            line = WhitespaceRegex()
                .Replace(line.Replace("`", "").Replace("**", "").Replace("__", "").Replace("~~", ""), " ")
                .Trim(' ', '*', '_', '-', '.', '!', '?', '。', '！', '？');
            // The text of a send with only pasted text is the PastedText label, which names nothing.
            if (
                string.IsNullOrWhiteSpace(line)
                || line == AgentStrings.PastedText
                || GreetingTitleRegex().IsMatch(line)
            )
                continue;
            int[] characters = StringInfo.ParseCombiningCharacters(line);
            return characters.Length > 60 ? line[..characters[59]].TrimEnd() + "…" : line;
        }
        return null;
    }

    [GeneratedRegex(@"^\s*(?:#{1,6}\s+|>\s*|[-+*]\s+|\d+[.)]\s+)+")]
    private static partial Regex LeadingMarkdownPrefixRegex();

    [GeneratedRegex(@"!?\[([^\]]*)\]\([^\r\n)]*\)")]
    private static partial Regex MarkdownLinkRegex();

    [GeneratedRegex(@"(?<!\S)(?:https?://\S+|[$@][\p{L}\p{N}_.:-]+)(?=\s|$)")]
    private static partial Regex InlineReferenceRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRegex();

    [GeneratedRegex(
        @"^(?:hi|hello|hey|test|hola|prueba|こんにちは|テスト|안녕하세요|你好|测试)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant
    )]
    private static partial Regex GreetingTitleRegex();
}

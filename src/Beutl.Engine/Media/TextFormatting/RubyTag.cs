using System.Runtime.InteropServices;
using static Beutl.Media.TextFormatting.FormattedTextParser;
using static Beutl.Media.TextFormatting.FormattedTextTokenizer;

namespace Beutl.Media.TextFormatting;

// Where <ruby=Reading>base</ruby> is in a text: from Start to End, with the base from BaseStart to BaseEnd.
internal readonly record struct RubyTag(int Start, int BaseStart, int BaseEnd, int End, string Reading)
{
    // The place of the closing tag among the tokens after an opening one. It is -1 without one on the same line, as while the
    // tag is being typed: the opening tag then gives nothing a reading.
    public static int FindEnd(ReadOnlySpan<Token> tokens)
    {
        int depth = 1;
        bool noParse = false;
        for (int i = 0; i < tokens.Length; i++)
        {
            Token token = tokens[i];
            if (token.Type == TokenType.TagStart && !noParse && TryParseTag(token.Text, out TagInfo tag))
            {
                noParse = tag.Type == TagType.NoParse;
                if (tag.TryGetRuby(out _)) depth++;
            }
            else if (token.Type == TokenType.TagClose)
            {
                TagType closed = GetCloseTagType(token.Text);
                if (closed == TagType.NoParse) noParse = false;
                else if (!noParse && closed == TagType.Ruby && --depth == 0) return i;
            }
            else if (token.Text.AsSpan().ContainsAny('\n', '\r'))
            {
                return -1;
            }
        }

        return -1;
    }

    // The tags of a text that give a part of it a reading.
    public static List<RubyTag> FindAll(string text)
    {
        var tags = new List<RubyTag>();
        bool noParse = false;
        Span<Token> tokens = Tokenize(text);
        for (int i = 0; i < tokens.Length; i++)
        {
            Token token = tokens[i];
            if (token.Type == TokenType.TagClose && GetCloseTagType(token.Text) == TagType.NoParse) noParse = false;
            if (noParse || token.Type != TokenType.TagStart || !TryParseTag(token.Text, out TagInfo tag)) continue;

            noParse = tag.Type == TagType.NoParse;
            if (!tag.TryGetRuby(out string? reading) || FindEnd(tokens[(i + 1)..]) is not (>= 0 and int end)) continue;

            StringSpan closing = tokens[i + 1 + end].Text;
            tags.Add(new RubyTag(token.Text.Start, token.Text.Start + token.Text.Length, closing.Start, closing.Start + closing.Length, reading));
            i += end + 1;
        }

        return tags;
    }

    // The tag that a selection, or the caret, is in.
    public static RubyTag? Find(string text, int start, int end)
    {
        foreach (RubyTag tag in FindAll(text))
        {
            if (tag.Start <= start && end <= tag.End && (start != end || (tag.Start < start && end < tag.End))) return tag;
        }

        return null;
    }

    // Gives a part of a text a reading. Null if it cannot have one, as it crosses a line, a tag or another reading.
    public static (string Text, RubyTag Tag)? Add(string text, int start, int end, string reading)
    {
        if (string.IsNullOrWhiteSpace(text[start..end])) return null;

        string tag = CreateTag(reading);
        string added = $"{text[..start]}{tag}{text[start..end]}{ClosingTag}{text[end..]}";
        var expected = new RubyTag(start, start + tag.Length, end + tag.Length, end + tag.Length + ClosingTag.Length, Clean(reading));
        List<RubyTag> before = FindAll(text);
        List<RubyTag> after = FindAll(added);
        // A tag that is cut in two becomes a part of the text.
        return after.Count == before.Count + 1 && after.Contains(expected) && GetContent(added) == GetContent(text) ? (added, expected) : null;
    }

    public (string Text, RubyTag Tag) WithReading(string text, string reading)
    {
        string tag = CreateTag(reading);
        int moved = Start + tag.Length - BaseStart;
        return ($"{text[..Start]}{tag}{text[BaseStart..]}", new RubyTag(Start, Start + tag.Length, BaseEnd + moved, End + moved, Clean(reading)));
    }

    public string Remove(string text) => $"{text[..Start]}{text[BaseStart..BaseEnd]}{text[End..]}";

    private const string ClosingTag = "</ruby>";

    // Quotation marks around the value of a tag do not belong to it.
    private static string CreateTag(string reading)
        => Clean(reading) is var value && value.IndexOfAny('"', '\'') is -1 ? $"<ruby={value}>" : $"<ruby=\"{value}\">";

    // The reading that a tag can hold: it ends at the first of these characters.
    public static string Clean(string reading) => string.Concat(reading.Where(c => c is not ('<' or '>' or '\n' or '\r'))).Trim();

    private static string GetContent(string text)
        => string.Concat(Tokenize(text).ToArray().Where(token => token.Type == TokenType.Content).Select(token => token.Text.ToString()));

    private static Span<Token> Tokenize(string text)
    {
        var tokenizer = new FormattedTextTokenizer(text);
        tokenizer.Tokenize();
        return CollectionsMarshal.AsSpan(tokenizer.Result);
    }
}

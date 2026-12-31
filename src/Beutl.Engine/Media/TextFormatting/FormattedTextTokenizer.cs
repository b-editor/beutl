using System.Runtime.InteropServices;
using System.Text;

namespace Beutl.Media.TextFormatting;

public readonly struct FormattedTextTokenizer(string str)
{
    public List<Token> Result { get; } = [];

    public void Tokenize()
    {
        Tokenize(new StringSpan(str, 0, str.Length));
    }

    public void WriteTo(StringBuilder sb)
    {
        foreach (Token item in CollectionsMarshal.AsSpan(Result))
        {
            switch (item.Type)
            {
                case TokenType.TagStart:
                case TokenType.TagClose:
                case TokenType.Content:
                    sb.Append(item.Text.AsSpan());
                    break;
                case TokenType.NewLine:
                    sb.AppendLine();
                    break;
                default:
                    break;
            }
        }
    }

    // A tag has no other bracket in it, so one that stands alone is a part of the text.
    private void Tokenize(StringSpan s)
    {
        ReadOnlySpan<char> span = s.AsSpan();
        int content = 0;
        int next = 0;
        while (span[next..].IndexOf('<') is >= 0 and var offset)
        {
            int start = next + offset;
            int length = span[(start + 1)..].IndexOfAny('<', '>') + 2;
            if (length < 2) break;

            next = start + length;
            if (span[next - 1] == '<')
            {
                next--;
                continue;
            }

            AddContent(s.Slice(content, start - content));
            TokenizeTag(s.Slice(start, length));
            content = next;
        }

        AddContent(s.Slice(content));
    }

    private void AddContent(StringSpan s)
    {
        if (s.Length > 0) Result.Add(new Token(s, TokenType.Content));
    }

    private void TokenizeTag(StringSpan s)
    {
        if (s.AsSpan().StartsWith("</", StringComparison.Ordinal))
        {
            Result.Add(new Token(s, TokenType.TagClose));
        }
        else
        {
            Result.Add(new Token(s, TokenType.TagStart));
        }
    }

    public record struct Token(StringSpan Text, TokenType Type)
    {
        public override string ToString()
        {
            if (Type == TokenType.NewLine)
            {
                return "newline";
            }

            return Text.AsSpan().ToString();
        }
    }

    public enum TokenType
    {
        TagStart,
        TagClose,
        Content,
        NewLine,
    }
}

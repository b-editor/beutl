using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Beutl.Media.TextFormatting;
using static Beutl.Media.TextFormatting.FormattedTextParser;
using static Beutl.Media.TextFormatting.FormattedTextTokenizer;

namespace Beutl.Editor.Services;

// What a tag of a text changes about the letters it is around.
internal enum LetterTag { Font, Size, Color, Stroke, Spacing, Weight, Style, SingleLine, Ruby }

// The tags that a letter is in, as they are written: the innermost of each kind, and the outermost reading. Of fonts it has all of
// them, since one that is not installed is drawn as the one around it.
internal sealed class LetterStyle : IEquatable<LetterStyle>
{
    // Base tells the letters under one reading from those beside them that have the same one. It is 0 for the other kinds.
    private readonly record struct Tag(string Text, int Base);

    public static readonly LetterStyle None = new(new Tag?[Enum.GetValues<LetterTag>().Length]);

    private readonly Tag?[] _tags;

    private LetterStyle(Tag?[] tags) => _tags = tags;

    public string? this[LetterTag kind] => _tags[(int)kind]?.Text;

    // Whether one tag of the kind is around both letters of a text, or none is.
    public bool Shares(LetterTag kind, LetterStyle other) => _tags[(int)kind] == other._tags[(int)kind];

    // For letters of two texts.
    public bool IsWrittenAs(LetterStyle other) => _tags.Select(tag => tag?.Text).SequenceEqual(other._tags.Select(tag => tag?.Text));

    public LetterStyle With(LetterTag kind, string? tag, int @base = 0) => With(kind, tag is null ? null : new Tag(tag, @base));

    // With the tag of the kind that the other one has.
    public LetterStyle With(LetterTag kind, LetterStyle other) => With(kind, other._tags[(int)kind]);

    private LetterStyle With(LetterTag kind, Tag? tag)
    {
        if (_tags[(int)kind] == tag) return this;

        Tag?[] tags = [.. _tags];
        tags[(int)kind] = tag;
        return new LetterStyle(tags);
    }

    public bool Equals(LetterStyle? other) => ReferenceEquals(this, other) || (other is not null && _tags.AsSpan().SequenceEqual(other._tags));

    public override bool Equals(object? obj) => Equals(obj as LetterStyle);

    public override int GetHashCode() => _tags.Aggregate(0, HashCode.Combine);
}

// The text of a text block without its tags, and for each letter those that it is in, so that both can be edited apart. Line breaks
// are single line feeds.
internal sealed partial class StyledText : IEquatable<StyledText>
{
    private readonly LetterStyle[] _styles;

    private StyledText(string text, LetterStyle[] styles)
    {
        Text = text;
        _styles = styles;
    }

    public string Text { get; }

    public IReadOnlyList<LetterStyle> Styles => _styles;

    // Reads the tags as the text block does. One that says nothing, such as a size that is no number, is left out, as it is drawn.
    public static StyledText Parse(string? source)
    {
        var tokenizer = new FormattedTextTokenizer(source ?? string.Empty);
        tokenizer.Tokenize();
        Span<Token> tokens = CollectionsMarshal.AsSpan(tokenizer.Result);
        var text = new StringBuilder();
        var styles = new List<LetterStyle>();
        var outer = new Dictionary<LetterTag, Stack<LetterStyle>>();
        LetterStyle current = LetterStyle.None;
        bool isLiteral = false;
        for (int i = 0; i < tokens.Length; i++)
        {
            Token token = tokens[i];
            if (!isLiteral && token.Type == TokenType.TagStart && TryParseTag(token.Text, out TagInfo tag))
            {
                if (tag.Type == TagType.NoParse)
                {
                    isLiteral = true;
                }
                // A reading needs an end on the same line.
                else if (FindKind(tag) is { } kind && (kind != LetterTag.Ruby || RubyTag.FindEnd(tokens[(i + 1)..]) >= 0))
                {
                    if (!outer.TryGetValue(kind, out Stack<LetterStyle>? stack)) outer[kind] = stack = new Stack<LetterStyle>();
                    // There is no line break within a single line, however many tags are around it.
                    if (kind == LetterTag.SingleLine) stack.Clear();
                    stack.Push(current);
                    // One within the base of another reading is not drawn.
                    if (kind != LetterTag.Ruby || current[kind] is null)
                    {
                        string? around = kind == LetterTag.Font ? current[kind] : null;
                        current = current.With(kind, around + token.Text, kind == LetterTag.Ruby ? i + 1 : 0);
                    }
                }

                continue;
            }

            if (token.Type == TokenType.TagClose)
            {
                TagType type = GetCloseTagType(token.Text);
                if (type == TagType.NoParse)
                    isLiteral = false;
                else if (!isLiteral && FindKind(type) is { } kind)
                    current = current.With(kind, kind != LetterTag.SingleLine && outer.TryGetValue(kind, out Stack<LetterStyle>? stack) && stack.TryPop(out LetterStyle? around) ? around : LetterStyle.None);
            }

            if (token.Type == TokenType.Content || isLiteral)
            {
                string part = NormalizeLineBreaks(token.Text.ToString());
                text.Append(part);
                styles.AddRange(Enumerable.Repeat(current, part.Length));
            }
        }

        // Two halves of a line break can be in different tags.
        for (int i = text.Length - 1; i > 0; i--)
        {
            if (text[i] != '\n' || text[i - 1] != '\r') continue;

            text.Remove(i - 1, 1);
            styles.RemoveAt(i - 1);
        }

        return new StyledText(text.Replace('\r', '\n').ToString(), [.. styles]);
    }

    public static string NormalizeLineBreaks(string text) => text.Replace("\r\n", "\n");

    // The text with its tags, as few as there can be.
    public string ToSource()
    {
        var source = new StringBuilder();
        var open = new List<LetterTag>();
        LetterStyle current = LetterStyle.None;
        for (int start = 0; ;)
        {
            LetterStyle next = start < Text.Length ? _styles[start] : LetterStyle.None;
            for (int i = open.Count - 1; i >= 0; i--)
            {
                if (current.Shares(open[i], next)) continue;

                source.Append(GetClosingTag(current[open[i]]!));
                open.RemoveAt(i);
            }

            // The one that goes on for longer is around the others.
            foreach (LetterTag kind in Enum.GetValues<LetterTag>()
                         .Where(kind => next[kind] is not null && !open.Contains(kind)).OrderByDescending(kind => FindEnd(start, kind)))
            {
                source.Append(next[kind]);
                open.Add(kind);
            }

            if (start == Text.Length) return source.ToString();

            int end = start + 1;
            while (end < Text.Length && _styles[end].Equals(next)) end++;
            AppendLiteral(source, Text[start..end]);
            current = next;
            start = end;
        }
    }

    // The new letters have one style. They are under a reading only when they are between two letters that are, and a line break
    // there ends the reading.
    public StyledText Replace(int start, int length, string inserted, LetterStyle style)
    {
        int end = start + length;
        LetterStyle around = start > 0 && end < Text.Length && _styles[start - 1].Shares(LetterTag.Ruby, _styles[end]) ? _styles[end] : LetterStyle.None;
        LetterStyle[] styles =
        [
            .. _styles.AsSpan(0, start), .. Enumerable.Repeat(style.With(LetterTag.Ruby, around), inserted.Length), .. _styles.AsSpan(end),
        ];
        if (around[LetterTag.Ruby] is not null && inserted.Contains('\n'))
        {
            foreach (ref LetterStyle letter in styles.AsSpan())
            {
                if (letter.Shares(LetterTag.Ruby, around)) letter = letter.With(LetterTag.Ruby, LetterStyle.None);
            }
        }

        return new StyledText(string.Concat(Text.AsSpan(0, start), inserted, Text.AsSpan(end)), styles);
    }

    // Gives the letters another tag of the kind, or none, depending on the one that each has.
    public StyledText ChangeTag(int start, int length, LetterTag kind, Func<string?, string?> change)
    {
        LetterStyle[] styles = [.. _styles];
        foreach (ref LetterStyle style in styles.AsSpan(start, length))
            style = style.With(kind, change(style[kind]));
        return new StyledText(Text, styles);
    }

    // The style of what is typed there: that of the letter before it, or of the first one of the line.
    public LetterStyle GetTypingStyle(int index)
        => index > 0 && Text[index - 1] != '\n' ? _styles[index - 1]
            : index < Text.Length ? _styles[index]
            : index > 0 ? _styles[index - 1]
            : LetterStyle.None;

    // A run of letters of the same kind around the index, as a double click selects it.
    public (int Start, int End) FindWord(int index)
    {
        if (Text.Length == 0) return (0, 0);

        index = Math.Clamp(index, 0, Text.Length - 1);
        int kind = GetWordKind(Text, index);
        int start = index, end = index + 1;
        while (start > 0 && GetWordKind(Text, start - 1) == kind) start--;
        while (end < Text.Length && GetWordKind(Text, end) == kind) end++;
        return (start, end);
    }

    // Two texts have the same readings when these begin and end at the same letters.
    public bool Equals(StyledText? other)
        => ReferenceEquals(this, other) || (other is not null && Text == other.Text && Enumerable.Range(0, _styles.Length).All(i =>
            _styles[i].IsWrittenAs(other._styles[i])
            && (i == 0 || _styles[i].Shares(LetterTag.Ruby, _styles[i - 1]) == other._styles[i].Shares(LetterTag.Ruby, other._styles[i - 1]))));

    public override bool Equals(object? obj) => Equals(obj as StyledText);

    public override int GetHashCode() => Text.GetHashCode();

    private static int GetWordKind(string text, int index)
    {
        char c = text[index];
        return c switch
        {
            '\n' => 0,
            _ when char.IsWhiteSpace(c) => 1,
            // The mark of a long vowel goes on with what is before it.
            '\u30FC' when index > 0 && text[index - 1] != c => GetWordKind(text, index - 1),
            >= '\u3041' and <= '\u309F' => 2,
            >= '\u30A0' and <= '\u30FF' or >= '\uFF66' and <= '\uFF9F' => 3,
            >= '\u3400' and <= '\u9FFF' or '\u3005' => 4,
            _ when char.IsLetterOrDigit(c) || c == '_' || char.IsSurrogate(c) || char.GetUnicodeCategory(c)
                is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark => 5,
            _ => 6,
        };
    }

    private int FindEnd(int start, LetterTag kind)
    {
        int end = start + 1;
        while (end < _styles.Length && _styles[end].Shares(kind, _styles[start])) end++;
        return end;
    }

    // What reads like a tag, but was typed as text, is kept from being one.
    private static void AppendLiteral(StringBuilder source, string text)
    {
        MatchCollection tags = TagPattern().Matches(text);
        if (tags.Count == 0)
        {
            source.Append(text);
            return;
        }

        // Nothing can enclose the end of the tag that encloses others, but its first bracket can stand alone.
        if (tags.Any(tag => GetCloseTagType(tag.Value) == TagType.NoParse))
        {
            source.Append(TagPattern().Replace(text, tag => $"<<noparse></noparse>{tag.Value[1..]}"));
            return;
        }

        int start = tags[0].Index;
        int end = tags[^1].Index + tags[^1].Length;
        source.Append(text, 0, start).Append("<noparse>").Append(text, start, end - start).Append("</noparse>").Append(text, end, text.Length - end);
    }

    // One for each of the tags.
    private static string GetClosingTag(string tags)
    {
        string name = tags.TrimStart('<').TrimEnd('>');
        string closing = name.StartsWith('#') ? "</#>" : $"</{name.Split('=')[0]}>";
        return string.Concat(Enumerable.Repeat(closing, tags.Count(c => c == '<')));
    }

    // Null for a tag that changes nothing, which has no place among those that its end would close.
    private static LetterTag? FindKind(TagInfo tag) => FindKind(tag.Type) is { } kind && kind switch
    {
        LetterTag.Size => tag.TryGetSize(out _),
        LetterTag.Color => tag.TryGetColor(out _),
        LetterTag.Stroke => tag.TryGetStroke(out _),
        LetterTag.Spacing => tag.TryGetCharSpace(out _) || tag.TryGetLetterSpacing(out _),
        LetterTag.Weight => tag.TryGetFontWeight(out _),
        LetterTag.Style => tag.TryGetFontStyle(out _),
        LetterTag.Ruby => tag.TryGetRuby(out _),
        _ => true,
    } ? kind : null;

    private static LetterTag? FindKind(TagType type) => type switch
    {
        TagType.Font => LetterTag.Font,
        TagType.Size => LetterTag.Size,
        TagType.Color or TagType.ColorHash => LetterTag.Color,
        TagType.Stroke => LetterTag.Stroke,
        TagType.CharSpace => LetterTag.Spacing,
        TagType.FontWeight or TagType.FontWeightBold => LetterTag.Weight,
        TagType.FontStyle or TagType.FontStyleItalic => LetterTag.Style,
        TagType.SingleLine => LetterTag.SingleLine,
        TagType.Ruby => LetterTag.Ruby,
        _ => null,
    };

    [GeneratedRegex("<[^<>]*>")]
    private static partial Regex TagPattern();
}

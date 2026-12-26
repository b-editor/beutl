using Avalonia.Controls.Documents;
using Avalonia.Styling;
using LiveMarkdown.Avalonia;
using TextMateSharp.Grammars;

namespace Beutl.Editor.Components.AgentTab.Views;

// Colors fenced code the way the timeline's code blocks do: LiveMarkdown's TextMate highlighting, read
// back from the runs it styles. Results are cached by language, code and theme, because the composer
// lays out again on every keystroke while the code itself rarely changes.
internal static class AgentComposerCodeHighlighter
{
    private const int CacheLimit = 32;
    private static readonly Dictionary<(string Language, string Code, ThemeName Theme), Token[]> s_cache = [];

    // The TextMate theme for code in the given theme variant, shared with the timeline's code blocks so a
    // prompt's code looks the same before and after it is sent.
    public static ThemeName ThemeFor(ThemeVariant? variant)
    {
        for (ThemeVariant? current = variant; current is not null; current = current.InheritVariant)
        {
            if (current == ThemeVariant.Dark)
                return ThemeName.DarkPlus;
            if (current == ThemeVariant.Light)
                return ThemeName.LightPlus;
        }

        return ThemeName.LightPlus;
    }

    // Each character's token id from typography.RegisterToken, or null when no code is highlighted.
    public static int[]? Highlight(
        AgentComposerMarkdownDocument document,
        ThemeName theme,
        AgentComposerTypography typography
    )
    {
        int[]? ids = null;
        foreach (AgentComposerCodeSection section in document.CodeSections)
        {
            foreach (Token token in GetTokens(section, document.Text, theme))
            {
                if (token.Line >= section.Lines.Count)
                    continue;

                (int lineStart, int lineLength) = section.Lines[token.Line];
                int start = lineStart + token.Offset;
                int end = Math.Min(lineStart + lineLength, start + token.Length);
                if (start >= end)
                    continue;

                ids ??= new int[document.Text.Length];
                int id = typography.RegisterToken(token.Style);
                Array.Fill(ids, id, start, end - start);
            }
        }

        return ids;
    }

    private static Token[] GetTokens(AgentComposerCodeSection section, string text, ThemeName theme)
    {
        string code = string.Join('\n', section.Lines.Select(line => text.Substring(line.Start, line.Length)));
        var key = (section.Language.ToLowerInvariant(), code, theme);
        if (s_cache.TryGetValue(key, out Token[]? cached))
            return cached;

        var inlines = new InlineCollection();
        foreach ((int start, int length) in section.Lines)
            inlines.Add(new Run(text.Substring(start, length)));

        try
        {
            SyntaxHighlighting.Create(key.Item1).FormatInlines(inlines, theme);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or KeyNotFoundException)
        {
            // An unknown or malformed grammar leaves the code in the plain code font.
            inlines.Clear();
        }

        var tokens = new List<Token>();
        for (int line = 0; line < inlines.Count && line < section.Lines.Count; line++)
        {
            switch (inlines[line])
            {
                case Run run when SyntaxHighlighting.IsRunFormatted(run):
                    Add(tokens, line, 0, run);
                    break;
                case Span span:
                    int offset = 0;
                    foreach (Inline inline in span.Inlines)
                    {
                        if (inline is not Run part)
                            continue;
                        Add(tokens, line, offset, part);
                        offset += part.Text?.Length ?? 0;
                    }

                    break;
            }
        }

        Token[] result = [.. tokens];
        if (s_cache.Count >= CacheLimit)
            s_cache.Clear();
        s_cache[key] = result;
        return result;
    }

    private static void Add(List<Token> tokens, int line, int offset, Run run)
    {
        int length = run.Text?.Length ?? 0;
        if (length == 0)
            return;

        var style = new AgentComposerTokenStyle(
            run.IsSet(TextElement.ForegroundProperty) ? run.Foreground : null,
            run.IsSet(TextElement.FontStyleProperty) ? run.FontStyle : null,
            run.IsSet(TextElement.FontWeightProperty) ? run.FontWeight : null
        );
        if (style.Foreground is null && style.FontStyle is null && style.FontWeight is null)
            return;

        tokens.Add(new Token(line, offset, length, style));
    }

    private readonly record struct Token(int Line, int Offset, int Length, AgentComposerTokenStyle Style);
}

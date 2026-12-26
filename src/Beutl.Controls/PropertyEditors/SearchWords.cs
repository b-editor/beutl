namespace Beutl.Controls.PropertyEditors;

// The words of a typed search, as every list reads them: each has to occur in one of the texts, and case, full and half
// width, and hiragana and katakana are not told apart.
internal readonly struct SearchWords
{
    private readonly string[]? _words;

    private SearchWords(string[] words) => _words = words;

    public string[] Words => _words ?? [];

    public bool IsEmpty => Words.Length == 0;

    public static SearchWords Parse(string? text) => new(Fold(text).Split(' ', StringSplitOptions.RemoveEmptyEntries));

    public static string Fold(string? text) => FontFamilySearchQuery.Normalize(text ?? string.Empty);

    public bool Match(params ReadOnlySpan<string?> texts)
    {
        var folded = new string[texts.Length];
        for (int i = 0; i < folded.Length; i++)
            folded[i] = Fold(texts[i]);

        return Array.TrueForAll(Words, word =>
            Array.Exists(folded, text => text.Contains(word, StringComparison.Ordinal))
        );
    }
}

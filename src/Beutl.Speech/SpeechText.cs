namespace Beutl.Speech;

/// <summary>What differs in the text of the languages.</summary>
public static class SpeechText
{
    /// <summary>
    /// Whether a letter is of a script without spaces between words, Chinese or Japanese, whose letters are also about twice as wide as those
    /// of the others.
    /// </summary>
    public static bool IsWithoutSpaces(char letter)
        => letter is >= '\u3040' and <= '\u30FF' or >= '\u3400' and <= '\u4DBF' or >= '\u4E00' and <= '\u9FFF' or >= '\uF900' and <= '\uFAFF'
            or >= '\uD840' and <= '\uD88F' or >= '\u31F0' and <= '\u31FF' or >= '\uFF66' and <= '\uFF9F' or '々';

    /// <summary>Whether a letter takes as much room as two of the Latin alphabet.</summary>
    public static bool IsWide(char letter)
        => IsWithoutSpaces(letter) || letter is >= '\uAC00' and <= '\uD7AF' or >= '\u3000' and <= '\u303F' or >= '\uFF01' and <= '\uFF60';

    /// <summary>Whether a text goes from the right to the left, as Arabic does, by its first letter.</summary>
    public static bool IsRightToLeft(string text)
        => text.FirstOrDefault(char.IsLetter) is >= '\u0590' and <= '\u08FF' or >= '\uFB1D' and <= '\uFDFF' or >= '\uFE70' and <= '\uFEFF';

    /// <summary>Whether a sentence ends with a word.</summary>
    public static bool EndsSentence(string word)
    {
        ReadOnlySpan<char> text = word.AsSpan().TrimEnd().TrimEnd("\"'”’»)」』）");
        return text is [.., '。' or '?' or '？' or '!' or '！' or '؟']
            // Not after a title or an initial, such as "Dr." and "J."
            || (text is [.., var last, '.'] && last != '.' && !(text.Length <= 4 && char.IsUpper(text[0]) && IsAbbreviation(text[..^1])));
    }

    /// <summary>Whether there is a pause in a sentence after a word, by its punctuation.</summary>
    public static bool EndsClause(string word) => word.AsSpan().TrimEnd() is [.., '、' or ',' or '，' or '،' or ';' or '；' or ':' or '：'];

    internal static bool HasSound(string text) => text.Any(static letter => char.IsLetterOrDigit(letter) || char.IsSurrogate(letter));

    private static bool IsAbbreviation(ReadOnlySpan<char> word)
        => word.Length == 1 || word is "Mr" or "Mrs" or "Ms" or "Dr" or "St" or "Sr" or "Sra" or "Jr" or "Hr" or "Fr" or "Nr" or "No";
}

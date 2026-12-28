namespace Beutl.Media.TextFormatting;

// A reading over a part of a text, its base. The texts that make up the base hold the same instance.
internal sealed class TextRuby(string reading)
{
    // A reading is drawn like its base, at half its size, which also halves the width of the stroke.
    public const float Scale = 0.5f;

    // A letter stands in a square of its size, which fonts for Japanese place this far above the baseline. In vertical text the
    // square is in the middle of the column. The square of the reading touches that of the base.
    private const float SquareAscent = 0.88f;

    public string Reading { get; } = reading;

    // How far the baseline of the reading, or the middle of its column, is from that of a base of the size.
    public static float GetShift(float size, bool vertical)
        => size * (vertical ? (1 + Scale) / 2 : SquareAscent + Scale * (1 - SquareAscent));

    // How far the reading reaches from the baseline of a base of the size, or from the middle of its column.
    public static float GetReach(float size, bool vertical) => size * (vertical ? 0.5f + Scale : SquareAscent + Scale);

    // The room that a reading, longer than its base by excess, needs at one end of the base. It goes over half of a letter there
    // that no one takes it for the reading of, so that two readings with one letter between them do not touch.
    public static float GetRoom(float excess, char letter, float advance)
        => MathF.Max(0, excess / 2 - (CanGoOver(letter) ? advance / 2 : 0));

    private static bool CanGoOver(char letter)
        => letter is >= '\u3041' and <= '\u30FF' || char.IsPunctuation(letter) || char.IsWhiteSpace(letter);
}

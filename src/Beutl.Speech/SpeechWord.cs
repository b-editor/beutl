namespace Beutl.Speech;

/// <summary>Something that was said, as short as one would select it.</summary>
/// <param name="Text">The letters, with the punctuation after them.</param>
/// <param name="Start">Where it begins in the sound, in seconds.</param>
/// <param name="End">Where it ends.</param>
/// <param name="IsFiller">Whether it only fills a pause, such as えーと.</param>
public sealed record SpeechWord(string Text, double Start, double End, bool IsFiller = false);

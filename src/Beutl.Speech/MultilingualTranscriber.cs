using System.Collections.Frozen;
using System.Text;

namespace Beutl.Speech;

// The words of a piece of sound in another language than Japanese. Whatever language it is told, it writes down the one that is spoken. Only
// the filler words depend on it, as what fills a pause in one language is a word in another one: "um" is a number in Portuguese.
internal sealed class MultilingualTranscriber(string models, string language) : SpeechTranscriber
{
    private static readonly FrozenDictionary<string, FrozenSet<string>> s_fillers = new Dictionary<string, string>
    {
        ["en"] = "uh uhh um umm uhm er erm hm hmm mm mmm",
        ["fr"] = "euh heu hum hm hmm mmm",
        ["de"] = "äh ähm öh öhm hm hmm mmm",
        ["es"] = "eh em ehm mmm hm hmm",
        ["it"] = "eh ehm uhm mmm hm hmm",
        ["pt"] = "ah éh hã hum ahn mmm hm hmm",
        ["nl"] = "uh uhm eh ehm hm hmm mmm",
        ["pl"] = "yyy yy eee ee yhm mmm hm hmm",
        ["el"] = "εε εεε εμ χμ μμμ",
        ["vi"] = "ờ ờm ừm hmm",
        ["ar"] = "آه اه إه امم اممم",
        ["ko"] = "음 으음 어 엄 에",
        ["zh"] = "嗯 呃 唔",
    }.ToFrozenDictionary(static pair => pair.Key, static pair => pair.Value.Split(' ').ToFrozenSet());

    private readonly CohereModel _recognizer = new(models);
    private readonly WordAligner _aligner = new(Path.Combine(models, WordAligner.TokensFile));

    public override int MaximumLength => 35 * SpeechFeatures.SampleRate;

    public override void Dispose() => _recognizer.Dispose();

    public override IReadOnlyList<SpeechWord> Transcribe(ReadOnlySpan<float> samples, CancellationToken cancellationToken)
    {
        (IReadOnlyList<string> pieces, WordScores scores) = _recognizer.Recognize(samples, language, cancellationToken);
        List<string> words = Divide(pieces);
        if (words.Count == 0)
            return [];
        cancellationToken.ThrowIfCancellationRequested();
        double length = samples.Length / (double)SpeechFeatures.SampleRate;
        // Without times of their own the letters share the sound evenly.
        double share = length / Math.Max(1, words.Sum(static word => word.Length));
        (double Start, double End)?[]? times = _aligner.Align(words, scores);
        var result = new List<SpeechWord>();
        double at = 0;
        for (int i = 0; i < words.Count; i++)
        {
            (double start, double end) = times == null ? (at, at + words[i].Length * share) : times[i] ?? (at, at);
            result.Add(new SpeechWord(words[i], Math.Min(start, length), Math.Min(end, length), IsFiller(words[i], language)));
            at = end;
        }

        return result;
    }

    // The words with the punctuation and the space after them, so that together they are the text. Chinese and Japanese have no spaces, and
    // what the recognizer writes at once is a word there.
    internal static List<string> Divide(IReadOnlyList<string> pieces)
    {
        var words = new List<StringBuilder>();
        bool continues = false;
        foreach (string piece in pieces)
        {
            string text = piece.Replace("\uFFFD", "");
            if (text.Trim().Length == 0)
            {
                continues &= text.Length == 0;
                continue;
            }

            bool isApart = words.Count > 0 && (SpeechText.IsWithoutSpaces(text.AsSpan().Trim()[0])
                || SpeechText.IsWithoutSpaces(words[^1].ToString().LastOrDefault(char.IsLetterOrDigit)));
            if (!continues || char.IsWhiteSpace(text[0]) || (isApart && SpeechText.HasSound(text)))
                words.Add(new StringBuilder());
            words[^1].Append(text.Trim());
            continues = true;
        }

        var result = new List<string>();
        foreach (string word in words.Select(static word => word.ToString()))
        {
            string space = SpeechText.IsWithoutSpaces(word.LastOrDefault(static letter => !char.IsPunctuation(letter))) ? "" : " ";
            // A mark that stands alone, as before a question mark in French. At the start it belongs to nothing that was said.
            if (SpeechText.HasSound(word))
                result.Add(word + space);
            else if (result.Count > 0)
                result[^1] += word + space;
        }

        return result;
    }

    internal static bool IsFiller(string word, string language)
        => s_fillers.TryGetValue(language, out FrozenSet<string>? fillers)
            && fillers.Contains(new string([.. word.Where(static letter => !char.IsPunctuation(letter) && !char.IsWhiteSpace(letter))]).ToLowerInvariant());
}

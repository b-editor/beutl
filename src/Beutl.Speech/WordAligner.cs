using System.Globalization;
using System.Text;

namespace Beutl.Speech;

// Finds where in the sound the words of a text are, from what the recognizer has heard, in the two steps that its makers describe: the
// likeliest way through the tokens of the words, to 80 ms, and then the likeliest edges near it, to 10 ms.
internal sealed class WordAligner(string tokens)
{
    public const string TokensFile = "alignment_tokenizer.json";
    // In hundredths of a second.
    private const int Reach = 48;
    private const int ShortestWord = 6;
    private const double PenaltyPerFrame = 0.05;
    private const double FrameSeconds = SpeechFeatures.HopSize / (double)SpeechFeatures.SampleRate;
    private readonly BpeTokenizer _tokens = new(tokens);

    // The start and end of each word in seconds, null for one that nothing is heard of. Null for all when there is not enough sound for them.
    public (double Start, double End)?[]? Align(IReadOnlyList<string> words, WordScores scores)
    {
        int blank = _tokens.GetId(BpeTokenizer.WordStart.ToString());
        int[][] tokens = [.. words.Select(word => _tokens.Encode(Prepare(word)).Where(token => token != blank).ToArray())];
        int[] all = [.. tokens.SelectMany(static word => word)];
        if (all.Length == 0)
            return new (double, double)?[words.Count];
        // For fast speech every step is taken twice.
        int split = 1;
        (int First, int Last)[]? path = PhonemeAligner.FindPath(scores.Tokens, scores.Steps, scores.Classes, all, blank);
        if (path == null)
            path = PhonemeAligner.FindPath(scores.Tokens, scores.Steps * (split = 2), scores.Classes, all, blank, split);
        if (path == null)
            return null;

        int stepFrames = CohereModel.Subsampling / split;
        var rough = new List<(int Start, int End)>();
        int at = 0;
        foreach (int[] word in tokens)
        {
            if (word.Length > 0)
                rough.Add((path[at].First * stepFrames, (path[at + word.Length - 1].Last + 1) * stepFrames));
            at += word.Length;
        }

        (int Start, int End)[] places = PlaceEdges(scores.Boundaries, scores.Frames, rough) ?? [.. rough];
        int next = 0;
        return [.. tokens.Select(word => word.Length == 0 ? ((double, double)?)null
            : (places[next].Start * FrameSeconds, Math.Min(places[next++].End, scores.Frames) * FrameSeconds))];
    }

    // The letters and digits of a word, as the tokens have them.
    internal static string Prepare(string word)
    {
        Rune[] letters = [.. word.Normalize(NormalizationForm.FormKC).ToLowerInvariant().Replace("ß", "ss").Replace('ς', 'σ').EnumerateRunes()];
        var text = new StringBuilder().Append(BpeTokenizer.WordStart);
        for (int i = 0; i < letters.Length; i++)
        {
            bool isPoint = letters[i].Value is '.' or '\u066B' && i > 0 && i + 1 < letters.Length && IsDigit(letters[i - 1]) && IsDigit(letters[i + 1]);
            if (isPoint)
                text.Append('.');
            else if (Rune.IsLetterOrDigit(letters[i]) || Rune.GetUnicodeCategory(letters[i]) is UnicodeCategory.NonSpacingMark
                or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark or UnicodeCategory.LetterNumber or UnicodeCategory.OtherNumber)
                text.Append(letters[i].ToString());
        }

        return text.ToString();

        static bool IsDigit(Rune rune) => Rune.GetUnicodeCategory(rune) is UnicodeCategory.DecimalDigitNumber or UnicodeCategory.OtherNumber;
    }

    // The likeliest edges in the order of the words, each one near where it was found roughly. Null when they do not fit there.
    internal static (int Start, int End)[]? PlaceEdges(ReadOnlySpan<float> boundaries, int frames, IReadOnlyList<(int Start, int End)> rough)
    {
        // One place more, where the last word can end.
        int places = frames + 1;
        var ways = new (int First, int[] From)[rough.Count * 2];
        double[] before = [];
        int beforeFirst = 0;
        for (int edge = 0; edge < ways.Length; edge++)
        {
            bool isEnd = edge % 2 == 1;
            int anchor = isEnd ? rough[edge / 2].End : rough[edge / 2].Start;
            int first = Math.Max(0, anchor - Reach);
            int count = Math.Min(places - 1, anchor + Reach) - first + 1;
            if (count <= 0)
                return null;
            var values = new double[count];
            var from = new int[count];
            // The best place of the edge before, among those that leave room.
            (double best, int bestAt, int seen) = (double.NegativeInfinity, 0, 0);
            for (int i = 0; i < count; i++)
            {
                int place = first + i;
                if (edge > 0)
                {
                    for (int room = place - (isEnd ? ShortestWord : 0) - beforeFirst; seen <= room && seen < before.Length; seen++)
                    {
                        if (before[seen] >= best)
                            (best, bestAt) = (before[seen], seen);
                    }
                }

                float score = boundaries[Math.Min(place, frames - 1) * 2 + (isEnd ? 1 : 0)];
                values[i] = (edge > 0 ? best : 0) + ToLogarithm(score) - PenaltyPerFrame * Math.Abs(place - anchor);
                from[i] = bestAt;
            }

            if (values.All(double.IsNegativeInfinity))
                return null;
            ways[edge] = (first, from);
            (before, beforeFirst) = (values, first);
        }

        var edges = new int[ways.Length];
        int at = Array.IndexOf(before, before.Max());
        for (int edge = ways.Length - 1; edge >= 0; edge--)
        {
            edges[edge] = ways[edge].First + at;
            at = ways[edge].From[at];
        }

        return [.. Enumerable.Range(0, rough.Count).Select(word => (edges[word * 2], edges[word * 2 + 1]))];

        // Of the probability that a score stands for.
        static double ToLogarithm(double score) => Math.Min(score, 0) - Math.Log(1 + Math.Exp(-Math.Abs(score)));
    }
}

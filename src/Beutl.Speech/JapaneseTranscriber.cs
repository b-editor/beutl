using System.Text;
using System.Text.RegularExpressions;

namespace Beutl.Speech;

// The words of a piece of sound with their times: the recognizer says what they are, the dictionary where one ends and how it is
// pronounced, and the phoneme model where in the sound that is.
internal sealed partial class JapaneseTranscriber(string recognizer, string aligner, string dictionary) : IDisposable
{
    // The longest piece that the recognizer gets at once.
    public const int MaximumLength = 20 * SpeechFeatures.SampleRate;
    private const int CutRange = 6 * SpeechFeatures.SampleRate;
    private const int LevelSize = SpeechFeatures.SampleRate / 100;
    // A drawn out vowel goes on after the phoneme model has heard it.
    private const double MaximumTail = 0.5;
    private const float QuietDecibels = 26;
    private readonly HaasModel _recognizer = new(recognizer);
    private readonly PhonemeAligner _aligner = new(aligner);
    private readonly JapaneseDictionary _dictionary = new(dictionary);

    public void Dispose()
    {
        _recognizer.Dispose();
        _aligner.Dispose();
        _dictionary.Dispose();
    }

    // How much of the sound to take next: up to its quietest place near the longest that is possible, so that no word is cut in two.
    public static int FindPieceLength(ReadOnlySpan<float> samples)
    {
        if (samples.Length <= MaximumLength)
            return samples.Length;
        float[] levels = MeasureLevels(samples[(MaximumLength - CutRange)..MaximumLength]);
        const int Width = 20;
        double sum = 0;
        for (int i = 0; i < Width; i++)
            sum += levels[i];
        (double best, int at) = (sum, 0);
        for (int i = Width; i < levels.Length; i++)
        {
            sum += levels[i] - levels[i - Width];
            if (sum <= best)
                (best, at) = (sum, i - Width + 1);
        }

        return MaximumLength - CutRange + (at + Width / 2) * LevelSize;
    }

    public IReadOnlyList<SpeechWord> Transcribe(ReadOnlySpan<float> samples, CancellationToken cancellationToken)
    {
        string text = _recognizer.Recognize(samples, cancellationToken);
        List<Word> words = Split(text);
        if (words.Count == 0)
            return [];

        var phonemes = new List<int>();
        foreach (Word word in words)
        {
            word.FirstPhoneme = phonemes.Count;
            phonemes.AddRange(word.Phonemes);
        }

        cancellationToken.ThrowIfCancellationRequested();
        double length = samples.Length / (double)SpeechFeatures.SampleRate;
        SetTimes(words, _aligner.Align(samples, phonemes), length);
        ExtendToQuiet(words, MeasureLevels(samples), length);
        return [.. words.Select(static word => new SpeechWord(word.Text.ToString(), word.Start, word.End, word.IsFiller))];
    }

    private List<Word> Split(string text)
    {
        text = text.Normalize(NormalizationForm.FormKC);
        (string reading, int[] origins) = ToReading(text);
        var words = new List<Word>();
        bool isAfterPrefix = false;
        string before = "";
        foreach (JapaneseMorpheme morpheme in _dictionary.Split(reading))
        {
            int start = origins[morpheme.Start];
            int end = origins[morpheme.Start + morpheme.Length];
            ReadOnlySpan<char> surface = text.AsSpan(start, Math.Max(0, end - start));
            // The later parts of a number have no letters of their own, but are heard.
            bool isSymbol = morpheme.PartOfSpeech == "記号"
                || (!surface.IsEmpty && surface.ToString().All(static c => char.IsPunctuation(c) || char.IsWhiteSpace(c)));
            bool isFiller = !isSymbol && IsFiller(morpheme, surface, end < text.Length ? text[end] : '、');
            bool continues = words.Count > 0
                && (isSymbol || (!isFiller && !words[^1].IsFiller
                    && (isAfterPrefix || morpheme.PartOfSpeech is "助詞" or "助動詞" || morpheme.Detail is "接尾" or "非自立"
                        || (morpheme.Detail == "数" && before == "数")
                        || (before == "サ変接続" && surface is "し" or "する" or "すれ" or "さ" or "せ" or "しろ")
                        || surface.IsEmpty)));
            if (!continues)
                words.Add(new Word { IsFiller = isFiller });
            Word word = words[^1];
            word.Text.Append(surface.ToString().Replace(" ", ""));
            if (!isSymbol)
            {
                ReadOnlySpan<char> spoken = reading.AsSpan(morpheme.Start, morpheme.Length);
                List<int> sounds = morpheme.Pronunciation is { } kana ? JapanesePhonemes.FromKana(kana) : [];
                word.Phonemes.AddRange(sounds.Count > 0 ? sounds : JapanesePhonemes.FromText(spoken));
                isAfterPrefix = morpheme.PartOfSpeech == "接頭詞";
            }

            before = morpheme.Detail;
        }

        // Punctuation at the start belongs to nothing that was said.
        words.RemoveAll(static word => word.Text.Length == 0 || word.Text.ToString().All(char.IsPunctuation));
        return words;
    }

    private static bool IsFiller(JapaneseMorpheme morpheme, ReadOnlySpan<char> surface, char next)
        => SureFiller().IsMatch(surface)
            || (surface.SequenceEqual("あの") && (morpheme.PartOfSpeech == "フィラー" || next is '、' or '。'));

    [GeneratedRegex("^(え[ーえぇ]+|え[ーえぇ]*っ?とー*|あの[ーうぉ]+|んー+|うーんー*)$")]
    private static partial Regex SureFiller();

    // How the dictionary writes it: wide letters, and numbers in kanji. The second array has the place in the text for each letter.
    private static (string Reading, int[] Origins) ToReading(string text)
    {
        var reading = new StringBuilder();
        var origins = new List<int>();
        for (int i = 0; i < text.Length;)
        {
            if (char.IsAsciiDigit(text[i]))
            {
                int end = i;
                while (end < text.Length && (char.IsAsciiDigit(text[end])
                    || (text[end] == ',' && end + 1 < text.Length && char.IsAsciiDigit(text[end + 1]))))
                {
                    end++;
                }

                string kanji = ToKanji(text[i..end].Replace(",", ""));
                for (int k = 0; k < kanji.Length; k++)
                {
                    reading.Append(kanji[k]);
                    // All of the number goes to the word that has its last part.
                    origins.Add(k == 0 ? i : end);
                }

                i = end;
                continue;
            }

            reading.Append(text[i] is >= '!' and <= '~' ? (char)(text[i] + 0xfee0) : text[i] == ' ' ? '　' : text[i]);
            origins.Add(i);
            i++;
        }

        origins.Add(text.Length);
        return (reading.ToString(), [.. origins]);
    }

    internal static string ToKanji(string digits)
    {
        const string Digits = "〇一二三四五六七八九";
        if (digits.Length > 12 || (digits.Length > 1 && digits[0] == '0'))
            return string.Concat(digits.Select(static digit => Digits[digit - '0']));
        long number = long.Parse(digits);
        if (number == 0)
            return "零";
        var kanji = new StringBuilder();
        foreach ((long unit, string name) in new[] { (100_000_000L, "億"), (10_000L, "万"), (1L, "") })
        {
            int part = (int)(number / unit);
            number %= unit;
            if (part == 0)
                continue;
            foreach ((int size, string sizeName) in new[] { (1000, "千"), (100, "百"), (10, "十"), (1, "") })
            {
                int digit = part / size;
                part %= size;
                if (digit == 0)
                    continue;
                if (digit > 1 || size == 1)
                    kanji.Append(Digits[digit]);
                kanji.Append(sizeName);
            }

            kanji.Append(name);
        }

        return kanji.ToString();
    }

    private static void SetTimes(List<Word> words, (double Start, double End)[]? phonemes, double length)
    {
        // Without times of their own the letters share the sound evenly.
        double letters = Math.Max(1, words.Sum(static word => word.Text.Length));
        double at = 0;
        foreach (Word word in words)
        {
            if (phonemes != null && word.Phonemes.Count > 0)
            {
                word.Start = phonemes[word.FirstPhoneme].Start;
                word.End = phonemes[word.FirstPhoneme + word.Phonemes.Count - 1].End;
                word.HasTimes = true;
            }
            else if (phonemes == null)
            {
                word.Start = at / letters * length;
                word.End = (at + word.Text.Length) / letters * length;
                word.HasTimes = true;
            }

            at += word.Text.Length;
        }

        // One of which nobody knows how it sounds is between its neighbors.
        for (int i = 0; i < words.Count; i++)
        {
            if (words[i].HasTimes)
                continue;
            int last = i;
            while (last + 1 < words.Count && !words[last + 1].HasTimes)
                last++;
            double from = i > 0 ? words[i - 1].End : 0;
            double to = last + 1 < words.Count ? words[last + 1].Start : length;
            double step = Math.Max(0, to - from) / (last - i + 1);
            for (int k = i; k <= last; k++)
                (words[k].Start, words[k].End, words[k].HasTimes) = (from + (k - i) * step, from + (k - i + 1) * step, true);
        }
    }

    private static void ExtendToQuiet(List<Word> words, float[] levels, double length)
    {
        if (levels.Length == 0)
            return;
        float[] sorted = [.. levels.Order()];
        float quiet = sorted[(int)(sorted.Length * 0.95)] - QuietDecibels;
        for (int i = 0; i < words.Count; i++)
        {
            double limit = Math.Min(i + 1 < words.Count ? words[i + 1].Start : length, words[i].End + MaximumTail);
            int level = (int)(words[i].End * 100);
            while (level < levels.Length && level < limit * 100 && levels[level] > quiet)
                level++;
            words[i].End = Math.Max(words[i].Start, Math.Min(limit, Math.Max(words[i].End, level / 100.0)));
        }
    }

    // In decibels, every 10 ms.
    private static float[] MeasureLevels(ReadOnlySpan<float> samples)
    {
        var levels = new float[samples.Length / LevelSize];
        for (int i = 0; i < levels.Length; i++)
        {
            float sum = 0;
            foreach (float sample in samples.Slice(i * LevelSize, LevelSize))
                sum += sample * sample;
            levels[i] = 10 * MathF.Log10(sum / LevelSize + 1e-9f);
        }

        return levels;
    }

    private sealed class Word
    {
        public StringBuilder Text { get; } = new();
        public List<int> Phonemes { get; } = [];
        public int FirstPhoneme { get; set; }
        public bool IsFiller { get; init; }
        public double Start { get; set; }
        public double End { get; set; }
        public bool HasTimes { get; set; }
    }
}

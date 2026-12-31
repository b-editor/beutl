namespace Beutl.Speech;

// Writes down a piece of sound, as words with their times in it.
internal abstract class SpeechTranscriber : IDisposable
{
    protected const int LevelSize = SpeechFeatures.SampleRate / 100;
    private const int CutRange = 6 * SpeechFeatures.SampleRate;
    // A shorter piece at the end is heard badly: a word that is alone there may be left out.
    private const int ShortestRest = 12 * SpeechFeatures.SampleRate;

    // The longest piece that the recognizer gets at once.
    public abstract int MaximumLength { get; }

    public abstract IReadOnlyList<SpeechWord> Transcribe(ReadOnlySpan<float> samples, CancellationToken cancellationToken);

    public abstract void Dispose();

    // How much of the sound to take next: up to its quietest place near the longest that is possible, so that no word is cut in two. The rest
    // is all that there is to listen to from here on, which can be longer than what was read of it.
    public static int FindPieceLength(ReadOnlySpan<float> samples, int maximum, int rest)
    {
        if (samples.Length <= maximum)
            return samples.Length;
        int end = rest - maximum < ShortestRest ? Math.Min(maximum, (rest + CutRange) / 2) : maximum;
        float[] levels = MeasureLevels(samples[(end - CutRange)..end]);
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

        return end - CutRange + (at + Width / 2) * LevelSize;
    }

    protected static float[] MeasureLevels(ReadOnlySpan<float> samples)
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
}

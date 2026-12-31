using Beutl.Matting;
using Microsoft.ML.OnnxRuntime;

namespace Beutl.Speech;

// Finds where in the sound each phoneme of a text is, with a model that hears the phonemes of Japanese every 20 ms. The recognizer itself
// knows the times of its words to 80 ms only, which is enough to damage the word before a cut.
internal sealed class PhonemeAligner(string model) : IDisposable
{
    private const double Step = 0.02;
    // Before and after, as the model hears the edges of the sound badly.
    private const int Margin = SpeechFeatures.SampleRate / 10;
    // What it says is that much late, measured with voices whose sounds have known times.
    private const double Delay = 0.02;
    private const int Blank = 0;
    private readonly InferenceSession _session = OnnxRuntimeLibrary.CreateSession(model, onGpu: false);

    public void Dispose() => _session.Dispose();

    // The start and end of each phoneme in seconds, or null when there is not enough sound for them.
    public (double Start, double End)[]? Align(ReadOnlySpan<float> samples, IReadOnlyList<int> phonemes)
    {
        if (phonemes.Count == 0)
            return [];
        var padded = new float[samples.Length + 2 * Margin];
        samples.CopyTo(padded.AsSpan(Margin));
        using var options = new RunOptions();
        using OrtValue input = OrtValue.CreateTensorValueFromMemory(padded, [1, padded.Length]);
        using IDisposableReadOnlyCollection<OrtValue> outputs = _session.Run(options, ["input_values"], [input], ["logits"]);
        long[] shape = outputs[0].GetTensorTypeAndShape().Shape;
        (int steps, int classes) = ((int)shape[1], (int)shape[2]);
        float[] scores = outputs[0].GetTensorDataAsSpan<float>().ToArray();
        for (int step = 0; step < steps; step++)
            ToLogarithms(scores.AsSpan(step * classes, classes));
        if (FindPath(scores, steps, classes, phonemes) is not { } path)
            return null;

        double limit = samples.Length / (double)SpeechFeatures.SampleRate;
        return [.. path.Select(range => (
            Math.Clamp(range.First * Step - 0.1 - Delay, 0, limit),
            Math.Clamp((range.Last + 1) * Step - 0.1 - Delay, 0, limit)))];
    }

    private static void ToLogarithms(Span<float> values)
    {
        float largest = float.NegativeInfinity;
        foreach (float value in values)
            largest = Math.Max(largest, value);
        double sum = 0;
        foreach (float value in values)
            sum += Math.Exp(value - largest);
        float total = largest + (float)Math.Log(sum);
        foreach (ref float value in values)
            value -= total;
    }

    // The likeliest way through: no sound, the first phoneme, no sound, the second one, and so on, where each lasts one step or more and no
    // sound can be left out between two different phonemes. The first and last step of each phoneme. There can be several steps to each
    // row of scores.
    internal static (int First, int Last)[]? FindPath(
        ReadOnlySpan<float> scores, int steps, int classes, IReadOnlyList<int> phonemes, int blank = Blank, int stepsPerRow = 1)
    {
        int states = phonemes.Count * 2 + 1;
        int repeated = 0;
        for (int i = 1; i < phonemes.Count; i++)
        {
            if (phonemes[i] == phonemes[i - 1])
                repeated++;
        }

        if (steps < phonemes.Count + repeated)
            return null;

        var current = new float[states];
        var previous = new float[states];
        var moves = new byte[steps * states];
        Array.Fill(previous, float.NegativeInfinity);
        previous[0] = scores[blank];
        previous[1] = scores[phonemes[0]];
        for (int step = 1; step < steps; step++)
        {
            ReadOnlySpan<float> row = scores.Slice(step / stepsPerRow * classes, classes);
            for (int state = 0; state < states; state++)
            {
                float best = previous[state];
                byte move = 0;
                if (state > 0 && previous[state - 1] > best)
                    (best, move) = (previous[state - 1], 1);
                if (state > 1 && state % 2 == 1 && phonemes[state / 2] != phonemes[state / 2 - 1] && previous[state - 2] > best)
                    (best, move) = (previous[state - 2], 2);
                current[state] = best + row[state % 2 == 0 ? blank : phonemes[state / 2]];
                moves[step * states + state] = move;
            }

            (current, previous) = (previous, current);
        }

        int at = previous[states - 1] >= previous[states - 2] ? states - 1 : states - 2;
        if (float.IsNegativeInfinity(previous[at]))
            return null;
        var ranges = new (int First, int Last)[phonemes.Count];
        Array.Fill(ranges, (-1, -1));
        for (int step = steps - 1; step >= 0; step--)
        {
            if (at % 2 == 1)
                ranges[at / 2] = (step, ranges[at / 2].Last < 0 ? step : ranges[at / 2].Last);
            at -= moves[step * states + at];
        }

        return ranges;
    }
}

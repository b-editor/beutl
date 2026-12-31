using Beutl.Audio;
using Beutl.Audio.Graph;
using Beutl.Media;

namespace Beutl.Editor.Services;

// How loud an element is by itself, with its volume and its effects. What stands far out of a voice for a moment, such as a knock on the
// table, hardly counts, as it would make the whole recording look louder than the voice in it is.
internal sealed class ElementLoudness(IReadOnlyList<double[]> blocks, double peakDb)
{
    // The peaks of a voice stay below this much over its loudness. Measured with interviews: holding back what is above changes the
    // loudness of speech by 0.2 dB at most, and a loud knock adds 0.5 dB to four seconds of it in place of up to 5 dB.
    private const double VoicePeakDb = 17;

    // The true peak, which can be above 0.
    public double PeakDb => peakDb;

    // The loudness of all parts together, or null where nothing is heard for at least 0.4 seconds.
    public static double? Integrate(IReadOnlyCollection<ElementLoudness> parts)
    {
        double[] all = [.. parts.SelectMany(part => part.Blocks(0))];
        if (LoudnessBlocks.Integrate(all) is not { } whole) return null;

        // How much is held back depends on the loudness, which gets lower by it.
        var limited = new double?[ElementLoudnessMeter.LimitCount + 1];
        double loudness = whole;
        for (int i = 0; i < 4; i++) loudness = LimitedTo(loudness + VoicePeakDb);
        return loudness;

        double LimitedTo(double limitDb)
        {
            // Above the highest limit, nothing is held back.
            double position = Math.Max(-1, (ElementLoudnessMeter.HighestLimitDb - limitDb) / ElementLoudnessMeter.LimitStepDb);
            int above = Math.Min((int)Math.Floor(position), ElementLoudnessMeter.LimitCount - 1);
            int below = Math.Min(above + 1, ElementLoudnessMeter.LimitCount - 1);
            double high = At(above + 1);
            return high + ((At(below + 1) - high) * Math.Min(1, position - above));
        }

        double At(int index)
            => limited[index] ??= LoudnessBlocks.Integrate([.. parts.SelectMany(part => part.Blocks(index))]) ?? whole;
    }

    private double[] Blocks(int index) => blocks[index];
}

// Measures one element in one pass: its loudness as it is, and what is left of it below a few limits.
internal sealed class ElementLoudnessMeter
{
    public const double HighestLimitDb = 6;
    public const double LimitStepDb = 4;
    public const int LimitCount = 13;
    private const int BlockSize = 8;

    private readonly KWeightedEnergy _energy;
    private readonly LoudnessBlocks _whole;
    private readonly MixPeaks _peaks;
    private readonly Limit[] _limits;
    // The energies of the blocks that the limiters look ahead of.
    private readonly double[] _pending;
    private long _blocks;
    private double _blockEnergy;
    private float _blockPeak;
    private int _blockSamples;
    private float _peak;

    public ElementLoudnessMeter(int sampleRate, AudioChannelLayout layout)
    {
        _energy = new KWeightedEnergy(sampleRate, layout);
        _whole = new LoudnessBlocks(sampleRate);
        _peaks = new MixPeaks(layout.ChannelCount);
        _limits =
        [
            .. Enumerable.Range(0, LimitCount).Select(i => new Limit(
                (float)Math.Pow(10, -(HighestLimitDb - (i * LimitStepDb)) / 20),
                new LimiterGain((double)sampleRate / BlockSize, reach: 1),
                new LoudnessBlocks(sampleRate))),
        ];
        _pending = new double[_limits[0].Limiter.Delay + 1];
    }

    public void Append(AudioBuffer samples, int count)
    {
        ReadOnlySpan<double> energy = _energy.Measure(samples, count);
        ReadOnlySpan<float> peaks = _peaks.Measure(samples, count);
        _whole.Append(energy);
        for (int i = 0; i < count; i++)
        {
            _blockEnergy += energy[i];
            if (peaks[i] > _blockPeak) _blockPeak = peaks[i];
            if (++_blockSamples == BlockSize) FinishBlock();
        }
    }

    public ElementLoudness Finish()
    {
        // The limiters still hold the last blocks.
        for (int i = 0; i < _pending.Length; i++) FinishBlock();
        const int Momentary = 4;
        return new ElementLoudness(
            [_whole.Measure(Momentary), .. _limits.Select(limit => limit.Loudness.Measure(Momentary))],
            20 * Math.Log10(Math.Max(_peak, 1e-6f)));
    }

    private void FinishBlock()
    {
        int length = _pending.Length;
        _pending[_blocks % length] = _blockEnergy;
        // The oldest one, which the gains of now are for.
        double energy = _pending[(_blocks + 1) % length];
        foreach (Limit limit in _limits)
        {
            float gain = limit.Limiter.Next(_blockPeak * limit.Factor);
            if (_blocks >= length - 1) limit.Loudness.Append(energy * gain * gain, BlockSize);
        }

        if (_blockPeak > _peak) _peak = _blockPeak;
        _blocks++;
        (_blockEnergy, _blockPeak, _blockSamples) = (0, 0, 0);
    }

    // Factor brings the limit to 1, where the limiter has its own.
    private sealed record Limit(float Factor, LimiterGain Limiter, LoudnessBlocks Loudness);
}

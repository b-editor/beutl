using Beutl.Audio;
using Beutl.Engine;
using Beutl.Media;

namespace Beutl.Editor.Services;

// Measures a signal fed in blocks of any size, and its sections in the same pass.
internal sealed class AudioLoudnessMeasurement
{
    private readonly int _sampleRate;
    private readonly AudioChannelLayout _layout;
    private readonly AudioLoudnessOptions _options;
    private readonly KWeightedEnergy _energy;
    private readonly AudioLoudnessAccumulator _overall;
    private readonly SectionRange[]? _sections;
    private long _position;

    public AudioLoudnessMeasurement(int sampleRate, AudioChannelLayout layout, AudioLoudnessOptions options)
    {
        _sampleRate = sampleRate;
        _layout = layout;
        _options = options;
        _energy = new KWeightedEnergy(sampleRate, layout);
        _overall = new AudioLoudnessAccumulator(sampleRate, layout.ChannelCount);
        _sections = options.Sections?
            .Select(section => new SectionRange(
                section,
                ToPosition(section.StartSeconds),
                ToPosition(section.EndSeconds),
                new AudioLoudnessAccumulator(sampleRate, layout.ChannelCount)))
            .ToArray();
    }

    public void Append(AudioBuffer samples, int count)
    {
        ReadOnlySpan<double> energy = _energy.Measure(samples, count);
        _overall.Append(samples, energy, 0, count);
        foreach (SectionRange section in _sections ?? [])
        {
            int start = (int)Math.Clamp(section.Start - _position, 0, count);
            int end = (int)Math.Clamp(section.End - _position, 0, count);
            if (start < end)
                section.Accumulator.Append(samples, energy, start, end - start);
        }

        _position += count;
    }

    public AudioLoudnessAnalysis Finish()
    {
        return new AudioLoudnessAnalysis(
            _sampleRate,
            _layout,
            _options.StartSeconds,
            _position / (double)_sampleRate,
            _overall.Finish(_options.StartSeconds, _options),
            _sections?
                .Where(section => section.Start < Math.Min(section.End, _position))
                .Select(section => new AudioLoudnessSectionResult(
                    section.Source.Name,
                    section.Source.Id,
                    ToSeconds(section.Start),
                    ToSeconds(Math.Min(section.End, _position)),
                    section.Accumulator.Finish(ToSeconds(section.Start), _options)))
                .ToArray());
    }

    private long ToPosition(double seconds)
        => (long)Math.Max(0, Math.Round((seconds - _options.StartSeconds) * _sampleRate));

    private double ToSeconds(long position) => _options.StartSeconds + (position / (double)_sampleRate);

    private sealed record SectionRange(
        AudioLoudnessSection Source, long Start, long End, AudioLoudnessAccumulator Accumulator);
}

// The BS.1770 energy of a signal per sample: each channel K-weighted, squared and scaled by its channel weight.
// The filters keep their state between blocks, unlike LoudnessMeter's, which start over on each one.
internal sealed class KWeightedEnergy
{
    private readonly Channel[] _channels;
    private double[] _filtered = [];
    private double[] _energy = [];

    public KWeightedEnergy(int sampleRate, AudioChannelLayout layout)
    {
        _channels = Enumerable.Range(0, layout.ChannelCount)
            .Select(index => new Channel(index, LoudnessChannelWeights.GetWeight(layout, index), new Biquad(), new Biquad()))
            .Where(channel => channel.Weight > 0)
            .ToArray();
        foreach (Channel channel in _channels)
        {
            KWeighting.ConfigurePair(sampleRate, channel.Pre, channel.Rlb);
        }
    }

    // The result is valid until the next call.
    public ReadOnlySpan<double> Measure(AudioBuffer samples, int count)
    {
        if (_energy.Length < count)
        {
            _filtered = new double[count];
            _energy = new double[count];
        }

        Span<double> filtered = _filtered.AsSpan(0, count);
        Span<double> energy = _energy.AsSpan(0, count);
        energy.Clear();
        foreach (Channel channel in _channels)
        {
            ReadOnlySpan<float> input = samples.GetChannelData(channel.Index)[..count];
            for (int i = 0; i < filtered.Length; i++)
            {
                // A NaN would stay in the filter state and lose the rest of the signal.
                filtered[i] = float.IsFinite(input[i]) ? input[i] : 0;
            }

            channel.Pre.Process(filtered, filtered);
            channel.Rlb.Process(filtered, filtered);
            for (int i = 0; i < filtered.Length; i++)
            {
                energy[i] += channel.Weight * filtered[i] * filtered[i];
            }
        }

        return energy;
    }

    private readonly record struct Channel(int Index, double Weight, Biquad Pre, Biquad Rlb);
}

// Collects the readings of one stretch of a signal: loudness per BS.1770-5 and EBU Tech 3341, loudness range per
// EBU Tech 3342, sample and true peak, clipping, and silence.
internal sealed class AudioLoudnessAccumulator
{
    // 0 dBFS in float audio = ±1.0. Use slightly below 1.0 as the trigger so that
    // values that round-trip through resampling/limiting still register.
    // Just below 1, so that 16-bit full scale (32767/32768) counts as clipped, as it does in the level meter.
    internal const float ClipThreshold = 0.999f;

    private const int MomentaryHops = 4;
    private const int ShortTermHops = 30;
    private const int BinsPerSecond = 50;

    private readonly int _sampleRate;
    private readonly TruePeakDetector.Accumulator[] _truePeaks;
    private readonly LoudnessBlocks _blocks;
    private readonly List<float> _binPeaks = [];
    private readonly int _binSize;

    private long _position;
    private float _binPeak;
    private int _binSamples;
    private long _clippedSamples;
    private long _firstClipped = long.MaxValue;

    public AudioLoudnessAccumulator(int sampleRate, int channels)
    {
        _sampleRate = sampleRate;
        _blocks = new LoudnessBlocks(sampleRate);
        _binSize = Math.Max(1, sampleRate / BinsPerSecond);
        _truePeaks = [.. Enumerable.Range(0, channels).Select(_ => new TruePeakDetector.Accumulator())];
    }

    // The energy holds the same samples as the buffer, from KWeightedEnergy.
    public void Append(AudioBuffer samples, ReadOnlySpan<double> energy, int offset, int count)
    {
        for (int channel = 0; channel < _truePeaks.Length; channel++)
        {
            _truePeaks[channel].Append(samples.GetChannelData(channel).Slice(offset, count));
        }

        AppendLevels(samples, offset, count);
        _blocks.Append(energy.Slice(offset, count));
        _position += count;
    }

    public AudioLoudnessMetrics Finish(double startSeconds, AudioLoudnessOptions options)
    {
        if (_binSamples > 0)
            FinishBin();

        double[] momentary = _blocks.Measure(MomentaryHops);
        double[] shortTerm = _blocks.Measure(ShortTermHops);
        return new AudioLoudnessMetrics(
            LoudnessBlocks.Integrate(momentary),
            MaxLufs(momentary),
            MaxLufs(shortTerm),
            MeasureRange(shortTerm),
            ToDecibels(_binPeaks.Where(float.IsFinite).DefaultIfEmpty().Max()),
            ToDecibels(_truePeaks.Max(peak => peak.Peak)),
            _clippedSamples,
            _clippedSamples > 0 ? startSeconds + (_firstClipped / (double)_sampleRate) : null,
            FindSilence(startSeconds, options));
    }

    private void AppendLevels(AudioBuffer samples, int offset, int count)
    {
        for (int done = 0; done < count;)
        {
            int length = Math.Min(count - done, _binSize - _binSamples);
            float peak = _binPeak;
            for (int channel = 0; channel < samples.ChannelCount; channel++)
            {
                ReadOnlySpan<float> block = samples.GetChannelData(channel).Slice(offset + done, length);
                for (int i = 0; i < block.Length; i++)
                {
                    float magnitude = MathF.Abs(block[i]);
                    // A NaN carries over to the whole bin, which SilenceDetector then never takes for silence.
                    peak = MathF.Max(peak, magnitude);
                    if (magnitude >= ClipThreshold)
                    {
                        _clippedSamples++;
                        _firstClipped = Math.Min(_firstClipped, _position + done + i);
                    }
                }
            }

            _binPeak = peak;
            _binSamples += length;
            done += length;
            if (_binSamples == _binSize)
                FinishBin();
        }
    }

    private void FinishBin()
    {
        _binPeaks.Add(_binPeak);
        _binPeak = 0;
        _binSamples = 0;
    }

    private static double? MeasureRange(double[] shortTerm)
    {
        double[] gated = LoudnessBlocks.Gate(shortTerm, relativeGateLu: -20);
        if (gated.Length == 0)
            return null;

        Array.Sort(gated);
        return LoudnessBlocks.ToLufs(Percentile(0.95)) - LoudnessBlocks.ToLufs(Percentile(0.10));

        double Percentile(double fraction)
            => gated[(int)Math.Round((gated.Length - 1) * fraction, MidpointRounding.AwayFromZero)];
    }

    private AudioSilence[] FindSilence(double startSeconds, AudioLoudnessOptions options)
    {
        // The detector spreads the bins evenly over the duration it gets, but the last one can be shorter.
        WaveformChunk[] bins = [.. _binPeaks.Select((peak, index) => new WaveformChunk(index, -peak, peak))];
        MediaTime binned = MediaTime.FromSamples((long)bins.Length * _binSize, _sampleRate);
        double duration = _position / (double)_sampleRate;
        MediaTime minDuration = MediaTime.FromSeconds(options.SilenceMinDurationSeconds);
        return
        [
            .. SilenceDetector.Detect(bins, binned, options.SilenceThresholdDb, minDuration, MediaTime.Zero)
                .Select(range => (Start: range.Start.ToSeconds(), End: Math.Min(range.End.ToSeconds(), duration)))
                .Where(range => range.End - range.Start >= options.SilenceMinDurationSeconds)
                .Select(range => new AudioSilence(startSeconds + range.Start, startSeconds + range.End))
        ];
    }

    private static double? MaxLufs(double[] blocks)
    {
        double max = blocks.DefaultIfEmpty().Max();
        return max > 0 ? LoudnessBlocks.ToLufs(max) : null;
    }

    private static double? ToDecibels(float peak)
        => peak > 0 && float.IsFinite(peak) ? 20 * Math.Log10(peak) : null;
}

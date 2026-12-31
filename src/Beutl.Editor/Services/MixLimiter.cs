using System.Numerics;
using Beutl.Audio;

namespace Beutl.Editor.Services;

// The highest true peak that any channel of a mix has at each sample. It keeps its state between the blocks.
internal sealed class MixPeaks(int channels)
{
    private readonly float[][] _windows = [.. Enumerable.Range(0, channels).Select(_ => new float[TruePeakDetector.History])];
    private float[] _peaks = [];

    // The result is valid until the next call.
    public ReadOnlySpan<float> Measure(AudioBuffer samples, int count)
    {
        const int History = TruePeakDetector.History;
        if (_peaks.Length < count) _peaks = new float[count];
        Span<float> peaks = _peaks.AsSpan(0, count);
        peaks.Clear();
        for (int channel = 0; channel < _windows.Length; channel++)
        {
            if (_windows[channel].Length < History + count) Array.Resize(ref _windows[channel], History + count);
            Span<float> window = _windows[channel].AsSpan(0, History + count);
            ReadOnlySpan<float> input = samples.GetChannelData(channel)[..count];
            for (int i = 0; i < count; i++)
            {
                float sample = float.IsFinite(input[i]) ? input[i] : 0;
                window[History + i] = sample;
                peaks[i] = Math.Max(peaks[i], Math.Abs(sample));
            }

            TruePeakDetector.DetectEach(window, peaks);
            window[^History..].CopyTo(window);
        }

        return peaks;
    }
}

// How far a signal has to be turned down at each position so that no peak is above 1. It looks ahead, so the gain goes down before a
// peak and not at it, and comes back slowly after it. The positions are samples, or blocks of a few samples each.
internal sealed class LimiterGain
{
    private const double LookaheadSeconds = 0.005;
    private const double ReleaseSeconds = 0.06;

    private readonly int _hold;
    private readonly float _release;
    // The gains that the peaks of the last positions ask for, each lower than those before it, with their positions.
    private readonly (long Position, float Gain)[] _wanted;
    private readonly int _mask;
    private readonly float[] _recent;
    private long _position;
    private int _first;
    private int _count;
    private int _next;
    private int _idle;
    private float _gain = 1;
    private double _sum;

    // reach is by how many positions the peak that Next is told can be later than where it is.
    public LimiterGain(double positionsPerSecond, int reach)
    {
        int smoothing = Math.Max(1, (int)Math.Round(positionsPerSecond * LookaheadSeconds));
        _hold = smoothing + reach;
        _release = (float)(1 - Math.Exp(-1 / (positionsPerSecond * ReleaseSeconds)));
        _wanted = new (long, float)[BitOperations.RoundUpToPowerOf2((uint)_hold + 1)];
        _mask = _wanted.Length - 1;
        _recent = new float[smoothing];
        Array.Fill(_recent, 1);
        _sum = _idle = smoothing;
    }

    // The gain that Next returns is for the position this many before.
    public int Delay => _hold - 1;

    public float Next(float peak)
    {
        long position = _position++;
        if (peak > 1)
        {
            float wanted = 1 / peak;
            while (_count > 0 && _wanted[(_first + _count - 1) & _mask].Gain >= wanted) _count--;
            _wanted[(_first + _count++) & _mask] = (position, wanted);
        }
        else if (_count == 0 && _idle >= _recent.Length)
        {
            return 1;
        }

        while (_count > 0 && _wanted[_first].Position <= position - _hold)
        {
            _first = (_first + 1) & _mask;
            _count--;
        }

        float limit = _count > 0 ? _wanted[_first].Gain : 1;
        _gain = Math.Min(limit, _gain + ((1 - _gain) * _release));
        if (_gain > 0.99999f) _gain = 1;
        _idle = _gain == 1 ? _idle + 1 : 0;
        // The mean of gains that all let the peak pass does so too.
        _sum += _gain - _recent[_next];
        _recent[_next] = _gain;
        _next = (_next + 1) % _recent.Length;
        if (_idle >= _recent.Length) _sum = _recent.Length;
        return (float)(_sum / _recent.Length);
    }
}

// Gives the mix of an export its loudness: a gain, with the peaks held under the ceiling of the plan. What comes out lags behind what
// goes in, so the first block is shorter, and Finish gives the rest.
internal sealed class MixLimiter
{
    private readonly int _sampleRate;
    private readonly float _gain;
    private readonly float _toCeiling;
    private readonly float _ceiling;
    private readonly MixPeaks _peaks;
    private readonly LimiterGain _limiter;
    private readonly KWeightedEnergy _energy;
    private readonly LoudnessBlocks _loudness;
    private readonly float[][] _delayed;
    private float[] _gains = [];
    private float[] _window = [];
    private int _toSkip;

    public MixLimiter(int sampleRate, AudioChannelLayout layout, LoudnessPlan plan)
    {
        _sampleRate = sampleRate;
        _gain = (float)Math.Pow(10, plan.GainDb / 20);
        _ceiling = (float)Math.Pow(10, plan.PeakLimitDb / 20);
        _toCeiling = _gain / _ceiling;
        _peaks = new MixPeaks(layout.ChannelCount);
        _limiter = new LimiterGain(sampleRate, TruePeakDetector.Reach);
        _energy = new KWeightedEnergy(sampleRate, layout);
        _loudness = new LoudnessBlocks(sampleRate);
        _toSkip = _limiter.Delay;
        _delayed = [.. Enumerable.Range(0, layout.ChannelCount).Select(_ => new float[_limiter.Delay])];
    }

    // The loudness of all that came out, once that is known.
    public double? Loudness { get; private set; }

    public AudioBuffer Process(AudioBuffer input)
    {
        int count = input.SampleCount, delay = _limiter.Delay;
        if (_gains.Length < count)
        {
            _gains = new float[count];
            _window = new float[delay + count];
        }

        ReadOnlySpan<float> peaks = _peaks.Measure(input, count);
        Span<float> gains = _gains.AsSpan(0, count);
        for (int i = 0; i < count; i++) gains[i] = _gain * _limiter.Next(peaks[i] * _toCeiling);

        int skipped = Math.Min(_toSkip, count);
        _toSkip -= skipped;
        var output = new AudioBuffer(_sampleRate, input.ChannelCount, count - skipped);
        Span<float> window = _window.AsSpan(0, delay + count);
        for (int channel = 0; channel < input.ChannelCount; channel++)
        {
            _delayed[channel].CopyTo(window);
            input.GetChannelData(channel).CopyTo(window[delay..]);
            window[count..].CopyTo(_delayed[channel]);
            Span<float> result = output.GetChannelData(channel);
            for (int i = 0; i < result.Length; i++)
            {
                float sample = window[skipped + i] * gains[skipped + i];
                result[i] = float.IsFinite(sample) ? Math.Clamp(sample, -_ceiling, _ceiling) : 0;
            }
        }

        _loudness.Append(_energy.Measure(output, output.SampleCount));
        return output;
    }

    public AudioBuffer Finish()
    {
        using var silence = new AudioBuffer(_sampleRate, _delayed.Length, _limiter.Delay);
        AudioBuffer rest = Process(silence);
        Loudness = _loudness.Integrate();
        return rest;
    }
}

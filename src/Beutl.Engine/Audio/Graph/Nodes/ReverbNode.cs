using Beutl.Animation;
using Beutl.Engine;
using NAudio.Effects;
using NAudio.Wave;
using static Beutl.Audio.Effects.ReverbParameters;

namespace Beutl.Audio.Graph.Nodes;

public sealed class ReverbNode : AudioNode
{
    private readonly List<(int Left, int Right, FdnReverbEffect Effect)> _routes = [];
    private int _sampleRate;
    private int _channels;
    private int _lfe;
    private float[] _stereo = [];
    private MediaTime? _lastTimeRangeEnd;
    private Settings? _last;

    public required IProperty<float> Decay { get; init; }

    public required IProperty<float> Size { get; init; }

    public required IProperty<float> Damping { get; init; }

    public required IProperty<float> PreDelay { get; init; }

    public required IProperty<float> Mix { get; init; }

    public override AudioBuffer Process(AudioProcessContext context)
    {
        if (Inputs.Count != 1)
            throw new InvalidOperationException("Reverb node requires exactly one input.");

        return RecordProcessedOutput(ProcessTail(Inputs[0].Process(context), context, draining: false));
    }

    internal override double? GetFiniteSourceEndSample(int sampleRate) => null;

    private void Configure(int rate, int channels)
    {
        _routes.Clear();
        _lastTimeRangeEnd = null;
        var layout = AudioChannelLayout.GetDefault(channels);
        var format = WaveFormat.CreateIeeeFloatWaveFormat(rate, 2);
        _lfe = layout.IndexOf(AudioSpeakers.LowFrequency);
        for (int i = 0; i < channels; i++)
        {
            if (i == _lfe || _routes.Any(route => route.Right == i))
                continue;

            var partner = layout.GetSpeaker(i) switch
            {
                AudioSpeakers.FrontLeft => AudioSpeakers.FrontRight,
                AudioSpeakers.BackLeft => AudioSpeakers.BackRight,
                AudioSpeakers.SideLeft => AudioSpeakers.SideRight,
                AudioSpeakers.FrontLeftOfCenter => AudioSpeakers.FrontRightOfCenter,
                AudioSpeakers.TopFrontLeft => AudioSpeakers.TopFrontRight,
                AudioSpeakers.TopBackLeft => AudioSpeakers.TopBackRight,
                _ => AudioSpeakers.None
            };
            int right = partner == AudioSpeakers.None ? -1 : layout.IndexOf(partner);
            // A seek resets the modulation phase, so disable modulation for repeatable exports.
            var effect = new FdnReverbEffect { Width = 1, ModulationDepthMs = 0 };
            effect.Configure(format);
            _routes.Add((i, right < 0 ? i : right, effect));
        }

        _sampleRate = rate;
        _channels = channels;
    }

    protected override AudioBuffer ProcessTail(AudioBuffer input, AudioProcessContext context, bool draining)
    {
        using var owned = input;
        var output = new AudioBuffer(input.SampleRate, input.ChannelCount, input.SampleCount);
        try
        {
            if (_sampleRate != context.SampleRate || _channels != input.ChannelCount)
                Configure(context.SampleRate, input.ChannelCount);

            if (_lfe >= 0)
                input.GetChannelData(_lfe).CopyTo(output.GetChannelData(_lfe));

            bool reset = _lastTimeRangeEnd is not { } end || !context.ContinuesFrom(end);
            bool animated = !draining && (AnimationSampler.IsAnimated(Decay) ||
                                          AnimationSampler.IsAnimated(Size) ||
                                          AnimationSampler.IsAnimated(Damping) ||
                                          AnimationSampler.IsAnimated(PreDelay) ||
                                          AnimationSampler.IsAnimated(Mix));
            if (animated)
            {
                ProcessAnimated(input, output, context, reset);
            }
            else
            {
                var settings = draining && _last is { } held ? held :
                    Sanitize(new Settings(Decay.Value, Size.Value, Damping.Value, PreDelay.Value, Mix.Value));
                Render(input, output, 0, input.SampleCount, settings, reset);
            }

            _lastTimeRangeEnd = context.TimeRange.Start + context.TimeRange.Duration;
            return output;
        }
        catch
        {
            output.Dispose();
            throw;
        }
    }

    private void ProcessAnimated(AudioBuffer input, AudioBuffer output, AudioProcessContext context, bool reset)
    {
        int capacity = Math.Min(1024, input.SampleCount);
        Span<float> aDecay = stackalloc float[capacity];
        Span<float> aSize = stackalloc float[capacity];
        Span<float> aDamping = stackalloc float[capacity];
        Span<float> aPreDelay = stackalloc float[capacity];
        Span<float> aMix = stackalloc float[capacity];
        for (int offset = 0; offset < input.SampleCount; offset += capacity)
        {
            int count = Math.Min(capacity, input.SampleCount - offset);
            var range = context.GetChunkRange(offset, count);
            context.AnimationSampler.SampleBuffer(Decay, range, context.SampleRate, aDecay[..count]);
            context.AnimationSampler.SampleBuffer(Size, range, context.SampleRate, aSize[..count]);
            context.AnimationSampler.SampleBuffer(Damping, range, context.SampleRate, aDamping[..count]);
            context.AnimationSampler.SampleBuffer(PreDelay, range, context.SampleRate, aPreDelay[..count]);
            context.AnimationSampler.SampleBuffer(Mix, range, context.SampleRate, aMix[..count]);
            for (int i = 0; i < count; i++)
            {
                var settings = Sanitize(new Settings(aDecay[i], aSize[i], aDamping[i], aPreDelay[i], aMix[i]));
                Render(input, output, offset + i, 1, settings, reset);
                reset = false;
            }
        }
    }

    private readonly record struct Settings(float Decay, float Size, float Damping, float PreDelay, float Mix);

    private Settings Sanitize(Settings s) => new(
        Clamp(s.Decay, Decay, DecayDefault, DecayMin, DecayMax),
        Clamp(s.Size, Size, SizeDefault, SizeMin, SizeMax),
        Clamp(s.Damping, Damping, DampingDefault, DampingMin, DampingMax),
        Clamp(s.PreDelay, PreDelay, PreDelayDefault, PreDelayMin, PreDelayMax),
        Clamp(s.Mix, Mix, MixDefault, MixMin, MixMax));

    private static float Clamp(float value, IProperty<float> property, float fallback, float min, float max)
    {
        if (!float.IsFinite(value))
            value = property.Value;
        return float.IsFinite(value) ? Math.Clamp(value, min, max) : fallback;
    }

    private void Render(AudioBuffer input, AudioBuffer output, int offset, int count, Settings s, bool reset)
    {
        _last = s;
        if (_stereo.Length < count * 2)
            _stereo = new float[count * 2];

        Span<float> stereo = _stereo.AsSpan(0, count * 2);
        foreach (var (left, right, effect) in _routes)
        {
            effect.DecaySeconds = s.Decay;
            effect.Size = s.Size / 100;
            effect.Damping = s.Damping / 100;
            effect.PreDelayMs = s.PreDelay;
            effect.Mix = s.Mix / 100;
            if (reset)
                effect.Reset();

            var l = input.GetChannelData(left).Slice(offset, count);
            var r = input.GetChannelData(right).Slice(offset, count);
            for (int i = 0; i < count; i++)
            {
                stereo[2 * i] = l[i];
                stereo[2 * i + 1] = r[i];
            }

            effect.Process(stereo);
            var outL = output.GetChannelData(left).Slice(offset, count);
            var outR = output.GetChannelData(right).Slice(offset, count);
            // Keep the network warm but bypass NAudio's ramp to zero.
            if (s.Mix == 0)
            {
                l.CopyTo(outL);
                r.CopyTo(outR);
            }
            else if (left == right)
            {
                for (int i = 0; i < count; i++)
                    outL[i] = (stereo[2 * i] + stereo[2 * i + 1]) * 0.5f;
            }
            else
            {
                for (int i = 0; i < count; i++)
                {
                    outL[i] = stereo[2 * i];
                    outR[i] = stereo[2 * i + 1];
                }
            }
        }
    }

    public void Reset()
    {
        _lastTimeRangeEnd = null;
        _last = null;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _routes.Clear();
            _stereo = [];
        }

        base.Dispose(disposing);
    }
}

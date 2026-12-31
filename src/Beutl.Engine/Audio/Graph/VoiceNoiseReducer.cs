using Beutl.Audio.VoiceIsolation;

namespace Beutl.Audio.Graph;

// Mixes the voices that a model isolates with a rest of the input, whose level the reduction sets. Every channel goes through the model
// by itself, but one that is the same as the first, as with a voice from one microphone, takes the result of that.
internal sealed class VoiceNoiseReducer : INoiseReducer, IDisposable
{
    private readonly IVoiceIsolationProvider _provider;
    private readonly Channel[] _channels;
    private readonly int _hopSize;
    private readonly int _delay;
    private long _inputBase;
    private long _inputEnd;
    private long _nextBlock;
    // The voices in Channel.Voice are those of the block that starts here.
    private long _voiceStart;
    // Nothing is left of the input from here on, though the model may have heard it already.
    private long _voiceEnd;
    private long _outputPosition;

    // first is the isolator of the first channel, and the provider makes those of others when they turn out to be needed.
    public VoiceNoiseReducer(IVoiceIsolationProvider provider, IVoiceIsolator first, int channels)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(channels);
        _provider = provider;
        _hopSize = first.BlockSize;
        _delay = first.Delay;
        if (_delay % _hopSize != 0)
            throw new ArgumentException("The delay must be a number of blocks.", nameof(first));

        _channels = [.. Enumerable.Range(0, channels).Select(_ => new Channel(_hopSize))];
        _channels[0].Isolator = first;
        Reset(0, 0);
    }

    public int ChannelCount => _channels.Length;

    public int HopSize => _hopSize;

    public long OutputPosition => _outputPosition;

    long IReadAheadInput.End => _inputEnd;

    public long GetRequiredInputEnd(long outputEnd)
        => outputEnd <= _outputPosition ? _inputBase : SpectralNoiseReducer.FloorToHop(outputEnd - 1, _hopSize) + _hopSize + _delay;

    public void Reset(long origin, long outputStart)
    {
        if (origin % _hopSize != 0)
            throw new ArgumentException("The origin must be a multiple of the hop.", nameof(origin));
        ArgumentOutOfRangeException.ThrowIfLessThan(outputStart, origin);

        _inputBase = _inputEnd = _nextBlock = origin;
        _voiceStart = long.MinValue;
        _voiceEnd = long.MaxValue;
        _outputPosition = outputStart;
        foreach (Channel channel in _channels)
        {
            channel.Isolator?.Reset();
            channel.IsSilent = true;
            channel.IsLikeFirst = true;
        }
    }

    public void Write(ReadOnlySpan<float> interleaved)
    {
        int count = interleaved.Length / _channels.Length;
        int offset = PrepareWrite(count);
        for (int i = 0; i < _channels.Length; i++)
        {
            Span<float> target = _channels[i].Input.AsSpan(offset, count);
            for (int n = 0; n < target.Length; n++)
            {
                float sample = interleaved[n * _channels.Length + i];
                target[n] = float.IsFinite(sample) ? sample : 0;
            }
        }

        _inputEnd += count;
    }

    public void WriteSilence(int frames)
    {
        int offset = PrepareWrite(frames);
        foreach (Channel channel in _channels)
            channel.Input.AsSpan(offset, frames).Clear();
        _inputEnd += frames;
    }

    public void TruncateAt(long position)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(position, _outputPosition);
        if (position >= _inputEnd)
            return;

        // What the model has heard of it only helped to tell the voices before it apart.
        _inputEnd = position;
        _voiceEnd = Math.Min(_voiceEnd, position);
    }

    public void Read(AudioBuffer output, Func<long, NoiseReductionSettings> settingsAt)
    {
        ArgumentNullException.ThrowIfNull(settingsAt);
        if (output.ChannelCount != _channels.Length)
            throw new ArgumentException("Output channel count must match the reducer.", nameof(output));
        if (output.SampleCount > 0 && _inputEnd < GetRequiredInputEnd(_outputPosition + output.SampleCount))
            throw new InvalidOperationException("The reducer needs more input before it can produce this output.");

        int written = 0;
        while (written < output.SampleCount)
        {
            long block = SpectralNoiseReducer.FloorToHop(_outputPosition, _hopSize);
            while (_voiceStart < block)
                IsolateNextBlock();

            int start = (int)(_outputPosition - block);
            int count = Math.Min(_hopSize - start, output.SampleCount - written);
            float from = GetRest(settingsAt(block));
            float step = (GetRest(settingsAt(block + _hopSize)) - from) / _hopSize;
            int voices = _voiceEnd >= _outputPosition + count ? count : (int)Math.Max(0, _voiceEnd - _outputPosition);
            for (int i = 0; i < _channels.Length; i++)
            {
                ReadOnlySpan<float> input = _channels[i].Input.AsSpan((int)(_outputPosition - _inputBase), count);
                ReadOnlySpan<float> voice = _channels[i].Voice.AsSpan(start, count);
                Span<float> target = output.GetChannelData(i).Slice(written, count);
                for (int n = 0; n < target.Length; n++)
                {
                    float rest = from + step * (start + n);
                    target[n] = rest * input[n] + (n < voices ? (1 - rest) * voice[n] : 0);
                }
            }

            written += count;
            _outputPosition += count;
        }
    }

    public void Dispose()
    {
        foreach (Channel channel in _channels)
            channel.Isolator?.Dispose();
    }

    private static float GetRest(in NoiseReductionSettings settings) => MathF.Pow(10, -settings.ReductionDb / 20);

    private void IsolateNextBlock()
    {
        int offset = (int)(_nextBlock - _inputBase);
        Channel first = _channels[0];
        ReadOnlySpan<float> firstInput = first.Input.AsSpan(offset, _hopSize);
        // The first one comes last, so that a channel which begins to differ can still go on from what both have been so far.
        for (int i = _channels.Length - 1; i > 0; i--)
        {
            Channel channel = _channels[i];
            ReadOnlySpan<float> input = channel.Input.AsSpan(offset, _hopSize);
            if (channel.IsLikeFirst && input.SequenceEqual(firstInput))
                continue;

            if (channel.IsLikeFirst)
            {
                channel.IsLikeFirst = false;
                channel.IsSilent = first.IsSilent;
                channel.Isolator ??= _provider.TryCreate() ?? throw new VoiceIsolationException("The model is no longer there.");
                channel.Isolator.CopyFrom(first.Isolator!);
            }

            channel.Isolate(input);
        }

        first.Isolate(firstInput);
        foreach (Channel channel in _channels)
        {
            if (channel != first && channel.IsLikeFirst)
                first.Voice.CopyTo(channel.Voice, 0);
        }

        _voiceStart = _nextBlock - _delay;
        _nextBlock += _hopSize;
    }

    // Makes room at the end, and gives the place of what is written next.
    private int PrepareWrite(int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        long keep = Math.Min(Math.Min(_nextBlock, _inputEnd), SpectralNoiseReducer.FloorToHop(_outputPosition, _hopSize));
        int drop = (int)Math.Clamp(keep - _inputBase, 0, _inputEnd - _inputBase);
        int length = (int)(_inputEnd - _inputBase);
        int needed = length - drop + count;
        foreach (Channel channel in _channels)
        {
            float[] input = channel.Input;
            if (input.Length < needed)
                channel.Input = new float[Math.Max(needed, input.Length * 2)];
            if (drop > 0 || channel.Input != input)
                input.AsSpan(drop, length - drop).CopyTo(channel.Input);
        }

        _inputBase += drop;
        return length - drop;
    }

    private sealed class Channel(int hopSize)
    {
        public readonly float[] Voice = new float[hopSize];

        public float[] Input = new float[hopSize * 8];

        public IVoiceIsolator? Isolator;

        // Whether it has been nothing but silence so far, which the model need not hear.
        public bool IsSilent = true;

        // Whether it has been the same as the first channel so far.
        public bool IsLikeFirst = true;

        public void Isolate(ReadOnlySpan<float> input)
        {
            IsSilent &= !input.ContainsAnyExcept(0f);
            if (IsSilent)
                Array.Clear(Voice);
            else
                Isolator!.Process(input, Voice);
        }
    }
}

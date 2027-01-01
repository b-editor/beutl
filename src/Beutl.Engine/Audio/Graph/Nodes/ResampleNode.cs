using System;
using Beutl.Media;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace Beutl.Audio.Graph.Nodes;

public sealed class ResampleNode : AudioNode, IAudioSampleRateConversionNode
{
    // A block's last outputs are interpolated toward the source samples after it. WdlResampler asks for four source
    // samples past those its output reaches and keeps them for the next block, so a block reads that far ahead.
    private const int ReadAheadSamples = 4;

    private readonly List<(AudioNode Node, int InputCount)> _inputTopology = [];
    private int _sourceSampleRate = 44100;
    private ResampleSampleProvider? _resampleProvider;
    private int _lastSampleRate;
    private MediaTime? _lastTimeRangeEnd;
    private long? _sourceSampleCursor;

    public int SourceSampleRate
    {
        get => _sourceSampleRate;
        set
        {
            if (_sourceSampleRate != value)
            {
                _sourceSampleRate = value;
                ResetStreamingState();
            }
        }
    }

    public override AudioBuffer Process(AudioProcessContext context)
        => ProcessCore(context, draining: false);

    public override AudioBuffer Flush(AudioProcessContext context)
        => ProcessCore(context, draining: true);

    // Upstream latency is counted at SourceSampleRate; round up so the output-rate budget never falls short.
    public override int GetTotalLatencySamples(int sampleRate)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sampleRate);

        return AudioLatency.ScaleSampleCount(base.GetTotalLatencySamples(SourceSampleRate), SourceSampleRate, sampleRate);
    }

    internal override bool HasFixedLatency(int sampleRate) => base.HasFixedLatency(SourceSampleRate);

    public override int GetDrainLatencySamples(int sampleRate)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sampleRate);

        return AudioLatency.ScaleSampleCount(
            GetMaxInputLatency(SourceSampleRate, drain: true), SourceSampleRate, sampleRate);
    }

    private AudioBuffer ProcessCore(AudioProcessContext context, bool draining)
    {
        if (Inputs.Count != 1)
            throw new InvalidOperationException("Resample node requires exactly one input.");

        // Compare the completed upstream graph; a reused ShiftNode can hide a replaced source.
        int inputIndex = 0;
        if (!MatchesInput(Inputs[0], ref inputIndex))
        {
            ResetStreamingState();
        }

        AudioProcessContext newContext = CreateUpstreamContext(context, out long sourceStart);
        if (_inputTopology.Count == 0)
        {
            CaptureInput(Inputs[0]);
        }

        AudioBuffer input = draining
            ? Inputs[0].Flush(newContext)
            : Inputs[0].Process(newContext);
        _sourceSampleCursor = checked(sourceStart + input.SampleCount);
        return RecordProcessedOutput(Resample(context, input));
    }

    private AudioBuffer Resample(AudioProcessContext context, AudioBuffer input)
    {
        // Same rate: pass the input through (caller owns it, don't dispose).
        if (input.SampleRate == context.SampleRate)
        {
            _resampleProvider?.Dispose();
            _resampleProvider = null;
            _lastTimeRangeEnd = context.TimeRange.End;
            return input;
        }

        if (_resampleProvider == null
            || _lastSampleRate != context.SampleRate
            || _resampleProvider.SourceSampleRate != input.SampleRate
            || _resampleProvider.ChannelCount != input.ChannelCount)
        {
            _resampleProvider?.Dispose();
            _resampleProvider = new ResampleSampleProvider(input, context.SampleRate);
            _lastSampleRate = context.SampleRate;
        }
        else
        {
            _resampleProvider.Append(input);
        }

        try
        {
            AudioBuffer output = _resampleProvider.Read(context.GetSampleCount());
            _lastTimeRangeEnd = context.TimeRange.End;
            return output;
        }
        catch
        {
            ResetStreamingState();
            throw;
        }
    }

    private AudioProcessContext CreateUpstreamContext(AudioProcessContext context, out long sourceStart)
    {
        if (_lastTimeRangeEnd is { } previousEnd && !context.ContinuesFrom(previousEnd))
        {
            ResetStreamingState();
        }

        sourceStart = _sourceSampleCursor
            ?? context.TimeRange.Start.ToSamples(SourceSampleRate, MidpointRounding.ToZero);

        // Same-rate input passes through unchanged, so read exactly the requested block. A block whose
        // times are off the sample grid can end just past its last sample; rounding that end up would
        // pull one extra sample and skip it on the next contiguous read.
        long sourceEnd = SourceSampleRate == context.SampleRate
            ? sourceStart + context.GetSampleCount()
            : GetResampledSourceEnd(context);
        long sourceCount = Math.Max(0, sourceEnd - sourceStart);
        if (sourceCount > int.MaxValue)
        {
            throw new ArgumentOutOfRangeException(
                nameof(context),
                $"Source sample count {sourceCount} exceeds Int32.MaxValue at sampleRate={SourceSampleRate}.");
        }

        int sampleCount = (int)sourceCount;
        var start = MediaTime.FromSamples(sourceStart, SourceSampleRate);
        MediaTime duration = AudioProcessContext.GetDurationForSampleCount(sampleCount, SourceSampleRate);
        return new AudioProcessContext(
            new TimeRange(start, duration),
            SourceSampleRate,
            context.AnimationSampler,
            context.OriginalTimeRange)
        {
            ProcessEndTime = context.ProcessEndTime,
            ClipEndTime = context.ClipEndTime
        };
    }

    // Without the samples after a block, its last outputs bend toward silence where the next block begins. The read
    // stops at the end of the live input, after which the upstream drains instead. A block whose input has no known end,
    // such as a drain, reads only itself: past the block can be a tail that a clip below drains into it, which the
    // composer counts as played while this node would only hold it.
    private long GetResampledSourceEnd(AudioProcessContext context)
    {
        long blockEnd = CeilingSampleIndex(context.TimeRange.End, SourceSampleRate);
        return context.ProcessEndTime is { } terminal
            ? Math.Max(blockEnd, Math.Min(blockEnd + ReadAheadSamples, CeilingSampleIndex(terminal, SourceSampleRate)))
            : blockEnd;
    }

    private static long CeilingSampleIndex(MediaTime time, int sampleRate)
        => time.ToSamples(sampleRate, MidpointRounding.ToPositiveInfinity);

    private bool MatchesInput(AudioNode input, ref int index)
    {
        if (index >= _inputTopology.Count)
            return false;

        var previous = _inputTopology[index++];
        if (!ReferenceEquals(previous.Node, input) || previous.InputCount != input.Inputs.Count)
            return false;

        for (int i = 0; i < input.Inputs.Count; i++)
        {
            if (!MatchesInput(input.Inputs[i], ref index))
                return false;
        }

        return true;
    }

    private void CaptureInput(AudioNode input)
    {
        _inputTopology.Add((input, input.Inputs.Count));
        for (int i = 0; i < input.Inputs.Count; i++)
        {
            CaptureInput(input.Inputs[i]);
        }
    }

    private void ResetStreamingState()
    {
        _inputTopology.Clear();
        _resampleProvider?.Dispose();
        _resampleProvider = null;
        _lastSampleRate = 0;
        _lastTimeRangeEnd = null;
        _sourceSampleCursor = null;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            ResetStreamingState();
        }

        base.Dispose(disposing);
    }

    private sealed class ResampleSampleProvider : IDisposable
    {
        private readonly int _targetSampleRate;
        private readonly int _sourceSampleRate;
        private readonly int _channelCount;
        private WdlResamplingSampleProvider? _wdlResampler;
        private readonly AudioBufferSampleProvider _inputProvider;
        private bool _disposed;

        public ResampleSampleProvider(AudioBuffer input, int targetSampleRate)
        {
            _targetSampleRate = targetSampleRate;
            _sourceSampleRate = input.SampleRate;
            _channelCount = input.ChannelCount;
            _inputProvider = new AudioBufferSampleProvider(input);
            // The default, Sinc64, interpolates from more source samples than ReadAheadSamples covers.
            _wdlResampler = new WdlResamplingSampleProvider(
                _inputProvider, _targetSampleRate, WdlResamplerQuality.Linear);
        }

        public int SourceSampleRate => _sourceSampleRate;

        public int ChannelCount => _channelCount;

        public void Append(AudioBuffer input)
        {
            _inputProvider.Append(input);
        }

        public AudioBuffer Read(int sampleCount)
        {
            var output = new AudioBuffer(_targetSampleRate, _channelCount, sampleCount);
            int totalSamples = sampleCount * _channelCount;
            float[] buffer = System.Buffers.ArrayPool<float>.Shared.Rent(totalSamples);
            try
            {
                int samplesRead = _wdlResampler!.Read(buffer.AsSpan(0, totalSamples));
                int framesRead = samplesRead / _channelCount;

                // Copy interleaved samples back to AudioBuffer
                if (_channelCount == 2)
                {
                    Span<float> ch0 = output.GetChannelData(0);
                    Span<float> ch1 = output.GetChannelData(1);
                    for (int i = 0, s = 0; i < framesRead; i++, s += 2)
                    {
                        ch0[i] = buffer[s];
                        ch1[i] = buffer[s + 1];
                    }
                }
                else if (_channelCount == 1)
                {
                    buffer.AsSpan(0, framesRead).CopyTo(output.GetChannelData(0));
                }
                else
                {
                    for (int ch = 0; ch < _channelCount; ch++)
                    {
                        Span<float> channelData = output.GetChannelData(ch);
                        for (int i = 0; i < framesRead; i++)
                        {
                            channelData[i] = buffer[i * _channelCount + ch];
                        }
                    }
                }

                return output;
            }
            catch
            {
                // Dispose the output the caller never received rather than leak it.
                output.Dispose();
                throw;
            }
            finally
            {
                System.Buffers.ArrayPool<float>.Shared.Return(buffer);
            }
        }

        public void Dispose()
        {
            if (!_disposed)
            {
                _wdlResampler = null;
                _inputProvider.Dispose();
                _disposed = true;
            }
        }
    }

    private sealed class AudioBufferSampleProvider : ISampleProvider, IDisposable
    {
        private readonly WaveFormat _waveFormat;
        private readonly Queue<AudioBuffer> _inputBuffers = new();
        private AudioBuffer? _currentBuffer;
        private int _position;
        private bool _disposed;

        public AudioBufferSampleProvider(AudioBuffer buffer)
        {
            _waveFormat = WaveFormat.CreateIeeeFloatWaveFormat(buffer.SampleRate, buffer.ChannelCount);
            _inputBuffers.Enqueue(buffer);
        }

        public WaveFormat WaveFormat => _waveFormat;

        private int ChannelCount => _waveFormat.Channels;

        public void Append(AudioBuffer buffer)
        {
            _inputBuffers.Enqueue(buffer);
        }

        public int Read(Span<float> buffer)
        {
            int total = 0;
            while (total < buffer.Length)
            {
                if (_currentBuffer is null)
                {
                    if (_inputBuffers.Count == 0)
                        break;

                    _currentBuffer = _inputBuffers.Dequeue();
                    _position = 0;
                }

                int samplesPerChannel = (buffer.Length - total) / ChannelCount;
                int availableSamples = _currentBuffer.SampleCount - _position;
                int samplesToRead = Math.Min(samplesPerChannel, availableSamples);
                if (samplesToRead <= 0)
                {
                    _currentBuffer.Dispose();
                    _currentBuffer = null;
                    continue;
                }

                int channels = ChannelCount;
                if (channels == 2)
                {
                    ReadOnlySpan<float> ch0 = _currentBuffer.GetChannelData(0).Slice(_position, samplesToRead);
                    ReadOnlySpan<float> ch1 = _currentBuffer.GetChannelData(1).Slice(_position, samplesToRead);
                    for (int i = 0, dst = total; i < samplesToRead; i++, dst += 2)
                    {
                        buffer[dst] = ch0[i];
                        buffer[dst + 1] = ch1[i];
                    }
                }
                else if (channels == 1)
                {
                    _currentBuffer.GetChannelData(0).Slice(_position, samplesToRead).CopyTo(buffer.Slice(total, samplesToRead));
                }
                else
                {
                    ReadOnlySpan<float> raw = _currentBuffer.GetRawSpan();
                    int stride = _currentBuffer.SampleCount;
                    for (int ch = 0; ch < channels; ch++)
                    {
                        ReadOnlySpan<float> src = raw.Slice(ch * stride + _position, samplesToRead);
                        for (int i = 0, dst = total + ch; i < samplesToRead; i++, dst += channels)
                        {
                            buffer[dst] = src[i];
                        }
                    }
                }

                total += samplesToRead * ChannelCount;
                _position += samplesToRead;
                if (_position == _currentBuffer.SampleCount)
                {
                    _currentBuffer.Dispose();
                    _currentBuffer = null;
                }
            }

            return total;
        }

        public void Dispose()
        {
            if (!_disposed)
            {
                _currentBuffer?.Dispose();
                _currentBuffer = null;
                while (_inputBuffers.Count > 0)
                {
                    _inputBuffers.Dequeue().Dispose();
                }

                _disposed = true;
            }
        }
    }
}

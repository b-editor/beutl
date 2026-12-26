using Beutl.Animation;
using Beutl.Audio.Effects.Equalizer;

namespace Beutl.Audio.Graph.Nodes;

public sealed class EqualizerNode : AudioNode
{
    // Filters per band and per channel [bandIndex][channelIndex]
    private BiQuadFilter[][]? _filters;
    private int _lastChannelCount;
    private MediaTime? _lastTimeRangeEnd;
    private readonly IReadOnlyList<EqualizerBand> _bands = null!;

    public required IReadOnlyList<EqualizerBand> Bands
    {
        get => _bands;
        init
        {
            if (value.Count == 0)
                throw new ArgumentException("Equalizer node requires at least one band.", nameof(Bands));

            _bands = value;
        }
    }

    public override AudioBuffer Process(AudioProcessContext context)
    {
        if (Inputs.Count != 1)
            throw new InvalidOperationException("Equalizer node requires exactly one input.");

        return RecordProcessedOutput(ProcessTail(Inputs[0].Process(context), context, draining: false));
    }

    protected override AudioBuffer ProcessTail(AudioBuffer input, AudioProcessContext context, bool draining)
    {
        // Every path emits a fresh buffer, so dispose the consumed input.
        using var owned = input;

        if (_filters == null || _lastChannelCount != input.ChannelCount)
        {
            InitializeFilters(input.ChannelCount);
            _lastChannelCount = input.ChannelCount;
        }

        // Reset whenever the chunk does not continue directly from the previous one, because the
        // node instance is cached across Compose() calls and stale IIR state would otherwise bleed
        // into the first samples after a seek or stop/restart.
        if (!_lastTimeRangeEnd.HasValue || !context.ContinuesFrom(_lastTimeRangeEnd.Value))
        {
            Reset();
        }
        _lastTimeRangeEnd = context.TimeRange.Start + context.TimeRange.Duration;

        bool hasAnimation = false;
        for (int i = 0; i < Bands.Count; i++)
        {
            if (IsBandAnimated(Bands[i]))
            {
                hasAnimation = true;
                break;
            }
        }

        if (!hasAnimation)
        {
            return ProcessStatic(input, context);
        }

        return ProcessAnimated(input, context);
    }

    private static bool IsBandAnimated(EqualizerBand band)
        => AnimationSampler.IsAnimated(band.FilterType) ||
           AnimationSampler.IsAnimated(band.Frequency) ||
           AnimationSampler.IsAnimated(band.Gain) ||
           AnimationSampler.IsAnimated(band.Q);

    private void InitializeFilters(int channelCount)
    {
        // Recreate the filters for the current band and channel counts.
        _filters = new BiQuadFilter[Bands.Count][];
        for (int bandIndex = 0; bandIndex < Bands.Count; bandIndex++)
        {
            _filters[bandIndex] = new BiQuadFilter[channelCount];
            for (int ch = 0; ch < channelCount; ch++)
            {
                _filters[bandIndex][ch] = new BiQuadFilter();
            }
        }
    }

    private AudioBuffer ProcessStatic(AudioBuffer input, AudioProcessContext context)
    {
        var output = new AudioBuffer(input.SampleRate, input.ChannelCount, input.SampleCount);
        for (int bandIndex = 0; bandIndex < Bands.Count; bandIndex++)
        {
            var band = Bands[bandIndex];
            var filterType = band.FilterType.Value;
            float frequency = band.Frequency.Value;
            float gain = band.Gain.Value;
            float q = band.Q.Value;

            BiQuadFilter[] bandFilters = _filters![bandIndex];
            BiQuadFilter first = bandFilters[0];
            if (first.TryCalculateCoefficients(filterType, frequency, q, gain, context.SampleRate))
            {
                for (int ch = 1; ch < bandFilters.Length; ch++)
                {
                    bandFilters[ch].CopyCoefficientsFrom(first);
                }
            }
        }

        for (int ch = 0; ch < input.ChannelCount; ch++)
        {
            ReadOnlySpan<float> inData = input.GetChannelData(ch);
            Span<float> outData = output.GetChannelData(ch);

            _filters![0][ch].ProcessBuffer(inData, outData);

            for (int bandIndex = 1; bandIndex < Bands.Count; bandIndex++)
            {
                _filters[bandIndex][ch].ProcessBuffer(outData, outData);
            }
        }

        // Clip protection is the master limiter's job (Composer.ApplyMasterEffects).
        // Applying it here would also compress hot input that the EQ itself did not amplify.
        return output;
    }

    private AudioBuffer ProcessAnimated(AudioBuffer input, AudioProcessContext context)
    {
        var output = new AudioBuffer(input.SampleRate, input.ChannelCount, input.SampleCount);
        try
        {
            const int maxChunkSize = 1024;
            Span<float> frequencies = stackalloc float[Math.Min(maxChunkSize, input.SampleCount)];
            Span<float> gains = stackalloc float[Math.Min(maxChunkSize, input.SampleCount)];
            Span<float> qs = stackalloc float[Math.Min(maxChunkSize, input.SampleCount)];

            // Precompute which bands are animated once per block, and compute coefficients for static bands once.
            int bandCount = Bands.Count;
            Span<bool> bandAnimated = bandCount <= 64 ? stackalloc bool[bandCount] : new bool[bandCount];
            for (int bandIndex = 0; bandIndex < bandCount; bandIndex++)
            {
                EqualizerBand band = Bands[bandIndex];
                bool animated = IsBandAnimated(band);
                bandAnimated[bandIndex] = animated;
                if (!animated)
                {
                    BiQuadFilter[] bandFilters = _filters![bandIndex];
                    BiQuadFilter first = bandFilters[0];
                    if (first.TryCalculateCoefficients(
                        band.FilterType.Value, band.Frequency.Value, band.Q.Value, band.Gain.Value, context.SampleRate))
                    {
                        for (int ch = 1; ch < bandFilters.Length; ch++)
                        {
                            bandFilters[ch].CopyCoefficientsFrom(first);
                        }
                    }
                }
            }

            int processed = 0;
            while (processed < input.SampleCount)
            {
                int chunkSize = Math.Min(maxChunkSize, input.SampleCount - processed);

                var chunkRange = context.GetChunkRange(processed, chunkSize);

                for (int ch = 0; ch < input.ChannelCount; ch++)
                {
                    input.GetChannelData(ch).Slice(processed, chunkSize).CopyTo(output.GetChannelData(ch).Slice(processed, chunkSize));
                }

                for (int bandIndex = 0; bandIndex < bandCount; bandIndex++)
                {
                    BiQuadFilter[] filters = _filters![bandIndex];
                    if (!bandAnimated[bandIndex])
                    {
                        for (int ch = 0; ch < filters.Length; ch++)
                        {
                            Span<float> channelChunk = output.GetChannelData(ch).Slice(processed, chunkSize);
                            filters[ch].ProcessBuffer(channelChunk, channelChunk);
                        }
                        continue;
                    }

                    var band = Bands[bandIndex];
                    // A type has nothing to interpolate, so it holds for the chunk and the filter keeps its state.
                    var filterType = context.AnimationSampler.SampleAt(band.FilterType, chunkRange.Start, context.SampleRate);

                    // Sampled once for all channels, as an expression runs a script for each evaluation.
                    context.AnimationSampler.SampleBuffer(band.Frequency, chunkRange, context.SampleRate, frequencies[..chunkSize]);
                    context.AnimationSampler.SampleBuffer(band.Gain, chunkRange, context.SampleRate, gains[..chunkSize]);
                    context.AnimationSampler.SampleBuffer(band.Q, chunkRange, context.SampleRate, qs[..chunkSize]);

                    // Every channel of a band follows the same settings, so one computes the coefficients for all.
                    BiQuadFilter first = filters[0];
                    Span<float> raw = output.GetRawSpan();
                    for (int i = 0; i < chunkSize; i++)
                    {
                        bool updated = first.TryCalculateCoefficients(filterType, frequencies[i], qs[i], gains[i], context.SampleRate);
                        int index = processed + i;
                        if (updated)
                        {
                            for (int ch = 1; ch < filters.Length; ch++)
                                filters[ch].CopyCoefficientsFrom(first);
                        }
                        for (int ch = 0; ch < filters.Length; ch++, index += output.SampleCount)
                        {
                            raw[index] = filters[ch].Process(raw[index]);
                        }
                    }
                }

                processed += chunkSize;
            }

            return output;
        }
        catch
        {
            // Dispose the output the caller never received rather than leak it.
            output.Dispose();
            throw;
        }
    }

    public void Reset()
    {
        if (_filters != null)
        {
            foreach (var bandFilters in _filters)
            {
                foreach (var filter in bandFilters)
                {
                    filter.Reset();
                }
            }
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _filters = null;
        }

        base.Dispose(disposing);
    }
}

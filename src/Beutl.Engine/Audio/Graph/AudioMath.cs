using System;
using System.Numerics;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Beutl.Audio.Graph;

public static class AudioMath
{
    public static float ConvertDbToLinear(float db)
    {
        return MathF.Pow(10f, db * 0.05f);
    }

    public static float ConvertLinearToDb(float linear)
    {
        return linear > 0f ? 20f * MathF.Log10(linear) : -100f;
    }

    public static float CalculateRms(ReadOnlySpan<float> samples)
    {
        if (samples.Length == 0)
            return 0f;

        double sum = 0.0;

        if (Vector.IsHardwareAccelerated && samples.Length >= Vector<float>.Count)
        {
            sum = CalculateRmsVectorized(samples);
        }
        else
        {
            for (int i = 0; i < samples.Length; i++)
            {
                float sample = samples[i];
                sum += sample * sample;
            }
        }

        return MathF.Sqrt((float)(sum / samples.Length));
    }

    public static float FindPeak(ReadOnlySpan<float> samples)
    {
        if (samples.Length == 0)
            return 0f;

        float peak = 0f;

        if (Vector.IsHardwareAccelerated && samples.Length >= Vector<float>.Count)
        {
            peak = FindPeakVectorized(samples);
        }
        else
        {
            for (int i = 0; i < samples.Length; i++)
            {
                float abs = MathF.Abs(samples[i]);
                if (abs > peak)
                    peak = abs;
            }
        }

        return peak;
    }

    /// <summary>
    /// Soft, ratio-based downward compressor applied in place: samples above <paramref name="threshold"/>
    /// are reduced toward <c>threshold + (excess / ratio)</c> but not held at a hard ceiling, so the
    /// output can still exceed the threshold. Despite the name this is NOT a brick-wall peak limiter
    /// (see <see cref="Beutl.Audio.Effects.LimiterEffect"/>); the always-on master stage in
    /// <see cref="Beutl.Audio.Composing.Composer"/> follows it with <see cref="ClampToFullScale"/>.
    /// </summary>
    public static void ApplyLimiter(Span<float> buffer, float threshold = 1.0f, float ratio = 10.0f)
    {
        float invRatio = 1f / ratio;
        int i = 0;
        if (Vector.IsHardwareAccelerated && buffer.Length >= Vector<float>.Count)
        {
            int vectorSize = Vector<float>.Count;
            int limit = buffer.Length - vectorSize;
            var vThreshold = new Vector<float>(threshold);
            var vInvRatio = new Vector<float>(invRatio);
            var vZero = Vector<float>.Zero;

            for (; i <= limit; i += vectorSize)
            {
                var sample = new Vector<float>(buffer.Slice(i, vectorSize));
                var abs = Vector.Abs(sample);
                var mask = Vector.GreaterThan(abs, vThreshold);
                if (mask != Vector<int>.Zero)
                {
                    var newAbs = vThreshold + ((abs - vThreshold) * vInvRatio);
                    var signed = Vector.ConditionalSelect(Vector.GreaterThanOrEqual(sample, vZero), newAbs, -newAbs);
                    Vector.ConditionalSelect(mask, signed, sample).CopyTo(buffer.Slice(i, vectorSize));
                }
            }
        }

        for (; i < buffer.Length; i++)
        {
            float sample = buffer[i];
            float abs = MathF.Abs(sample);

            if (abs > threshold)
            {
                float newAbs = threshold + ((abs - threshold) * invRatio);
                buffer[i] = sample >= 0 ? newAbs : -newAbs;
            }
        }
    }

    // Raises each of peaks to the largest finite magnitude the channels of input have at that sample.
    internal static void MaxAbsAcrossChannels(AudioBuffer input, Span<float> peaks)
    {
        for (int channel = 0; channel < input.ChannelCount; channel++)
        {
            ReadOnlySpan<float> samples = input.GetChannelData(channel);
            for (int i = 0; i < peaks.Length; i++)
            {
                float magnitude = MathF.Abs(samples[i]);
                if (float.IsFinite(magnitude) && magnitude > peaks[i])
                    peaks[i] = magnitude;
            }
        }
    }

    // Raises each of target, sampled at targetRate from targetStart, to the source peak at the same time. A source
    // may have been read over a shifted window, so its samples are placed by time rather than by index.
    internal static void MaxPeaksByTime(
        ReadOnlySpan<float> source, MediaTime sourceStart, int sourceRate,
        Span<float> target, MediaTime targetStart, int targetRate)
    {
        long firstSample = (targetStart - sourceStart).ToSamples(sourceRate, MidpointRounding.ToZero);
        double step = (double)sourceRate / targetRate;
        for (int i = 0; i < target.Length; i++)
        {
            long sample = firstSample + (long)(i * step);
            if ((ulong)sample < (ulong)source.Length)
                target[i] = Math.Max(target[i], source[(int)sample]);
        }
    }

    /// <summary>
    /// Holds every sample within full scale, <c>[-1, 1]</c>, in place, and silences a sample that is not finite.
    /// </summary>
    internal static void ClampToFullScale(Span<float> buffer)
    {
        int i = 0;
        if (Vector.IsHardwareAccelerated && buffer.Length >= Vector<float>.Count)
        {
            int vectorSize = Vector<float>.Count;
            int limit = buffer.Length - vectorSize;
            var vNegOne = new Vector<float>(-1f);
            var vOne = Vector<float>.One;
            var vInf = new Vector<float>(float.PositiveInfinity);
            var vZero = Vector<float>.Zero;

            for (; i <= limit; i += vectorSize)
            {
                var sample = new Vector<float>(buffer.Slice(i, vectorSize));
                // Fast skip when every lane is finite and already within [-1, 1] (NaN makes both comparisons false).
                if (Vector.GreaterThanOrEqualAll(sample, vNegOne) && Vector.LessThanOrEqualAll(sample, vOne))
                    continue;

                var isFinite = Vector.LessThan(Vector.Abs(sample), vInf);
                var clamped = Vector.Min(Vector.Max(sample, vNegOne), vOne);
                Vector.ConditionalSelect(isFinite, clamped, vZero).CopyTo(buffer.Slice(i, vectorSize));
            }
        }

        for (; i < buffer.Length; i++)
        {
            float sample = buffer[i];
            buffer[i] = float.IsFinite(sample) ? Math.Clamp(sample, -1f, 1f) : 0f;
        }
    }

    /// <summary>
    /// Fused master stage: applies <paramref name="gain"/>, soft limiter (threshold 1.0, ratio 10.0),
    /// and optional full-scale clamp in a single memory pass.
    /// </summary>
    internal static void ApplyMasterStage(Span<float> buffer, float gain, bool clampToFullScale)
    {
        const float threshold = 1.0f;
        const float invRatio = 0.1f;
        bool applyGain = gain != 1f;

        int i = 0;
        if (Vector.IsHardwareAccelerated && buffer.Length >= Vector<float>.Count)
        {
            int vectorSize = Vector<float>.Count;
            int limit = buffer.Length - vectorSize;
            var vGain = new Vector<float>(gain);
            var vOne = Vector<float>.One;
            var vNegOne = new Vector<float>(-1f);
            var vInvRatio = new Vector<float>(invRatio);
            var vZero = Vector<float>.Zero;
            var vInf = new Vector<float>(float.PositiveInfinity);

            for (; i <= limit; i += vectorSize)
            {
                Span<float> slice = buffer.Slice(i, vectorSize);
                var sample = new Vector<float>(slice);
                if (applyGain)
                    sample *= vGain;

                // Common fast path: finite samples within [-1, 1] need neither limiter nor clamp.
                if (Vector.GreaterThanOrEqualAll(sample, vNegOne) && Vector.LessThanOrEqualAll(sample, vOne))
                {
                    if (applyGain)
                        sample.CopyTo(slice);
                    continue;
                }

                var abs = Vector.Abs(sample);
                var overMask = Vector.GreaterThan(abs, vOne);
                if (overMask != Vector<int>.Zero)
                {
                    var newAbs = vOne + ((abs - vOne) * vInvRatio);
                    var signed = Vector.ConditionalSelect(Vector.GreaterThanOrEqual(sample, vZero), newAbs, -newAbs);
                    sample = Vector.ConditionalSelect(overMask, signed, sample);
                }

                if (clampToFullScale)
                {
                    var isFinite = Vector.LessThan(Vector.Abs(sample), vInf);
                    var clamped = Vector.Min(Vector.Max(sample, vNegOne), vOne);
                    sample = Vector.ConditionalSelect(isFinite, clamped, vZero);
                }

                sample.CopyTo(slice);
            }
        }

        for (; i < buffer.Length; i++)
        {
            float sample = applyGain ? buffer[i] * gain : buffer[i];
            float abs = MathF.Abs(sample);
            if (abs > threshold)
            {
                float newAbs = threshold + ((abs - threshold) * invRatio);
                sample = sample >= 0 ? newAbs : -newAbs;
            }

            if (clampToFullScale)
                sample = float.IsFinite(sample) ? Math.Clamp(sample, -1f, 1f) : 0f;

            buffer[i] = sample;
        }
    }

    internal static void Add(Span<float> destination, ReadOnlySpan<float> source)
    {
        int i = 0;
        if (Vector.IsHardwareAccelerated && source.Length >= Vector<float>.Count)
        {
            int vectorSize = Vector<float>.Count;
            int limit = source.Length - vectorSize;
            for (; i <= limit; i += vectorSize)
            {
                Span<float> dstSlice = destination.Slice(i, vectorSize);
                (new Vector<float>(dstSlice) + new Vector<float>(source.Slice(i, vectorSize))).CopyTo(dstSlice);
            }
        }

        for (; i < source.Length; i++)
        {
            destination[i] += source[i];
        }
    }

    internal static void AddScaled(Span<float> destination, ReadOnlySpan<float> source, float gain)
    {
        if (gain == 1f)
        {
            Add(destination, source);
            return;
        }

        int i = 0;
        if (Vector.IsHardwareAccelerated && source.Length >= Vector<float>.Count)
        {
            int vectorSize = Vector<float>.Count;
            int limit = source.Length - vectorSize;
            var vGain = new Vector<float>(gain);
            for (; i <= limit; i += vectorSize)
            {
                Span<float> dstSlice = destination.Slice(i, vectorSize);
                (new Vector<float>(dstSlice) + (new Vector<float>(source.Slice(i, vectorSize)) * vGain)).CopyTo(dstSlice);
            }
        }

        for (; i < source.Length; i++)
        {
            destination[i] += source[i] * gain;
        }
    }

    internal static void Scale(ReadOnlySpan<float> source, Span<float> destination, float gain)
    {
        int i = 0;
        if (Vector.IsHardwareAccelerated && source.Length >= Vector<float>.Count)
        {
            int vectorSize = Vector<float>.Count;
            int limit = source.Length - vectorSize;
            var vGain = new Vector<float>(gain);
            for (; i <= limit; i += vectorSize)
            {
                (new Vector<float>(source.Slice(i, vectorSize)) * vGain).CopyTo(destination.Slice(i, vectorSize));
            }
        }

        for (; i < source.Length; i++)
        {
            destination[i] = source[i] * gain;
        }
    }

    internal static void Multiply(ReadOnlySpan<float> source, ReadOnlySpan<float> factors, Span<float> destination)
    {
        int i = 0;
        if (Vector.IsHardwareAccelerated && factors.Length >= Vector<float>.Count)
        {
            int vectorSize = Vector<float>.Count;
            int limit = factors.Length - vectorSize;
            for (; i <= limit; i += vectorSize)
            {
                (new Vector<float>(source.Slice(i, vectorSize)) * new Vector<float>(factors.Slice(i, vectorSize)))
                    .CopyTo(destination.Slice(i, vectorSize));
            }
        }

        for (; i < factors.Length; i++)
        {
            destination[i] = source[i] * factors[i];
        }
    }

    internal static void ScaleInPlace(Span<float> buffer, float gain)
    {
        int i = 0;
        if (Vector.IsHardwareAccelerated && buffer.Length >= Vector<float>.Count)
        {
            int vectorSize = Vector<float>.Count;
            int limit = buffer.Length - vectorSize;
            var vGain = new Vector<float>(gain);
            for (; i <= limit; i += vectorSize)
            {
                Span<float> slice = buffer.Slice(i, vectorSize);
                (new Vector<float>(slice) * vGain).CopyTo(slice);
            }
        }

        for (; i < buffer.Length; i++)
        {
            buffer[i] *= gain;
        }
    }

    internal static void MultiplyInPlace(Span<float> buffer, ReadOnlySpan<float> factors)
    {
        int i = 0;
        if (Vector.IsHardwareAccelerated && factors.Length >= Vector<float>.Count)
        {
            int vectorSize = Vector<float>.Count;
            int limit = factors.Length - vectorSize;
            for (; i <= limit; i += vectorSize)
            {
                Span<float> slice = buffer.Slice(i, vectorSize);
                (new Vector<float>(slice) * new Vector<float>(factors.Slice(i, vectorSize))).CopyTo(slice);
            }
        }

        for (; i < factors.Length; i++)
        {
            buffer[i] *= factors[i];
        }
    }

    #region Vectorized Implementations

    private static double CalculateRmsVectorized(ReadOnlySpan<float> samples)
    {
        int vectorSize = Vector<float>.Count;
        int limit = samples.Length - vectorSize;
        var sumLo = Vector<double>.Zero;
        var sumHi = Vector<double>.Zero;
        int i = 0;

        for (; i <= limit; i += vectorSize)
        {
            var vector = new Vector<float>(samples.Slice(i, vectorSize));
            var squared = vector * vector;
            Vector.Widen(squared, out Vector<double> lo, out Vector<double> hi);
            sumLo += lo;
            sumHi += hi;
        }

        double sum = Vector.Sum(sumLo + sumHi);

        for (; i < samples.Length; i++)
        {
            float sample = samples[i];
            sum += sample * sample;
        }

        return sum;
    }

    private static float FindPeakVectorized(ReadOnlySpan<float> samples)
    {
        int vectorSize = Vector<float>.Count;
        int limit = samples.Length - vectorSize;
        var vPeak = Vector<float>.Zero;
        int i = 0;

        for (; i <= limit; i += vectorSize)
        {
            var vector = new Vector<float>(samples.Slice(i, vectorSize));
            var abs = Vector.Abs(vector);
            // GreaterThan returns false when abs is NaN, preserving any prior finite peak across platforms.
            vPeak = Vector.ConditionalSelect(Vector.GreaterThan(abs, vPeak), abs, vPeak);
        }

        float peak = 0f;
        for (int j = 0; j < vectorSize; j++)
        {
            float lane = vPeak[j];
            if (lane > peak)
                peak = lane;
        }

        for (; i < samples.Length; i++)
        {
            float abs = MathF.Abs(samples[i]);
            if (abs > peak)
                peak = abs;
        }

        return peak;
    }

    #endregion
}

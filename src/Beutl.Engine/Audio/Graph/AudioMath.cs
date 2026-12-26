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
        for (int i = 0; i < buffer.Length; i++)
        {
            float sample = buffer[i];
            float abs = MathF.Abs(sample);

            if (abs > threshold)
            {
                float excess = abs - threshold;
                float compressedExcess = excess / ratio;
                float newAbs = threshold + compressedExcess;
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
        ReadOnlySpan<float> source,
        MediaTime sourceStart,
        int sourceRate,
        Span<float> target,
        MediaTime targetStart,
        int targetRate
    )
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
        for (int i = 0; i < buffer.Length; i++)
        {
            float sample = buffer[i];
            buffer[i] = float.IsFinite(sample) ? Math.Clamp(sample, -1f, 1f) : 0f;
        }
    }

    #region Vectorized Implementations

    private static double CalculateRmsVectorized(ReadOnlySpan<float> samples)
    {
        double sum = 0.0;
        int vectorSize = Vector<float>.Count;
        int vectorCount = samples.Length / vectorSize;

        for (int i = 0; i < vectorCount; i++)
        {
            int offset = i * vectorSize;
            var vector = new Vector<float>(samples.Slice(offset, vectorSize));
            var squared = vector * vector;

            for (int j = 0; j < vectorSize; j++)
            {
                sum += squared[j];
            }
        }

        // Handle remaining elements
        int remaining = samples.Length % vectorSize;
        if (remaining > 0)
        {
            int offset = vectorCount * vectorSize;
            for (int i = offset; i < samples.Length; i++)
            {
                float sample = samples[i];
                sum += sample * sample;
            }
        }

        return sum;
    }

    private static float FindPeakVectorized(ReadOnlySpan<float> samples)
    {
        float peak = 0f;
        int vectorSize = Vector<float>.Count;
        int vectorCount = samples.Length / vectorSize;

        for (int i = 0; i < vectorCount; i++)
        {
            int offset = i * vectorSize;
            var vector = new Vector<float>(samples.Slice(offset, vectorSize));
            var abs = Vector.Abs(vector);

            for (int j = 0; j < vectorSize; j++)
            {
                if (abs[j] > peak)
                    peak = abs[j];
            }
        }

        // Handle remaining elements
        int remaining = samples.Length % vectorSize;
        if (remaining > 0)
        {
            int offset = vectorCount * vectorSize;
            for (int i = offset; i < samples.Length; i++)
            {
                float abs = MathF.Abs(samples[i]);
                if (abs > peak)
                    peak = abs;
            }
        }

        return peak;
    }

    #endregion
}

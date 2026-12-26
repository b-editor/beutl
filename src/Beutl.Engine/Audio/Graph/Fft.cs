using System.Collections.Concurrent;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Beutl.Audio.Graph;

internal static class Fft
{
    private sealed class FloatPlan
    {
        public readonly int[] BitRev;
        public readonly float[] TwiddleReal;
        public readonly float[] TwiddleImag;

        public FloatPlan(int n)
        {
            BitRev = new int[n];
            int j = 0;
            for (int i = 1; i < n; i++)
            {
                int bit = n >> 1;
                for (; (j & bit) != 0; bit >>= 1)
                    j ^= bit;
                j ^= bit;
                BitRev[i] = j;
            }

            // Stage `size` uses `half = size >> 1` twiddle factors packed at offset `half - 1` (total n - 1 entries).
            // Computed with the exact float recurrence so SIMD butterflies stay bit-identical to the scalar reference.
            TwiddleReal = new float[n];
            TwiddleImag = new float[n];
            for (int size = 2; size <= n; size <<= 1)
            {
                int half = size >> 1;
                int offset = half - 1;
                double theta = -2.0 * Math.PI / size;
                float wStepReal = (float)Math.Cos(theta);
                float wStepImag = (float)Math.Sin(theta);
                float wr = 1f;
                float wi = 0f;
                for (int k = 0; k < half; k++)
                {
                    TwiddleReal[offset + k] = wr;
                    TwiddleImag[offset + k] = wi;
                    float nextWr = wr * wStepReal - wi * wStepImag;
                    float nextWi = wr * wStepImag + wi * wStepReal;
                    wr = nextWr;
                    wi = nextWi;
                }
            }
        }
    }

    private static readonly ConcurrentDictionary<int, float[]> s_hannWindows = new();
    private static readonly ConcurrentDictionary<int, FloatPlan> s_floatPlans = new();

    public static bool IsPowerOfTwo(int value) => value > 0 && (value & (value - 1)) == 0;

    public static int ClampToPowerOfTwo(int value, int min = 64, int max = 16384)
    {
        if (value < min) value = min;
        if (value > max) value = max;
        int p = 1;
        while (p < value) p <<= 1;
        if (p > max) p >>= 1;
        return p;
    }

    public static void ApplyHann(Span<float> window)
    {
        int n = window.Length;
        if (n <= 1) return;

        float[] coeffs = s_hannWindows.GetOrAdd(n, static size =>
        {
            float[] arr = new float[size];
            double factor = 2.0 * Math.PI / (size - 1);
            for (int i = 0; i < size; i++)
            {
                arr[i] = (float)(0.5 * (1.0 - Math.Cos(factor * i)));
            }
            return arr;
        });

        AudioMath.MultiplyInPlace(window, coeffs);
    }

    // Generic so double callers run the same operations, in the same order, as float ones.
    public static void Forward<T>(Span<T> real, Span<T> imag)
        where T : IFloatingPointIeee754<T>
    {
        int n = real.Length;
        if (n != imag.Length) throw new ArgumentException("real and imag must have the same length.");
        if (!IsPowerOfTwo(n)) throw new ArgumentException("length must be a power of two.", nameof(real));
        if (n <= 1) return;

        if (typeof(T) == typeof(float))
        {
            ForwardFloat(
                MemoryMarshal.CreateSpan(ref Unsafe.As<T, float>(ref MemoryMarshal.GetReference(real)), n),
                MemoryMarshal.CreateSpan(ref Unsafe.As<T, float>(ref MemoryMarshal.GetReference(imag)), n));
            return;
        }

        // Bit-reversal permutation
        int j = 0;
        for (int i = 1; i < n; i++)
        {
            int bit = n >> 1;
            for (; (j & bit) != 0; bit >>= 1)
            {
                j ^= bit;
            }
            j ^= bit;
            if (i < j)
            {
                (real[i], real[j]) = (real[j], real[i]);
                (imag[i], imag[j]) = (imag[j], imag[i]);
            }
        }

        // Cooley-Tukey butterflies
        for (int size = 2; size <= n; size <<= 1)
        {
            int half = size >> 1;
            double theta = -2.0 * Math.PI / size;
            (double sinTheta, double cosTheta) = Math.SinCos(theta);
            T wStepReal = T.CreateTruncating(cosTheta);
            T wStepImag = T.CreateTruncating(sinTheta);

            for (int start = 0; start < n; start += size)
            {
                T wr = T.One;
                T wi = T.Zero;
                for (int k = 0; k < half; k++)
                {
                    int evenIdx = start + k;
                    int oddIdx = evenIdx + half;

                    T tReal = wr * real[oddIdx] - wi * imag[oddIdx];
                    T tImag = wr * imag[oddIdx] + wi * real[oddIdx];

                    real[oddIdx] = real[evenIdx] - tReal;
                    imag[oddIdx] = imag[evenIdx] - tImag;
                    real[evenIdx] += tReal;
                    imag[evenIdx] += tImag;

                    T nextWr = wr * wStepReal - wi * wStepImag;
                    T nextWi = wr * wStepImag + wi * wStepReal;
                    wr = nextWr;
                    wi = nextWi;
                }
            }
        }
    }

    private static void ForwardFloat(Span<float> real, Span<float> imag)
    {
        int n = real.Length;
        FloatPlan plan = s_floatPlans.GetOrAdd(n, static size => new FloatPlan(size));
        int[] bitRev = plan.BitRev;

        for (int i = 1; i < n; i++)
        {
            int j = bitRev[i];
            if (i < j)
            {
                (real[i], real[j]) = (real[j], real[i]);
                (imag[i], imag[j]) = (imag[j], imag[i]);
            }
        }

        ReadOnlySpan<float> twiddleReal = plan.TwiddleReal;
        ReadOnlySpan<float> twiddleImag = plan.TwiddleImag;
        int vectorSize = Vector<float>.Count;

        for (int size = 2; size <= n; size <<= 1)
        {
            int half = size >> 1;
            int twiddleOffset = half - 1;

            if (Vector.IsHardwareAccelerated && half >= vectorSize)
            {
                ReadOnlySpan<float> stageWr = twiddleReal.Slice(twiddleOffset, half);
                ReadOnlySpan<float> stageWi = twiddleImag.Slice(twiddleOffset, half);

                for (int start = 0; start < n; start += size)
                {
                    int k = 0;
                    for (; k <= half - vectorSize; k += vectorSize)
                    {
                        int evenIdx = start + k;
                        int oddIdx = evenIdx + half;

                        var wr = new Vector<float>(stageWr.Slice(k, vectorSize));
                        var wi = new Vector<float>(stageWi.Slice(k, vectorSize));
                        var er = new Vector<float>(real.Slice(evenIdx, vectorSize));
                        var ei = new Vector<float>(imag.Slice(evenIdx, vectorSize));
                        var or = new Vector<float>(real.Slice(oddIdx, vectorSize));
                        var oi = new Vector<float>(imag.Slice(oddIdx, vectorSize));

                        var tr = wr * or - wi * oi;
                        var ti = wr * oi + wi * or;

                        (er - tr).CopyTo(real.Slice(oddIdx, vectorSize));
                        (ei - ti).CopyTo(imag.Slice(oddIdx, vectorSize));
                        (er + tr).CopyTo(real.Slice(evenIdx, vectorSize));
                        (ei + ti).CopyTo(imag.Slice(evenIdx, vectorSize));
                    }

                    for (; k < half; k++)
                    {
                        int evenIdx = start + k;
                        int oddIdx = evenIdx + half;
                        float wr = stageWr[k];
                        float wi = stageWi[k];
                        float or = real[oddIdx];
                        float oi = imag[oddIdx];
                        float tr = wr * or - wi * oi;
                        float ti = wr * oi + wi * or;
                        real[oddIdx] = real[evenIdx] - tr;
                        imag[oddIdx] = imag[evenIdx] - ti;
                        real[evenIdx] += tr;
                        imag[evenIdx] += ti;
                    }
                }
            }
            else
            {
                for (int start = 0; start < n; start += size)
                {
                    for (int k = 0; k < half; k++)
                    {
                        int evenIdx = start + k;
                        int oddIdx = evenIdx + half;
                        float wr = twiddleReal[twiddleOffset + k];
                        float wi = twiddleImag[twiddleOffset + k];
                        float or = real[oddIdx];
                        float oi = imag[oddIdx];
                        float tr = wr * or - wi * oi;
                        float ti = wr * oi + wi * or;
                        real[oddIdx] = real[evenIdx] - tr;
                        imag[oddIdx] = imag[evenIdx] - ti;
                        real[evenIdx] += tr;
                        imag[evenIdx] += ti;
                    }
                }
            }
        }
    }

    public static void Magnitudes(ReadOnlySpan<float> real, ReadOnlySpan<float> imag, Span<float> outMagnitudes)
    {
        int bins = outMagnitudes.Length;
        int i = 0;
        if (Vector.IsHardwareAccelerated && bins >= Vector<float>.Count)
        {
            int vectorSize = Vector<float>.Count;
            int limit = bins - vectorSize;
            for (; i <= limit; i += vectorSize)
            {
                var vRe = new Vector<float>(real.Slice(i, vectorSize));
                var vIm = new Vector<float>(imag.Slice(i, vectorSize));
                Vector.SquareRoot((vRe * vRe) + (vIm * vIm)).CopyTo(outMagnitudes.Slice(i, vectorSize));
            }
        }

        for (; i < bins; i++)
        {
            float re = real[i];
            float im = imag[i];
            outMagnitudes[i] = MathF.Sqrt(re * re + im * im);
        }
    }

    public static float MagnitudeToDb(float magnitude, float reference)
    {
        if (magnitude <= 0f || reference <= 0f) return -160f;
        return 20f * MathF.Log10(magnitude / reference);
    }
}

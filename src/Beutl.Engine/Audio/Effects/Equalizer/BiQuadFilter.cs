namespace Beutl.Audio.Effects.Equalizer;

/// <summary>
/// Implementation of a BiQuad (second-order IIR) filter.
/// </summary>
public sealed class BiQuadFilter
{
    // Normalized filter coefficients
    private float _b0, _b1, _b2;
    private float _a1, _a2;

    // State variables (Direct Form II Transposed)
    private float _z1, _z2;

    // Current settings
    private BiQuadFilterType _type;
    private float _frequency;
    private float _q;
    private float _gainDb;
    private int _sampleRate;

    /// <summary>
    /// Calculates the filter coefficients.
    /// </summary>
    /// <param name="type">Filter type.</param>
    /// <param name="frequency">Center frequency in Hz.</param>
    /// <param name="q">Q factor (determines bandwidth).</param>
    /// <param name="gainDb">Gain in dB - used for Peak, LowShelf, and HighShelf filters.</param>
    /// <param name="sampleRate">Sample rate.</param>
    public void CalculateCoefficients(BiQuadFilterType type, float frequency, float q, float gainDb, int sampleRate)
    {
        TryCalculateCoefficients(type, frequency, q, gainDb, sampleRate);
    }

    internal bool TryCalculateCoefficients(BiQuadFilterType type, float frequency, float q, float gainDb, int sampleRate)
    {
        // Skip recalculation only when the new parameters are indistinguishable from the last ones.
        // ProcessAnimated calls this per-sample, so the threshold must be tight enough that smooth
        // per-sample Q/gain/frequency ramps are not quantized into audible stair-steps.
        const float epsilon = 1e-5f;
        if (_type == type && Math.Abs(_frequency - frequency) < epsilon &&
            Math.Abs(_q - q) < epsilon && Math.Abs(_gainDb - gainDb) < epsilon &&
            _sampleRate == sampleRate)
        {
            return false;
        }

        _type = type;
        _frequency = frequency;
        _q = q;
        _gainDb = gainDb;
        _sampleRate = sampleRate;

        ComputeCoefficients(type, frequency, q, gainDb, sampleRate,
            out _b0, out _b1, out _b2, out _a1, out _a2);
        return true;
    }

    // Takes the coefficients and settings of a filter with the same history, keeping this filter's own state.
    internal void CopyCoefficientsFrom(BiQuadFilter source)
    {
        _b0 = source._b0;
        _b1 = source._b1;
        _b2 = source._b2;
        _a1 = source._a1;
        _a2 = source._a2;
        _type = source._type;
        _frequency = source._frequency;
        _q = source._q;
        _gainDb = source._gainDb;
        _sampleRate = source._sampleRate;
    }

    /// <summary>
    /// Computes normalized BiQuad coefficients without touching any filter state.
    /// </summary>
    public static void ComputeCoefficients(
        BiQuadFilterType type, float frequency, float q, float gainDb, int sampleRate,
        out float b0Out, out float b1Out, out float b2Out, out float a1Out, out float a2Out)
    {
        // Closer to the Nyquist frequency, single-precision coefficients lose their stability margin. The 20 kHz top
        // of an equalizer band stays below this limit at 44.1 kHz and above.
        frequency = Math.Clamp(frequency, 20f, Math.Max(20f, sampleRate * 0.49f));
        q = Math.Max(q, 0.1f);

        // Normalized angular frequency
        float omega = 2f * MathF.PI * frequency / sampleRate;
        (float sinOmega, float cosOmega) = MathF.SinCos(omega);
        float alpha = sinOmega / (2f * q);

        float b0, b1, b2, a0, a1, a2;

        switch (type)
        {
            case BiQuadFilterType.LowPass:
                b0 = (1f - cosOmega) / 2f;
                b1 = 1f - cosOmega;
                b2 = (1f - cosOmega) / 2f;
                a0 = 1f + alpha;
                a1 = -2f * cosOmega;
                a2 = 1f - alpha;
                break;

            case BiQuadFilterType.HighPass:
                b0 = (1f + cosOmega) / 2f;
                b1 = -(1f + cosOmega);
                b2 = (1f + cosOmega) / 2f;
                a0 = 1f + alpha;
                a1 = -2f * cosOmega;
                a2 = 1f - alpha;
                break;

            case BiQuadFilterType.BandPass:
                b0 = alpha;
                b1 = 0f;
                b2 = -alpha;
                a0 = 1f + alpha;
                a1 = -2f * cosOmega;
                a2 = 1f - alpha;
                break;

            case BiQuadFilterType.Notch:
                b0 = 1f;
                b1 = -2f * cosOmega;
                b2 = 1f;
                a0 = 1f + alpha;
                a1 = -2f * cosOmega;
                a2 = 1f - alpha;
                break;

            case BiQuadFilterType.Peak:
                {
                    float A = MathF.Pow(10f, gainDb / 40f); // sqrt(10^(dB/20))
                    b0 = 1f + alpha * A;
                    b1 = -2f * cosOmega;
                    b2 = 1f - alpha * A;
                    a0 = 1f + alpha / A;
                    a1 = -2f * cosOmega;
                    a2 = 1f - alpha / A;
                }
                break;

            case BiQuadFilterType.LowShelf:
                {
                    float A = MathF.Pow(10f, gainDb / 40f);
                    float sqrtA = MathF.Sqrt(A);
                    float sqrtA2Alpha = 2f * sqrtA * alpha;
                    b0 = A * ((A + 1f) - (A - 1f) * cosOmega + sqrtA2Alpha);
                    b1 = 2f * A * ((A - 1f) - (A + 1f) * cosOmega);
                    b2 = A * ((A + 1f) - (A - 1f) * cosOmega - sqrtA2Alpha);
                    a0 = (A + 1f) + (A - 1f) * cosOmega + sqrtA2Alpha;
                    a1 = -2f * ((A - 1f) + (A + 1f) * cosOmega);
                    a2 = (A + 1f) + (A - 1f) * cosOmega - sqrtA2Alpha;
                }
                break;

            case BiQuadFilterType.HighShelf:
                {
                    float A = MathF.Pow(10f, gainDb / 40f);
                    float sqrtA = MathF.Sqrt(A);
                    float sqrtA2Alpha = 2f * sqrtA * alpha;
                    b0 = A * ((A + 1f) + (A - 1f) * cosOmega + sqrtA2Alpha);
                    b1 = -2f * A * ((A - 1f) + (A + 1f) * cosOmega);
                    b2 = A * ((A + 1f) + (A - 1f) * cosOmega - sqrtA2Alpha);
                    a0 = (A + 1f) - (A - 1f) * cosOmega + sqrtA2Alpha;
                    a1 = 2f * ((A - 1f) - (A + 1f) * cosOmega);
                    a2 = (A + 1f) - (A - 1f) * cosOmega - sqrtA2Alpha;
                }
                break;

            default:
                // Pass-through
                b0Out = 1f;
                b1Out = 0f;
                b2Out = 0f;
                a1Out = 0f;
                a2Out = 0f;
                return;
        }

        // Normalize by a0
        b0Out = b0 / a0;
        b1Out = b1 / a0;
        b2Out = b2 / a0;
        a1Out = a1 / a0;
        a2Out = a2 / a0;
    }

    /// <summary>
    /// Evaluates |H(e^jω)| in dB at <paramref name="measuredFrequency"/> for the given band settings,
    /// without touching any filter state. Matches the transfer function the renderer applies at runtime.
    /// </summary>
    public static double CalculateResponseDb(
        BiQuadFilterType type, float centerFrequency, float q, float gainDb,
        int sampleRate, float measuredFrequency)
    {
        ComputeCoefficients(type, centerFrequency, q, gainDb, sampleRate,
            out float b0, out float b1, out float b2, out float a1, out float a2);

        double omega = 2.0 * Math.PI * Math.Clamp(measuredFrequency, 0.0001f, sampleRate / 2f) / sampleRate;
        double cos1 = Math.Cos(omega);
        double sin1 = Math.Sin(omega);
        double cos2 = Math.Cos(2.0 * omega);
        double sin2 = Math.Sin(2.0 * omega);

        double numR = b0 + b1 * cos1 + b2 * cos2;
        double numI = -(b1 * sin1 + b2 * sin2);
        double denR = 1.0 + a1 * cos1 + a2 * cos2;
        double denI = -(a1 * sin1 + a2 * sin2);

        double numMag2 = numR * numR + numI * numI;
        double denMag2 = denR * denR + denI * denI;

        const double minDb = -96.0;
        if (denMag2 <= double.Epsilon || numMag2 <= 0.0) return minDb;
        double ratio = numMag2 / denMag2;
        if (ratio <= 0.0) return minDb;
        return Math.Max(10.0 * Math.Log10(ratio), minDb);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    public float Process(float input)
    {
        // Direct Form II Transposed
        float output = _b0 * input + _z1;
        _z1 = _b1 * input - _a1 * output + _z2;
        _z2 = _b2 * input - _a2 * output;
        return output;
    }

    public void ProcessBuffer(ReadOnlySpan<float> input, Span<float> output)
    {
        if (input.Length != output.Length)
            throw new ArgumentException("Input and output buffers must have the same length.");

        float b0 = _b0, b1 = _b1, b2 = _b2;
        float a1 = _a1, a2 = _a2;
        float z1 = _z1, z2 = _z2;

        for (int i = 0; i < input.Length; i++)
        {
            float sample = input[i];
            float y = b0 * sample + z1;
            z1 = b1 * sample - a1 * y + z2;
            z2 = b2 * sample - a2 * y;
            output[i] = y;
        }

        _z1 = z1;
        _z2 = z2;
    }

    public void Reset()
    {
        _z1 = 0f;
        _z2 = 0f;
    }

    /// <summary>
    /// Creates a new instance of the filter with the same coefficients.
    /// </summary>
    /// <returns>A new BiQuadFilter instance.</returns>
    public BiQuadFilter Clone()
    {
        return new BiQuadFilter
        {
            _b0 = _b0,
            _b1 = _b1,
            _b2 = _b2,
            _a1 = _a1,
            _a2 = _a2,
            _type = _type,
            _frequency = _frequency,
            _q = _q,
            _gainDb = _gainDb,
            _sampleRate = _sampleRate
            // State variables are reset
        };
    }
}

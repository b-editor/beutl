using System.Runtime.InteropServices;
using Beutl.Audio.Graph;

namespace Beutl.Speech;

// The features that NeMo's models are trained on: 128 mel bands every 10 ms, as logarithms, each band with a mean of 0 and a deviation of 1.
internal static class SpeechFeatures
{
    public const int SampleRate = 16000;
    public const int Bands = 128;
    public const int HopSize = 160;
    private const int FftSize = 512;
    private const int WindowSize = 400;
    private const int Bins = FftSize / 2 + 1;
    private const float Preemphasis = 0.97f;
    private static readonly float[] s_window = CreateWindow();
    private static readonly (int First, float[] Weights)[] s_filters = CreateFilters();

    // Band by band, so that the array is what the model takes: [bands, frames].
    public static float[] Compute(ReadOnlySpan<float> samples, out int frames)
    {
        frames = samples.Length / HopSize;
        var features = new float[Bands * frames];
        var real = new float[FftSize];
        var imaginary = new float[FftSize];
        var power = new float[Bins];
        for (int frame = 0; frame < frames; frame++)
        {
            int start = frame * HopSize - FftSize / 2;
            for (int i = 0; i < FftSize; i++)
            {
                int at = start + i;
                float value = at >= 0 && at < samples.Length ? samples[at] - (at > 0 ? Preemphasis * samples[at - 1] : 0) : 0;
                real[i] = value * s_window[i];
            }

            Array.Clear(imaginary);
            Fft.Forward(real, imaginary);
            for (int i = 0; i < Bins; i++)
                power[i] = real[i] * real[i] + imaginary[i] * imaginary[i];
            for (int band = 0; band < Bands; band++)
            {
                (int first, float[] weights) = s_filters[band];
                double sum = 0;
                for (int i = 0; i < weights.Length; i++)
                    sum += weights[i] * power[first + i];
                features[band * frames + frame] = MathF.Log((float)sum + 5.9604645e-8f);
            }
        }

        for (int band = 0; band < Bands; band++)
            Normalize(features.AsSpan(band * frames, frames));
        return features;
    }

    private static void Normalize(Span<float> values)
    {
        if (values.Length < 2)
            return;
        double mean = 0;
        foreach (float value in values)
            mean += value;
        mean /= values.Length;
        double variance = 0;
        foreach (float value in values)
            variance += (value - mean) * (value - mean);
        double deviation = Math.Sqrt(variance / (values.Length - 1)) + 1e-5;
        foreach (ref float value in values)
            value = (float)((value - mean) / deviation);
    }

    private static float[] CreateWindow()
    {
        var window = new float[FftSize];
        const int Padding = (FftSize - WindowSize) / 2;
        for (int i = 0; i < WindowSize; i++)
            window[Padding + i] = (float)(0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (WindowSize - 1)));
        return window;
    }

    // As librosa makes them: Slaney's scale, linear below 1 kHz, and triangles of the same area.
    private static (int, float[])[] CreateFilters()
    {
        double highest = ToMel(SampleRate / 2.0);
        var edges = new double[Bands + 2];
        for (int i = 0; i < edges.Length; i++)
            edges[i] = ToHertz(highest * i / (Bands + 1));
        var filters = new (int, float[])[Bands];
        for (int band = 0; band < Bands; band++)
        {
            (double left, double center, double right) = (edges[band], edges[band + 1], edges[band + 2]);
            var weights = new float[Bins];
            for (int i = 0; i < Bins; i++)
            {
                double hertz = i * (double)SampleRate / FftSize;
                double weight = Math.Min((hertz - left) / (center - left), (right - hertz) / (right - center));
                weights[i] = (float)(Math.Max(0, weight) * 2 / (right - left));
            }

            int first = Array.FindIndex(weights, static weight => weight > 0);
            int last = Array.FindLastIndex(weights, static weight => weight > 0);
            filters[band] = first < 0 ? (0, []) : (first, weights[first..(last + 1)]);
        }

        return filters;
    }

    private const double LinearStep = 200.0 / 3;
    // The logarithm of 6.4, by 27.
    private const double LogStep = 0.06875177742094912;

    private static double ToMel(double hertz)
        => hertz < 1000 ? hertz / LinearStep : 1000 / LinearStep + Math.Log(hertz / 1000) / LogStep;

    private static double ToHertz(double mel)
        => mel < 1000 / LinearStep ? mel * LinearStep : 1000 * Math.Exp(LogStep * (mel - 1000 / LinearStep));
}

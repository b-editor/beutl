using Beutl.Audio;
using Beutl.Audio.Graph;
using Beutl.Media.Decoding;

namespace Beutl.Editor.Services.SoundSync;

// The sound of a file in one channel at 8 kHz, and how it goes up and down in 16 bands and in all of them together. That is all it takes to
// find the same sound in another file.
internal sealed class SoundTrack
{
    public const int SampleRate = 8000;
    // The curves have a value every 10 ms.
    public const int Hop = 80;
    // What is outside is mostly the noise of a room, or was cut off by a recorder.
    public const double LowestFrequency = 100;
    public const double HighestFrequency = 3800;
    private const int Window = 256;
    private const int BandCount = 16;
    // How far to both sides the mean goes that is taken out of a curve.
    private const int MeanReach = 50;

    public SoundTrack(float[] samples)
    {
        Samples = samples;
        (Bands, Loudness) = Measure(samples);
    }

    public float[] Samples { get; }

    public float[][] Bands { get; }

    public float[] Loudness { get; }

    // Null for a file without sound. It is read from its start on, as a position in a compressed file is not always exact.
    public static SoundTrack? Read(string path, DecoderRegistry decoders, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        using MediaReader reader = MediaReader.Open(path, new MediaOptions(MediaMode.Audio) { IsBackground = true }, decoders);
        if (!reader.HasAudio || reader.AudioInfo.SampleRate <= 0) return null;

        int rate = reader.AudioInfo.SampleRate;
        double duration = reader.AudioInfo.Duration.ToDouble();
        var resampler = new SoundTrackResampler(rate, (int)Math.Clamp(duration * SampleRate, 0, int.MaxValue / 8));
        var mono = new float[rate];
        for (long position = 0; position <= int.MaxValue - rate; position += rate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // What comes after a part that cannot be read has no certain place.
            if (!reader.ReadAudio((int)position, rate, out AudioBuffer? buffer)) break;
            using (buffer)
            {
                int count = Math.Min(rate, buffer.SampleCount);
                MixDown(buffer, mono.AsSpan(0, count));
                resampler.Append(mono.AsSpan(0, count));
                if (count < rate) break;
            }

            if (duration > 0) progress?.Report(Math.Min(1, (position + rate) / (duration * rate)));
        }

        float[] samples = resampler.Finish();
        return samples.Length > 0 ? new SoundTrack(samples) : null;
    }

    private static void MixDown(AudioBuffer buffer, Span<float> target)
    {
        target.Clear();
        float scale = 1f / Math.Max(1, buffer.ChannelCount);
        for (int channel = 0; channel < buffer.ChannelCount; channel++)
        {
            ReadOnlySpan<float> source = buffer.GetChannelData(channel)[..target.Length];
            for (int i = 0; i < target.Length; i++) target[i] += source[i] * scale;
        }
    }

    private static (float[][] Bands, float[] Loudness) Measure(float[] samples)
    {
        int length = Math.Max(0, ((samples.Length - Window) / Hop) + 1);
        int[][] bins = FindBins();
        var window = new float[Window];
        for (int i = 0; i < Window; i++) window[i] = (float)(0.5 - (0.5 * Math.Cos(2 * Math.PI * i / Window)));

        float[][] bands = [.. bins.Select(_ => new float[length])];
        var loudness = new float[length];
        var real = new float[Window];
        var imaginary = new float[Window];
        for (int at = 0; at < length; at++)
        {
            for (int i = 0; i < Window; i++) real[i] = samples[(at * Hop) + i] * window[i];
            Array.Clear(imaginary);
            Fft.Forward<float>(real, imaginary);
            for (int band = 0; band < bins.Length; band++)
            {
                float energy = 0;
                foreach (int bin in bins[band]) energy += (real[bin] * real[bin]) + (imaginary[bin] * imaginary[bin]);
                bands[band][at] = energy;
                loudness[at] += energy;
            }
        }

        foreach (float[] band in bands) Normalize(band);
        Normalize(loudness);
        return (bands, loudness);
    }

    // The bands are as wide as they are heard. The lowest are narrower than the steps of the spectrum, and take the nearest one.
    private static int[][] FindBins()
        => [.. Enumerable.Range(0, BandCount).Select(static band =>
        {
            double low = Edge(band);
            double high = Edge(band + 1);
            int[] bins = [.. Enumerable.Range(0, (Window / 2) + 1).Where(bin => FrequencyOf(bin) >= low - 1e-6 && FrequencyOf(bin) < high)];
            return bins.Length > 0 ? bins : [(int)Math.Round((low + high) / 2 * Window / SampleRate)];
        })];

    private static double Edge(int band) => LowestFrequency * Math.Pow(HighestFrequency / LowestFrequency, band / (double)BandCount);

    private static double FrequencyOf(int bin) => bin * (double)SampleRate / Window;

    // Only how it goes up and down counts, and not how loud a recorder was set.
    private static void Normalize(float[] curve)
    {
        if (curve.Length == 0) return;

        float floor = (float)((1e-3 * curve.Average(static value => (double)value)) + 1e-9);
        var sums = new double[curve.Length + 1];
        for (int i = 0; i < curve.Length; i++)
        {
            curve[i] = MathF.Log(curve[i] + floor);
            sums[i + 1] = sums[i] + curve[i];
        }

        for (int i = 0; i < curve.Length; i++)
        {
            int from = Math.Max(0, i - MeanReach);
            int to = Math.Min(curve.Length, i + MeanReach + 1);
            curve[i] = (float)(curve[i] - ((sums[to] - sums[from]) / (to - from)));
        }

        double mean = curve.Average(static value => (double)value);
        double deviation = Math.Sqrt(curve.Average(value => (value - mean) * (value - mean)));
        if (deviation < 1e-6) return;
        for (int i = 0; i < curve.Length; i++) curve[i] = (float)(curve[i] / deviation);
    }
}

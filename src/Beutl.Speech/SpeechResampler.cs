namespace Beutl.Speech;

// To the 16 kHz of the models, with a windowed sinc that keeps what is above 8 kHz out.
internal static class SpeechResampler
{
    private const int ZeroCrossings = 16;

    public static float[] Resample(float[] samples, int rate)
    {
        if (rate == SpeechFeatures.SampleRate)
            return samples;
        double ratio = (double)SpeechFeatures.SampleRate / rate;
        double cutoff = Math.Min(1, ratio) * 0.95;
        double reach = ZeroCrossings / cutoff;
        var result = new float[(int)(samples.LongLength * SpeechFeatures.SampleRate / rate)];
        Parallel.For(0, result.Length, i =>
        {
            double center = i / ratio;
            int first = Math.Max(0, (int)Math.Ceiling(center - reach));
            int last = Math.Min(samples.Length - 1, (int)Math.Floor(center + reach));
            double sum = 0;
            for (int k = first; k <= last; k++)
            {
                double distance = k - center;
                double angle = Math.PI * distance * cutoff;
                double sinc = Math.Abs(angle) < 1e-9 ? 1 : Math.Sin(angle) / angle;
                double window = 0.5 + 0.5 * Math.Cos(Math.PI * distance / reach);
                sum += samples[k] * sinc * window * cutoff;
            }

            result[i] = (float)sum;
        });
        return result;
    }
}

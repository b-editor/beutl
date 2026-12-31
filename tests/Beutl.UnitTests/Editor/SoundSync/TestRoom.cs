namespace Beutl.UnitTests.Editor.SoundSync;

// What is said in a room, and how recorders hear it, each with its own start, distance, noise and clock.
internal static class TestRoom
{
    private const int Rate = 16000;

    // Syllables of noise at different pitches, none of which comes again.
    public static float[] Talk(int seed, double seconds)
    {
        var random = new Random(seed);
        var samples = new float[(int)(seconds * Rate)];
        double low = 0, band = 0;
        for (int at = 0; at < samples.Length;)
        {
            int length = (int)((0.08 + (random.NextDouble() * 0.25)) * Rate);
            double level = 0.1 + (random.NextDouble() * 0.6);
            double pitch = 2 * Math.Sin(Math.PI * (200 + (random.NextDouble() * 2500)) / Rate);
            for (int i = 0; i < length && at < samples.Length; i++, at++)
            {
                double high = ((random.NextDouble() - 0.5) * level * Math.Sin(Math.PI * i / length)) - low - (0.4 * band);
                band += pitch * high;
                low += pitch * band;
                samples[at] = (float)Math.Clamp(band, -1, 1);
            }

            at += random.Next(3) == 0 ? (int)(random.NextDouble() * 0.4 * Rate) : 0;
        }

        return samples;
    }

    // From start of the room on. A clock that runs fast by drift takes more samples for the same time.
    public static float[] Hear(float[] room, double start, double seconds, int seed, double noise = 0.02, double echo = 0.3, double drift = 0, int rate = Rate)
    {
        var random = new Random(seed);
        var samples = new float[(int)(seconds * rate)];
        for (int i = 0; i < samples.Length; i++)
        {
            double at = (start + (i / (double)rate / (1 + drift))) * Rate;
            samples[i] = (float)Math.Clamp(At(at) + (echo * At(at - (0.011 * Rate))) + (noise * (random.NextDouble() - 0.5)), -1, 1);
        }

        return samples;

        double At(double index)
        {
            int before = (int)Math.Floor(index);
            if (before < 0 || before + 1 >= room.Length) return 0;
            return room[before] + ((index - before) * (room[before + 1] - room[before]));
        }
    }

    public static void Write(string path, float[] samples, int rate = Rate)
    {
        using var writer = new BinaryWriter(File.Create(path));
        writer.Write("RIFF"u8);
        writer.Write(36 + (samples.Length * 2));
        writer.Write("WAVEfmt "u8);
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)1);
        writer.Write(rate);
        writer.Write(rate * 2);
        writer.Write((short)2);
        writer.Write((short)16);
        writer.Write("data"u8);
        writer.Write(samples.Length * 2);
        foreach (float sample in samples) writer.Write((short)(short.MaxValue * sample));
    }
}

namespace Beutl.FFmpegIpc.Tests;

/// <summary>Writes WAV inputs for the tests that start FFmpeg, here and in Beutl.FFmpegWorker.Tests.</summary>
internal static class TestWav
{
    // 0.1 s of 8 kHz mono 16-bit silence: decodable by FFmpeg's base demuxer, but without a video stream.
    public static void WriteSilentPcmWav(string path)
    {
        const int sampleRate = 8000;
        const int dataSize = 1600;

        using var writer = new BinaryWriter(new FileStream(path, FileMode.Create, FileAccess.Write));
        writer.Write("RIFF"u8);
        writer.Write(36 + dataSize);
        writer.Write("WAVE"u8);
        writer.Write("fmt "u8);
        writer.Write(16);
        writer.Write((short)1); // PCM
        writer.Write((short)1); // mono
        writer.Write(sampleRate);
        writer.Write(sampleRate * 2);
        writer.Write((short)2);
        writer.Write((short)16);
        writer.Write("data"u8);
        writer.Write(dataSize);
        writer.Write(new byte[dataSize]);
    }

    /// <summary>The value of sample <paramref name="index"/> of <see cref="WriteSinePcmWav"/>, as FFmpeg decodes it to float.</summary>
    public static float SineSample(int index, int sampleRate)
        => (short)Math.Round(Math.Sin(2 * Math.PI * 440 * index / sampleRate) * 12000) / 32768f;

    // A 440 Hz tone, mono 16-bit, that FFmpeg decodes without loss.
    public static void WriteSinePcmWav(string path, int sampleRate, int sampleCount)
    {
        int dataSize = sampleCount * 2;

        using var writer = new BinaryWriter(new FileStream(path, FileMode.Create, FileAccess.Write));
        writer.Write("RIFF"u8);
        writer.Write(36 + dataSize);
        writer.Write("WAVE"u8);
        writer.Write("fmt "u8);
        writer.Write(16);
        writer.Write((short)1); // PCM
        writer.Write((short)1); // mono
        writer.Write(sampleRate);
        writer.Write(sampleRate * 2);
        writer.Write((short)2);
        writer.Write((short)16);
        writer.Write("data"u8);
        writer.Write(dataSize);
        for (int i = 0; i < sampleCount; i++)
            writer.Write((short)Math.Round(Math.Sin(2 * Math.PI * 440 * i / sampleRate) * 12000));
    }
}

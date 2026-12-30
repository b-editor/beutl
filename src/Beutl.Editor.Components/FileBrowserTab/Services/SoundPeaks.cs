using Beutl.Audio;
using Beutl.Media.Decoding;
using Beutl.Media.Proxy;

namespace Beutl.Editor.Components.FileBrowserTab.Services;

// How loud a sound file is along its length, for a small picture of it.
internal static class SoundPeaks
{
    public const int Count = 64;

    // The highest value of a part alone says little: in most music it is close to the limit from the start to the end. So it is the
    // average of so many short pieces of the part.
    private const int Pieces = 16;
    private const int SamplesPerPiece = 512;

    // From 0 to 1, or null for a file without a sound that can be read.
    public static float[]? Read(DecoderRegistry decoders, string path, CancellationToken cancellationToken)
    {
        if (!ProxyFingerprint.TryFromFile(path, out ProxyFingerprint file)) return null;

        // As an element plays it that nothing was changed on, so that the timeline and this share what was decoded.
        using var reader = new AudioPeakReader(decoders, file, new AudioPeakReader.Mix(AudioChannelMap.Auto, 100, 0));
        (int rate, long samples) = reader.GetMetadata();
        if (rate <= 0 || samples is <= 0 or > int.MaxValue) return null;

        float[] peaks = new float[Count];
        for (int i = 0; i < Count; i++)
        {
            long start = samples * i / Count;
            long end = Math.Max(samples * (i + 1) / Count, start + 1);
            // The reader decodes whole seconds. Of a long part one of them has to do, as all of the file would take too long.
            if (end - start >= 2 * rate)
            {
                start = (start + rate - 1) / rate * rate;
                end = start + rate;
            }

            int pieces = (int)Math.Clamp((end - start) / SamplesPerPiece, 1, Pieces);
            float sum = 0;
            for (int j = 0; j < pieces; j++)
            {
                long from = start + ((end - start) * j / pieces);
                long length = Math.Min(SamplesPerPiece, end - from);
                if (reader.Measure(from, length, rate, samples, cancellationToken) is not { } peak) return null;

                sum += Math.Clamp(Math.Max(-peak.Min, peak.Max), 0, 1);
            }

            peaks[i] = sum / pieces;
        }

        return peaks;
    }
}

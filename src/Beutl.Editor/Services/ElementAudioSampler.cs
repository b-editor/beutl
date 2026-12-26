using Beutl.Audio;
using Beutl.Audio.Graph;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.ProjectSystem;

namespace Beutl.Editor.Services;

// Composes one clip's audio as it plays in the scene, mixed to one channel, so trims, speed and effects count.
internal static class ElementAudioSampler
{
    internal static async Task<float[]> ReadMonoAsync(
        Scene scene,
        Element element,
        TimeRange range,
        int sampleRate,
        FontManager fonts,
        DecoderRegistry? decoders,
        CancellationToken cancellationToken,
        IProgress<int>? progress = null
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (sampleRate <= 0)
        {
            return [];
        }

        int totalSamples = checked((int)range.Duration.ToSamples(sampleRate, MidpointRounding.AwayFromZero));
        if (totalSamples <= 0)
        {
            return [];
        }

        var samples = new float[totalSamples];
        ElementAudioComposition composition = await ElementAudioComposition
            .CreateAsync(fonts, scene, element, sampleRate, decoders, cancellationToken)
            .ConfigureAwait(false);
        await using var _ = composition.ConfigureAwait(false);

        int reported = -1;
        for (int written = 0; written < totalSamples; )
        {
            cancellationToken.ThrowIfCancellationRequested();
            int count = Math.Min(sampleRate, totalSamples - written);
            var window = new TimeRange(
                range.Start + MediaTime.FromSamples(written, sampleRate),
                AudioProcessContext.GetDurationForSampleCount(count, sampleRate)
            );

            using (
                AudioBuffer? buffer = await composition.ComposeAsync(window, cancellationToken).ConfigureAwait(false)
            )
                MixDown(buffer, samples.AsSpan(written, count));

            written += count;
            int percent = (int)((long)written * 100 / totalSamples);
            if (percent != reported)
            {
                reported = percent;
                progress?.Report(percent);
            }
        }

        return samples;
    }

    // Mix every channel: after pan and routing, one channel alone can be silent.
    private static void MixDown(AudioBuffer? buffer, Span<float> target)
    {
        if (buffer is not { SampleCount: > 0, ChannelCount: > 0 })
            return;

        int copied = Math.Min(target.Length, buffer.SampleCount);
        float scale = 1f / buffer.ChannelCount;
        for (int channel = 0; channel < buffer.ChannelCount; channel++)
        {
            Span<float> source = buffer.GetChannelData(channel)[..copied];
            for (int i = 0; i < copied; i++)
            {
                target[i] += source[i] * scale;
            }
        }
    }
}

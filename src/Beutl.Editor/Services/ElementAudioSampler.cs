using Beutl.Audio;
using Beutl.Audio.Composing;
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
        IProgress<int>? progress = null)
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

        // Composition reads the live scene's graph, so composition and its cleanup both stay on the thread that
        // owns the scene; callers move the analysis itself to the pool.
        TaskScheduler owner = SynchronizationContext.Current is null
            ? TaskScheduler.Current
            : TaskScheduler.FromCurrentSynchronizationContext();
        var samples = new float[totalSamples];
        var services = new SceneRenderServices(fonts, decoders);
        var composer = new Composer { SampleRate = sampleRate, ChannelLayout = scene.GetChannelLayout() };
        var compositor = new SceneCompositor(scene, services) { ForceOriginalSource = true };
        try
        {
            int reported = -1;
            for (int written = 0; written < totalSamples;)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int count = Math.Min(sampleRate, totalSamples - written);
                int destination = written;
                var window = new TimeRange(
                    range.Start + MediaTime.FromSamples(written, sampleRate),
                    AudioProcessContext.GetDurationForSampleCount(count, sampleRate));

                await Task.Factory.StartNew(
                    () => ComposeWindow(window, count, destination),
                    cancellationToken,
                    TaskCreationOptions.DenyChildAttach,
                    owner).ConfigureAwait(false);

                written += count;
                int percent = (int)((long)written * 100 / totalSamples);
                if (percent != reported)
                {
                    reported = percent;
                    progress?.Report(percent);
                }
            }
        }
        finally
        {
            await Task.Factory.StartNew(
                () =>
                {
                    try
                    {
                        composer.Dispose();
                    }
                    finally
                    {
                        compositor.Dispose();
                    }
                },
                CancellationToken.None,
                TaskCreationOptions.DenyChildAttach,
                owner).ConfigureAwait(false);
        }

        return samples;

        void ComposeWindow(TimeRange window, int count, int destination)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var reads = new AudioReadScope();
            using AudioBuffer? buffer = composer.Compose(window, compositor.EvaluateElementAudio(element, window));
            if (reads.HasFailures)
            {
                throw new InvalidDataException("Audio could not be read.");
            }

            if (buffer is { SampleCount: > 0, ChannelCount: > 0 })
            {
                // Mix every channel: after pan and routing, one channel alone can be silent.
                int copied = Math.Min(count, buffer.SampleCount);
                Span<float> target = samples.AsSpan(destination, copied);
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
    }
}

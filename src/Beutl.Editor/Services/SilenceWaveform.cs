using System.Runtime.CompilerServices;
using Beutl.Audio;
using Beutl.Audio.Graph;
using Beutl.Engine;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Source;
using Beutl.ProjectSystem;

namespace Beutl.Editor.Services;

/// <summary>Full-coverage, channel-preserving peak envelopes for silence analysis.</summary>
internal static class SilenceWaveform
{
    internal static bool HasAnalyzableAudio(Element element) =>
        element.Length.Value > MediaTime.Zero && element.Objects.Any(HasAudioSource);

    private static bool HasAudioSource(EngineObject obj) =>
        obj.IsEnabled.Value
        && obj switch
        {
            SourceSound sound => sound.Source.Value != null || sound.Source.HasExpression,
            SceneSound sound => sound.ReferencedScene.Value != null || sound.ReferencedScene.HasExpression,
            SoundGroup group => group.Children.Any(HasAudioSource),
            _ => false,
        };

    internal static int GetChunkCount(MediaTime duration) =>
        Math.Max(1, checked((int)Math.Ceiling(duration.ToSeconds() / 0.02)));

    public static async IAsyncEnumerable<WaveformChunk> GetChunksAsync(
        FontManager fonts,
        Scene scene,
        Element element,
        int chunkCount,
        [EnumeratorCancellation] CancellationToken cancellationToken = default,
        Action<Scene>? observeScene = null,
        DecoderRegistry? decoders = null,
        Action<Action>? invokeOnOwner = null,
        TimeRange? analysisRange = null
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(chunkCount);
        TimeRange range = analysisRange is { } requested ? element.Range.Intersect(requested) : element.Range;
        int sampleRate = scene.GetSampleRate();
        if (range.Duration <= MediaTime.Zero)
            yield break;
        long totalSamples = range.Duration.ToSamples(sampleRate, MidpointRounding.ToZero);
        if (totalSamples < chunkCount)
            yield break;

        ElementAudioComposition composition = await ElementAudioComposition
            .CreateAsync(fonts, scene, element, sampleRate, decoders, cancellationToken, observeScene, invokeOnOwner)
            .ConfigureAwait(false);
        await using var _ = composition.ConfigureAwait(false);

        // Compose about one second per dispatch, then reduce it into small envelope bins. This
        // avoids tens of thousands of dispatcher hops and preserves state across contiguous blocks.
        int batchSize = Math.Max(1, (int)Math.Min(chunkCount, sampleRate * (long)chunkCount / totalSamples));
        for (int first = 0; first < chunkCount; first += batchSize)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int from = first;
            int to = Math.Min(chunkCount, first + batchSize);
            long start = Position(from);
            long end = Position(to);
            int count = checked((int)(end - start));
            var window = new TimeRange(
                range.Start + MediaTime.FromSamples(start, sampleRate),
                AudioProcessContext.GetDurationForSampleCount(count, sampleRate)
            );
            using AudioBuffer? buffer = await composition.ComposeAsync(window, cancellationToken).ConfigureAwait(false);
            var result = new WaveformChunk[to - from];
            for (int i = from; i < to; i++)
            {
                int begin = checked((int)(Position(i) - start));
                int finish = checked((int)(Position(i + 1) - start));
                float min = float.PositiveInfinity;
                float max = float.NegativeInfinity;
                if (buffer != null && buffer.SampleCount >= finish)
                {
                    // Averaging channels would label audible opposite-phase stereo as silence.
                    for (int channel = 0; channel < buffer.ChannelCount; channel++)
                    {
                        var data = buffer.GetChannelData(channel);
                        for (int sample = begin; sample < finish; sample++)
                        {
                            min = Math.Min(min, data[sample]);
                            max = Math.Max(max, data[sample]);
                        }
                    }
                }
                result[i - from] = new WaveformChunk(i, min, max);
            }
            foreach (var chunk in result)
                yield return chunk;
        }

        long Position(int index) => (long)((Int128)index * totalSamples / chunkCount);
    }
}

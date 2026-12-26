using Beutl.Audio;
using Beutl.Audio.Composing;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Models;
using Beutl.ProjectSystem;

namespace Beutl.Editor.Services;

// Times are in seconds from the start of the file or of the scene's time range, sections included.
internal sealed record AudioLoudnessOptions
{
    public const double DefaultSilenceThresholdDb = -50;
    public const double DefaultSilenceMinDurationSeconds = 0.5;

    public double StartSeconds { get; init; }

    // Null measures to the end.
    public double? DurationSeconds { get; init; }

    public double SilenceThresholdDb { get; init; } = DefaultSilenceThresholdDb;

    public double SilenceMinDurationSeconds { get; init; } = DefaultSilenceMinDurationSeconds;

    public IReadOnlyList<AudioLoudnessSection>? Sections { get; init; }
}

// An end of positive infinity is the end of the audio.
internal sealed record AudioLoudnessSection(string Name, double StartSeconds, double EndSeconds, string? Id = null);

internal sealed record AudioSilence(double StartSeconds, double EndSeconds);

// The loudness values are null for a signal below the absolute gate or shorter than their block, and the peaks for
// digital silence.
internal sealed record AudioLoudnessMetrics(
    double? IntegratedLufs,
    double? MomentaryMaxLufs,
    double? ShortTermMaxLufs,
    double? LoudnessRangeLu,
    double? SamplePeakDbfs,
    double? TruePeakDbtp,
    long ClippedSamples,
    double? FirstClippedSeconds,
    IReadOnlyList<AudioSilence> SilentRanges
);

// The section's times are clipped to the measured audio.
internal sealed record AudioLoudnessSectionResult(
    string Name,
    string? Id,
    double StartSeconds,
    double EndSeconds,
    AudioLoudnessMetrics Metrics
);

internal sealed record AudioLoudnessAnalysis(
    int SampleRate,
    AudioChannelLayout ChannelLayout,
    double StartSeconds,
    double DurationSeconds,
    AudioLoudnessMetrics Overall,
    IReadOnlyList<AudioLoudnessSectionResult>? Sections
);

internal sealed class AudioLoudnessAnalyzer(DecoderRegistry decoders)
{
    public AudioLoudnessAnalysis AnalyzeFile(
        string path,
        AudioLoudnessOptions options,
        CancellationToken cancellationToken
    )
    {
        using MediaReader reader = MediaReader.Open(path, new MediaOptions(MediaMode.Audio), decoders);
        if (!reader.HasAudio || reader.AudioInfo.SampleRate <= 0)
            throw new UnsupportedMediaException($"'{path}' has no readable audio.", path);

        int sampleRate = reader.AudioInfo.SampleRate;
        AudioChannelLayout layout = reader.AudioInfo.ChannelLayout;
        // Without positions the channels are in Beutl's default order, as AudioChannelMatrix takes them in a mix.
        if (!layout.HasPositions)
            layout = AudioChannelLayout.GetDefault(layout.ChannelCount);
        var measurement = new AudioLoudnessMeasurement(sampleRate, layout, options);
        double start = Math.Round(options.StartSeconds * sampleRate);
        double end = Math.Min(
            int.MaxValue,
            options.DurationSeconds is { } duration ? start + Math.Round(duration * sampleRate) : int.MaxValue
        );
        for (double position = start; position < end; )
        {
            cancellationToken.ThrowIfCancellationRequested();
            int length = (int)Math.Min(sampleRate, end - position);
            // A short read is the end of the audio; a failed one must not pass for it.
            if (!reader.ReadAudio((int)position, length, out AudioBuffer? samples))
            {
                throw new UnsupportedMediaException(
                    $"The audio of '{path}' could not be decoded from {TimeSpan.FromSeconds(position / sampleRate):hh\\:mm\\:ss} on.",
                    path
                );
            }

            using (samples)
            {
                measurement.Append(samples, samples.SampleCount);
                if (samples.SampleCount < length)
                    break;
            }

            position += length;
        }

        return measurement.Finish();
    }

    // Measures the mix the way SampleProviderImpl composes it for an encoder.
    public async Task<AudioLoudnessAnalysis> AnalyzeSceneAsync(
        Scene scene,
        FontManager fonts,
        int sampleRate,
        AudioLoudnessOptions options,
        CancellationToken cancellationToken
    )
    {
        MediaTime sceneEnd = scene.Start.Value + scene.Duration.Value;
        MediaTime start = scene.Start.Value + MediaTime.FromSeconds(options.StartSeconds);
        double available = (sceneEnd - start).ToSeconds();
        long sampleCount = (long)Math.Round(Math.Min(options.DurationSeconds ?? available, available) * sampleRate);
        var measurement = new AudioLoudnessMeasurement(sampleRate, scene.GetChannelLayout(), options);
        if (sampleCount <= 0)
            return measurement.Finish();

        SceneComposer composer = await ComposeThread
            .Dispatcher.InvokeAsync(
                () =>
                {
                    ThrowIfSourcesMissing(scene, new TimeRange(start, MediaTime.FromSamples(sampleCount, sampleRate)));
                    return ExportRendererFactory.CreateComposer(scene, fonts, decoders, sampleRate);
                },
                ct: cancellationToken
            )
            .ConfigureAwait(false);
        try
        {
            for (long offset = 0; offset < sampleCount; offset += sampleRate)
            {
                var range = new TimeRange(start + MediaTime.FromSamples(offset, sampleRate), MediaTime.FromSeconds(1));
                using AudioBuffer samples = await ComposeThread
                    .Dispatcher.InvokeAsync(
                        () =>
                            composer.ComposePlayback(range, sceneEnd)
                            ?? throw new InvalidOperationException("The scene's audio could not be composed."),
                        ct: cancellationToken
                    )
                    .ConfigureAwait(false);
                measurement.Append(samples, (int)Math.Min(samples.SampleCount, sampleCount - offset));
            }
        }
        finally
        {
            await ComposeThread.Dispatcher.InvokeAsync(composer.Dispose).ConfigureAwait(false);
        }

        return measurement.Finish();
    }

    // A missing source composes as silence, which would read as a quieter mix.
    private static void ThrowIfSourcesMissing(Scene scene, TimeRange range)
    {
        IReadOnlyList<string> missing = ExportSourceValidator.GetMissingPaths(
            ExportSourceValidator.CollectRenderableSources(scene, range, includeVideo: false, includeAudio: true)
        );
        if (missing.Count > 0)
        {
            throw new FileNotFoundException(
                $"Missing source files required to measure the mix: {string.Join(", ", missing)}",
                missing[0]
            );
        }
    }
}

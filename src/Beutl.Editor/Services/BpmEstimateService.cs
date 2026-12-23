using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.ProjectSystem;

namespace Beutl.Editor.Services;

internal readonly record struct BpmEstimate(double Bpm, double FirstBeatOffsetSeconds);

// Estimates a clip's tempo from the audio its used range actually plays, so trims, speed and effects count.
internal static class BpmEstimateService
{
    // A minute holds enough beats at any supported tempo; longer recordings would only grow the PCM buffer.
    internal const double MaxAnalysisSeconds = 60;

    internal static bool CanAnalyze(Element element) => SilenceWaveform.HasAnalyzableAudio(element);

    internal static async Task<BpmEstimate?> AnalyzeAsync(
        Scene scene,
        Element element,
        FontManager fonts,
        DecoderRegistry? decoders,
        CancellationToken cancellationToken,
        IProgress<int>? progress = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!CanAnalyze(element))
        {
            return null;
        }

        int sampleRate = scene.GetSampleRate();
        double durationSeconds = Math.Min(element.Length.Value.ToSeconds(), MaxAnalysisSeconds);
        int totalSamples = checked((int)Math.Round(durationSeconds * sampleRate));
        if (sampleRate <= 0 || totalSamples <= 0)
        {
            return null;
        }

        // Read once: the clip can be moved while its audio is composed.
        MediaTime start = element.Start.Value;
        var range = new TimeRange(
            start,
            MediaTime.FromSamples(totalSamples, sampleRate));
        float[] samples = await ElementAudioSampler.ReadMonoAsync(
            scene,
            element,
            range,
            sampleRate,
            fonts,
            decoders,
            cancellationToken,
            progress).ConfigureAwait(false);

        var analyzer = new AudioRhythmAnalyzer(decoders);
        AudioRhythmAnalysis analysis = await Task.Run(
            () => analyzer.AnalyzePcm(samples, sampleRate, cancellationToken),
            cancellationToken).ConfigureAwait(false);
        if (!(analysis.EstimatedBpm > 0) || analysis.BeatTimesSeconds.Count == 0)
        {
            return null;
        }

        // The grid repeats, so only the first beat's phase within a beat matters.
        double bpm = Math.Round(analysis.EstimatedBpm, 2, MidpointRounding.AwayFromZero);
        double firstBeatSceneSeconds = start.ToSeconds() + analysis.BeatTimesSeconds[0];
        double offset = MapOffsetSeconds(firstBeatSceneSeconds, 60d / bpm);
        return new BpmEstimate(bpm, offset);
    }

    // Where a beat in scene time falls within the grid's repeating beat, in [0, beatLength).
    internal static double MapOffsetSeconds(double sceneBeatSeconds, double beatLengthSeconds)
    {
        if (!double.IsFinite(sceneBeatSeconds) || !double.IsFinite(beatLengthSeconds) || !(beatLengthSeconds > 0))
        {
            return 0;
        }

        double offset = sceneBeatSeconds % beatLengthSeconds;
        if (offset < 0)
        {
            offset += beatLengthSeconds;
        }

        return offset >= beatLengthSeconds ? 0 : offset;
    }

    // The same options the BPM grid flyout writes: a new tempo and phase, the grid on, and its subdivisions kept.
    internal static BpmGridOptions ApplyTo(BpmGridOptions current, double bpm, double firstBeatOffsetSeconds)
    {
        return new BpmGridOptions(
            bpm,
            current.Subdivisions,
            MediaTime.FromSeconds(Math.Max(0, firstBeatOffsetSeconds)),
            true);
    }
}

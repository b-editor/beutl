using Beutl.AgentToolkit.Reconciliation;
using Beutl.AgentToolkit.Rendering;
using Beutl.Editor.Services;
using Beutl.Media;
using Beutl.Models;
using Beutl.ProjectSystem;

namespace Beutl.AgentToolkit.Tools;

public sealed partial class RenderTools
{
    private const int LeastOutputSide = 16;
    private const int MostOutputSide = 16384;

    // The limits are those of the export panel.
    private static ExportOutputOptions CreateExportOutputOptions(
        int? width, int? height, string? frameFit, double? loudnessLufs, double? peakLimitDbtp, ExportPreset? preset = null)
    {
        if (width.HasValue != height.HasValue)
        {
            throw ReconcileException.Rejected(
                "Give width and height together.", width.HasValue ? nameof(height) : nameof(width));
        }

        if (width is { } w && height is { } h
            && (w is < LeastOutputSide or > MostOutputSide || h is < LeastOutputSide or > MostOutputSide || w % 2 != 0 || h % 2 != 0))
        {
            throw ReconcileException.Rejected(
                $"width and height must be even numbers from {LeastOutputSide} to {MostOutputSide}.", nameof(width));
        }

        if (frameFit is not null && width is null && preset?.Size is null)
        {
            throw ReconcileException.Rejected(
                "frameFit says how the frame fills an output of another shape, so it needs width and height.", nameof(frameFit));
        }

        if (loudnessLufs is { } lufs && !LoudnessTarget.IsLoudness(lufs))
        {
            throw ReconcileException.Rejected(
                $"loudnessLufs must be from {LoudnessTarget.LeastLufs} to {LoudnessTarget.MostLufs}.", nameof(loudnessLufs));
        }

        if (peakLimitDbtp is { } limit)
        {
            if (loudnessLufs is null && preset?.Loudness is null)
                throw ReconcileException.Rejected("peakLimitDbtp needs loudnessLufs.", nameof(peakLimitDbtp));

            if (!LoudnessTarget.IsPeakLimit(limit))
            {
                throw ReconcileException.Rejected(
                    $"peakLimitDbtp must be from {LoudnessTarget.LeastPeakLimitDb} to 0.", nameof(peakLimitDbtp));
            }
        }

        return new ExportOutputOptions
        {
            Preset = preset,
            Size = width is { } outputWidth && height is { } outputHeight ? new PixelSize(outputWidth, outputHeight) : preset?.Size,
            Fit = frameFit switch
            {
                null => preset?.FrameFit ?? FrameFitMode.Letterbox,
                "letterbox" => FrameFitMode.Letterbox,
                "crop" => FrameFitMode.Crop,
                "blurred_background" => FrameFitMode.BlurredBackground,
                _ => throw ReconcileException.Rejected("Choose 'letterbox', 'crop', or 'blurred_background'.", nameof(frameFit))
            },
            Loudness = (loudnessLufs ?? preset?.Loudness?.Lufs) is { } loudness
                ? new LoudnessTarget(loudness, peakLimitDbtp ?? preset?.Loudness?.PeakLimitDb ?? LoudnessTarget.DefaultPeakLimitDb)
                : null,
        };
    }

    // Leaves of the snapshot only the part that is exported, as the export panel does with its range. The times count from the start of
    // the scene, as those of check_scene and measure_audio_loudness do.
    // Returns that part, or null for all of the scene.
    private static TimeRange? LimitToExportedPart(Scene snapshot, double? startSeconds, double? durationSeconds)
    {
        if (startSeconds is null && durationSeconds is null)
            return null;

        Rational rate = snapshot.GetFrameRate();
        double sceneSeconds = snapshot.Duration.Value.ToSeconds();
        MediaTime end = snapshot.Start.Value + snapshot.Duration.Value;
        if (startSeconds is { } from && (!double.IsFinite(from) || from < 0 || from >= sceneSeconds))
        {
            throw ReconcileException.Rejected(
                FormattableString.Invariant($"startSeconds counts from the start of the scene, which lasts {sceneSeconds:0.###} seconds, and must be zero or more and lie before its end."),
                nameof(startSeconds));
        }

        if (durationSeconds is { } length && (!double.IsFinite(length) || length <= 0))
            throw ReconcileException.Rejected("durationSeconds must be positive.", nameof(durationSeconds));

        // There is always a frame between the two ends, and it is one of the scene.
        var frame = MediaTime.FromFrames(1, rate);
        MediaTime start = snapshot.Start.Value + ToFrames(startSeconds ?? 0);
        MediaTime last = end - frame > snapshot.Start.Value ? end - frame : snapshot.Start.Value;
        if (start > last) start = last;
        // A length past the end of the scene, however large, stops there.
        MediaTime stop = durationSeconds is { } seconds && seconds < sceneSeconds ? start + ToFrames(seconds) : end;
        if (stop > end) stop = end;
        if (stop <= start) stop = start + frame;
        snapshot.Start.Value = start;
        snapshot.Duration.Value = stop - start;
        return new TimeRange(start, stop - start);

        MediaTime ToFrames(double value) => MediaTime.FromSeconds(value).RoundToFrame(rate, MidpointRounding.AwayFromZero);
    }
}

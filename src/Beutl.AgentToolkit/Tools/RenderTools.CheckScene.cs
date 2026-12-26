using System.ComponentModel;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Reconciliation;
using Beutl.AgentToolkit.Rendering;
using Beutl.Editor.Services;
using Beutl.ProjectSystem;
using ModelContextProtocol.Server;

namespace Beutl.AgentToolkit.Tools;

public sealed partial class RenderTools
{
    [McpServerTool(Name = "check_scene", ReadOnly = true)]
    [Description(
        "Sweeps the current scene, or a time window of it, for objective layout, timing, audio, and motion findings: text outside the frame or title-safe area, overlapping text, text visible for less time than its length needs, blank frames, frames that one flat colour or gradient fills for a moment between detailed frames (flat_frame, as at the full cover of a wipe), frames that for a moment show much less than the frames around them (content_dip, as when old content leaves before new content arrives or a card waits empty at a scene start), static stretches, missing or unreadable audio, and audio clips playing silence; flashes measures the frames of the window that can differ from the frame before them, up to 7200, and reports flash_rate for windows with more than three general or red flashes per second; with checks omitted it measures only the frames around cuts, jumps and fast keyframe changes, so name flashes in checks to also measure smooth motion, expressions, video and other content that changes continuously; motion_easings reports linear_easing_majority and unanimated_clip for keyframed motion, opening_motion reports opening_low_motion for low change in the opening, and rhythm_alignment reports cut_off_beat against beats and onsets when a source is supplied. Reports each finding as a code with its time range, measured value, and reference, plus Element/object IDs for element- and object-scoped findings (omitted for scene-wide findings such as first_frame_empty, blank_span, flat_frame, content_dip, flash_rate, static_stretch, and opening_low_motion). Returns no score, grade, or pass/fail verdict; treat findings as questions to judge, not rules."
    )]
    public ValueTask<ToolResult<CheckSceneResponse>> CheckScene(
        [Description("Start of the checked window in seconds from the scene's visible start. Defaults to 0.")]
            double startSeconds = 0,
        [Description("Length of the checked window in seconds. Omit to check to the scene end.")]
            double? durationSeconds = null,
        [Description(
            "Sampling interval in seconds for rendered frame checks. Clamped by maxSamples so the sweep stays bounded."
        )]
            double sampleIntervalSeconds = 0.25,
        [Description(
            "Maximum number of evenly spaced frame samples. Gap midpoints for blank-frame checks may add up to 32 more samples, flat_frames and content_dips render up to 160 more frames around transitions and around samples that are flat or dip, and opening_motion adds its own, at most 10 per second of openingSeconds."
        )]
            int maxSamples = 120,
        [Description(
            "Render scale for the frame sweep. 0.5 keeps bounds in logical scene pixels while rendering half-size frames."
        )]
            float renderScale = 0.5f,
        [Description(
            "Check categories to run: text_bounds, text_overlap, reading_time, blank_frames, flat_frames, content_dips, flashes, static_stretches, audio, motion_easings, opening_motion, rhythm_alignment. Omit for all, which measures flashes only around cuts and fast keyframe changes; name flashes to measure every frame that can change. rhythm_alignment needs rhythmElementId or rhythmAudioPath."
        )]
            string[]? checks = null,
        [Description("Element or object IDs to ignore, for intended overlaps or off-frame text. Values must be GUIDs.")]
            string[]? ignoreIds = null,
        [Description(
            "Fraction of the frame considered title-safe, centered. Defaults to 0.9, matching the preview guide."
        )]
            double titleSafeScale = 0.9,
        [Description(
            "Shortest unchanged stretch to report as a static_stretch, and shortest on-screen time for an unanimated_clip, in seconds."
        )]
            double staticStretchMinSeconds = 3.0,
        [Description(
            "Sum of absolute red, green and blue sRGB deltas above which a pixel counts as changed, from 1 to 765."
        )]
            int pixelDeltaThreshold = 48,
        [Description("Threshold on the brightest sRGB color channel (0-255) used to count foreground pixels.")]
            int foregroundLumaThreshold = 24,
        [Description("Changed pixel ratio at or below which two frames count as unchanged, from 0 to 1.")]
            double staticChangedPixelRatioThreshold = 0.002,
        [Description(
            "Longest flat or content-dip state that flat_frames and content_dips report, in seconds, more than 0 and at most 10; a longer one counts as a deliberate hold, such as a one-colour title card. content_dips also compares each frame with the frames this far before and after it."
        )]
            double transitionMaxSeconds = 1.0,
        [Description("Peak level in dBFS, from -120 to 0, at or below which audio counts as silent.")]
            double silenceThresholdDb = AudioLoudnessOptions.DefaultSilenceThresholdDb,
        [Description("Shortest silent range to report, in seconds.")]
            double silenceMinDurationSeconds = AudioLoudnessOptions.DefaultSilenceMinDurationSeconds,
        [Description(
            "Length of the opening measured from the scene's visible start, in seconds, more than 0 and at most 10."
        )]
            double openingSeconds = 2.0,
        [Description(
            "Highest peak changed pixel ratio between two opening samples that still counts as low motion, from 0 to 1."
        )]
            double openingChangedPixelRatioThreshold = 0.01,
        [Description(
            "Element ID whose audio supplies the beats and onsets rhythm_alignment compares against, usually the music bed."
        )]
            string? rhythmElementId = null,
        [Description(
            "Absolute path of an audio file outside the scene whose beats and onsets rhythm_alignment compares against, lined up with the scene's visible start."
        )]
            string? rhythmAudioPath = null,
        [Description(
            "Distance in milliseconds from the nearest beat or onset above which a rhythm_alignment cut is reported, more than 0 and at most 1000."
        )]
            double beatToleranceMilliseconds = 50,
        [Description(
            "Minimum share of the frame that must change in one direction to count a flash transition, more than 0 and at most 1. Defaults to 0.25."
        )]
            double flashAreaShare = SceneCheckOptions.DefaultFlashAreaShare,
        CancellationToken cancellationToken = default
    )
    {
        return ExecuteAsync(async () =>
        {
            if (!double.IsFinite(startSeconds) || startSeconds < 0)
                throw ReconcileException.Rejected("startSeconds must be zero or more.", nameof(startSeconds));
            if (durationSeconds is { } duration && !(double.IsFinite(duration) && duration > 0))
                throw ReconcileException.Rejected("durationSeconds must be positive.", nameof(durationSeconds));
            if (!double.IsFinite(sampleIntervalSeconds) || sampleIntervalSeconds <= 0)
                throw ReconcileException.Rejected(
                    "sampleIntervalSeconds must be positive.",
                    nameof(sampleIntervalSeconds)
                );
            if (maxSamples is < 1 or > 1000)
                throw ReconcileException.Rejected("maxSamples must be between 1 and 1000.", nameof(maxSamples));
            if (!float.IsFinite(renderScale) || renderScale <= 0)
                throw ReconcileException.Rejected("renderScale must be positive.", nameof(renderScale));
            if (!double.IsFinite(titleSafeScale) || titleSafeScale is <= 0 or > 1)
                throw ReconcileException.Rejected(
                    "titleSafeScale must be greater than 0 and at most 1.",
                    nameof(titleSafeScale)
                );
            if (!double.IsFinite(staticStretchMinSeconds) || staticStretchMinSeconds <= 0)
                throw ReconcileException.Rejected(
                    "staticStretchMinSeconds must be positive.",
                    nameof(staticStretchMinSeconds)
                );
            if (pixelDeltaThreshold is < 1 or > 765)
                throw ReconcileException.Rejected(
                    "pixelDeltaThreshold must be between 1 and 765.",
                    nameof(pixelDeltaThreshold)
                );
            if (foregroundLumaThreshold is < 0 or > 255)
                throw ReconcileException.Rejected(
                    "foregroundLumaThreshold must be between 0 and 255.",
                    nameof(foregroundLumaThreshold)
                );
            if (!double.IsFinite(staticChangedPixelRatioThreshold) || staticChangedPixelRatioThreshold is < 0 or > 1)
            {
                throw ReconcileException.Rejected(
                    "staticChangedPixelRatioThreshold must be between 0 and 1.",
                    nameof(staticChangedPixelRatioThreshold)
                );
            }

            if (!double.IsFinite(transitionMaxSeconds) || transitionMaxSeconds is <= 0 or > 10)
            {
                throw ReconcileException.Rejected(
                    "transitionMaxSeconds must be greater than 0 and at most 10.",
                    nameof(transitionMaxSeconds)
                );
            }

            if (!double.IsFinite(flashAreaShare) || flashAreaShare is <= 0 or > 1)
                throw ReconcileException.Rejected(
                    "flashAreaShare must be greater than 0 and at most 1.",
                    nameof(flashAreaShare)
                );

            if (!double.IsFinite(silenceThresholdDb) || silenceThresholdDb is < -120 or > 0)
                throw ReconcileException.Rejected(
                    "Supply a threshold between -120 and 0 dBFS.",
                    nameof(silenceThresholdDb)
                );
            if (!double.IsFinite(silenceMinDurationSeconds) || silenceMinDurationSeconds <= 0)
                throw ReconcileException.Rejected(
                    "silenceMinDurationSeconds must be positive.",
                    nameof(silenceMinDurationSeconds)
                );
            if (!double.IsFinite(openingSeconds) || openingSeconds is <= 0 or > 10)
                throw ReconcileException.Rejected(
                    "openingSeconds must be greater than 0 and at most 10.",
                    nameof(openingSeconds)
                );
            if (!double.IsFinite(openingChangedPixelRatioThreshold) || openingChangedPixelRatioThreshold is < 0 or > 1)
            {
                throw ReconcileException.Rejected(
                    "openingChangedPixelRatioThreshold must be between 0 and 1.",
                    nameof(openingChangedPixelRatioThreshold)
                );
            }
            if (!double.IsFinite(beatToleranceMilliseconds) || beatToleranceMilliseconds is <= 0 or > 1000)
            {
                throw ReconcileException.Rejected(
                    "beatToleranceMilliseconds must be greater than 0 and at most 1000.",
                    nameof(beatToleranceMilliseconds)
                );
            }

            foreach (string check in checks ?? [])
            {
                if (!SceneCheckCategories.All.Contains(check, StringComparer.Ordinal))
                {
                    throw ReconcileException.Rejected(
                        $"Unknown check category '{check}'. Use one of: {string.Join(", ", SceneCheckCategories.All)}.",
                        nameof(checks)
                    );
                }
            }

            bool hasElementSource = rhythmElementId is not null;
            bool hasFileSource = rhythmAudioPath is not null;
            if (hasElementSource && hasFileSource)
            {
                throw ReconcileException.Rejected(
                    "Supply either rhythmElementId or rhythmAudioPath, not both.",
                    nameof(rhythmAudioPath)
                );
            }

            bool rhythmRequested =
                checks is { Length: > 0 }
                && checks.Contains(SceneCheckCategories.RhythmAlignment, StringComparer.Ordinal);
            if (!hasElementSource && !hasFileSource && rhythmRequested)
            {
                throw ReconcileException.Rejected(
                    "rhythm_alignment requires rhythmElementId or rhythmAudioPath.",
                    nameof(rhythmElementId)
                );
            }

            Guid? parsedRhythmElementId = null;
            if (hasElementSource)
            {
                if (!Guid.TryParse(rhythmElementId, out Guid id))
                {
                    throw ReconcileException.Rejected(
                        $"rhythmElementId contains '{rhythmElementId}', which is not a GUID.",
                        nameof(rhythmElementId)
                    );
                }

                parsedRhythmElementId = id;
            }

            string? resolvedRhythmAudioPath = hasFileSource
                ? ToolPaths.RequireAbsolute(rhythmAudioPath, nameof(rhythmAudioPath))
                : null;

            HashSet<Guid>? parsedIgnoreIds = null;
            if (ignoreIds is { Length: > 0 })
            {
                parsedIgnoreIds = new HashSet<Guid>();
                foreach (string value in ignoreIds)
                {
                    if (!Guid.TryParse(value, out Guid id))
                    {
                        throw ReconcileException.Rejected(
                            $"ignoreIds contains '{value}', which is not a GUID.",
                            nameof(ignoreIds)
                        );
                    }

                    parsedIgnoreIds.Add(id);
                }
            }

            using OwnedOutputOperation outputOperation = BeginOutputOperation();
            Scene scene = RequireSceneSnapshot(out Media.FontManager fonts);
            double sceneDuration = Math.Max(0, scene.Duration.Value.ToSeconds());
            if (sceneDuration > 0 && startSeconds >= sceneDuration)
            {
                throw ReconcileException.Rejected(
                    $"startSeconds must be less than the scene duration of {sceneDuration.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)} seconds.",
                    nameof(startSeconds)
                );
            }

            renderScale = ValidateRenderScale(scene, renderScale, "check_scene");
            if (parsedRhythmElementId is { } rhythmId)
            {
                Element? rhythmElement = scene.Children.FirstOrDefault(element => element.Id.Value == rhythmId);
                if (rhythmElement is null)
                {
                    throw ReconcileException.Rejected(
                        $"rhythmElementId '{rhythmId}' does not name an Element of this scene.",
                        nameof(rhythmElementId)
                    );
                }

                if (!rhythmElement.IsEnabled.Value)
                {
                    throw ReconcileException.Rejected(
                        $"rhythmElementId '{rhythmId}' names a disabled Element.",
                        nameof(rhythmElementId)
                    );
                }

                if (!SilenceWaveform.HasAnalyzableAudio(rhythmElement))
                {
                    throw ReconcileException.Rejected(
                        $"rhythmElementId '{rhythmId}' names an Element without analyzable audio.",
                        nameof(rhythmElementId)
                    );
                }
            }

            var options = new SceneCheckOptions
            {
                StartSeconds = startSeconds,
                DurationSeconds = durationSeconds,
                SampleIntervalSeconds = sampleIntervalSeconds,
                MaxSamples = maxSamples,
                RenderScale = renderScale,
                Checks = checks is { Length: > 0 } ? checks : null,
                IgnoreIds = parsedIgnoreIds,
                TitleSafeScale = titleSafeScale,
                StaticStretchMinSeconds = staticStretchMinSeconds,
                PixelDeltaThreshold = pixelDeltaThreshold,
                ForegroundLumaThreshold = foregroundLumaThreshold,
                StaticChangedPixelRatioThreshold = staticChangedPixelRatioThreshold,
                TransitionMaxSeconds = transitionMaxSeconds,
                FlashAreaShare = flashAreaShare,
                SilenceThresholdDb = silenceThresholdDb,
                SilenceMinDurationSeconds = silenceMinDurationSeconds,
                OpeningSeconds = openingSeconds,
                OpeningChangedPixelRatioThreshold = openingChangedPixelRatioThreshold,
                RhythmElementId = parsedRhythmElementId,
                RhythmAudioPath = resolvedRhythmAudioPath,
                BeatToleranceMilliseconds = beatToleranceMilliseconds,
            };

            return await _sceneCheckAnalyzer
                .AnalyzeAsync(scene, options, fonts, cancellationToken)
                .ConfigureAwait(false);
        });
    }
}

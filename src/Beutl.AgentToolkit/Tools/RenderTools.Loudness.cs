using System.ComponentModel;
using System.Globalization;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Reconciliation;
using Beutl.AgentToolkit.Rendering;
using Beutl.Editor.Services;
using Beutl.ProjectSystem;
using ModelContextProtocol.Server;

namespace Beutl.AgentToolkit.Tools;

public sealed record AudioLoudnessSectionInput(string Name, double StartSeconds, double EndSeconds);

public sealed record AudioLoudnessWindow(double StartSeconds, double DurationSeconds);

public sealed record AudioLoudnessSectionReadings(
    string Name,
    string? Id,
    double StartSeconds,
    double EndSeconds,
    AudioLoudnessReadings Readings
);

public sealed record MeasureAudioLoudnessResponse(
    string SchemaVersion,
    string Target,
    int SampleRate,
    int Channels,
    AudioLoudnessWindow AnalyzedWindow,
    AudioLoudnessReadings Overall,
    IReadOnlyList<AudioLoudnessSectionReadings>? Sections
);

public sealed partial class RenderTools
{
    [McpServerTool(Name = "measure_audio_loudness")]
    [Description(
        "Measures the current scene's mix as export_video composes it, or an audio or video file such as an exported MP4: integrated loudness (BS.1770, gated), momentary (400 ms) and short-term (3 s) maxima, loudness range (EBU Tech 3342), sample peak, true peak (4x oversampled), clipped samples (0.999 of full scale and above, counted per channel), and silent ranges. A loudness is null or absent when the audio is shorter than its block or, for the integrated loudness and the range, stays below -70 LUFS. Returns no pass/fail, quality score, or completion verdict."
    )]
    public ValueTask<ToolResult<MeasureAudioLoudnessResponse>> MeasureAudioLoudness(
        [Description("Absolute path of the audio or video file to measure. Omit to measure the current scene's mix.")]
            string? path = null,
        [Description(
            "Start of the measured window in seconds, from the start of the file or scene. A scene's audio is composed from here on, so echoes and reverb of earlier sound are missing; use sections to measure a part with them."
        )]
            double startSeconds = 0,
        [Description("Length of the measured window in seconds. Defaults to the rest of the file or scene.")]
            double? durationSeconds = null,
        [Description(
            "Sample rate in Hz for composing the scene's mix. Defaults to the scene's rate (44100 Hz without one), as in export_video. A file is measured at its own rate."
        )]
            int? sampleRate = null,
        [Description(
            "Named time ranges to measure in addition to the window, in seconds from the start of the file or scene. These, perMarker, and layer are alternatives. Sections are clipped to the window, and ones outside it are omitted."
        )]
            AudioLoudnessSectionInput[]? sections = null,
        [Description(
            "Scene mix only: also measure the stretch from each scene marker to the next. Each section's id is its marker's."
        )]
            bool perMarker = false,
        [Description(
            "Scene mix only: timeline layer (ZIndex). Also measure the whole mix during each Element on it. Each section's id is its Element's."
        )]
            int? layer = null,
        [Description("Peak level in dBFS, from -120 to 0, at or below which audio counts as silent.")]
            double silenceThresholdDb = AudioLoudnessOptions.DefaultSilenceThresholdDb,
        [Description("Shortest silent range to report, in seconds.")]
            double silenceMinDurationSeconds = AudioLoudnessOptions.DefaultSilenceMinDurationSeconds,
        CancellationToken cancellationToken = default
    )
    {
        return ExecuteAsync(async () =>
        {
            if (!double.IsFinite(startSeconds) || startSeconds < 0)
                throw ReconcileException.Rejected("startSeconds must be zero or more.", nameof(startSeconds));
            if (durationSeconds is { } duration && !(double.IsFinite(duration) && duration > 0))
                throw ReconcileException.Rejected("durationSeconds must be positive.", nameof(durationSeconds));
            if (sampleRate <= 0)
                throw ReconcileException.Rejected("sampleRate must be positive.", nameof(sampleRate));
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
            if ((sections is { Length: > 0 } ? 1 : 0) + (perMarker ? 1 : 0) + (layer is null ? 0 : 1) > 1)
                throw ReconcileException.Rejected("Pass only one of sections, perMarker, and layer.", nameof(sections));

            var options = new AudioLoudnessOptions
            {
                StartSeconds = startSeconds,
                DurationSeconds = durationSeconds,
                SilenceThresholdDb = silenceThresholdDb,
                SilenceMinDurationSeconds = silenceMinDurationSeconds,
                Sections = sections is { Length: > 0 } ? [.. sections.Select(ToSection)] : null,
            };
            if (!string.IsNullOrWhiteSpace(path))
            {
                if (perMarker || layer is not null)
                {
                    throw ReconcileException.Rejected(
                        "perMarker and layer need the scene's mix; pass sections to measure parts of a file.",
                        perMarker ? nameof(perMarker) : nameof(layer)
                    );
                }

                return ToResponse(
                    "file",
                    _audioLoudnessAnalyzer.AnalyzeFile(
                        ToolPaths.RequireAbsolute(path, nameof(path)),
                        options,
                        cancellationToken
                    )
                );
            }

            using OwnedOutputOperation outputOperation = BeginOutputOperation();
            Scene scene = RequireSceneSnapshot(out Media.FontManager fonts);
            if (perMarker)
                options = options with { Sections = GetMarkerSections(scene) };
            else if (layer is { } zIndex)
                options = options with { Sections = GetElementSections(scene, zIndex) };

            return ToResponse(
                "scene",
                await _audioLoudnessAnalyzer
                    .AnalyzeSceneAsync(scene, fonts, sampleRate ?? scene.GetSampleRate(), options, cancellationToken)
                    .ConfigureAwait(false)
            );
        });
    }

    private static AudioLoudnessSection ToSection(AudioLoudnessSectionInput section)
    {
        if (
            !double.IsFinite(section.StartSeconds)
            || !double.IsFinite(section.EndSeconds)
            || section.StartSeconds < 0
            || section.EndSeconds <= section.StartSeconds
        )
        {
            throw ReconcileException.Rejected(
                $"Section '{section.Name}' must start at zero or later and end after its start.",
                "sections"
            );
        }

        return new AudioLoudnessSection(section.Name, section.StartSeconds, section.EndSeconds);
    }

    private static AudioLoudnessSection[] GetMarkerSections(Scene scene)
    {
        (SceneMarker Marker, double Seconds)[] markers =
        [
            .. scene
                .Markers.Select(marker => (marker, scene.ToWindowTime(marker.Time.Value).ToSeconds()))
                .OrderBy(item => item.Item2),
        ];
        return
        [
            .. markers.Select(
                (item, index) =>
                    new AudioLoudnessSection(
                        string.IsNullOrWhiteSpace(item.Marker.Name.Value)
                            ? string.Create(CultureInfo.InvariantCulture, $"marker at {item.Seconds:0.###} s")
                            : item.Marker.Name.Value,
                        item.Seconds,
                        index + 1 < markers.Length ? markers[index + 1].Seconds : double.PositiveInfinity,
                        item.Marker.Id.Value.ToString()
                    )
            ),
        ];
    }

    private static AudioLoudnessSection[] GetElementSections(Scene scene, int layer)
    {
        return
        [
            .. scene
                .Children.Where(element => element.ZIndex.Value == layer)
                .OrderBy(element => element.Start.Value)
                .Select(element => new AudioLoudnessSection(
                    element.Name.Value,
                    scene.ToWindowTime(element.Range.Start).ToSeconds(),
                    scene.ToWindowTime(element.Range.End).ToSeconds(),
                    element.Id.Value.ToString()
                )),
        ];
    }

    private static MeasureAudioLoudnessResponse ToResponse(string target, AudioLoudnessAnalysis analysis)
    {
        return new MeasureAudioLoudnessResponse(
            SchemaVersion.Current,
            target,
            analysis.SampleRate,
            analysis.ChannelLayout.ChannelCount,
            new AudioLoudnessWindow(
                AudioLoudnessReadings.RoundSeconds(analysis.StartSeconds),
                AudioLoudnessReadings.RoundSeconds(analysis.DurationSeconds)
            ),
            AudioLoudnessReadings.From(analysis.Overall),
            analysis
                .Sections?.Select(section => new AudioLoudnessSectionReadings(
                    section.Name,
                    section.Id,
                    AudioLoudnessReadings.RoundSeconds(section.StartSeconds),
                    AudioLoudnessReadings.RoundSeconds(section.EndSeconds),
                    AudioLoudnessReadings.From(section.Metrics)
                ))
                .ToArray()
        );
    }
}

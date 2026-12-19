using System.Text.Json.Serialization;
using Beutl.AgentToolkit.Tools;
using Beutl.Editor.Services;

namespace Beutl.AgentToolkit.Rendering;

public static class SceneCheckCategories
{
    public const string TextBounds = "text_bounds";
    public const string TextOverlap = "text_overlap";
    public const string ReadingTime = "reading_time";
    public const string BlankFrames = "blank_frames";
    public const string FlatFrames = "flat_frames";
    public const string ContentDips = "content_dips";
    public const string Flashes = "flashes";
    public const string StaticStretches = "static_stretches";
    public const string Audio = "audio";
    public const string MotionEasings = "motion_easings";
    public const string OpeningMotion = "opening_motion";
    public const string RhythmAlignment = "rhythm_alignment";

    public static readonly IReadOnlyList<string> All =
    [
        TextBounds,
        TextOverlap,
        ReadingTime,
        BlankFrames,
        FlatFrames,
        ContentDips,
        Flashes,
        StaticStretches,
        Audio,
        MotionEasings,
        OpeningMotion,
        RhythmAlignment
    ];
}

public static class SceneCheckCodes
{
    public const string TextOutsideFrame = "text_outside_frame";
    public const string TextOutsideTitleSafe = "text_outside_title_safe";
    public const string TextOverlap = "text_overlap";
    public const string TextReadingTime = "text_reading_time";
    public const string FirstFrameEmpty = "first_frame_empty";
    public const string BlankSpan = "blank_span";
    public const string FlatFrame = "flat_frame";
    public const string ContentDip = "content_dip";
    public const string FlashRate = "flash_rate";
    public const string StaticStretch = "static_stretch";
    public const string AudioMissingOrUnreadable = "audio_missing_or_unreadable";
    public const string AudioClipSilent = "audio_clip_silent";
    public const string LinearEasingMajority = "linear_easing_majority";
    public const string UnanimatedClip = "unanimated_clip";
    public const string OpeningLowMotion = "opening_low_motion";
    public const string CutOffBeat = "cut_off_beat";
}

public sealed record SceneCheckTimeRange(double StartSeconds, double EndSeconds);

public sealed record SceneCheckFinding(
    string Code,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? ElementId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? ObjectId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? RelatedElementId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? RelatedObjectId,
    SceneCheckTimeRange TimeRange,
    string Measured,
    string Reference,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    ObjectBoundsRect? Bounds = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    int? SampleCount = null,
    bool SingleSample = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? Detail = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? DeltaMilliseconds { get; init; }
}

public sealed record SceneCheckUnmeasuredObject(
    string ElementId,
    string ObjectId,
    string Type,
    string Reason);

public sealed record SceneCheckEasingUse(string Easing, int SegmentCount);

public sealed record SceneCheckMotionEasings(
    int AnimatedPropertyCount,
    int SegmentCount,
    int LinearSegmentCount,
    int CurvedSegmentCount,
    int HoldSegmentCount,
    IReadOnlyList<SceneCheckEasingUse> Easings);

public sealed record SceneCheckOpeningMotion(
    SceneCheckTimeRange TimeRange,
    double SampleIntervalSeconds,
    int SampleCount,
    double AverageChangedPixelRatio,
    double PeakChangedPixelRatio,
    double PeakAtSeconds);

public sealed record SceneCheckRhythmSection(
    double StartSeconds,
    double EndSeconds,
    double EstimatedBpm,
    double Confidence);

public sealed record SceneCheckRhythmAlignment(
    IReadOnlyList<SceneCheckRhythmSection> Sections,
    int BeatCount,
    int OnsetCount,
    int MomentCount,
    int AlignedMomentCount);

public sealed record CheckSceneResponse(
    string SchemaVersion,
    string SceneId,
    int FrameWidth,
    int FrameHeight,
    ObjectBoundsRect TitleSafeBounds,
    SceneCheckTimeRange CheckedWindow,
    double SampleIntervalSeconds,
    int SampleCount,
    IReadOnlyList<string> ChecksRun,
    IReadOnlyList<SceneCheckFinding> Findings,
    IReadOnlyList<SceneCheckUnmeasuredObject> UnmeasuredObjects,
    IReadOnlyList<string> Warnings)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SceneCheckMotionEasings? MotionEasings { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SceneCheckOpeningMotion? OpeningMotion { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SceneCheckRhythmAlignment? RhythmAlignment { get; init; }
}

public sealed record SceneCheckOptions
{
    // ITU-R BT.1702-3, Annex 1, Guideline 1 uses 25% of the displayed screen area.
    // https://www.itu.int/rec/R-REC-BT.1702-3-202311-I/en
    internal const double DefaultFlashAreaShare = 0.25;

    public double StartSeconds { get; init; }

    public double? DurationSeconds { get; init; }

    public double SampleIntervalSeconds { get; init; } = 0.25;

    public int MaxSamples { get; init; } = 120;

    public float RenderScale { get; init; } = 0.5f;

    public IReadOnlyList<string>? Checks { get; init; }

    public IReadOnlySet<Guid>? IgnoreIds { get; init; }

    public double TitleSafeScale { get; init; } = 0.9;

    public double StaticStretchMinSeconds { get; init; } = 3.0;

    public int PixelDeltaThreshold { get; init; } = 48;

    public int ForegroundLumaThreshold { get; init; } = 24;

    public double StaticChangedPixelRatioThreshold { get; init; } = 0.002;

    public double TransitionMaxSeconds { get; init; } = 1.0;

    public double FlashAreaShare { get; init; } = DefaultFlashAreaShare;

    internal int MaxFlashFrames { get; init; } = 7200;

    // Whether flashes leaves out the frames that must equal the one before them; tests turn it off to compare.
    internal bool SkipStaticFlashFrames { get; init; } = true;

    public double SilenceThresholdDb { get; init; } = AudioLoudnessOptions.DefaultSilenceThresholdDb;

    public double SilenceMinDurationSeconds { get; init; } = AudioLoudnessOptions.DefaultSilenceMinDurationSeconds;

    public double OpeningSeconds { get; init; } = 2.0;

    public double OpeningChangedPixelRatioThreshold { get; init; } = 0.01;

    public Guid? RhythmElementId { get; init; }

    public string? RhythmAudioPath { get; init; }

    public double BeatToleranceMilliseconds { get; init; } = 50;
}

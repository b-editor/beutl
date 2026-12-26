using System.ComponentModel;
using System.Text.Json.Serialization;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Reconciliation;
using Beutl.AgentToolkit.Sessions;
using Beutl.Editor.Services;
using Beutl.Language;
using Beutl.Media;
using Beutl.ProjectSystem;
using ModelContextProtocol.Server;

namespace Beutl.AgentToolkit.Tools;

public sealed record DetectedCut(double TimeSeconds, long FrameIndex, double Score);

public sealed record DetectedShot(int Index, double StartSeconds, double EndSeconds, double DurationSeconds);

public sealed record DetectCutsResponse(
    string Target,
    double DurationSeconds,
    double FrameRate,
    double AnalyzedStartSeconds,
    double AnalyzedEndSeconds,
    int SampleStrideFrames,
    IReadOnlyList<DetectedCut> Cuts,
    IReadOnlyList<DetectedShot> Shots
)
{
    // Set for an element only: its times are timeline seconds, and this converts them to scene-relative ones.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? SceneStartSeconds { get; init; }
}

public sealed partial class TimelineEditTools
{
    private const string AnalyzableVideoMessage =
        "The element needs an enabled video from a local file with constant source, speed, offset, and loop, and no time controller.";

    [McpServerTool(Name = "detect_cuts", ReadOnly = true)]
    [Description(
        "Finds shot changes in a video file or in a clip on the timeline by comparing neighboring frames' brightness distribution. Returns each cut's time, source frame index and score (0 to 1), and the shots between them. Gradual dissolves and cuts between shots with a similar brightness distribution can be missed. Pass path for a file, where every time, input and output, is in file seconds, or elementId for a timeline clip, where every time is in timeline seconds from timeline zero, the same as split_elements.timeSeconds. Windows of more than 9000 frames are sampled with a stride, so a shot shorter than the stride can be missed; sampleStrideFrames is 1 when every frame was compared, and a shorter window gives 1. Returns measurements only."
    )]
    public ValueTask<ToolResult<DetectCutsResponse>> DetectCuts(
        [Description("Absolute path of a video file. It does not need to be in the project.")] string? path = null,
        [Description("Element ID of a clip in the target scene.")] string? elementId = null,
        [Description("Score threshold from 0.01 to 1. Lower values report weaker changes. Defaults to 0.3.")]
            double threshold = 0.3,
        [Description(
            "Minimum time between two cuts in seconds; the stronger one wins. More than 0, up to 3600. Defaults to 0.5."
        )]
            double minIntervalSeconds = 0.5,
        [Description(
            "Start of the analyzed window: file seconds for path, timeline seconds for elementId. Defaults to the start of the file or clip."
        )]
            double? startSeconds = null,
        [Description("Length of the analyzed window in seconds. Defaults to the rest of the file or clip.")]
            double? durationSeconds = null,
        CancellationToken cancellationToken = default
    ) =>
        ExecuteAsync(async () =>
        {
            bool hasPath = !string.IsNullOrWhiteSpace(path);
            bool hasElement = !string.IsNullOrWhiteSpace(elementId);
            if (hasPath == hasElement)
                throw ReconcileException.Rejected("Supply either path or elementId.", nameof(elementId));
            MediaTime minimumInterval = ValidateCutSettings(threshold, minIntervalSeconds);
            if (startSeconds is { } startValue && (!double.IsFinite(startValue) || startValue < 0))
                throw ReconcileException.Rejected(
                    "startSeconds must be finite and zero or more.",
                    nameof(startSeconds)
                );
            if (durationSeconds is { } durationValue && (!double.IsFinite(durationValue) || durationValue <= 0))
                throw ReconcileException.Rejected("durationSeconds must be positive.", nameof(durationSeconds));
            MediaTime? start = startSeconds is { } startRaw ? ReadTime(startRaw, nameof(startSeconds)) : null;
            MediaTime? duration = durationSeconds is { } durationRaw
                ? ReadTime(durationRaw, nameof(durationSeconds))
                : null;

            if (hasPath)
            {
                string filePath = ToolPaths.RequireAbsolute(path, nameof(path));
                CutDetectionResult result;
                try
                {
                    result = await new CutAnalyzer(decoders)
                        .AnalyzeFileAsync(filePath, start ?? MediaTime.Zero, duration, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (ArgumentOutOfRangeException ex) when (ex.ParamName == "start")
                {
                    throw ReconcileException.Rejected(
                        "startSeconds is at or after the end of the file.",
                        nameof(startSeconds)
                    );
                }
                catch (InvalidDataException)
                {
                    throw new ReconcileException(
                        new ToolError(ErrorCode.MediaUnsupported, "The video's frames could not be read.", filePath)
                    );
                }

                return ToDetectCutsResponse("file", result, threshold, minimumInterval, sceneStart: null);
            }

            IEditingSession session = sessions.RequireSession();
            string id = elementId!;
            var analysis = session.ReadOnSession(() =>
            {
                Scene scene = RequireSceneRoot(session);
                Element element = ReadElement(scene, id);
                if (CutDetectionService.FindVideo(element) is null)
                    throw ReconcileException.Rejected(AnalyzableVideoMessage, nameof(elementId));
                TimeRange clipRange = element.Range;
                MediaTime windowStart = start ?? clipRange.Start;
                MediaTime windowEnd;
                if (duration is { } length)
                {
                    Int128 end = (Int128)windowStart.Flicks + length.Flicks;
                    windowEnd = end > long.MaxValue ? MediaTime.MaxValue : new MediaTime((long)end);
                }
                else
                {
                    windowEnd = clipRange.End;
                }
                // Without a length, a window that starts past the clip has no positive duration.
                if (windowStart >= windowEnd || !clipRange.Intersects(TimeRange.FromRange(windowStart, windowEnd)))
                    throw ReconcileException.Rejected("The window does not overlap the clip.", nameof(startSeconds));
                TimeRange window = TimeRange.FromRange(windowStart, windowEnd);
                MediaTime sceneStart = scene.Start.Value;
                var service = new CutDetectionService(session.History, configuration.EditorConfig, decoders);
                Task<CutDetectionResult> task = service.AnalyzeAsync(scene, element, cancellationToken, window: window);
                return (SceneStart: sceneStart, Task: task);
            });
            CutDetectionResult clipResult;
            try
            {
                clipResult = await analysis.Task.ConfigureAwait(false);
            }
            catch (InvalidDataException)
            {
                throw new ReconcileException(
                    new ToolError(ErrorCode.MediaUnsupported, "The video's frames could not be read.", id)
                );
            }

            return ToDetectCutsResponse("element", clipResult, threshold, minimumInterval, analysis.SceneStart);
        });

    [McpServerTool(Name = "split_on_cuts")]
    [Description(
        "Analyzes clips with video and splits them at detected shot changes in one undo step using the editor's cut detection. Returns the new element IDs and any locked clips skipped. Gradual dissolves and cuts between shots with a similar brightness distribution can be missed. With includeLinked enabled, the first eligible clip in each linked group supplies the cuts for the whole group; a locked group member blocks that group. With no detected cuts, returns changed: false."
    )]
    public ValueTask<ToolResult<TimelineEditResponse>> SplitOnCuts(
        [Description("Element IDs from read_document_summary. Supply either elementIds or layers.")]
            string[]? elementIds = null,
        [Description(
            "Timeline layer indices (ZIndex) whose video clips to analyze. Supply either layers or elementIds."
        )]
            int[]? layers = null,
        [Description("Score threshold from 0.01 to 1. Lower values report weaker changes. Defaults to 0.3.")]
            double threshold = 0.3,
        [Description(
            "Minimum time between two cuts in seconds; the stronger one wins. More than 0, up to 3600. Defaults to 0.5."
        )]
            double minIntervalSeconds = 0.5,
        [Description(
            "Apply the first eligible clip's cuts to its linked group, including on other layers. A locked group member blocks that group."
        )]
            bool includeLinked = true,
        CancellationToken cancellationToken = default
    ) =>
        ExecuteAsync(async () =>
        {
            if (elementIds == null ? layers is not { Length: > 0 } : elementIds.Length == 0 || layers != null)
                throw ReconcileException.Rejected(
                    "Supply either a non-empty elementIds array or a non-empty layers array.",
                    nameof(elementIds)
                );
            MediaTime minimumInterval = ValidateCutSettings(threshold, minIntervalSeconds);

            IEditingSession session = sessions.RequireSession();
            SceneAnalysisGuard? guard = null;
            try
            {
                var initial = session.ReadOnSession(() =>
                {
                    Scene scene = RequireSceneRoot(session);
                    var (targets, locked) = SelectAnalysisTargets(scene, elementIds, layers, includeLinked, element =>
                        CutDetectionService.FindVideo(element) is not null && element.Length.Value > MediaTime.Zero
                    );
                    var analysisGuard = new SceneAnalysisGuard(session, scene, "split_on_cuts", "cut analysis");
                    guard = analysisGuard;
                    return (
                        Scene: scene,
                        History: session.History,
                        Targets: targets,
                        Locked: locked,
                        Guard: analysisGuard
                    );
                });

                if (initial.Targets.Length == 0)
                    throw ReconcileException.Rejected(AnalyzableVideoMessage, nameof(elementIds));

                var service = new CutDetectionService(initial.History, configuration.EditorConfig, decoders);
                var analyzed = new List<(Element Element, IReadOnlyList<MediaTime> Cuts)>();
                foreach (Element element in initial.Targets)
                {
                    SceneAnalysisGuard analysisGuard = initial.Guard;
                    string id = element.Id.Value.ToString();
                    Task<CutDetectionResult> analysis = session.ReadOnSession(() =>
                    {
                        analysisGuard.Check(initial.Scene);
                        return service.AnalyzeAsync(initial.Scene, element, cancellationToken);
                    });
                    CutDetectionResult result;
                    try
                    {
                        result = await analysis.ConfigureAwait(false);
                    }
                    catch (InvalidDataException)
                    {
                        throw new ReconcileException(
                            new ToolError(ErrorCode.MediaUnsupported, "The video's frames could not be read.", id)
                        );
                    }
                    IReadOnlyList<MediaTime> cuts = result.GetCuts(threshold, minimumInterval);
                    if (cuts.Count > 0)
                        analyzed.Add((element, cuts));
                }

                return await ApplyTimelineAsync(
                        session,
                        CommandNames.AutoSplitByCuts,
                        (scene, history) =>
                        {
                            initial.Guard.Check(scene);
                            HashSet<Element> originals = [.. scene.Children];
                            var splitService = new CutDetectionService(history, configuration.EditorConfig, decoders);
                            foreach (var (element, cuts) in analyzed)
                            {
                                try
                                {
                                    splitService.ApplySplit(scene, element, cuts, includeLinked, cancellationToken);
                                }
                                catch (InvalidOperationException)
                                {
                                    throw ReconcileException.Rejected(
                                        "The clip cannot be split at a detected cut while leaving a frame on each side.",
                                        element.Id.Value.ToString(),
                                        "Set includeLinked to false or use a larger minIntervalSeconds."
                                    );
                                }
                            }

                            cancellationToken.ThrowIfCancellationRequested();
                            string[] created = ElementIds(
                                scene.Children.Where(element => !originals.Contains(element))
                            );
                            return new TimelineEditResponse(created.Length > 0, created, initial.Locked);
                        },
                        cancellationToken
                    )
                    .ConfigureAwait(false);
            }
            finally
            {
                guard?.Dispose();
            }
        });

    internal static MediaTime ValidateCutSettings(double threshold, double minIntervalSeconds)
    {
        if (!double.IsFinite(threshold) || threshold is < 0.01 or > 1)
            throw ReconcileException.Rejected("Supply a threshold between 0.01 and 1.", nameof(threshold));
        if (!double.IsFinite(minIntervalSeconds) || minIntervalSeconds <= 0 || minIntervalSeconds > 3600)
            throw ReconcileException.Rejected(
                "Supply a minimum interval of more than 0 and at most 3600 seconds.",
                nameof(minIntervalSeconds)
            );
        return MediaTime.FromSeconds(minIntervalSeconds);
    }

    internal static MediaTime ReadTime(double seconds, string parameter)
    {
        try
        {
            return MediaTime.FromSeconds(seconds);
        }
        catch (OverflowException)
        {
            throw ReconcileException.Rejected("The time in seconds is outside the supported range.", parameter);
        }
    }

    private static DetectCutsResponse ToDetectCutsResponse(
        string target,
        CutDetectionResult result,
        double threshold,
        MediaTime minimumInterval,
        MediaTime? sceneStart
    )
    {
        IReadOnlyList<CutFrameScore> scored = result.GetScoredCuts(threshold, minimumInterval);
        double analyzedStart = result.ClipRange.Start.ToSeconds();
        double analyzedEnd = result.ClipRange.End.ToSeconds();
        DetectedCut[] cuts = scored
            .Select(cut => new DetectedCut(cut.Time.ToSeconds(), cut.SourceFrame, cut.Score))
            .ToArray();
        IReadOnlyList<TimeRange> shotRanges = result.GetShots(threshold, minimumInterval);
        var shots = new DetectedShot[shotRanges.Count];
        for (int i = 0; i < shotRanges.Count; i++)
        {
            double shotStart = shotRanges[i].Start.ToSeconds();
            double shotEnd = shotRanges[i].End.ToSeconds();
            shots[i] = new DetectedShot(i, shotStart, shotEnd, shotEnd - shotStart);
        }

        return new DetectCutsResponse(
            target,
            result.SourceDuration.ToSeconds(),
            result.SourceFrameRate.ToDouble(),
            analyzedStart,
            analyzedEnd,
            result.SampleStride,
            cuts,
            shots
        )
        {
            SceneStartSeconds = sceneStart?.ToSeconds(),
        };
    }
}

using System.ComponentModel;
using System.Globalization;
using System.Text.Json.Serialization;
using Beutl;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Reconciliation;
using Beutl.AgentToolkit.Rendering;
using Beutl.Editor.Services;
using Beutl.Media;
using Beutl.Media.Source;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Beutl.AgentToolkit.Tools;

public sealed record MediaStoryboardFrame(
    string Name,
    double TimeSeconds,
    long FrameIndex,
    string StillPath,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? ShotStartSeconds = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? ShotEndSeconds = null);

public sealed record MediaStoryboardResponse(
    string ContactSheetPath,
    int Width,
    int Height,
    double FrameRate,
    double DurationSeconds,
    IReadOnlyList<MediaStoryboardFrame> Frames);

public sealed partial class RenderTools
{
    [McpServerTool(Name = "extract_media_storyboard")]
    [Description("Extracts frames from a video file at explicit times, evenly spaced samples, or one midpoint per detected shot, writes the still PNGs and a contact sheet into outputDirectory, and returns the frame metadata. Works without an open project. Pass timeSeconds for exact file times, sampleCount with optional startSeconds and durationSeconds for evenly spaced frames, or omit both to sample one frame at each shot midpoint detected with threshold and minIntervalSeconds. At most 48 frames.")]
    public ValueTask<CallToolResult> ExtractMediaStoryboard(
        [Description("Absolute path of the video file. It does not need to be in the project.")]
        string path,
        [Description("Absolute folder for the stills and the contact sheet.")]
        string outputDirectory,
        [Description("Exact file times in seconds; frames are returned in ascending time order. Cannot be combined with sampleCount, startSeconds, or durationSeconds. Entries that land on the same frame are rejected.")]
        double[]? timeSeconds = null,
        [Description("Number of evenly spaced frames in the sampled window, from 1 to 48. Cannot be combined with timeSeconds.")]
        int? sampleCount = null,
        [Description("Start of the sampled window in seconds. Defaults to the start of the file. Cannot be combined with timeSeconds.")]
        double? startSeconds = null,
        [Description("Length of the sampled window in seconds. Defaults to the rest of the file. Cannot be combined with timeSeconds.")]
        double? durationSeconds = null,
        [Description("Shot detection score threshold from 0.01 to 1, as in detect_cuts. Lower values report weaker changes. Defaults to 0.3.")]
        double threshold = 0.3,
        [Description("Minimum time between two shots in seconds; the stronger one wins. More than 0, up to 3600. Defaults to 0.5.")]
        double minIntervalSeconds = 0.5,
        [Description("Basename used for the still PNGs and the contact sheet. Defaults to the video's file name without its extension plus -storyboard.")]
        string? basename = null,
        [Description("Stills are scaled down to this long edge in pixels, never up. 0 keeps the source size; negative values are rejected.")]
        int maxLongEdge = 1280,
        [Description("Required when a still or the contact sheet already exists.")]
        bool confirmOverwrite = false,
        [Description("When true, append the contact sheet as one downscaled image/png MCP content block.")]
        bool returnImageContent = false,
        CancellationToken cancellationToken = default)
    {
        return ExecuteMcpAsync<MediaStoryboardResponse>(async () =>
        {
            if (timeSeconds is not null
                && (sampleCount is not null || startSeconds is not null || durationSeconds is not null))
            {
                throw ReconcileException.Rejected(
                    "timeSeconds cannot be combined with sampleCount, startSeconds, or durationSeconds.",
                    nameof(timeSeconds));
            }

            if (timeSeconds is { } explicitTimes)
            {
                if (explicitTimes.Length == 0)
                {
                    throw ReconcileException.Rejected(
                        "timeSeconds must contain at least one time.",
                        nameof(timeSeconds));
                }

                if (explicitTimes.Length > MaxStoryboardFrameCount)
                {
                    throw CreateTooManyMediaStoryboardFramesError(explicitTimes.Length, nameof(timeSeconds));
                }

                for (int i = 0; i < explicitTimes.Length; i++)
                {
                    double seconds = explicitTimes[i];
                    if (!double.IsFinite(seconds) || seconds < 0)
                    {
                        throw ReconcileException.Rejected(
                            $"timeSeconds[{i}] must be finite and zero or more.",
                            nameof(timeSeconds));
                    }

                    try
                    {
                        _ = MediaTime.FromSeconds(seconds);
                    }
                    catch (OverflowException)
                    {
                        throw ReconcileException.Rejected(
                            $"timeSeconds[{i}] is outside the supported range.",
                            nameof(timeSeconds));
                    }
                }
            }

            if (sampleCount is { } count && (count < 1 || count > MaxStoryboardFrameCount))
            {
                throw ReconcileException.Rejected(
                    $"sampleCount must be between 1 and {MaxStoryboardFrameCount}.",
                    nameof(sampleCount),
                    "Pass a smaller sampleCount or use a shorter window.");
            }

            MediaTime minimumInterval = TimelineEditTools.ValidateCutSettings(threshold, minIntervalSeconds);
            if (startSeconds is { } startValue && (!double.IsFinite(startValue) || startValue < 0))
            {
                throw ReconcileException.Rejected(
                    "startSeconds must be finite and zero or more.",
                    nameof(startSeconds));
            }

            if (durationSeconds is { } durationValue && (!double.IsFinite(durationValue) || durationValue <= 0))
            {
                throw ReconcileException.Rejected(
                    "durationSeconds must be positive.",
                    nameof(durationSeconds));
            }

            if (maxLongEdge < 0)
            {
                throw ReconcileException.Rejected(
                    "maxLongEdge must be zero or more.",
                    nameof(maxLongEdge));
            }

            MediaTime? start = startSeconds is { } startRaw
                ? TimelineEditTools.ReadTime(startRaw, nameof(startSeconds))
                : null;
            MediaTime? duration = durationSeconds is { } durationRaw
                ? TimelineEditTools.ReadTime(durationRaw, nameof(durationSeconds))
                : null;
            string filePath = ToolPaths.RequireAbsolute(path, nameof(path));
            string normalizedDirectory = ToolPaths.RequireAbsolute(outputDirectory, nameof(outputDirectory));
            string safeBasename = NormalizeStoryboardBasename(
                basename ?? $"{Path.GetFileNameWithoutExtension(filePath)}-storyboard");

            await using MediaStoryboardOutcome outcome = await Task.Run(
                () => ExtractMediaStoryboardCoreAsync(
                    filePath,
                    normalizedDirectory,
                    safeBasename,
                    timeSeconds,
                    sampleCount,
                    start,
                    duration,
                    threshold,
                    minimumInterval,
                    maxLongEdge,
                    confirmOverwrite,
                    cancellationToken),
                cancellationToken).ConfigureAwait(false);
            ImageContentBlock? image = returnImageContent
                ? ImageContentBlock.FromBytes(
                    storyboardRenderer.RenderContactSheetPng(
                        outcome.Cells, StoryboardRenderer.MaxColumns, ImagePreviewEncoder.DefaultMaxLongEdge),
                    "image/png")
                : null;
            return (outcome.Response, image);
        });
    }

    private async Task<MediaStoryboardOutcome> ExtractMediaStoryboardCoreAsync(
        string filePath,
        string normalizedDirectory,
        string safeBasename,
        double[]? timeSeconds,
        int? sampleCount,
        MediaTime? start,
        MediaTime? duration,
        double threshold,
        MediaTime minimumInterval,
        int maxLongEdge,
        bool confirmOverwrite,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            using VideoFileReader reader = VideoFileReader.Open(filePath, decoders, cancellationToken);
            var selections = new List<MediaStoryboardFrameSelection>();
            if (timeSeconds is not null)
            {
                var entries = new List<(double Seconds, MediaTime Time, long FrameIndex)>(timeSeconds.Length);
                for (int i = 0; i < timeSeconds.Length; i++)
                {
                    double seconds = timeSeconds[i];
                    MediaTime time = MediaTime.FromSeconds(seconds);
                    if (time >= reader.Duration)
                    {
                        throw ReconcileException.Rejected(
                            $"timeSeconds[{i}]={seconds.ToString(CultureInfo.InvariantCulture)} is at or past the end of the video.",
                            nameof(timeSeconds));
                    }

                    entries.Add((seconds, time, reader.GetFrameIndex(time)));
                }

                entries.Sort((left, right) => left.Time.CompareTo(right.Time));
                var seenFrames = new HashSet<long>();
                foreach ((double seconds, MediaTime _, long frameIndex) in entries)
                {
                    if (!seenFrames.Add(frameIndex))
                    {
                        throw ReconcileException.Rejected(
                            $"Two timeSeconds entries land on frame {frameIndex}; pass times that select different frames.",
                            nameof(timeSeconds));
                    }

                    selections.Add(new MediaStoryboardFrameSelection(
                        CreateExplicitStoryboardTimeName(seconds),
                        frameIndex,
                        null,
                        null));
                }
            }
            else if (sampleCount is { } count)
            {
                MediaTime windowStart = start ?? MediaTime.Zero;
                MediaTime fileDuration = reader.Duration;
                if (windowStart >= fileDuration)
                {
                    throw ReconcileException.Rejected(
                        "startSeconds is at or after the end of the file.",
                        "startSeconds");
                }

                MediaTime windowEnd = fileDuration;
                if (duration is { } length)
                {
                    Int128 candidate = (Int128)windowStart.Flicks + length.Flicks;
                    if (candidate < fileDuration.Flicks)
                    {
                        windowEnd = new MediaTime((long)candidate);
                    }
                }

                SelectSampleFrameIndices(reader, windowStart, windowEnd, count, selections);
            }
            else
            {
                CutDetectionResult analysis;
                try
                {
                    analysis = await new CutAnalyzer(decoders)
                        .AnalyzeFileAsync(filePath, start ?? MediaTime.Zero, duration, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (ArgumentOutOfRangeException ex) when (ex.ParamName == "start")
                {
                    throw ReconcileException.Rejected(
                        "startSeconds is at or after the end of the file.",
                        "startSeconds");
                }

                IReadOnlyList<TimeRange> shots = analysis.GetShots(threshold, minimumInterval);
                if (shots.Count > MaxStoryboardFrameCount)
                {
                    throw CreateTooManyMediaStoryboardFramesError(shots.Count, "durationSeconds");
                }

                for (int i = 0; i < shots.Count; i++)
                {
                    TimeRange shot = shots[i];
                    MediaTime midpoint = shot.Start + new MediaTime(shot.Duration.Flicks / 2);
                    // Rounded down, because the nearest frame to the midpoint of a one-frame shot is the next shot's.
                    long frame = midpoint.ToFrame(reader.FrameRate, MidpointRounding.ToNegativeInfinity);
                    selections.Add(new MediaStoryboardFrameSelection(
                        $"shot-{i}",
                        Math.Clamp(frame, 0, reader.FrameCount - 1),
                        shot.Start.ToSeconds(),
                        shot.End.ToSeconds()));
                }
            }

            string resolvedContactSheetPath = ToolPaths.ResolveForWrite(
                Path.Combine(normalizedDirectory, $"{safeBasename}-contact-sheet.png"),
                "outputDirectory");
            destructiveGuard.EnsureOverwriteAllowed(resolvedContactSheetPath, confirmOverwrite);

            var plannedFrames = new List<(MediaStoryboardFrameSelection Selection, string StillPath, double TimeSeconds)>(
                selections.Count);
            for (int i = 0; i < selections.Count; i++)
            {
                MediaStoryboardFrameSelection selection = selections[i];
                MediaTime frameTime = MediaTime.FromFrames(selection.FrameIndex, reader.FrameRate);
                long milliseconds = Math.Max(0, (long)Math.Round(frameTime.ToSeconds() * 1000));
                string resolvedStillPath = ToolPaths.ResolveForWrite(
                    Path.Combine(
                        normalizedDirectory,
                        $"{safeBasename}-frame-{i:D2}-{milliseconds:D8}ms.png"),
                    "outputDirectory");
                destructiveGuard.EnsureOverwriteAllowed(resolvedStillPath, confirmOverwrite);
                plannedFrames.Add((selection, resolvedStillPath, frameTime.ToSeconds()));
            }

            Directory.CreateDirectory(normalizedDirectory);

            // Each still is written on the thread pool while the next frame is read, and leaves a scaled-down copy for the
            // contact sheet, which is then drawn from memory.
            var stills = new StoryboardStillWriter(plannedFrames.Count, cancellationToken);
            try
            {
                var responseFrames = new List<MediaStoryboardFrame>(plannedFrames.Count);
                foreach ((MediaStoryboardFrameSelection selection, string stillPath, double frameSeconds) in plannedFrames)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!reader.TryReadFrame(selection.FrameIndex, out Ref<Bitmap>? bitmap))
                    {
                        throw new ReconcileException(new ToolError(
                            ErrorCode.MediaUnsupported,
                            "The video's frames could not be read.",
                            filePath));
                    }

                    // The reader's frame can point into memory it reuses for the next read, so the writer gets a copy.
                    RenderedFrameAnalysis? still;
                    using (bitmap)
                    {
                        still = new RenderedFrameAnalysis(
                            MediaTime.FromFrames(selection.FrameIndex, reader.FrameRate),
                            CreateStill(bitmap.Value, maxLongEdge),
                            []);
                    }

                    try
                    {
                        // A parallel call can have written the same name since the check above.
                        destructiveGuard.EnsureOverwriteAllowed(stillPath, confirmOverwrite);
                        var shot = new RenderStoryboardShot(
                            selection.Name,
                            frameSeconds,
                            stillPath,
                            VisibilityAnalysis: null);
                        await stills.AddAsync(still, stillPath, StoryboardRenderer.CreateLabel(shot)).ConfigureAwait(false);
                        still = null;
                    }
                    finally
                    {
                        still?.Dispose();
                    }

                    responseFrames.Add(new MediaStoryboardFrame(
                        selection.Name,
                        frameSeconds,
                        selection.FrameIndex,
                        stillPath,
                        selection.ShotStartSeconds,
                        selection.ShotEndSeconds));
                }

                IReadOnlyList<ContactSheetCell> cells = await stills.CompleteAsync().ConfigureAwait(false);
                destructiveGuard.EnsureOverwriteAllowed(resolvedContactSheetPath, confirmOverwrite);
                storyboardRenderer.RenderContactSheet(cells, StoryboardRenderer.MaxColumns, resolvedContactSheetPath);
                return new MediaStoryboardOutcome(
                    new MediaStoryboardResponse(
                        resolvedContactSheetPath,
                        reader.FrameSize.Width,
                        reader.FrameSize.Height,
                        reader.FrameRate.ToDouble(),
                        reader.Duration.ToSeconds(),
                        responseFrames),
                    cells,
                    stills);
            }
            catch
            {
                await stills.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }
        catch (InvalidDataException)
        {
            throw new ReconcileException(new ToolError(
                ErrorCode.MediaUnsupported,
                "The video's frames could not be read.",
                filePath));
        }
    }

    private static void SelectSampleFrameIndices(
        VideoFileReader reader,
        MediaTime windowStart,
        MediaTime windowEnd,
        int sampleCount,
        List<MediaStoryboardFrameSelection> selections)
    {
        long firstFrame = windowStart.ToFrame(reader.FrameRate, MidpointRounding.ToPositiveInfinity);
        long lastFrameExclusive = windowEnd.ToFrame(reader.FrameRate, MidpointRounding.ToPositiveInfinity);
        firstFrame = Math.Clamp(firstFrame, 0, reader.FrameCount - 1);
        lastFrameExclusive = Math.Clamp(lastFrameExclusive, firstFrame + 1, reader.FrameCount);
        long framesInWindow = lastFrameExclusive - firstFrame;
        if (framesInWindow <= sampleCount)
        {
            for (long frame = firstFrame; frame < lastFrameExclusive; frame++)
            {
                selections.Add(new MediaStoryboardFrameSelection(
                    $"sample-{selections.Count + 1}",
                    frame,
                    null,
                    null));
            }

            return;
        }

        long windowFlicks = windowEnd.Flicks - windowStart.Flicks;
        var seenFrames = new HashSet<long>();
        for (int i = 0; i < sampleCount; i++)
        {
            double fraction = (i + 0.5) / sampleCount;
            long offset = (long)Math.Round(windowFlicks * fraction, MidpointRounding.AwayFromZero);
            MediaTime time = new(windowStart.Flicks + offset);
            long frame = reader.GetFrameIndex(time);
            if (seenFrames.Add(frame))
            {
                selections.Add(new MediaStoryboardFrameSelection(
                    $"sample-{selections.Count + 1}",
                    frame,
                    null,
                    null));
            }
        }
    }

    private static ReconcileException CreateTooManyMediaStoryboardFramesError(int frameCount, string target)
    {
        return ReconcileException.Rejected(
            $"The storyboard would extract {frameCount} frames, above the limit of {MaxStoryboardFrameCount}.",
            target,
            "Pass a smaller sampleCount or use a shorter window.");
    }

    // The still a frame becomes: the frame scaled down to maxLongEdge, or a copy of it. Either way the result is the writer's,
    // and nothing in it points into the reader's memory.
    private static Bitmap CreateStill(Bitmap frame, int maxLongEdge)
    {
        PixelSize targetSize = ScaleDownSize(frame.Width, frame.Height, maxLongEdge);
        return targetSize.Width != frame.Width || targetSize.Height != frame.Height
            ? MediaFrameComparer.ToMeasurable(frame, new PixelRect(0, 0, frame.Width, frame.Height), targetSize)
            : frame.Clone();
    }

    private static PixelSize ScaleDownSize(int width, int height, int maxLongEdge)
    {
        if (maxLongEdge <= 0)
        {
            return new PixelSize(width, height);
        }

        int longEdge = Math.Max(width, height);
        if (longEdge <= maxLongEdge)
        {
            return new PixelSize(width, height);
        }

        double scale = maxLongEdge / (double)longEdge;
        return new PixelSize(
            Math.Max(1, (int)Math.Round(width * scale, MidpointRounding.AwayFromZero)),
            Math.Max(1, (int)Math.Round(height * scale, MidpointRounding.AwayFromZero)));
    }

    private sealed record MediaStoryboardFrameSelection(
        string Name,
        long FrameIndex,
        double? ShotStartSeconds,
        double? ShotEndSeconds);

    // What a media storyboard leaves behind: its response, and the scaled-down frames its contact sheet was drawn from,
    // which a preview of the sheet is drawn from too. Disposing it frees the frames.
    private sealed class MediaStoryboardOutcome(
        MediaStoryboardResponse response,
        IReadOnlyList<ContactSheetCell> cells,
        StoryboardStillWriter stills) : IAsyncDisposable
    {
        public MediaStoryboardResponse Response { get; } = response;

        public IReadOnlyList<ContactSheetCell> Cells { get; } = cells;

        public ValueTask DisposeAsync() => stills.DisposeAsync();
    }
}

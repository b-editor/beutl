using System.ComponentModel;
using System.Globalization;
using System.Text.Json.Serialization;
using Beutl;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Reconciliation;
using Beutl.AgentToolkit.Rendering;
using Beutl.Editor.Services;
using Beutl.Graphics;
using Beutl.Media;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using SkiaSharp;

namespace Beutl.AgentToolkit.Tools;

// Edges as shares of the compared region's width and height, 0 to 1.
public sealed record ComparedForeground(double Left, double Top, double Right, double Bottom, double PixelRatio);

public sealed record ComparedFrame(
    double SceneTimeSeconds,
    double ReferenceTimeSeconds,
    long ReferenceFrameIndex,
    double StructuralSimilarity,
    double MeanAbsoluteDelta,
    double ChangedPixelRatio,
    ComparedForeground? SceneForeground,
    ComparedForeground? ReferenceForeground
);

public sealed record ComparedRegion(int X, int Y, int Width, int Height);

public sealed record CompareSceneWithMediaResponse(
    double SceneDurationSeconds,
    double ReferenceDurationSeconds,
    int SceneWidth,
    int SceneHeight,
    int ReferenceWidth,
    int ReferenceHeight,
    double ReferenceFrameRate,
    ComparedRegion ComparedRegion,
    int PixelDeltaThreshold,
    IReadOnlyList<ComparedFrame> Frames,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ComparisonSheetPath = null
);

public sealed partial class RenderTools
{
    private const int MaxComparisonFrameCount = 24;
    private const int ComparisonCellMaxLongEdge = 960;

    [McpServerTool(Name = "compare_scene_with_media")]
    [Description(
        "Renders selected scene times and compares them with paired frames of a reference video file. Returns per-frame measurements: structural similarity of sRGB luma (1 for identical pictures, lower as pictures differ), mean absolute delta, changed pixel ratio, and foreground bounds of each picture. Only the region both pictures cover is compared, so letterbox bars are excluded. Optionally writes a side-by-side PNG comparison sheet with the scene left and the reference right, and appends the sheet as one downscaled image/png content block. Returns measurements only; no pass/fail verdict."
    )]
    public ValueTask<CallToolResult> CompareSceneWithMedia(
        [Description("Absolute path of the reference video file.")] string referencePath,
        [Description(
            "Optional explicit scene times in seconds, as in render_still. Entries are kept in the given order and paired by index with referenceTimeSeconds or shifted by referenceOffsetSeconds. From 1 to 24 entries."
        )]
            double[]? timeSeconds = null,
        [Description(
            "Optional reference times in seconds, one for each timeSeconds entry. Requires timeSeconds of the same length and referenceOffsetSeconds of 0."
        )]
            double[]? referenceTimeSeconds = null,
        [Description(
            "Reference time = scene time + referenceOffsetSeconds when referenceTimeSeconds is omitted. May be negative."
        )]
            double referenceOffsetSeconds = 0,
        [Description("Number of evenly spaced samples when timeSeconds is omitted, from 1 to 24.")] int sampleCount = 5,
        [Description(RenderScaleDescription)] float renderScale = 1,
        [Description(
            "Sum of a pixel's absolute red, green and blue deltas in sRGB (0-765) above which it counts as changed. This is a measurement parameter, not a quality threshold."
        )]
            int pixelDeltaThreshold = 48,
        [Description(
            "Optional absolute path of a side-by-side comparison PNG. Existing files require confirmOverwrite. It must not be the reference video file."
        )]
            string? outputPath = null,
        [Description(ConfirmOverwriteDescription)] bool confirmOverwrite = false,
        [Description(
            "When true, append the comparison as one downscaled image/png MCP content block. Many pairs are placed side by side to keep them readable. Works without outputPath."
        )]
            bool returnImageContent = false,
        CancellationToken cancellationToken = default
    )
    {
        return ExecuteMcpAsync<CompareSceneWithMediaResponse>(async () =>
        {
            using OwnedOutputOperation outputOperation = BeginOutputOperation();
            Scene scene = RequireSceneSnapshot(out Media.FontManager fonts);
            renderScale = ValidateRenderScale(scene, renderScale, "compare_scene_with_media");

            if (!double.IsFinite(referenceOffsetSeconds))
            {
                throw ReconcileException.Rejected(
                    "referenceOffsetSeconds must be finite.",
                    nameof(referenceOffsetSeconds)
                );
            }

            if (referenceTimeSeconds is not null && timeSeconds is null)
            {
                throw ReconcileException.Rejected(
                    "referenceTimeSeconds requires timeSeconds.",
                    nameof(referenceTimeSeconds)
                );
            }

            MediaTime sceneDuration = GetEffectiveSceneDuration(scene);
            MediaTime[]? resolvedSceneTimes = null;
            if (timeSeconds is { } explicitTimes)
            {
                if (explicitTimes.Length is < 1 or > MaxComparisonFrameCount)
                {
                    throw ReconcileException.Rejected(
                        $"timeSeconds must contain between 1 and {MaxComparisonFrameCount} times.",
                        nameof(timeSeconds)
                    );
                }

                if (referenceTimeSeconds is { } explicitReferenceTimes)
                {
                    if (explicitReferenceTimes.Length != explicitTimes.Length)
                    {
                        throw ReconcileException.Rejected(
                            "referenceTimeSeconds must have the same length as timeSeconds.",
                            nameof(referenceTimeSeconds)
                        );
                    }

                    if (referenceOffsetSeconds != 0)
                    {
                        throw ReconcileException.Rejected(
                            "referenceOffsetSeconds cannot be combined with referenceTimeSeconds; pass 0.",
                            nameof(referenceOffsetSeconds)
                        );
                    }

                    for (int i = 0; i < explicitReferenceTimes.Length; i++)
                    {
                        double seconds = explicitReferenceTimes[i];
                        if (!double.IsFinite(seconds) || seconds < 0)
                        {
                            throw ReconcileException.Rejected(
                                $"referenceTimeSeconds[{i}] must be finite and zero or more.",
                                nameof(referenceTimeSeconds)
                            );
                        }

                        try
                        {
                            _ = MediaTime.FromSeconds(seconds);
                        }
                        catch (OverflowException)
                        {
                            throw ReconcileException.Rejected(
                                $"referenceTimeSeconds[{i}] is outside the supported range.",
                                nameof(referenceTimeSeconds)
                            );
                        }
                    }
                }

                resolvedSceneTimes = new MediaTime[explicitTimes.Length];
                double sceneDurationSeconds = sceneDuration.ToSeconds();
                for (int i = 0; i < explicitTimes.Length; i++)
                {
                    double seconds = explicitTimes[i];
                    if (!double.IsFinite(seconds))
                    {
                        throw ReconcileException.Rejected($"timeSeconds[{i}] must be finite.", nameof(timeSeconds));
                    }

                    if (seconds < 0 || seconds > sceneDurationSeconds)
                    {
                        throw ReconcileException.Rejected(
                            $"timeSeconds[{i}]={seconds.ToString(CultureInfo.InvariantCulture)} is outside the scene range 0..{sceneDurationSeconds.ToString(CultureInfo.InvariantCulture)} seconds.",
                            nameof(timeSeconds)
                        );
                    }

                    try
                    {
                        resolvedSceneTimes[i] = ClampShotToRenderableRange(
                            MediaTime.FromSeconds(seconds),
                            sceneDuration
                        );
                    }
                    catch (OverflowException)
                    {
                        throw ReconcileException.Rejected(
                            $"timeSeconds[{i}] is outside the supported range.",
                            nameof(timeSeconds)
                        );
                    }
                }
            }
            else if (sampleCount is < 1 or > MaxComparisonFrameCount)
            {
                throw ReconcileException.Rejected(
                    $"sampleCount must be between 1 and {MaxComparisonFrameCount}.",
                    nameof(sampleCount)
                );
            }

            string resolvedReferencePath = ToolPaths.RequireAbsolute(referencePath, nameof(referencePath));
            string? resolvedOutputPath = null;
            if (outputPath is not null)
            {
                resolvedOutputPath = ToolPaths.ResolveForWrite(outputPath, nameof(outputPath));
                if (
                    FilePathComparison.AreSameCanonicalPath(
                        FilePathComparison.ResolveCanonicalPath(resolvedReferencePath),
                        resolvedOutputPath
                    )
                )
                {
                    throw ReconcileException.Rejected(
                        "outputPath must not be the reference video file.",
                        nameof(outputPath)
                    );
                }

                destructiveGuard.EnsureOverwriteAllowed(resolvedOutputPath, confirmOverwrite);
            }

            int normalizedDeltaThreshold = Math.Clamp(pixelDeltaThreshold, 1, 3 * byte.MaxValue);

            VideoFileReader reference;
            try
            {
                reference = await Task.Run(
                        () => VideoFileReader.Open(resolvedReferencePath, decoders, cancellationToken),
                        cancellationToken
                    )
                    .ConfigureAwait(false);
            }
            catch (InvalidDataException)
            {
                throw new ReconcileException(
                    new ToolError(
                        ErrorCode.MediaUnsupported,
                        "The video's frames could not be read.",
                        resolvedReferencePath
                    )
                );
            }

            try
            {
                List<ComparisonPair> pairs = ResolveComparisonPairs(
                    reference,
                    sceneDuration,
                    resolvedSceneTimes,
                    timeSeconds is not null ? referenceTimeSeconds : null,
                    referenceOffsetSeconds,
                    sampleCount
                );
                bool wantsSheet = resolvedOutputPath is not null || returnImageContent;
                var sheetCells = wantsSheet ? new List<(string Label, byte[] Png)>(pairs.Count * 2) : null;
                var frames = new List<ComparedFrame>(pairs.Count);
                PixelSize renderedSceneSize = default;
                PixelRect comparedRegion = default;

                foreach (ComparisonPair pair in pairs)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    Bitmap? sceneBitmap = null;
                    Ref<Bitmap>? referenceFrame = null;
                    Bitmap? sceneMeasurable = null;
                    Bitmap? referenceMeasurable = null;
                    try
                    {
                        sceneBitmap = await stillRenderer
                            .RenderBitmapAsync(scene, pair.SceneTime, renderScale, cancellationToken, fonts)
                            .ConfigureAwait(false);
                        referenceFrame = await Task.Run(
                                () =>
                                {
                                    cancellationToken.ThrowIfCancellationRequested();
                                    if (!reference.TryReadFrame(pair.ReferenceFrameIndex, out Ref<Bitmap>? decoded))
                                    {
                                        throw new ReconcileException(
                                            new ToolError(
                                                ErrorCode.MediaUnsupported,
                                                "The video's frames could not be read.",
                                                resolvedReferencePath
                                            )
                                        );
                                    }

                                    return decoded;
                                },
                                cancellationToken
                            )
                            .ConfigureAwait(false);
                        Bitmap referenceBitmap = referenceFrame.Value;
                        PixelSize frameSceneSize = new(sceneBitmap.Width, sceneBitmap.Height);
                        PixelRect region = MediaFrameComparer.FitInto(reference.FrameSize, frameSceneSize);
                        if (frames.Count == 0)
                        {
                            renderedSceneSize = frameSceneSize;
                            comparedRegion = region;
                        }

                        byte[]? sceneCellPng = null;
                        byte[]? referenceCellPng = null;
                        if (sheetCells is not null)
                        {
                            sceneCellPng = EncodeComparisonFramePng(sceneBitmap, ComparisonCellMaxLongEdge);
                            referenceCellPng = EncodeComparisonFramePng(referenceBitmap, ComparisonCellMaxLongEdge);
                        }

                        sceneMeasurable = MediaFrameComparer.ToMeasurable(sceneBitmap, region, region.Size);
                        sceneBitmap.Dispose();
                        sceneBitmap = null;
                        referenceMeasurable = MediaFrameComparer.ToMeasurable(
                            referenceBitmap,
                            new PixelRect(0, 0, referenceBitmap.Width, referenceBitmap.Height),
                            region.Size
                        );
                        referenceFrame.Dispose();
                        referenceFrame = null;

                        MediaFrameMeasurement measurement = MediaFrameComparer.Measure(
                            sceneMeasurable,
                            referenceMeasurable,
                            normalizedDeltaThreshold
                        );
                        frames.Add(
                            new ComparedFrame(
                                pair.SceneTime.ToSeconds(),
                                pair.ReferenceTime.ToSeconds(),
                                pair.ReferenceFrameIndex,
                                measurement.StructuralSimilarity,
                                measurement.MeanAbsoluteDelta,
                                measurement.ChangedPixelRatio,
                                ToComparedForeground(measurement.SceneVisibility, region.Width, region.Height),
                                ToComparedForeground(measurement.ReferenceVisibility, region.Width, region.Height)
                            )
                        );
                        if (sheetCells is not null)
                        {
                            sheetCells.Add(
                                ($"scene {FormatComparisonTimecode(pair.SceneTime.ToSeconds())}", sceneCellPng!)
                            );
                            sheetCells.Add(
                                (
                                    $"reference {FormatComparisonTimecode(pair.ReferenceTime.ToSeconds())} #{pair.ReferenceFrameIndex}",
                                    referenceCellPng!
                                )
                            );
                        }
                    }
                    finally
                    {
                        sceneBitmap?.Dispose();
                        referenceFrame?.Dispose();
                        sceneMeasurable?.Dispose();
                        referenceMeasurable?.Dispose();
                    }
                }

                string? comparisonSheetPath = null;
                ImageContentBlock? image = null;
                if (sheetCells is not null)
                {
                    ContactSheetCell[] cells = CreateContactSheetCells(sheetCells);
                    byte[]? imageBytes = null;
                    if (resolvedOutputPath is not null)
                    {
                        storyboardRenderer.RenderContactSheet(cells, 2, resolvedOutputPath);
                        comparisonSheetPath = resolvedOutputPath;
                    }

                    if (returnImageContent)
                    {
                        PixelSize cellSize = ScaleDownSize(
                            renderedSceneSize.Width,
                            renderedSceneSize.Height,
                            ComparisonCellMaxLongEdge
                        );
                        imageBytes = storyboardRenderer.RenderContactSheetPng(
                            cells,
                            GetPreviewColumns(pairs.Count, cellSize),
                            ImagePreviewEncoder.DefaultMaxLongEdge
                        );
                    }

                    if (imageBytes is not null)
                    {
                        image = ImageContentBlock.FromBytes(imageBytes, "image/png");
                    }
                }

                var response = new CompareSceneWithMediaResponse(
                    sceneDuration.ToSeconds(),
                    reference.Duration.ToSeconds(),
                    renderedSceneSize.Width,
                    renderedSceneSize.Height,
                    reference.FrameSize.Width,
                    reference.FrameSize.Height,
                    reference.FrameRate.ToDouble(),
                    new ComparedRegion(comparedRegion.X, comparedRegion.Y, comparedRegion.Width, comparedRegion.Height),
                    normalizedDeltaThreshold,
                    frames,
                    comparisonSheetPath
                );
                return (response, image);
            }
            finally
            {
                reference.Dispose();
            }
        });
    }

    private static List<ComparisonPair> ResolveComparisonPairs(
        VideoFileReader reference,
        MediaTime sceneDuration,
        MediaTime[]? explicitSceneTimes,
        double[]? explicitReferenceTimes,
        double referenceOffsetSeconds,
        int sampleCount
    )
    {
        var pairs = new List<ComparisonPair>();
        if (explicitSceneTimes is not null)
        {
            MediaTime? offsetTime = null;
            if (explicitReferenceTimes is null)
            {
                offsetTime = TimelineEditTools.ReadTime(referenceOffsetSeconds, nameof(referenceOffsetSeconds));
            }

            for (int i = 0; i < explicitSceneTimes.Length; i++)
            {
                MediaTime sceneTime = explicitSceneTimes[i];
                MediaTime referenceTime;
                if (explicitReferenceTimes is { } referenceTimes)
                {
                    referenceTime = MediaTime.FromSeconds(referenceTimes[i]);
                    if (referenceTime >= reference.Duration)
                    {
                        throw ReconcileException.Rejected(
                            $"referenceTimeSeconds[{i}] is at or past the end of the reference video.",
                            "referenceTimeSeconds"
                        );
                    }
                }
                else
                {
                    Int128 referenceFlicks = (Int128)sceneTime.Flicks + offsetTime!.Value.Flicks;
                    if (referenceFlicks < 0 || referenceFlicks >= reference.Duration.Flicks)
                    {
                        throw ReconcileException.Rejected(
                            $"The reference time for timeSeconds[{i}] is outside the reference range 0..{reference.Duration.ToSeconds().ToString(CultureInfo.InvariantCulture)} seconds.",
                            nameof(referenceOffsetSeconds)
                        );
                    }

                    referenceTime = new MediaTime((long)referenceFlicks);
                }

                pairs.Add(new ComparisonPair(sceneTime, referenceTime, reference.GetFrameIndex(referenceTime)));
            }

            return pairs;
        }

        double sceneDurationSeconds = sceneDuration.ToSeconds();
        double referenceDurationSeconds = reference.Duration.ToSeconds();
        double lower = Math.Max(0, -referenceOffsetSeconds);
        double upper = Math.Min(sceneDurationSeconds, referenceDurationSeconds - referenceOffsetSeconds);
        if (!(upper > lower))
        {
            throw ReconcileException.Rejected(
                "The scene and reference do not overlap at referenceOffsetSeconds; the sampled stretch is empty.",
                nameof(referenceOffsetSeconds)
            );
        }

        for (int i = 0; i < sampleCount; i++)
        {
            double fraction = (i + 0.5) / sampleCount;
            double sceneSeconds = lower + ((upper - lower) * fraction);
            MediaTime sceneTime;
            try
            {
                sceneTime = ClampShotToRenderableRange(MediaTime.FromSeconds(sceneSeconds), sceneDuration);
            }
            catch (OverflowException)
            {
                throw ReconcileException.Rejected(
                    "The sampled scene time is outside the supported range.",
                    nameof(sampleCount)
                );
            }

            MediaTime referenceTime = MediaTime.FromSeconds(sceneSeconds + referenceOffsetSeconds);
            if (referenceTime < MediaTime.Zero || referenceTime >= reference.Duration)
            {
                throw ReconcileException.Rejected(
                    "The sampled reference time is outside the reference video at referenceOffsetSeconds.",
                    nameof(referenceOffsetSeconds)
                );
            }

            pairs.Add(new ComparisonPair(sceneTime, referenceTime, reference.GetFrameIndex(referenceTime)));
        }

        return pairs;
    }

    private static ComparedForeground? ToComparedForeground(
        StillFrameVisibilityAnalysis visibility,
        int width,
        int height
    )
    {
        if (visibility.ForegroundPixels <= 0)
        {
            return null;
        }

        return new ComparedForeground(
            visibility.Left / (double)width,
            visibility.Top / (double)height,
            (visibility.Right + 1) / (double)width,
            (visibility.Bottom + 1) / (double)height,
            visibility.ForegroundPixelRatio
        );
    }

    private static byte[] EncodeComparisonFramePng(Bitmap bitmap, int maxLongEdge)
    {
        PixelSize targetSize = ScaleDownSize(bitmap.Width, bitmap.Height, maxLongEdge);
        Bitmap? scaled = null;
        try
        {
            Bitmap toEncode = bitmap;
            if (targetSize.Width != bitmap.Width || targetSize.Height != bitmap.Height)
            {
                scaled = MediaFrameComparer.ToMeasurable(
                    bitmap,
                    new PixelRect(0, 0, bitmap.Width, bitmap.Height),
                    targetSize
                );
                toEncode = scaled;
            }

            using var stream = new MemoryStream();
            if (!toEncode.Save(stream, EncodedImageFormat.Png))
            {
                throw new IOException("Failed to encode a comparison sheet cell.");
            }

            return stream.ToArray();
        }
        finally
        {
            scaled?.Dispose();
        }
    }

    // One pair per row would shrink many pairs to a few pixels, so the preview puts pairs side by side when that keeps
    // them larger.
    private static int GetPreviewColumns(int pairCount, PixelSize cellSize)
    {
        return Enumerable
            .Range(1, pairCount)
            .Select(pairsPerRow => pairsPerRow * 2)
            .MaxBy(columns =>
                StoryboardRenderer
                    .CalculateLayout(
                        pairCount * 2,
                        cellSize.Width,
                        cellSize.Height,
                        ImagePreviewEncoder.DefaultMaxLongEdge,
                        columns
                    )
                    .CellWidth
            );
    }

    private static ContactSheetCell[] CreateContactSheetCells(List<(string Label, byte[] Png)> sheetCells)
    {
        var cells = new ContactSheetCell[sheetCells.Count];
        for (int i = 0; i < sheetCells.Count; i++)
        {
            (string label, byte[] png) = sheetCells[i];
            cells[i] = new ContactSheetCell(label, () => DecodeContactSheetPng(png));
        }

        return cells;
    }

    private static SKBitmap DecodeContactSheetPng(byte[] png)
    {
        return SKBitmap.Decode(png) ?? throw new IOException("Failed to read a comparison sheet cell image.");
    }

    private static string FormatComparisonTimecode(double timeSeconds)
    {
        double seconds = double.IsFinite(timeSeconds) ? Math.Max(0, timeSeconds) : 0;
        return TimeSpan.FromSeconds(seconds).ToString(@"hh\:mm\:ss\.fff", CultureInfo.InvariantCulture);
    }

    private sealed record ComparisonPair(MediaTime SceneTime, MediaTime ReferenceTime, long ReferenceFrameIndex);
}

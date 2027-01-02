using System.ComponentModel;
using System.Globalization;
using System.Reactive.Disposables;
using System.Text.Json;
using System.Text.Json.Nodes;
using Beutl;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Extensions;
using Beutl.AgentToolkit.Reconciliation;
using Beutl.AgentToolkit.Rendering;
using Beutl.AgentToolkit.Sessions;
using Beutl.AgentToolkit.Workspace;
using Beutl.Editor;
using Beutl.Editor.Services;
using Beutl.Extensibility;
using Beutl.Extensions.FFmpeg;
using Beutl.Extensions.FFmpeg.Encoding;
using Beutl.FFmpegIpc;
using Beutl.Graphics.Rendering;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Encoding;
using Beutl.Models;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Beutl.AgentToolkit.Tools;

public sealed record AudioRhythmWindow(
    double StartSeconds,
    double DurationSeconds);

public sealed record AnalyzeAudioRhythmResponse(
    string SchemaVersion,
    int SampleRate,
    AudioRhythmWindow AnalyzedWindow,
    double EstimatedBpm,
    double Confidence,
    IReadOnlyList<double> BeatTimesSeconds,
    IReadOnlyList<double> StrongOnsetTimesSeconds);

[McpServerToolType]
public sealed partial class RenderTools(
    AgentSessionManager sessions,
    DestructiveGuard destructiveGuard,
    StillRenderer stillRenderer,
    StoryboardRenderer storyboardRenderer,
    FrameDifferenceAnalyzer frameDifferenceAnalyzer,
    DecoderRegistry decoders,
    VideoExporter videoExporter,
    RenderJobManager renderJobs,
    IOutputOperationLeaseProvider outputOperations,
    IExportObserver exports,
    IInstalledExtensionPackages? extensionPackages = null,
    IExportPresets? presets = null,
    IExportComputers? computers = null) : ToolBase
{
    private const int MaxStoryboardFrameCount = 48;
    private const int MaxStoryboardSubdivisionLevel = 3;
    private const string StoryboardFrameKindShot = "shot";
    private const string StoryboardFrameKindInbetween = "inbetween";
    private const string RenderScaleDescription =
        "Supersampling render scale. Non-finite values and values <= 0 use 1. The ceil(frame size * renderScale) output extent must not exceed 16384 pixels on either axis, and less than that on a graphics device that attaches less; the rejection names the limit that applied.";
    private const string SampleCountDescription =
        "Number of evenly spaced samples when timeSeconds is omitted. Clamped to 2..8.";
    private const string ConfirmOverwriteDescription =
        "Required when outputPath already exists.";

    private readonly AudioRhythmAnalyzer _audioRhythmAnalyzer = new(decoders);
    private readonly AudioLoudnessAnalyzer _audioLoudnessAnalyzer = new(decoders);
    private readonly SceneCheckAnalyzer _sceneCheckAnalyzer = new(decoders);

    [McpServerTool(Name = "render_still")]
    [Description("Renders a still PNG from the current scene to an absolute output path and returns image dimensions, active elements, and pixel measurements. Its warnings also name each node graph node that failed while the frame drew, such as a GPU pass the device refused, and say once when the render left out objects Beutl could not load, naming the installed package and why when one holds them. Pass returnImageContent:true to append a downscaled image/png content block for multimodal review. Each call with it adds an image to the conversation, and some model providers reject every later request once one message holds many images, as when one script renders many stills with it. To look at several moments, call render_storyboard with returnImageContent:true for one tiled contact sheet, or return at most one or two stills at a time.")]
    public ValueTask<CallToolResult> RenderStill(
        [Description("Absolute output path. Existing files require confirmOverwrite.")]
        string outputPath,
        [Description("Scene time in seconds. Use this exact parameter name; time is not a render_still parameter.")]
        double timeSeconds = 0,
        [Description(RenderScaleDescription)]
        float renderScale = 1,
        [Description(ConfirmOverwriteDescription)]
        bool confirmOverwrite = false,
        [Description("When true, append a downscaled image/png MCP content block with a long edge of about 768 px.")]
        bool returnImageContent = false,
        CancellationToken cancellationToken = default)
    {
        return ExecuteMcpAsync<RenderStillResponse>(async () =>
        {
            using OwnedOutputOperation outputOperation = BeginOutputOperation();
            Scene scene = RequireSceneSnapshot(out Media.FontManager fonts, out UnloadedObjectSceneCapture unloadedObjects);
            renderScale = ValidateRenderScale(scene, renderScale, "render_still");
            string resolvedPath = ToolPaths.ResolveForWrite(outputPath, nameof(outputPath));
            destructiveGuard.EnsureOverwriteAllowed(resolvedPath, confirmOverwrite);
            MediaTime time = MediaTime.FromSeconds(Math.Max(0, timeSeconds));
            RenderStillResponse response = await stillRenderer.RenderAsync(
                scene,
                time,
                resolvedPath,
                renderScale,
                cancellationToken,
                fonts).ConfigureAwait(false);
            IReadOnlyList<string> unloadedWarnings = unloadedObjects.ForTime(time, InstalledPackages());
            if (unloadedWarnings.Count > 0)
            {
                response = response with { Warnings = [.. response.Warnings, .. unloadedWarnings] };
            }

            ImageContentBlock? image = returnImageContent
                ? ImageContentBlock.FromBytes(
                    ImagePreviewEncoder.EncodePngFile(response.OutputPath),
                    "image/png")
                : null;
            return (response, image);
        });
    }

    [McpServerTool(Name = "render_storyboard")]
    [Description("Renders a storyboard contact sheet from explicit sample times, explicit shots, or one auto-derived midpoint per timeline Element. Writes individual still PNGs and the contact sheet into outputDirectory. Its warnings name each node graph node that failed while frames drew, and say once when the render left out objects Beutl could not load, naming the installed package and why when one holds them. Pass timeSeconds for continuous single-shot pieces where Element-boundary shot detection would collapse the arc. Pass subdivisionLevel:1..3 to insert binary in-between frames between adjacent anchors for transition review. For scenes with many Elements this can exceed the MCP client request timeout; pass background:true to run it as a job and poll read_render_job(jobId) instead. Pass returnImageContent:true on a synchronous call to append one downscaled image/png contact-sheet content block.")]
    public ValueTask<CallToolResult> RenderStoryboard(
        [Description("Absolute output directory. Existing files require confirmOverwrite.")]
        string outputDirectory,
        [Description("Optional explicit storyboard shots. When omitted, one midpoint is derived per timeline Element.")]
        StoryboardShotInput[]? shots = null,
        [Description("Optional explicit scene times in seconds. When supplied, this overrides shots and auto shot detection entirely; each value becomes an anchor frame named t:<seconds>. Values must be finite, within the scene duration, non-empty, and stay within the 48-frame cap after subdivision.")]
        double[]? timeSeconds = null,
        [Description("Basename used for generated still PNGs and the contact sheet. Omit for a collision-free default containing the active session id; explicit values preserve exact filenames.")]
        string? basename = null,
        [Description(RenderScaleDescription)]
        float renderScale = 1,
        [Description("Required when generated output paths already exist.")]
        bool confirmOverwrite = false,
        [Description("When true, run the render as a background job and return {status:running, jobId} immediately; poll read_render_job(jobId) for completion. Do not issue apply_edit while a background render is running.")]
        bool background = false,
        [Description("When true on a synchronous call, append a downscaled image/png MCP content block of the storyboard contact sheet. Cannot be combined with background:true because the image is not available until the job completes.")]
        bool returnImageContent = false,
        [Description("Binary subdivision depth for in-between frames between adjacent shots. 0 renders one frame per shot; 1 adds midpoints, 2 adds quarter points, 3 adds eighth points. Values are clamped to 0..3.")]
        int subdivisionLevel = 0,
        CancellationToken cancellationToken = default)
    {
        return ExecuteMcpAsync<RenderStoryboardResult>(async () =>
        {
            using OwnedOutputOperation outputOperation = BeginOutputOperation();
            if (background && returnImageContent)
            {
                throw new ReconcileException(new ToolError(
                    ErrorCode.ValidationRejected,
                    "returnImageContent cannot be combined with background:true; run render_storyboard synchronously when the contact-sheet image block is needed."));
            }

            IEditingSession session = sessions.RequireSession();
            Media.FontManager fonts = session.Fonts;
            Scene scene = CreateSceneSnapshot(session, out UnloadedObjectSceneCapture unloadedObjects);
            renderScale = ValidateRenderScale(scene, renderScale, "render_storyboard");
            int normalizedSubdivisionLevel = NormalizeStoryboardSubdivisionLevel(subdivisionLevel);
            IReadOnlyList<ResolvedStoryboardFrame> resolvedShots = ResolveStoryboardFrames(
                scene,
                shots,
                timeSeconds,
                normalizedSubdivisionLevel);
            ValidateStoryboardFrameCount(
                resolvedShots.Count,
                normalizedSubdivisionLevel,
                timeSeconds is null ? "subdivisionLevel" : "timeSeconds");
            IReadOnlyList<string> unloadedWarnings = unloadedObjects.ForTimes(
                resolvedShots.Select(static shot => shot.Time),
                InstalledPackages());
            string normalizedDirectory = ToolPaths.RequireAbsolute(outputDirectory, nameof(outputDirectory));
            string safeBasename = NormalizeStoryboardBasename(basename ?? $"storyboard-{session.SessionId}");
            StoryboardRenderPlan plan = PlanStoryboardOutputs(
                scene,
                fonts,
                renderScale,
                resolvedShots,
                normalizedDirectory,
                safeBasename,
                confirmOverwrite,
                unloadedWarnings);

            if (background)
            {
                string jobId = outputOperation.Transfer(lease => renderJobs.Enqueue(
                    "storyboard",
                    async (progress, token) =>
                    {
                        await using StoryboardRenderOutcome outcome = await RenderStoryboardFramesAsync(plan, progress, token).ConfigureAwait(false);
                        return JsonSerializer.SerializeToNode(outcome.Response, JsonSerializerOptions.Web)!;
                    },
                    lease));
                return (new RenderStoryboardResult("running", jobId, null), (ImageContentBlock?)null);
            }

            await using StoryboardRenderOutcome outcome = await RenderStoryboardFramesAsync(plan, RenderJobProgressReporter.Ignored, cancellationToken).ConfigureAwait(false);
            ImageContentBlock? image = returnImageContent
                ? ImageContentBlock.FromBytes(
                    storyboardRenderer.RenderStoryboardPreview(outcome.Cells),
                    "image/png")
                : null;
            return (new RenderStoryboardResult("completed", null, outcome.Response), image);
        });
    }

    [McpServerTool(Name = "measure_frame_differences")]
    [Description("Renders selected scene times and returns pixel differences, foreground bounds, and coverage measurements. Returns no pass/fail, quality score, or completion verdict.")]
    public ValueTask<ToolResult<FrameDifferenceResponse>> MeasureFrameDifferences(
        [Description("Optional scene times in seconds. At least two distinct samples are required; omit to sample across the scene.")]
        double[]? timeSeconds = null,
        [Description(SampleCountDescription)]
        int sampleCount = 5,
        [Description(RenderScaleDescription)]
        float renderScale = 1,
        [Description("Sum of a pixel's absolute red, green and blue deltas in sRGB (0-765) above which it counts as changed. This is a measurement parameter, not a quality threshold.")]
        int pixelDeltaThreshold = 48,
        [Description("Threshold on the brightest sRGB color channel (0-255) used to count foreground pixels.")]
        int foregroundLumaThreshold = 24,
        CancellationToken cancellationToken = default)
    {
        return ExecuteAsync(async () =>
        {
            using OwnedOutputOperation outputOperation = BeginOutputOperation();
            Scene scene = RequireSceneSnapshot(out Media.FontManager fonts);
            renderScale = ValidateRenderScale(scene, renderScale, "measure_frame_differences");
            IReadOnlyList<MediaTime> sampleTimes = ResolveFrameSampleTimes(scene, timeSeconds, sampleCount);
            return await frameDifferenceAnalyzer.AnalyzeAsync(
                scene, sampleTimes, renderScale, pixelDeltaThreshold, foregroundLumaThreshold,
                cancellationToken, fonts).ConfigureAwait(false);
        });
    }

    [McpServerTool(Name = "analyze_audio_rhythm")]
    [Description("Decodes an audio/music-bed file through Beutl's audio source path and returns measured BPM, beat times, and strong onset times as measurement data. The beats are one evenly spaced grid for a steady tempo, so for music whose tempo changes, analyze windows with startSeconds and durationSeconds. Reads are unrestricted; nonexistent paths return media_not_found.")]
    public ValueTask<ToolResult<AnalyzeAudioRhythmResponse>> AnalyzeAudioRhythm(
        [Description("Absolute path of a readable audio file.")]
        string path,
        [Description("Optional start time in seconds for the analysis window. Defaults to 0.")]
        double? startSeconds = null,
        [Description("Optional positive duration in seconds for the analysis window. Defaults to the remaining decoded audio.")]
        double? durationSeconds = null,
        [Description("Optional lower BPM constraint. The estimator always stays inside the supported 60-200 BPM range.")]
        double? expectedBpmMin = null,
        [Description("Optional upper BPM constraint. The estimator always stays inside the supported 60-200 BPM range.")]
        double? expectedBpmMax = null,
        CancellationToken cancellationToken = default)
    {
        return ExecuteAsync(async () =>
        {
            AudioRhythmAnalysis analysis = await _audioRhythmAnalyzer.AnalyzeFileAsync(
                ToolPaths.RequireAbsolute(path, nameof(path)),
                startSeconds,
                durationSeconds,
                expectedBpmMin,
                expectedBpmMax,
                cancellationToken).ConfigureAwait(false);

            return new AnalyzeAudioRhythmResponse(
                SchemaVersion.Current,
                analysis.SampleRate,
                new AudioRhythmWindow(analysis.AnalyzedWindow.StartSeconds, analysis.AnalyzedWindow.DurationSeconds),
                analysis.EstimatedBpm,
                analysis.Confidence,
                analysis.BeatTimesSeconds,
                analysis.StrongOnsetTimesSeconds);
        });
    }

    [McpServerTool(Name = "export_video")]
    [Description("Exports the current scene to an absolute output path with the first encoder that writes its file type, or with the one that encoder or preset names; list_export_options lists them, those of installed extensions included. Omitted frame and audio sample rates use the scene settings (30 fps / 44100 Hz without a scene rate). Control size/quality with crf or bitrate. FFmpeg encoder settings can also be passed as videoCodec, pixelFormat, colorPrimaries, colorTransfer, colorMatrix, colorRange, encoderOptions, audioCodec, audioBitrate and containerOptions; unknown names are errors and these settings never fall back to a non-FFmpeg encoder. Pass width and height with frameFit to write another shape than the scene's, startSeconds and durationSeconds to export a part of it, and loudnessLufs to bring the sound to a delivery loudness; none of them changes the scene. In a running editor, computer has another computer of the user make the file, which leaves this one free. The result's encoderSettings reports the encoder settings the file was written with. If AVFoundation is selected, a requested crf is ignored and reported in the successful result warnings. The warnings also name each node graph node that failed while frames drew, and say once when the render left out objects Beutl could not load, naming the installed package and why when one holds them. The result reports the integrated loudness (audioIntegratedLufs) and true peak (audioTruePeakDbtp) of the written file's audio, which lossy encoding can raise above the mix's; measure_audio_loudness gives the mix's before the export and more readings of the file. Pass background:true to run as a job and poll read_render_job(jobId).")]
    public ValueTask<ToolResult<ExportVideoResult>> ExportVideo(
        [Description("Absolute output path. Render outputs use outputPath/outputDirectory; project file tools use path. Existing files require confirmOverwrite.")]
        string outputPath,
        [Description("Frame-rate numerator. Defaults to the scene frame rate, or 30 without a scene rate.")]
        int? frameRateNumerator = null,
        [Description("Frame-rate denominator.")]
        int frameRateDenominator = 1,
        [Description("Audio sample rate. Defaults to the scene sample rate, or 44100 without a scene rate.")]
        int? sampleRate = null,
        [Description(RenderScaleDescription + " Omit for that of the preset, or 1.")]
        float? renderScale = null,
        [Description("Constant Rate Factor for the FFmpeg H.264/x265 encoder (0-51, lower is higher quality/larger file; libx264 default is 23). Mutually exclusive with bitrate. AVFoundation has no CRF control; when it is selected, the successful result contains a warning that crf was ignored. Raise it (e.g. 28-30) to shrink hard-to-compress content such as full-frame grain.")]
        int? crf = null,
        [Description("Target average video bitrate in bits per second (e.g. 4000000). Mutually exclusive with crf; forces ABR by dropping the crf option. AVFoundation treats this as a target; the successful result includes a warning when the estimated video bitrate is below 50% of the request. The estimate subtracts configured audio bitrate when known and otherwise identifies its container-wide audio/muxing approximation.")]
        int? bitrate = null,
        [Description("FFmpeg video encoder name such as libx264, libx265, libsvtav1, or prores_ks. Unknown names are errors.")]
        string? videoCodec = null,
        [Description("FFmpeg pixel format name such as yuv420p or yuv422p10le. Unknown names are errors.")]
        string? pixelFormat = null,
        [Description("FFmpeg color primaries name such as bt709 or bt2020. Names are matched case-insensitively with underscores and hyphens ignored; unknown names are errors.")]
        string? colorPrimaries = null,
        [Description("FFmpeg color transfer characteristic name such as bt709, smpte2084, or arib-std-b67. Names are matched case-insensitively with underscores and hyphens ignored; unknown names are errors.")]
        string? colorTransfer = null,
        [Description("FFmpeg color matrix (colorspace) name such as bt709, bt2020nc, or bt2020c. Names are matched case-insensitively with underscores and hyphens ignored; unknown names are errors.")]
        string? colorMatrix = null,
        [Description("FFmpeg color range name: tv for limited range (also mpeg) or pc for full range (also jpeg). Unknown names are errors.")]
        string? colorRange = null,
        [Description("Extra FFmpeg video encoder options as a name-to-value object, applied on top of the defaults. A value replaces a default option of the same name (case-insensitive), and an empty string removes that option, such as {\"crf\":\"\"}. Cannot give crf here while the crf parameter is also set.")]
        Dictionary<string, string>? encoderOptions = null,
        [Description("FFmpeg audio encoder name such as aac, libopus, or flac. Unknown names are errors.")]
        string? audioCodec = null,
        [Description("Audio bitrate in bits per second. Must be positive.")]
        int? audioBitrate = null,
        [Description("FFmpeg muxer (container) options as a name-to-value object, such as {\"movflags\":\"+faststart\"}. Unknown options are errors.")]
        Dictionary<string, string>? containerOptions = null,
        [Description("Width of the written picture in pixels, an even number given together with height. Omit both for the scene's frame size. The scene keeps its size, so one landscape scene can be written as 1080x1920 or 1080x1080 too.")]
        int? width = null,
        [Description("Height of the written picture in pixels, an even number given together with width.")]
        int? height = null,
        [Description("How the frame fills a width x height of another shape: 'letterbox' (default) shows all of it between black bars, 'crop' fills the picture with the middle of the frame, 'blurred_background' shows all of it over a blurred copy of itself.")]
        string? frameFit = null,
        [Description("Start of the part to export, in seconds from the start of the scene. Omit to begin with the scene. The scene is not changed.")]
        double? startSeconds = null,
        [Description("Length of the part to export in seconds. Omit to export up to the end of the scene.")]
        double? durationSeconds = null,
        [Description("Integrated loudness that the sound is brought to, in LUFS from -40 to -5, such as -14 for online video or -16 for a podcast. The mix is measured first, then gets one gain, and a limiter holds its peaks at peakLimitDbtp. Omit to export the sound as it is mixed.")]
        double? loudnessLufs = null,
        [Description("True peak that the sound stays below while loudnessLufs is set, in dBTP from -9 to 0. Defaults to -1.")]
        double? peakLimitDbtp = null,
        [Description("Name of a preset that the user saved in the export panel, from list_export_options. It gives the encoder, its settings, the fit and the loudness, and the size and the rates where it sets them. Every other parameter that you pass goes before it.")]
        string? preset = null,
        [Description("Name of the encoder, from list_export_options, such as 'FFmpeg' or that of an installed extension. No other one is tried then.")]
        string? encoder = null,
        [Description("Settings of the encoder's own for the picture, as a name-to-value object, such as {\"Codec\":\"HEVC\"}. list_export_options with fileType lists them with their values. Unknown names are errors. FFmpeg has the parameters above.")]
        JsonObject? videoSettings = null,
        [Description("Settings of the encoder's own for the sound, in the same form.")]
        JsonObject? audioSettings = null,
        [Description("Saves the settings that this export used as a preset of this name in the export panel, once the file is written. It takes the place of one with that name.")]
        string? savePresetAs = null,
        [Description("Running editor only: name of another computer of the user, from list_export_options, that makes the file in place of this one. It gets a copy of the scene and the media it lacks, and the file comes back to outputPath. Combine it with background:true, as sending takes a while.")]
        string? computer = null,
        [Description(ConfirmOverwriteDescription)]
        bool confirmOverwrite = false,
        [Description("When true, run the export as a background job and return {status:running, jobId} immediately; poll read_render_job(jobId) for completion. Do not issue apply_edit while a background export is running.")]
        bool background = false,
        CancellationToken cancellationToken = default)
    {
        return ExecuteAsync<ExportVideoResult>(async () =>
        {
            using OwnedOutputOperation outputOperation = BeginOutputOperation();
            Scene scene = RequireSceneSnapshot(out Media.FontManager fonts, out UnloadedObjectSceneCapture unloadedObjects);
            string resolvedPath = ToolPaths.ResolveForWrite(outputPath, nameof(outputPath));
            ExportPreset? usedPreset = preset is null ? null : RequirePreset(preset, nameof(preset));
            string? newPreset = NormalizeName(savePresetAs, nameof(savePresetAs));
            if (newPreset is not null) RequirePresets(nameof(savePresetAs));
            float scale = ValidateRenderScale(scene, renderScale ?? usedPreset?.Supersampling ?? 1, "export_video");
            ExportEncoderSettings? encoderSettings = CreateExportEncoderSettings(
                videoCodec, pixelFormat, colorPrimaries, colorTransfer, colorMatrix, colorRange,
                encoderOptions, audioCodec, audioBitrate, containerOptions, crf);
            ExportOutputOptions outputOptions = CreateExportOutputOptions(width, height, frameFit, loudnessLufs, peakLimitDbtp, usedPreset) with
            {
                Encoder = ChooseEncoder(encoder, usedPreset, encoderSettings, videoSettings is not null || audioSettings is not null, resolvedPath),
                VideoSettings = videoSettings,
                AudioSettings = audioSettings,
                KeepsExistingFiles = !confirmOverwrite,
            };

            // Only preflight-reject when FFmpeg is the sole encoder for this container; a non-FFmpeg
            // encoder (e.g. AVFoundation for macOS .mp4/.mov) can export without the worker. Explicit
            // FFmpeg settings need the worker too, because the other encoders would ignore them.
            bool needsWorker = outputOptions.Encoder is { } only
                ? only is FFmpegHeadlessEncodingExtension
                : videoExporter.RequiresFFmpegWorker(resolvedPath) || encoderSettings is not null;
            if (needsWorker && computer is null
                && !FFmpegWorkerProcess.IsWorkerAvailable(AppContext.BaseDirectory))
            {
                throw new ReconcileException(new ToolError(
                    ErrorCode.CodecUnavailable,
                    "export_video requires the Beutl.FFmpegWorker next to this MCP host, but it was not found under the server directory.",
                    "exportVideo",
                    "Run the stdio MCP host from the installed Beutl app directory, or, in a source checkout, build it with `dotnet build src/Beutl.AgentToolkit.Mcp` and run it from its bin output, where the worker is copied under FFmpegWorker/. A bare `dotnet publish` and runners that skip post-build steps leave the worker out. The in-app MCP endpoint (Tools > AI Agents) can export video too."));
            }

            Rational frameRate = frameRateNumerator is { } numerator
                ? new Rational(numerator, frameRateDenominator)
                : usedPreset?.FrameRate ?? scene.GetFrameRate();
            int resolvedSampleRate = sampleRate ?? usedPreset?.SampleRate ?? scene.GetSampleRate();
            ValidateExportOptions(frameRate, crf, bitrate);
            // Names and values that the encoder does not know are refused here, and not by a job.
            if (outputOptions.Encoder is not null) SetUp(outputOptions.Encoder);

            destructiveGuard.EnsureOverwriteAllowed(resolvedPath, confirmOverwrite);
            if (NormalizeName(computer, nameof(computer)) is { } other)
            {
                if (computers is null)
                {
                    throw ReconcileException.Rejected(
                        "Only a running Beutl reaches the user's other computers.", nameof(computer), "Pass the instanceId of a running Beutl, from list_instances.");
                }

                if (encoderSettings?.PixelFormat is { } format && VideoExporter.FindPixelFormat(format) is null)
                    throw ReconcileException.Rejected($"The pixel format '{format}' cannot be sent to another computer.", nameof(pixelFormat));

                if (scale != MathF.Round(scale) || scale < 1)
                    throw ReconcileException.Rejected("Another computer renders at a whole renderScale only, from 1.", nameof(renderScale));

                // The settings of FFmpeg go with its encoder, also when it cannot run here.
                ControllableEncodingExtension sent = outputOptions.Encoder
                    ?? (encoderSettings is null ? FindFirst(resolvedPath)
                        : videoExporter.Encoders.FindAllForOutput(resolvedPath).OfType<FFmpegHeadlessEncodingExtension>().FirstOrDefault())
                    ?? throw new CodecUnavailableException($"No encoder is registered for '{Path.GetExtension(resolvedPath)}'.");
                EncodingController controller = SetUp(sent);
                IEditingSession session = sessions.RequireSession();
                // Taken before the snapshot is limited to a part, as the other computer gets all of the scene and the part.
                SceneSnapshot.SceneCapture copy = SceneSnapshot.Capture(scene);
                TimeRange? part = LimitToExportedPart(scene, startSeconds, durationSeconds);
                var request = new ComputerExportRequest
                {
                    Computer = other,
                    Scene = copy,
                    SceneId = scene.Id.Value,
                    Range = part,
                    MinAppVersion = session.ReadOnSession(() => (session.Root as Scene)?.FindHierarchicalParent<Project>()?.MinAppVersion) ?? FileFormat.Floor,
                    Fonts = fonts,
                    OutputPath = resolvedPath,
                    Encoder = sent,
                    Video = EncoderSettingsJson.Serialize(controller.VideoSettings),
                    Audio = EncoderSettingsJson.Serialize(controller.AudioSettings),
                    Fit = outputOptions.Fit,
                    Supersampling = (int)scale,
                    Loudness = outputOptions.Loudness,
                    KeepsExistingFiles = outputOptions.KeepsExistingFiles,
                };
                outputOperation.Dispose();
                return await ExportOnComputerAsync(
                    request, (file, token) => SavePreset(WarnOfOptions(videoExporter.DescribeReceived(scene, file, sent, controller, token)), sent),
                    background, cancellationToken)
                    .ConfigureAwait(false);
            }

            LimitToExportedPart(scene, startSeconds, durationSeconds);
            IReadOnlyList<string> unloadedWarnings = unloadedObjects.ForWindow(ExportRange.From(scene), InstalledPackages());

            // Shown from here on, when nothing about the request can be rejected any more, until its output operation ends.
            // A job cancelled while it is queued never runs, so the work itself could not end it.
            IObservedExport shown = exports.Begin(scene, resolvedPath);
            outputOperation.Attach(shown);
            bool published = false;

            async Task<ExportVideoResponse> RunExportAsync(RenderJobProgressReporter progress, CancellationToken token)
            {
                shown.Start();
                // Re-verify at write time: background jobs are serialized, so a preceding job may
                // have created this file after the pre-flight overwrite check passed.
                destructiveGuard.EnsureOverwriteAllowed(resolvedPath, confirmOverwrite);
                ExportVideoResponse exported = await videoExporter.ExportAsync(
                    scene,
                    resolvedPath,
                    frameRate,
                    resolvedSampleRate,
                    scale,
                    token,
                    fonts,
                    crf,
                    bitrate,
                    encoderSettings,
                    (done, total) =>
                    {
                        Volatile.Write(ref published, done >= total);
                        progress.Report(
                            (int)Math.Min(done, int.MaxValue), (int)Math.Min(total, int.MaxValue),
                            done < total ? "encoding" : "finishing");
                        shown.Report(done, total);
                    },
                    outputOptions).ConfigureAwait(false);
                if (unloadedWarnings.Count > 0)
                {
                    exported = exported with { Warnings = [.. exported.Warnings, .. unloadedWarnings] };
                }

                shown.Complete();
                return SavePreset(exported, outputOptions.Encoder ?? videoExporter.Encoders.Encoders.First(used => EncoderRegistration.GetName(used) == exported.Encoder));
            }

            EncodingController SetUp(ControllableEncodingExtension encoder)
            {
                EncodingController controller = encoder.CreateController(resolvedPath);
                VideoExporter.ConfigureController(controller, scene, frameRate, resolvedSampleRate, crf, bitrate, encoderSettings, outputOptions);
                return controller;
            }

            // It does not say which names it did not know.
            ExportVideoResponse WarnOfOptions(ExportVideoResponse exported) => encoderOptions is { Count: > 0 } || containerOptions is { Count: > 0 }
                ? exported with { Warnings = [.. exported.Warnings, "The other computer leaves out encoderOptions and containerOptions that its FFmpeg does not know, without an error."] }
                : exported;

            // The export is done, so a preset that cannot be saved is only told of.
            ExportVideoResponse SavePreset(ExportVideoResponse exported, ControllableEncodingExtension encoder)
            {
                if (newPreset is null) return exported;

                try
                {
                    presets!.Save(CreatePreset(newPreset, scene, encoder, SetUp(encoder), outputOptions, scale));
                    List<string> lost = [];
                    if (encoderSettings?.PixelFormat is { } format && VideoExporter.FindPixelFormat(format) is null) lost.Add($"pixelFormat '{format}'");
                    if (!IsPresetScale(scale)) lost.Add(FormattableString.Invariant($"renderScale {scale}"));
                    return exported with
                    {
                        SavedPreset = newPreset,
                        Warnings = lost.Count == 0 ? exported.Warnings
                            : [.. exported.Warnings, $"The preset '{newPreset}' does not keep {string.Join(" and ", lost)}, to be passed with it."],
                    };
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    return exported with { Warnings = [.. exported.Warnings, $"The preset '{newPreset}' could not be saved: {ex.Message}"] };
                }
            }

            if (background)
            {
                string jobId = outputOperation.Transfer(lease => renderJobs.Enqueue(
                    "export",
                    async (progress, token) =>
                    {
                        try
                        {
                            return JsonSerializer.SerializeToNode(
                                await RunExportAsync(progress, token).ConfigureAwait(false),
                                JsonSerializerOptions.Web)!;
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
                        {
                            // The agent may have ended its turn without waiting for the job.
                            shown.Fail(ex);
                            throw;
                        }
                    },
                    lease));
                // Once its file is in place the export is done, and only its audio is still measured.
                shown.StopRequested.Register(() =>
                {
                    if (!Volatile.Read(ref published))
                        renderJobs.Cancel(jobId, StoppedByUser(resolvedPath));
                });
                return new ExportVideoResult("running", jobId, null);
            }

            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, shown.StopRequested);
            try
            {
                ExportVideoResponse response = await RunExportAsync(RenderJobProgressReporter.Ignored, cancellation.Token).ConfigureAwait(false);
                return new ExportVideoResult("completed", null, response);
            }
            catch (OperationCanceledException) when (shown.StopRequested.IsCancellationRequested)
            {
                throw StoppedByUser(resolvedPath);
            }
        });
    }

    // Says who stopped it: an agent that took the cancellation for a failure would start the export again.
    private static ReconcileException StoppedByUser(string outputPath)
        => new(new ToolError(
            ErrorCode.StoppedByUser,
            "The user stopped this export in Beutl.",
            outputPath,
            "Do not start it again unless the user asks for it."));

    private IReadOnlyList<InstalledExtensionPackage> InstalledPackages()
        => extensionPackages?.Packages ?? [];

    [McpServerTool(Name = "read_render_job")]
    [Description("Reports the status of a background render/export job started with background:true on render_storyboard or export_video. Poll until state is 'completed' (result holds the render_storyboard/export_video payload), 'failed' (error explains why), or 'cancelled' (error is stopped_by_user when the user stopped it in Beutl). While it runs, progress carries {completed, total, ratio, stage} — shots rendered for a storyboard, frames encoded for an export, or milliseconds of audio when its format holds no video — so a slow job can be told apart from a hung one without watching the output file grow. stage is 'queued' while another job holds the single render slot, and 'finishing' once an export's file is in place and its audio is being measured.")]
    public ToolResult<RenderJobSnapshot> ReadRenderJob(
        [Description("Job id returned by a background render_storyboard/export_video call.")]
        string jobId)
    {
        return Execute(() => RequireRenderJob(jobId));
    }

    [McpServerTool(Name = "cancel_render_job")]
    [Description("Requests cancellation of a running background render/export job. Returns the job snapshot; a still-running job transitions to 'cancelled' once it observes the request.")]
    public ToolResult<RenderJobSnapshot> CancelRenderJob(
        [Description("Job id to cancel.")]
        string jobId)
    {
        return Execute(() =>
        {
            renderJobs.Cancel(jobId);
            return RequireRenderJob(jobId);
        });
    }

    private RenderJobSnapshot RequireRenderJob(string jobId)
    {
        return renderJobs.Get(jobId)
               ?? throw new ReconcileException(new ToolError(
                   ErrorCode.StaleHandle,
                   $"No render job with id '{jobId}' exists.",
                   jobId));
    }

    private static ExportEncoderSettings? CreateExportEncoderSettings(
        string? videoCodec,
        string? pixelFormat,
        string? colorPrimaries,
        string? colorTransfer,
        string? colorMatrix,
        string? colorRange,
        Dictionary<string, string>? encoderOptions,
        string? audioCodec,
        int? audioBitrate,
        Dictionary<string, string>? containerOptions,
        int? crf)
    {
        if (crf.HasValue
            && encoderOptions is not null
            && encoderOptions.Keys.Any(key => string.Equals(key, "crf", StringComparison.OrdinalIgnoreCase)))
        {
            throw new ReconcileException(new ToolError(
                ErrorCode.ValidationRejected,
                "Give crf either as the crf parameter or in encoderOptions, not both.",
                "crf"));
        }

        if (audioBitrate is int audioBitrateValue && audioBitrateValue <= 0)
        {
            throw new ReconcileException(new ToolError(
                ErrorCode.ValidationRejected,
                "audioBitrate must be positive.",
                "audioBitrate"));
        }

        videoCodec = NormalizeName(videoCodec, "videoCodec");
        pixelFormat = NormalizeName(pixelFormat, "pixelFormat");
        audioCodec = NormalizeName(audioCodec, "audioCodec");
        FFColorPrimaries? primaries = ParseColorName<FFColorPrimaries>(
            colorPrimaries, "colorPrimaries", ExportColorNames.TryParsePrimaries, ExportColorNames.AcceptedPrimaries);
        FFColorTransfer? transfer = ParseColorName<FFColorTransfer>(
            colorTransfer, "colorTransfer", ExportColorNames.TryParseTransfer, ExportColorNames.AcceptedTransfers);
        FFColorSpace? matrix = ParseColorName<FFColorSpace>(
            colorMatrix, "colorMatrix", ExportColorNames.TryParseSpace, ExportColorNames.AcceptedSpaces);
        FFColorRange? range = ParseColorName<FFColorRange>(
            colorRange, "colorRange", ExportColorNames.TryParseRange, ExportColorNames.AcceptedRanges);

        bool hasAny = videoCodec is not null
            || pixelFormat is not null
            || colorPrimaries is not null
            || colorTransfer is not null
            || colorMatrix is not null
            || colorRange is not null
            || encoderOptions is not null
            || audioCodec is not null
            || audioBitrate is not null
            || containerOptions is not null;
        if (!hasAny)
        {
            return null;
        }

        return new ExportEncoderSettings
        {
            VideoCodec = videoCodec,
            PixelFormat = pixelFormat,
            ColorPrimaries = primaries,
            ColorTransfer = transfer,
            ColorMatrix = matrix,
            ColorRange = range,
            EncoderOptions = encoderOptions,
            AudioCodec = audioCodec,
            AudioBitrate = audioBitrate,
            ContainerOptions = containerOptions,
        };
    }

    private static string? NormalizeName(string? value, string parameterName)
    {
        if (value is null) return null;
        string trimmed = value.Trim();
        if (trimmed.Length == 0)
        {
            throw new ReconcileException(new ToolError(
                ErrorCode.ValidationRejected,
                $"{parameterName} must not be blank.",
                parameterName));
        }

        return trimmed;
    }

    private delegate bool ColorNameParser<T>(string? name, out T value) where T : struct, Enum;

    private static T? ParseColorName<T>(
        string? value, string parameterName, ColorNameParser<T> parser, string acceptedNames)
        where T : struct, Enum
    {
        if (value is null) return null;
        if (!parser(value, out T parsed))
        {
            throw new ReconcileException(new ToolError(
                ErrorCode.ValidationRejected,
                $"Unknown {parameterName} '{value}'. Accepted names: {acceptedNames}.",
                parameterName));
        }

        return parsed;
    }

    private static void ValidateExportOptions(Rational frameRate, int? crf, int? bitrate)
    {
        if (frameRate.Numerator <= 0 || frameRate.Denominator <= 0)
        {
            throw new ReconcileException(new ToolError(
                ErrorCode.ValidationRejected,
                "Frame-rate numerator and denominator must be positive."));
        }

        if (crf is int crfValue && (crfValue < 0 || crfValue > 51))
        {
            throw new ReconcileException(new ToolError(
                ErrorCode.ValidationRejected,
                "crf must be between 0 and 51."));
        }

        if (bitrate is int bitrateValue && bitrateValue <= 0)
        {
            throw new ReconcileException(new ToolError(
                ErrorCode.ValidationRejected,
                "bitrate must be positive."));
        }

        if (crf.HasValue && bitrate.HasValue)
        {
            throw new ReconcileException(new ToolError(
                ErrorCode.ValidationRejected,
                "Provide either crf or bitrate, not both."));
        }
    }

    private static IReadOnlyList<MediaTime>? NormalizeFrameSampleTimesOrNull(double[]? timeSeconds)
    {
        if (timeSeconds is not { Length: > 0 })
        {
            return null;
        }

        return timeSeconds
            .Where(double.IsFinite)
            .Select(seconds => MediaTime.FromSeconds(Math.Max(0, seconds)))
            .Distinct()
            .OrderBy(time => time)
            .ToArray();
    }

    internal static IReadOnlyList<MediaTime> ResolveFrameSampleTimes(Scene scene, double[]? timeSeconds, int sampleCount)
    {
        IReadOnlyList<MediaTime>? explicitTimes = NormalizeFrameSampleTimesOrNull(timeSeconds);
        if (explicitTimes is not null && explicitTimes.Count < 2)
        {
            // A caller-supplied list that collapses to fewer than two distinct finite times must be
            // rejected, not silently replaced with auto-generated samples the caller never asked for.
            throw new ReconcileException(new ToolError(
                ErrorCode.ValidationRejected,
                "timeSeconds must contain at least two distinct finite sample times.",
                "timeSeconds",
                "Provide two or more distinct sample times, or omit timeSeconds to use auto-generated samples."));
        }

        if (explicitTimes is { Count: >= 2 })
        {
            MediaTime duration = GetEffectiveSceneDuration(scene);
            // TimeRange.Contains excludes the end, so clamp to the last renderable flick rather than the
            // exclusive Duration, which would sample a blank frame with no active elements.
            MediaTime lastRenderable = duration - new MediaTime(1);
            MediaTime[] clamped = explicitTimes
                .Select(time => time > lastRenderable ? lastRenderable : time)
                .Distinct()
                .OrderBy(time => time)
                .ToArray();

            // Multiple out-of-range times can all clamp to the last flick and collapse to one sample,
            // which FrameDifferenceAnalyzer would reject with an unmapped ArgumentException; surface a
            // typed validation error instead of leaking it.
            if (clamped.Length < 2)
            {
                throw new ReconcileException(new ToolError(
                    ErrorCode.ValidationRejected,
                    "timeSeconds must contain at least two distinct times within the scene duration.",
                    "timeSeconds",
                    $"Provide two or more sample times inside [0, {duration.ToSeconds():0.###}] seconds."));
            }

            return clamped;
        }

        int count = Math.Clamp(sampleCount, 2, 8);
        double durationSeconds = GetEffectiveSceneDuration(scene).ToSeconds();
        return Enumerable
            .Range(0, count)
            .Select(index => MediaTime.FromSeconds(durationSeconds * (index + 0.5) / count))
            .ToArray();
    }

    private static MediaTime GetEffectiveSceneDuration(Scene scene)
        => scene.Duration.Value > MediaTime.Zero ? scene.Duration.Value : MediaTime.FromSeconds(1);

    private OwnedOutputOperation BeginOutputOperation()
    {
        IDisposable lease = outputOperations.TryBeginOutputOperation()
                            ?? throw new OutputOperationBusyException();
        return new OwnedOutputOperation(lease);
    }

    private sealed class OwnedOutputOperation(IDisposable lease) : IDisposable
    {
        private IDisposable? _lease = lease;

        // Whoever owns the lease at the end disposes attached right before it.
        public void Attach(IDisposable attached)
        {
            IDisposable current = _lease
                                  ?? throw new InvalidOperationException("The output operation lease was already transferred.");
            _lease = Disposable.Create(() =>
            {
                try
                {
                    attached.Dispose();
                }
                finally
                {
                    current.Dispose();
                }
            });
        }

        public T Transfer<T>(Func<IDisposable, T> transfer)
        {
            ArgumentNullException.ThrowIfNull(transfer);
            IDisposable current = _lease
                                  ?? throw new InvalidOperationException("The output operation lease was already transferred.");
            T result = transfer(current);
            _lease = null;
            return result;
        }

        public void Dispose()
        {
            Interlocked.Exchange(ref _lease, null)?.Dispose();
        }
    }

    internal static float ValidateRenderScale(Scene scene, float renderScale, string toolName)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentException.ThrowIfNullOrWhiteSpace(toolName);

        float normalizedScale = float.IsFinite(renderScale) && renderScale > 0f ? renderScale : 1f;
        PixelSize frameSize = scene.FrameSize.Value;

        // Validate against the allocator reached by StillRenderer or VideoExporter, not the engine ceiling.
        int maxDimension = BufferDimensionBudget.Resolve(BufferBudgetScope.Prediction).MaxDimension;
        double requestedWidth = GetRootDeviceExtent(frameSize.Width, normalizedScale);
        double requestedHeight = GetRootDeviceExtent(frameSize.Height, normalizedScale);
        if (requestedWidth <= maxDimension && requestedHeight <= maxDimension)
        {
            return normalizedScale;
        }

        // The hint is in thousandths strictly below the exact limit, so it is up to 0.001 lower and a retry with it
        // passes despite float rounding. A frame side over 1000 times the limit leaves no such scale.
        long maximumScaleThousandths = (1000L * maxDimension - 1) / Math.Max(frameSize.Width, frameSize.Height);
        string maximumScaleText = (maximumScaleThousandths / 1000.0).ToString("0.###", CultureInfo.InvariantCulture);
        string requestedExtent = $"{FormatDeviceExtent(requestedWidth)}x{FormatDeviceExtent(requestedHeight)}";
        throw new ReconcileException(new ToolError(
            ErrorCode.ValidationRejected,
            $"{toolName} renderScale {normalizedScale.ToString("G9", CultureInfo.InvariantCulture)} requests an output extent of {requestedExtent} pixels. "
            + $"Each output axis is limited to {maxDimension} pixels; "
            + (maximumScaleThousandths > 0
                ? $"the maximum usable renderScale for frame {frameSize.Width}x{frameSize.Height} is {maximumScaleText}."
                : $"frame {frameSize.Width}x{frameSize.Height} needs a renderScale below 0.001."),
            "renderScale",
            maximumScaleThousandths > 0
                ? $"Use renderScale <= {maximumScaleText} for this frame size."
                : "Use a renderScale below 0.001 for this frame size."));
    }

    private static float GetRootDeviceExtent(int logicalExtent, float renderScale)
    {
        return MathF.Ceiling(logicalExtent * renderScale);
    }

    private static string FormatDeviceExtent(double extent)
    {
        return extent >= long.MinValue && extent <= long.MaxValue
            ? ((long)extent).ToString(CultureInfo.InvariantCulture)
            : extent.ToString("G17", CultureInfo.InvariantCulture);
    }
}

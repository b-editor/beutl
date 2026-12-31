using System.Globalization;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using Beutl.AgentToolkit.NodeGraphs;
using Beutl.Collections;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Extensibility;
using Beutl.Extensions.AVFoundation.Encoding;
using Beutl.Extensions.FFmpeg;
using Beutl.Extensions.FFmpeg.Encoding;
using Beutl.FFmpegIpc;
using Beutl.Graphics;
using Beutl.Graphics.Rendering;
using Beutl.IO;
using Beutl.Logging;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Encoding;
using Beutl.Models;
using Beutl.NodeGraph;
using Beutl.ProjectSystem;
using Microsoft.Extensions.Logging;

namespace Beutl.AgentToolkit.Rendering;

public sealed class VideoExporter(EncoderRegistration encoders, DecoderRegistry decoders)
{
    private static readonly ILogger s_logger = Log.CreateLogger<VideoExporter>();
    private readonly AudioLoudnessAnalyzer _loudnessAnalyzer = new(decoders);

    internal EncoderRegistration Encoders => encoders;

    // True only when FFmpeg is the sole encoder for this container, so a missing worker leaves no
    // fallback. AVFoundation (macOS .mp4/.mov) makes this false and the export must not preflight-reject.
    public bool RequiresFFmpegWorker(string outputPath)
    {
        IReadOnlyList<ControllableEncodingExtension> candidates = encoders.FindAllForOutput(outputPath);
        return candidates.Count > 0 && candidates.All(encoder => encoder is FFmpegHeadlessEncodingExtension);
    }

    public async ValueTask<ExportVideoResponse> ExportAsync(
        Scene scene,
        string outputPath,
        Rational frameRate,
        int sampleRate,
        float renderScale,
        CancellationToken cancellationToken,
        FontManager fonts,
        int? crf = null,
        int? bitrate = null,
        ExportEncoderSettings? settings = null,
        // Called with (done, total) in frames or, for a format without video, in milliseconds of audio. Done reaches total
        // once the file is in place.
        Action<long, long>? onProgress = null,
        ExportOutputOptions? output = null)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);

        IReadOnlyList<ControllableEncodingExtension> candidates = output?.Encoder is { } chosen ? [chosen] : encoders.FindAllForOutput(outputPath);
        if (candidates.Count == 0)
        {
            throw new CodecUnavailableException(
                $"No encoder is registered for '{Path.GetExtension(outputPath)}'.");
        }

        bool hasEncoderSettings = settings?.HasAnySettings == true;
        if (hasEncoderSettings)
        {
            // The other encoders cannot apply FFmpeg settings, so a settings request must not fall through to them.
            candidates = [.. candidates.Where(candidate => candidate is FFmpegHeadlessEncodingExtension)];
            if (candidates.Count == 0)
            {
                throw new CodecUnavailableException(
                    $"The FFmpeg encoder is not available for '{Path.GetExtension(outputPath)}'.");
            }

            if (!FFmpegWorkerProcess.IsWorkerAvailable(AppContext.BaseDirectory))
            {
                throw new CodecUnavailableException("The FFmpeg worker is not available.");
            }
        }

        string? directory = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        float normalizedScale = float.IsFinite(renderScale) && renderScale > 0f ? renderScale : 1f;
        int normalizedSampleRate = sampleRate > 0 ? sampleRate : 44100;
        // What the providers render, which every figure below follows.
        TimeRange range = ExportRange.From(scene);

        async Task<ExportVideoResponse> EncodeWithAsync(ControllableEncodingExtension encoder)
        {
            List<string> warnings = [];
            int requestedAudioBitrate = 0;
            long totalProgress = 0;
            ExportedEncoderSettings? exportedSettings = null;
            var graphWarnings = new RenderWarningSet();
            // The snapshot is not edited while it exports, so it is walked for its graphs and its HTML clips once.
            IReadOnlyList<(EngineObject Owner, GraphModel Root)>? graphRoots = null;
            IReadOnlyList<HtmlClip>? htmlClips = null;
            var job = new ExportJob(scene, fonts, decoders)
            {
                FrameRate = frameRate,
                SampleRate = normalizedSampleRate,
                RenderScale = normalizedScale,
                FrameFit = output?.Fit ?? FrameFitMode.Letterbox,
                Loudness = output?.Loudness,
                KeepsExistingFiles = output?.KeepsExistingFiles == true,
                PrepareAsync = async (controller, token) =>
                {
                    warnings = ConfigureController(
                        controller, scene, frameRate, normalizedSampleRate, crf, bitrate, settings, output);
                    requestedAudioBitrate = controller.AudioSettings.Bitrate.Value;
                    // The first frame is rendered after this returns, and only a clip that it draws may report why it failed.
                    HtmlClipDiagnostics.ForgetRenderReports(scene);
                    // Like the editor's output panel, write only what the format holds: an audio-only file
                    // (.mp3, .wav) neither renders frames nor needs the video sources.
                    if (controller.IsVideoEnabled)
                    {
                        // Scene3DRenderNode silently renders nothing without a 3D-capable context, so exporting
                        // would succeed with the 3D layers missing; fail up front like render_still does.
                        await StillRenderer.ThrowIfGpuContextUnavailableAsync(scene, null, token).ConfigureAwait(false);
                    }

                    await ThrowIfExportSourcesMissingAsync(
                        scene, range, frameRate, controller.IsVideoEnabled, controller.IsAudioEnabled, token).ConfigureAwait(false);
                },
                OnFrameRendered = renderedScene =>
                {
                    graphRoots ??= NodeGraphDiagnostics.ListGraphRoots(renderedScene);
                    htmlClips ??= HtmlClipDiagnostics.ListClips(renderedScene);
                    IReadOnlyList<string> failures =
                        [.. NodeGraphDiagnostics.CollectRenderFailures(graphRoots), .. HtmlClipDiagnostics.CollectRenderReports(htmlClips)];
                    graphWarnings.AddRange(failures);
                },
                ObserveProgress = (providers, controller) =>
                {
                    bool videoEnabled = controller.IsVideoEnabled;
                    totalProgress = videoEnabled ? providers.FrameProvider.FrameCount : ToMilliseconds(range.Duration);
                    if (onProgress is null)
                    {
                        return Disposable.Empty;
                    }

                    long total = totalProgress;
                    // Both signals come before the encoder gets what they name, so not even the last one is the end.
                    IObservable<long> progress = videoEnabled
                        ? providers.FrameProgress.Select(time => time.ToFrame(frameRate, MidpointRounding.AwayFromZero))
                        : providers.SampleProgress.Select(ToMilliseconds);
                    return progress.Subscribe(done => onProgress(Math.Max(0, Math.Min(done, total - 1)), total));
                },
                AfterEncode = (controller, stagedPath) =>
                {
                    if (controller is FFmpegEncodingControllerProxy ffmpeg)
                        warnings.AddRange(ffmpeg.Warnings);

                    if (controller.AudioSettings.Bitrate.Value > requestedAudioBitrate && requestedAudioBitrate > 0)
                        warnings.Add($"The audio encoder raised the bitrate from {requestedAudioBitrate} to {controller.AudioSettings.Bitrate.Value} bit/s for {controller.AudioSettings.Channels.Value} channels.");
                    if (encoder is AVFEncodingExtension
                        && bitrate is int requestedBitrate
                        && CreateAvFoundationBitrateWarning(
                            stagedPath,
                            range.Duration,
                            requestedBitrate,
                            controller.AudioSettings.Bitrate.Value > 0
                                ? controller.AudioSettings.Bitrate.Value
                                : null) is { } bitrateWarning)
                    {
                        warnings.Add(bitrateWarning);
                    }

                    warnings.AddRange(graphWarnings.ToList());

                    if (HtmlClipDiagnostics.TakeInstallNote(decoders) is { } installNote)
                    {
                        warnings.Add(installNote);
                    }
                },
            };

            ExportJobResult result = await job.RunAsync(encoder, outputPath, cancellationToken).ConfigureAwait(false);
            if (result.Controller is FFmpegEncodingControllerProxy ffmpeg)
            {
                exportedSettings = CreateExportedEncoderSettings(ffmpeg);
            }

            onProgress?.Invoke(totalProgress, totalProgress);
            AddIgnoredOptionWarnings(warnings, output, result);
            PixelSize? written = result.VideoEnabled ? result.Controller.VideoSettings.DestinationSize.Value : null;
            string file = result.PublishedFiles is [{ } first, ..] ? first : outputPath;
            AudioLoudnessReadings? audio = result.AudioEnabled && result.SampleCount > 0
                ? MeasureExportedAudio(file, warnings, cancellationToken)
                : null;
            return new ExportVideoResponse(
                file,
                result.FrameCount,
                result.SampleCount,
                range.Duration.ToTimeSpan().ToString("c"),
                EncoderRegistration.GetName(encoder),
                warnings)
            {
                FileCount = result.PublishedFiles.Count is > 1 and var count ? count : null,
                Width = written?.Width,
                Height = written?.Height,
                AudioChannels = result.Controller.AudioSettings.Channels.Value,
                AudioIntegratedLufs = audio?.IntegratedLufs,
                AudioTruePeakDbtp = audio?.TruePeakDbtp,
                EncoderSettings = exportedSettings,
            };
        }

        // FFmpeg registers first, but its native libraries or out-of-process worker may be absent; fall
        // through to the next encoder that supports this container (e.g. AVFoundation on macOS) before giving up.
        bool workerAvailable = FFmpegWorkerProcess.IsWorkerAvailable(AppContext.BaseDirectory);
        CodecUnavailableException? ffmpegFailure = null;
        for (int i = 0; i < candidates.Count; i++)
        {
            // A missing worker fails during process start (not FFmpegLibrariesNotFoundException), so skip
            // the FFmpeg encoder up front when the worker is absent and another encoder can take over.
            if (!hasEncoderSettings
                && candidates[i] is FFmpegHeadlessEncodingExtension
                && !workerAvailable
                && candidates.Count > 1)
            {
                continue;
            }

            try
            {
                return await EncodeWithAsync(candidates[i]).ConfigureAwait(false);
            }
            catch (FFmpegLibrariesNotFoundException ex)
            {
                ffmpegFailure = new CodecUnavailableException("FFmpeg libraries are not available.", ex);
            }
            catch (FFmpegWorkerException ex)
            {
                ffmpegFailure = new CodecUnavailableException(ex.Message, ex);
            }
        }

        throw ffmpegFailure ?? new CodecUnavailableException("FFmpeg libraries are not available.");
    }

    // What there is to say of a file that another computer has made for this one.
    internal ExportVideoResponse DescribeReceived(
        Scene scene, string file, ControllableEncodingExtension encoder, EncodingController controller, CancellationToken cancellationToken)
    {
        TimeRange range = ExportRange.From(scene);
        PixelSize? size = controller.IsVideoEnabled ? controller.VideoSettings.DestinationSize.Value : null;
        List<string> warnings = [];
        AudioLoudnessReadings? audio = controller.IsAudioEnabled ? MeasureExportedAudio(file, warnings, cancellationToken) : null;
        return new ExportVideoResponse(
            file,
            controller.IsVideoEnabled ? ExportRange.FrameCount(scene, range, controller.VideoSettings.FrameRate.Value) : 0,
            controller.IsAudioEnabled ? FrameProviderImpl.ToFrameCount(range.Duration, new Rational(controller.AudioSettings.SampleRate.Value)) : 0,
            range.Duration.ToTimeSpan().ToString("c"),
            EncoderRegistration.GetName(encoder),
            warnings)
        {
            Width = size?.Width,
            Height = size?.Height,
            AudioChannels = controller.AudioSettings.Channels.Value,
            AudioIntegratedLufs = audio?.IntegratedLufs,
            AudioTruePeakDbtp = audio?.TruePeakDbtp,
        };
    }

    // What was asked for and did not come out as asked.
    private static void AddIgnoredOptionWarnings(List<string> warnings, ExportOutputOptions? output, ExportJobResult result)
    {
        if (output is null)
            return;

        if (output.Size is not null && !result.VideoEnabled)
            warnings.Add("width, height and frameFit were ignored: this format holds no video.");

        if (output.Loudness is not { } target)
            return;

        if (!result.AudioEnabled)
        {
            warnings.Add("loudnessLufs was ignored: this format holds no audio.");
        }
        else if (result.Loudness is not { } reached)
        {
            warnings.Add("loudnessLufs was ignored: the mix is silent, or heard for less than 0.4 seconds.");
        }
        else if (Math.Abs(reached - target.Lufs) >= 0.5)
        {
            warnings.Add(string.Create(
                CultureInfo.InvariantCulture,
                $"The mix cannot be brought to {target.Lufs:0.#} LUFS with peaks held at {target.PeakLimitDb:0.#} dBTP; it was brought to about {reached:0.#} LUFS."));
        }
    }

    private static long ToMilliseconds(MediaTime time) => (long)time.ToTimeSpan().TotalMilliseconds;

    internal static List<string> ConfigureController(
        EncodingController controller,
        Scene scene,
        Rational frameRate,
        int sampleRate,
        int? crf,
        int? bitrate,
        ExportEncoderSettings? settings = null,
        ExportOutputOptions? output = null)
    {
        controller.VideoSettings.SourceSize.Value = scene.FrameSize.Value;
        controller.AudioSettings.SetChannels(scene.GetChannelLayout().ChannelCount);
        output?.Preset?.ApplyTo(controller);
        // The size and the rates are worked out with the preset already.
        controller.VideoSettings.DestinationSize.Value = output?.Size ?? scene.FrameSize.Value;
        controller.VideoSettings.FrameRate.Value = frameRate;
        controller.AudioSettings.SampleRate.Value = sampleRate;
        if (output?.VideoSettings is { } video) EncoderSettingValues.Apply(controller.VideoSettings, video, "videoSettings");
        if (output?.AudioSettings is { } audio) EncoderSettingValues.Apply(controller.AudioSettings, audio, "audioSettings");
        if (settings is not null)
        {
            ApplyEncoderSettings(controller, settings);
        }

        var warnings = new List<string>(ApplyQualitySettings(controller.VideoSettings, crf, bitrate));
        if (settings is not null && crf.HasValue && controller is FFmpegEncodingControllerProxy proxy)
        {
            proxy.ExplicitVideoOptions = [.. proxy.ExplicitVideoOptions, "crf"];
        }

        return warnings;
    }

    internal static void ApplyEncoderSettings(EncodingController controller, ExportEncoderSettings settings)
    {
        if (controller.VideoSettings is FFmpegVideoEncoderSettings video)
        {
            if (settings.VideoCodec is { } videoCodec)
            {
                video.Codec.Value = new CodecRecord(videoCodec, videoCodec);
            }

            if (settings.ColorPrimaries is { } primaries)
            {
                video.ColorPrimaries.Value = primaries;
            }

            if (settings.ColorTransfer is { } transfer)
            {
                video.ColorTrc.Value = transfer;
            }

            if (settings.ColorMatrix is { } matrix)
            {
                video.ColorSpace.Value = matrix;
            }

            if (settings.ColorRange is { } range)
            {
                video.ColorRange.Value = range;
            }

            ApplyOptionOverrides(video.Options.Value, settings.EncoderOptions);
            ApplyOptionOverrides(video.ContainerOptions.Value, settings.ContainerOptions);
        }

        if (controller.AudioSettings is FFmpegAudioEncoderSettings audio)
        {
            if (settings.AudioCodec is { } audioCodec)
            {
                audio.Codec.Value = new CodecRecord(audioCodec, audioCodec);
                // The default sample format suits the default AAC encoder; let the worker pick one the chosen encoder
                // takes, as libopus takes no planar float.
                audio.Format.Value = FFmpegAudioEncoderSettings.AudioFormat.Default;
            }

            if (settings.AudioBitrate is { } audioBitrate)
            {
                audio.Bitrate.Value = audioBitrate;
            }
        }

        if (controller is FFmpegEncodingControllerProxy proxy)
        {
            if (settings.PixelFormat is { } pixelFormat)
            {
                proxy.PixelFormatName = pixelFormat;
                // The settings, which a preset keeps and another computer gets, have the number.
                proxy.VideoSettings.Format.Value = FindPixelFormat(pixelFormat) ?? proxy.VideoSettings.Format.Value;
            }

            proxy.RejectUnknownOptions = settings.HasAnySettings;
            proxy.ExplicitVideoOptions = settings.EncoderOptions is { } named
                ? [.. named.Where(option => !string.IsNullOrEmpty(option.Value)).Select(option => option.Key)]
                : [];
        }
    }

    // The number of the pixel formats that Beutl knows by theirs. FFmpeg finds every other one by its name.
    internal static int? FindPixelFormat(string name) => name.ToLowerInvariant() switch
    {
        "yuv420p" => FFPixelFormat.YUV420P,
        "yuv420p10le" => FFPixelFormat.YUV420P10LE,
        "yuva444p10le" => FFPixelFormat.YUVA444P10LE,
        _ => null,
    };

    internal static ExportedEncoderSettings CreateExportedEncoderSettings(FFmpegEncodingControllerProxy proxy)
    {
        FFmpegVideoEncoderSettings video = proxy.VideoSettings;
        // An audio-only file, such as WAV or MP3, has no video stream, so it reports no video settings.
        bool wroteVideo = proxy.VideoCodecName is not null;
        // The worker reports what it wrote: options it left out or corrected, and the color tags it filled in.
        IReadOnlyDictionary<string, string> encoderOptions = !wroteVideo
            ? new Dictionary<string, string>()
            : proxy.WrittenVideoOptions ?? ToOptionDictionary(video.Options.Value);
        int? videoBitrate = wroteVideo
            && video.Bitrate.Value > 0
            && !encoderOptions.Keys.Any(name => string.Equals(name, "crf", StringComparison.OrdinalIgnoreCase))
            ? video.Bitrate.Value
            : null;
        return new ExportedEncoderSettings(
            proxy.VideoCodecName,
            wroteVideo ? proxy.PixelFormatName : null,
            wroteVideo ? proxy.WrittenColorPrimaries ?? ExportColorNames.ToFfmpegName(video.ColorPrimaries.Value) : null,
            wroteVideo ? proxy.WrittenColorTransfer ?? ExportColorNames.ToFfmpegName(video.ColorTrc.Value) : null,
            wroteVideo ? proxy.WrittenColorMatrix ?? ExportColorNames.ToFfmpegName(video.ColorSpace.Value) : null,
            wroteVideo ? proxy.WrittenColorRange ?? ExportColorNames.ToFfmpegName(video.ColorRange.Value) : null,
            encoderOptions,
            videoBitrate,
            proxy.AudioCodecName,
            proxy.AudioBitrate,
            ToOptionDictionary(video.ContainerOptions.Value));
    }

    private static void ApplyOptionOverrides(
        CoreList<AdditionalOption> options, IReadOnlyDictionary<string, string>? overrides)
    {
        if (overrides is null) return;
        foreach ((string name, string value) in overrides)
        {
            if (string.IsNullOrWhiteSpace(name)) continue;
            if (string.IsNullOrEmpty(value))
            {
                RemoveOption(options, name);
            }
            else
            {
                SetOption(options, name, value);
            }
        }
    }

    private static Dictionary<string, string> ToOptionDictionary(IEnumerable<AdditionalOption> options)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (AdditionalOption option in options)
        {
            if (string.IsNullOrWhiteSpace(option.Name.Value)) continue;
            result[option.Name.Value] = option.Value.Value;
        }

        return result;
    }

    // Final export forces original media, so fail fast on missing or unopenable sources (as StillRenderer does).
    // CollectFileSources walks the mutable scene graph, so run it on the render thread; opening files happens on a worker.
    private async ValueTask ThrowIfExportSourcesMissingAsync(
        Scene scene, TimeRange range, Rational frameRate, bool includeVideo, bool includeAudio,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<Beutl.Editor.ExportSourceValidator.ExportSourceFile> renderableSources = await RenderThread.Dispatcher.InvokeAsync(
            () => Beutl.Editor.ExportSourceValidator.CollectFileSources(
                scene, range, includeVideo, includeAudio, frameRate),
            ct: cancellationToken).ConfigureAwait(false);
        Beutl.Editor.ExportSourceValidator.ExportSourceCheck sourceCheck =
            await Beutl.Editor.ExportSourceValidator.CheckSourcesAsync(renderableSources, decoders, cancellationToken).ConfigureAwait(false);
        if (sourceCheck.Missing.Count > 0)
        {
            throw new RenderingUnavailableException(
                $"Missing source files required to export: {string.Join(", ", sourceCheck.Missing)}");
        }
        if (sourceCheck.Unopenable.Count > 0)
        {
            throw new RenderingUnavailableException(
                $"Source files required to export cannot be opened: {string.Join(", ", sourceCheck.Unopenable)}");
        }
    }

    internal static IReadOnlyList<string> ApplyQualitySettings(
        VideoEncoderSettings settings,
        int? crf,
        int? bitrate)
    {
        if (settings is FFmpegVideoEncoderSettings ffmpeg)
        {
            if (crf is int crfValue)
            {
                SetOption(ffmpeg.Options.Value, "crf", crfValue.ToString(CultureInfo.InvariantCulture));
            }

            if (bitrate is int bitrateValue)
            {
                settings.Bitrate.Value = bitrateValue;
                // libx264 ignores the target bitrate while a crf option is present, so drop crf for ABR.
                RemoveOption(ffmpeg.Options.Value, "crf");
            }

            return [];
        }

        if (settings is AVFVideoEncoderSettings)
        {
            if (bitrate is int bitrateValue)
            {
                settings.Bitrate.Value = bitrateValue;
            }

            return crf.HasValue
                ?
                [
                    "AVFoundation ignored the requested crf parameter because its VideoToolbox encoder "
                    + "has no CRF control; use bitrate to request an average data rate."
                ]
                : [];
        }

        if (bitrate is int fallbackBitrate)
        {
            settings.Bitrate.Value = fallbackBitrate;
        }

        return [];
    }

    internal static string? CreateAvFoundationBitrateWarning(
        string outputPath,
        MediaTime duration,
        int requestedBitrate,
        int? configuredAudioBitrate = null)
    {
        if (requestedBitrate <= 0
            || duration <= MediaTime.Zero
            || !File.Exists(outputPath))
        {
            return null;
        }

        double containerBitrate = new FileInfo(outputPath).Length * 8d / duration.ToSeconds();
        double measuredVideoBitrate = configuredAudioBitrate is > 0
            ? Math.Max(0, containerBitrate - configuredAudioBitrate.Value)
            : containerBitrate;
        if (measuredVideoBitrate >= requestedBitrate * 0.5d)
            return null;

        if (configuredAudioBitrate is > 0)
        {
            return FormattableString.Invariant(
                $"AVFoundation produced an estimated average video bitrate of {Math.Round(measuredVideoBitrate):F0} bit/s after subtracting the configured {configuredAudioBitrate.Value} bit/s audio stream from the {Math.Round(containerBitrate):F0} bit/s container rate. This is below 50% of the requested {requestedBitrate} bit/s; VideoToolbox treats the bitrate as a target rather than a guaranteed floor.");
        }

        return FormattableString.Invariant(
            $"AVFoundation produced an average container bitrate of {Math.Round(containerBitrate):F0} bit/s, below 50% of the requested {requestedBitrate} bit/s. This container-wide approximation includes audio and muxing overhead because the audio stream bitrate is not known; VideoToolbox treats the bitrate as a target rather than a guaranteed floor.");
    }

    // Reads back what was written: lossy encoding can raise the true peak above the mix's.
    private AudioLoudnessReadings? MeasureExportedAudio(
        string outputPath, List<string> warnings, CancellationToken cancellationToken)
    {
        try
        {
            return AudioLoudnessReadings.From(
                _loudnessAnalyzer.AnalyzeFile(outputPath, new AudioLoudnessOptions(), cancellationToken).Overall);
        }
        catch (Exception ex)
        {
            // The export is already in place, so it succeeds without the readings, also when it is cancelled here.
            s_logger.LogWarning(ex, "The exported audio could not be measured.");
            warnings.Add("The exported audio could not be measured, so the result has no audioIntegratedLufs and audioTruePeakDbtp.");
            return null;
        }
    }

    private static void SetOption(CoreList<AdditionalOption> options, string name, string value)
    {
        foreach (AdditionalOption option in options)
        {
            if (string.Equals(option.Name.Value, name, StringComparison.OrdinalIgnoreCase))
            {
                option.Value.Value = value;
                return;
            }
        }

        options.Add(new AdditionalOption(name, value));
    }

    private static void RemoveOption(CoreList<AdditionalOption> options, string name)
    {
        for (int i = options.Count - 1; i >= 0; i--)
        {
            if (string.Equals(options[i].Name.Value, name, StringComparison.OrdinalIgnoreCase))
            {
                options.RemoveAt(i);
            }
        }
    }
}

using System.Text.Json;
using System.Text.Json.Serialization;
using Beutl.Extensions.FFmpeg.Encoding;
using Beutl.FFmpegIpc;
using Beutl.Logging;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Proxy;
using Beutl.Media.Source;
using Microsoft.Extensions.Logging;

namespace Beutl.Extensions.FFmpeg.Proxy;

public sealed partial class FFmpegProxyGenerator(IProxyStore store, DecoderRegistry decoders) : IProxyGenerator, IProxyGeneratorAvailability
{
    private static readonly ILogger s_logger = Log.CreateLogger<FFmpegProxyGenerator>();

    private const int DenseTailProbes = 32;

    private const string StillImageSkipReason = "Still images are not eligible for proxy generation.";

    private static readonly JsonSerializerOptions s_jsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public bool IsAvailable
        => !FFmpegLibraryState.IsLibrariesMissing
            && !FFmpegLibraryState.IsVerificationInProgress;

    public event EventHandler? AvailabilityChanged
    {
        add => FFmpegLibraryState.AvailabilityChanged += value;
        remove => FFmpegLibraryState.AvailabilityChanged -= value;
    }

    public async ValueTask GenerateAsync(ProxyJob job)
    {
        ArgumentNullException.ThrowIfNull(job);

        string sourcePath = job.Source.SourcePath;
        if (!File.Exists(sourcePath))
            throw new FileNotFoundException(null, sourcePath);

        // The file may have been replaced while queued, and publishing its new bytes under the old fingerprint
        // would orphan the entry. Skip instead; the UI scan queues a job for the new fingerprint.
        if (ProxyFingerprint.FromFile(sourcePath) != job.Source)
        {
            // Mark the old proxies stale first: offline resolution cannot restat the source and would still pick them.
            MarkSourceProxiesStale(store, job.Source, "Source changed since the job was queued.");
            throw new ProxyGenerationSkippedException("Source changed since the job was queued.");
        }

        if (IsAlwaysStillImage(sourcePath))
            throw new ProxyGenerationSkippedException(StillImageSkipReason);

        using MediaReader reader = OpenSourceReader(sourcePath, job.Deinterlace);

        if (!reader.HasVideo)
            throw new ProxyGenerationSkippedException("Source has no video stream.");

        if (reader.VideoInfo.DeinterlaceStatus == DeinterlaceApplicationStatus.UnsupportedByBackend)
            throw new ProxyGenerationSkippedException("No available decoder supports the requested deinterlacing settings.");

        long frameCount = ResolveFrameCount(reader.VideoInfo);
        if (frameCount > 0)
            frameCount = CountReadableFrames(reader, frameCount, job.CancellationToken);
        if (frameCount <= 0)
            throw new ProxyGenerationSkippedException("Source has no decodable video frames.");

        // An APNG/GIF/WebP container is exposed as video by the animated-image readers; only its
        // multi-frame form is an expensive timeline source worth proxying. A single-frame one is a
        // still image, so skip it here — the frame count, not the extension, decides.
        if (frameCount <= 1 && IsAnimatableImage(sourcePath))
            throw new ProxyGenerationSkippedException(StillImageSkipReason);

        PixelSize originalSize = reader.VideoInfo.FrameSize;
        if (originalSize.Width <= 0 || originalSize.Height <= 0)
            throw new ProxyGenerationSkippedException("Source video has no frame size.");

        PixelSize proxySize = CalculateProxySize(originalSize, job.Preset);
        string relative = ProxyPathUtilities.BuildRelativePath(job.Source, job.Preset, Guid.NewGuid(), job.Deinterlace);
        string finalPath = Path.Combine(store.StoreRootPath, relative.Replace('/', Path.DirectorySeparatorChar));
        string tempPath = CreateTempPathForOutput(finalPath);
        Directory.CreateDirectory(Path.GetDirectoryName(finalPath)!);

        await EncodeAndPublishGuardedAsync(tempPath, async () =>
        {
            if (File.Exists(tempPath))
                File.Delete(tempPath);

            using var frameProvider = new ReaderFrameProvider(reader, frameCount, job.Progress);
            var controller = new FFmpegEncodingControllerProxy(tempPath, new FFmpegEncodingSettings());
            Configure(controller, reader.VideoInfo, proxySize, job.Preset);

            await controller.EncodeVideoOnly(frameProvider, job.CancellationToken);

            EnsureSourceUnchanged(store, job, sourcePath);

            await PublishAsync(tempPath, finalPath, job, relative, originalSize, proxySize, job.CancellationToken,
                sourceVideo: reader.VideoInfo, originalIccColorSpace: frameProvider.OriginalIccColorSpace);
        });
    }

    // Re-stat the source after the encode so no Ready proxy is published for bytes that changed. A source that
    // vanished mid-encode is skipped like a changed one rather than reported as a failed generation.
    internal static void EnsureSourceUnchanged(IProxyStore store, ProxyJob job, string sourcePath)
    {
        if (!ProxyFingerprint.TryFromFile(sourcePath, out ProxyFingerprint current))
            throw new ProxyGenerationSkippedException("Source became unavailable during encoding.");
        if (current != job.Source)
        {
            MarkSourceProxiesStale(store, job.Source, "Source changed during encoding.");
            throw new ProxyGenerationSkippedException("Source changed during encoding.");
        }
    }

    // All presets of a source share its fingerprint, and offline ResolveByPath cannot restat the file, so mark
    // every Ready entry of that fingerprint stale, not just the queued preset.
    internal static void MarkSourceProxiesStale(IProxyStore store, ProxyFingerprint source, string reason)
    {
        foreach (ProxyEntry entry in store.Enumerate())
        {
            if (entry.Source == source && entry.State == ProxyState.Ready)
                store.TryTransition(entry.Source, entry.Preset, ProxyState.Stale, reason, entry.Deinterlace);
        }
    }

    // The temp artifact must not outlive a failed or canceled generation: nothing else reclaims it
    // until the age-based reconcile sweep, so every failure path deletes it here.
    internal static async Task EncodeAndPublishGuardedAsync(string tempPath, Func<Task> encodeAndPublish)
    {
        try
        {
            await encodeAndPublish();
        }
        catch (FFmpegLibrariesNotFoundException ex)
        {
            TryDelete(tempPath);
            throw CreateUnavailableException(ex);
        }
        catch
        {
            TryDelete(tempPath);
            throw;
        }
    }

    internal static void Configure(
        FFmpegEncodingControllerProxy controller,
        VideoStreamInfo videoInfo,
        PixelSize proxySize,
        ProxyPreset preset)
    {
        ProxyEncodeParameters parameters = ProxyPresetDefinitions.Get(preset);
        var videoSettings = controller.VideoSettings;
        videoSettings.SourceSize.Value = videoInfo.FrameSize;
        videoSettings.DestinationSize.Value = proxySize;
        videoSettings.FrameRate.Value = videoInfo.FrameRate;
        videoSettings.Codec.Value = new CodecRecord("libx264", "H.264 / AVC");
        videoSettings.Options.Value.Clear();
        videoSettings.Options.Value.Add(new AdditionalOption("preset", parameters.Preset));
        videoSettings.Options.Value.Add(new AdditionalOption("crf", parameters.Crf.ToString()));
        videoSettings.Options.Value.Add(new AdditionalOption("tune", parameters.Tune));
        videoSettings.Options.Value.Add(new AdditionalOption("profile", "high"));
        // No fixed level: a hard cap (e.g. 4.0) rejects legal high-FPS proxies such as 1080p60 from a
        // 4K60 source. libx264 derives a valid level from the frame size and rate.
    }

    internal static PixelSize CalculateProxySize(PixelSize original, ProxyPreset preset)
    {
        ProxyEncodeParameters parameters = ProxyPresetDefinitions.Get(preset);
        float scale = parameters.Scale;
        int longEdge = Math.Max(original.Width, original.Height);
        if (parameters.LongEdgeClamp is { } clamp && longEdge * scale > clamp)
        {
            scale = clamp / (float)longEdge;
        }

        // Round the long edge from the single scale, then derive the short edge from the *realized*
        // long edge so both axes share one scale and the proxy aspect ratio tracks the source. The
        // even-dimension constraint still leaves an unavoidable sub-pixel AR deviation.
        if (original.Width >= original.Height)
        {
            int width = MakeEven(original.Width * scale);
            int height = MakeEven(width * (double)original.Height / original.Width);
            return new PixelSize(width, height);
        }
        else
        {
            int height = MakeEven(original.Height * scale);
            int width = MakeEven(height * (double)original.Width / original.Height);
            return new PixelSize(width, height);
        }
    }

    private MediaReader OpenSourceReader(string sourcePath, VideoDeinterlaceOptions deinterlace)
    {
        try
        {
            return MediaReader.Open(
                sourcePath,
                new MediaOptions(MediaMode.Video) { IsBackground = true, Deinterlace = deinterlace }, decoders);
        }
        catch (FFmpegLibrariesNotFoundException ex)
        {
            throw CreateUnavailableException(ex);
        }
        catch (Exception ex) when (FFmpegLibraryState.IsLibrariesMissing)
        {
            // The FFmpeg decoder recorded the libraries missing while opening and no fallback decoder
            // could open this source; treat it as unavailable so the queue pauses rather than draining
            // the batch as ordinary per-file failures.
            throw CreateUnavailableException(ex);
        }
        catch (UnsupportedMediaException) when (OpensAsAudio(sourcePath))
        {
            // No decoder opens a file for a stream it lacks, so an audio-only source is skipped here.
            throw new ProxyGenerationSkippedException("Source has no video stream.");
        }
    }

    private bool OpensAsAudio(string sourcePath)
    {
        using MediaReader? reader = decoders.OpenMediaFile(
            sourcePath, new MediaOptions(MediaMode.Audio) { PreferProxy = false, IsBackground = true });
        return reader != null;
    }

    private static int MakeEven(double value)
    {
        int rounded = (int)Math.Round(value / 2.0, MidpointRounding.AwayFromZero) * 2;
        return Math.Max(2, rounded);
    }

    // Formats that can only ever hold one frame: reject them without paying to open a reader.
    internal static bool IsAlwaysStillImage(string path)
    {
        return Path.GetExtension(path).ToLowerInvariant() is ".jpg"
            or ".jpeg"
            or ".bmp"
            or ".tif"
            or ".tiff";
    }

    // Image containers that may be animated (APNG / GIF / WebP): stillness is decided by frame count
    // after opening the reader, not by the extension. `.apng` is included because AnimatedPngDecoderInfo
    // advertises it too, so a single-frame .apng must also be frame-count-checked rather than proxied.
    internal static bool IsAnimatableImage(string path)
    {
        return Path.GetExtension(path).ToLowerInvariant() is ".png"
            or ".apng"
            or ".gif"
            or ".webp";
    }

    private static ProxyGeneratorUnavailableException CreateUnavailableException(Exception ex)
    {
        FFmpegLibraryState.NotifyMissing();
        return new ProxyGeneratorUnavailableException(ex.Message);
    }

    // Some containers / variable-frame-rate media report nb_frames == 0 even though they decode
    // video; derive the count from duration * frame rate so the encode loop (bounded by
    // FrameProvider.FrameCount) does not produce an empty proxy.
    internal static long ResolveFrameCount(VideoStreamInfo info)
    {
        if (info.NumFrames > 0)
            return info.NumFrames;

        // A positive duration * frame rate that truncates to 0 (very short clip or imprecise
        // metadata) still has at least one frame; don't skip it over rounding.
        double estimate = (info.Duration * info.FrameRate).ToDouble();
        return estimate > 0 ? Math.Max(1L, (long)estimate) : 0;
    }

    // Some containers declare only a duration that also covers their audio, so the frame count derived from it can run
    // past the last video frame. Only a tail in which no readable frame turns up is cut off; an unreadable frame
    // before that tail still fails the encode.
    private static long CountReadableFrames(MediaReader reader, long frameCount, CancellationToken cancellationToken)
    {
        if (CanRead(frameCount - 1)) return frameCount;

        long readable = 0;
        long unreadable = frameCount - 1;
        while (readable < unreadable)
        {
            long middle = readable + (unreadable - readable) / 2;
            if (CanRead(middle)) readable = middle + 1;
            else unreadable = middle;
        }

        // A reader reports a decode error and the end of the stream alike, so look for video after the gap. Reads
        // past the end can be costly: test every frame near the gap and ever fewer farther from it.
        long step = 1;
        for (long frame = readable + 1; frame < frameCount - 1; frame += step)
        {
            if (CanRead(frame))
                return frameCount;
            if (frame - readable >= DenseTailProbes)
                step += Math.Max(1, step / 2);
        }

        return readable;

        bool CanRead(long frame)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!reader.ReadVideo((int)frame, out Ref<Bitmap>? bitmap)) return false;
            bitmap.Dispose();
            return true;
        }
    }

    internal static string CreateTempPathForOutput(string finalPath)
        => CreateSiblingPath(finalPath, "tmp");

    private static string CreateSiblingPath(string path, string tag)
    {
        string directory = Path.GetDirectoryName(path) ?? string.Empty;
        string extension = Path.GetExtension(path);
        string fileName = $"{Path.GetFileNameWithoutExtension(path)}.{Guid.NewGuid():N}.{tag}{extension}";
        return Path.Combine(directory, fileName);
    }
}

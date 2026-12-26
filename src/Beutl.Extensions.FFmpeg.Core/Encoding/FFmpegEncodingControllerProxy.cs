using System.Buffers;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using Beutl.Audio;
using Beutl.Extensibility;
using Beutl.FFmpegIpc;
using Beutl.FFmpegIpc.Protocol;
using Beutl.FFmpegIpc.Protocol.Messages;
using Beutl.FFmpegIpc.SharedMemory;
using Beutl.FFmpegIpc.Transport;
using Beutl.Logging;
using Beutl.Media;
using Microsoft.Extensions.Logging;

namespace Beutl.Extensions.FFmpeg.Encoding;

public class FFmpegEncodingControllerProxy(string outputFile, FFmpegEncodingSettings settings)
    : EncodingController(outputFile)
{
    private readonly ILogger _logger = Log.CreateLogger<FFmpegEncodingControllerProxy>();

    public override FFmpegVideoEncoderSettings VideoSettings { get; } = new() { OutputFile = outputFile };

    public override FFmpegAudioEncoderSettings AudioSettings { get; } = new() { OutputFile = outputFile };

    public IReadOnlyList<string> Warnings { get; private set; } = [];

    public string? VideoCodecName { get; private set; }

    // Set before an encode to choose the pixel format by name; after an encode it holds the format written.
    public string? PixelFormatName { get; set; }

    public string? AudioCodecName { get; private set; }

    public int? AudioBitrate { get; private set; }

    public bool RejectUnknownOptions { get; set; }

    // The video options the caller named itself; with RejectUnknownOptions only these fail the encode when unknown.
    public IReadOnlyCollection<string> ExplicitVideoOptions { get; set; } = [];

    // The video options and the color tags (FFmpeg names) the last encode wrote.
    public IReadOnlyDictionary<string, string>? WrittenVideoOptions { get; private set; }

    public string? WrittenColorPrimaries { get; private set; }

    public string? WrittenColorTransfer { get; private set; }

    public string? WrittenColorMatrix { get; private set; }

    public string? WrittenColorRange { get; private set; }

    // Test seam: creates the worker an encode runs in.
    internal Func<FFmpegWorkerProcess> WorkerFactory { get; init; } = FFmpegWorkerProcess.CreateForEncoding;

    public override bool IsVideoEnabled => Path.GetExtension(OutputFile).ToLowerInvariant() is not (".wav" or ".mp3");

    public override BitmapColorSpace? PreferredSdrFrameColorSpace => ResolvePreferredSdrColorSpace();

    private BitmapColorSpace? ResolvePreferredSdrColorSpace()
    {
        if (!IsVideoEnabled)
            return null;

        FFColorTransfer trc = VideoSettings.ColorTrc.Value;
        if (trc is FFColorTransfer.SMPTE2084 or FFColorTransfer.ARIB_STD_B67)
            return null;

        if (trc is FFColorTransfer.LOG or FFColorTransfer.LOG_SQRT)
            trc = FFColorTransfer.IEC61966_2_1;

        FFColorPrimaries primaries = VideoSettings.ColorPrimaries.Value;
        // When both tags are explicit SDR, match the exact target color space regardless of container/codec.
        if (trc != FFColorTransfer.UNSPECIFIED && primaries != FFColorPrimaries.UNSPECIFIED)
        {
            return BitmapColorSpaceMapping.BuildTargetColorSpace(
                FFColorMapping.ToBitmap(trc),
                FFColorMapping.ToBitmap(primaries)
            );
        }

        // For standard YCbCr SDR containers with default/standard pixel formats, match VideoColorDefaults (BT.709/BT.709).
        if (VideoSettings.Format.Value != FFPixelFormat.None)
            return null;

        string ext = Path.GetExtension(OutputFile).ToLowerInvariant();
        string codecName = VideoSettings.Codec.Value.Name;
        bool isStandardContainer = ext is ".mp4" or ".mov" or ".mkv" or ".webm";
        bool isRgbOrJpegCodec =
            codecName.Contains("mjpeg", StringComparison.OrdinalIgnoreCase)
            || codecName.Contains("png", StringComparison.OrdinalIgnoreCase)
            || codecName.Contains("qtrle", StringComparison.OrdinalIgnoreCase)
            || codecName.Contains("x264rgb", StringComparison.OrdinalIgnoreCase)
            || codecName.Contains("utvideo", StringComparison.OrdinalIgnoreCase)
            || codecName.Contains("rawvideo", StringComparison.OrdinalIgnoreCase);
        if (!isStandardContainer || isRgbOrJpegCodec)
            return null;

        VideoColorTags defaults = VideoColorDefaults.Get(VideoColorTarget.YCbCr, hdr: false, recordsColor: true);
        BitmapColorTransfer resolvedTransfer =
            trc == FFColorTransfer.UNSPECIFIED ? defaults.Transfer : FFColorMapping.ToBitmap(trc);
        BitmapColorPrimaries resolvedPrimaries =
            primaries == FFColorPrimaries.UNSPECIFIED ? defaults.Primaries : FFColorMapping.ToBitmap(primaries);
        return BitmapColorSpaceMapping.BuildTargetColorSpace(resolvedTransfer, resolvedPrimaries);
    }

    public override ValueTask Encode(
        IFrameProvider frameProvider,
        ISampleProvider sampleProvider,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(sampleProvider);
        return EncodeCore(frameProvider, sampleProvider, cancellationToken);
    }

    internal ValueTask EncodeVideoOnly(IFrameProvider frameProvider, CancellationToken cancellationToken) =>
        EncodeCore(frameProvider, sampleProvider: null, cancellationToken);

    private async ValueTask EncodeCore(
        IFrameProvider frameProvider,
        ISampleProvider? sampleProvider,
        CancellationToken cancellationToken
    )
    {
        string? pixelFormatName = PixelFormatName;
        Warnings = [];
        VideoCodecName = null;
        PixelFormatName = null;
        AudioCodecName = null;
        AudioBitrate = null;
        WrittenVideoOptions = null;
        WrittenColorPrimaries = null;
        WrittenColorTransfer = null;
        WrittenColorMatrix = null;
        WrittenColorRange = null;
        // エンコード設定をシリアライズ
        EncodeStartRequest startRequest = CreateStartRequest(frameProvider, sampleProvider, pixelFormatName);
        // Name the shared buffers here instead of learning the names from the acknowledgement, so that they can be
        // removed even when the encode ends before the worker acknowledges.
        (string video0, string video1, string audio0, string audio1) = EncodeStartRequest.SharedMemoryNames(
            $"{Environment.ProcessId}-{Guid.NewGuid():N}"
        );
        startRequest.VideoSharedMemoryName = video0;
        startRequest.VideoSharedMemoryName2 = video1;
        startRequest.AudioSharedMemoryName = audio0;
        startRequest.AudioSharedMemoryName2 = audio1;
        HashSet<string> sharedMemoryNames = [video0, video1, audio0, audio1];

        try
        {
            await EncodeInWorkerAsync(
                startRequest,
                sharedMemoryNames,
                frameProvider,
                sampleProvider,
                cancellationToken
            );
        }
        finally
        {
            // Disposing the worker waited for its process to exit, so nothing creates these names again. A worker killed
            // before it disposed its buffers leaves them behind on macOS and Linux.
            foreach (string name in sharedMemoryNames)
                SharedMemoryBuffer.TryRemoveBacking(name);
        }
    }

    // Runs the encode in a worker of its own, adding to sharedMemoryNames the names the worker reports, should they
    // differ from the requested ones.
    private async ValueTask EncodeInWorkerAsync(
        EncodeStartRequest startRequest,
        HashSet<string> sharedMemoryNames,
        IFrameProvider frameProvider,
        ISampleProvider? sampleProvider,
        CancellationToken cancellationToken
    )
    {
        using var worker = WorkerFactory();
        IpcConnection connection;
        try
        {
            connection = await worker.EnsureStartedAsync(cancellationToken);
        }
        catch (FFmpegLibrariesNotFoundException)
        {
            FFmpegLibraryState.NotifyMissing();
            throw;
        }

        // StartEncode送信
        var startMsg = IpcMessage.Create(connection.NextId(), MessageType.StartEncode, startRequest);
        var ack = await connection.SendAndReceiveAsync(startMsg, cancellationToken);

        var ackPayload = ack.GetPayload<EncodeStartAckMessage>()
            ?? throw new InvalidOperationException("StartEncodeAck missing payload");
        // A worker that predates the requested names reports names of its own.
        sharedMemoryNames.UnionWith([
            ackPayload.VideoSharedMemoryName,
            ackPayload.VideoSharedMemoryName2,
            ackPayload.AudioSharedMemoryName,
            ackPayload.AudioSharedMemoryName2,
        ]);

        // 共有メモリオープン (ダブルバッファリング: Worker側で作成済み、名前はACKから取得)
        SharedMemoryBuffer? videoBuffer0 = null;
        SharedMemoryBuffer? videoBuffer1 = null;
        SharedMemoryBuffer? audioBuffer0 = null;
        SharedMemoryBuffer? audioBuffer1 = null;
        try
        {
            videoBuffer0 = SharedMemoryBuffer.Open(ackPayload.VideoSharedMemoryName, ackPayload.VideoBufferSize);
            videoBuffer1 = SharedMemoryBuffer.Open(ackPayload.VideoSharedMemoryName2, ackPayload.VideoBufferSize);
            audioBuffer0 = SharedMemoryBuffer.Open(ackPayload.AudioSharedMemoryName, ackPayload.AudioBufferSize);
            audioBuffer1 = SharedMemoryBuffer.Open(ackPayload.AudioSharedMemoryName2, ackPayload.AudioBufferSize);
        }
        catch
        {
            videoBuffer0?.Dispose();
            videoBuffer1?.Dispose();
            audioBuffer0?.Dispose();
            audioBuffer1?.Dispose();
            // EncodeCore removes all the names once the worker has exited.
            throw;
        }

        using var v0 = videoBuffer0;
        using var v1 = videoBuffer1;
        using var a0 = audioBuffer0;
        using var a1 = audioBuffer1;

        // Both endpoints now hold live mappings; unlink the names (the POSIX names of macOS, the files of Linux) so that
        // killing either process never leaves a buffer behind.
        v0.UnlinkBacking();
        v1.UnlinkBacking();
        a0.UnlinkBacking();
        a1.UnlinkBacking();

        SharedMemoryBuffer[] videoBuffers = [v0, v1];
        SharedMemoryBuffer[] audioBuffers = [a0, a1];

        // Dispatch video and audio requests to independent serialized pumps so video prefetch never blocks audio.
        using var loopCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var videoRequests = Channel.CreateUnbounded<IpcMessage>(
            new UnboundedChannelOptions { SingleReader = true, SingleWriter = true }
        );
        var audioRequests = Channel.CreateUnbounded<IpcMessage>(
            new UnboundedChannelOptions { SingleReader = true, SingleWriter = true }
        );
        Exception? pumpError = null;

        void FailPump(Exception ex)
        {
            if (Interlocked.CompareExchange(ref pumpError, ex, null) is null)
            {
                try
                {
                    loopCts.Cancel();
                }
                catch (ObjectDisposedException) { }
            }
        }

        Task videoPump = Task.Run(
            async () =>
            {
                long nextFrame = 0;
                try
                {
                    await foreach (IpcMessage msg in videoRequests.Reader.ReadAllAsync(loopCts.Token))
                    {
                        var frameReq = msg.GetPayload<RequestFrameMessage>()
                            ?? throw new InvalidOperationException("Missing payload for RequestFrame");
                        if (frameReq.BufferIndex is not (0 or 1))
                            throw new InvalidOperationException($"Invalid BufferIndex: {frameReq.BufferIndex}");
                        if (frameReq.FrameIndex != nextFrame)
                            throw new InvalidOperationException(
                                $"The worker asked for frame {frameReq.FrameIndex}, but the next frame is {nextFrame}."
                            );
                        using var bitmap = await frameProvider.ReadNextFrame()
                            ?? throw new InvalidOperationException(
                                $"The frame provider ended before frame {nextFrame}."
                            );
                        if (loopCts.IsCancellationRequested)
                            break;

                        nextFrame++;

                        var targetVideoBuffer = videoBuffers[frameReq.BufferIndex];
                        bool wrote;
                        unsafe
                        {
                            wrote = targetVideoBuffer.TryWrite(
                                new ReadOnlySpan<byte>((void*)bitmap.Data, bitmap.ByteCount)
                            );
                        }

                        if (!wrote || loopCts.IsCancellationRequested)
                            break;

                        await connection.SendAsync(
                            IpcMessage.Create(msg.Id, MessageType.ProvideFrame, CreateFrameMessage(bitmap)),
                            loopCts.Token
                        );
                    }
                }
                catch (OperationCanceledException) when (loopCts.IsCancellationRequested) { }
                catch (Exception ex)
                {
                    FailPump(ex);
                }
            },
            CancellationToken.None
        );

        Task audioPump = Task.Run(
            async () =>
            {
                long nextSample = 0;
                try
                {
                    await foreach (IpcMessage msg in audioRequests.Reader.ReadAllAsync(loopCts.Token))
                    {
                        if (sampleProvider is null)
                            throw new InvalidOperationException("The worker requested audio for a video-only encode.");

                        var sampleReq = msg.GetPayload<RequestSampleMessage>()
                            ?? throw new InvalidOperationException("Missing payload for RequestSample");
                        if (sampleReq.BufferIndex is not (0 or 1))
                            throw new InvalidOperationException($"Invalid BufferIndex: {sampleReq.BufferIndex}");
                        if (sampleReq.Offset != nextSample)
                            throw new InvalidOperationException(
                                $"The worker asked for samples from {sampleReq.Offset}, but the next sample is {nextSample}."
                            );
                        using var audio = await sampleProvider.ReadNextSamples(checked((int)sampleReq.Length))
                            ?? throw new InvalidOperationException(
                                $"The sample provider ended before sample {nextSample}."
                            );
                        if (loopCts.IsCancellationRequested)
                            break;
                        if (audio.ChannelCount != sampleProvider.ChannelLayout.ChannelCount)
                            throw new InvalidOperationException(
                                "The audio buffer does not match the provider channel layout."
                            );

                        nextSample += sampleReq.Length;

                        var targetAudioBuffer = audioBuffers[sampleReq.BufferIndex];
                        int length = checked(audio.SampleCount * sampleProvider.ChannelLayout.ChannelCount);
                        float[] interleaved = ArrayPool<float>.Shared.Rent(length);
                        bool wrote;
                        try
                        {
                            AudioConversion.Interleave(audio, interleaved);
                            wrote = targetAudioBuffer.TryWrite(MemoryMarshal.AsBytes(interleaved.AsSpan(0, length)));
                        }
                        finally
                        {
                            ArrayPool<float>.Shared.Return(interleaved);
                        }

                        if (!wrote || loopCts.IsCancellationRequested)
                            break;

                        await connection.SendAsync(
                            IpcMessage.Create(
                                msg.Id,
                                MessageType.ProvideSample,
                                new ProvideSampleMessage
                                {
                                    NumSamples = audio.SampleCount,
                                    DataLength = length * sizeof(float),
                                }
                            ),
                            loopCts.Token
                        );
                    }
                }
                catch (OperationCanceledException) when (loopCts.IsCancellationRequested) { }
                catch (Exception ex)
                {
                    FailPump(ex);
                }
            },
            CancellationToken.None
        );

        // メッセージループ: Workerからの要求をVideo/Audio各ポンプへ並列振り分け
        try
        {
            while (!loopCts.IsCancellationRequested)
            {
                var msg = await connection.ReceiveAsync(loopCts.Token);
                if (msg == null)
                    throw new IOException("Connection closed during encoding");

                switch (msg.Type)
                {
                    case MessageType.RequestFrame:
                        videoRequests.Writer.TryWrite(msg);
                        break;

                    case MessageType.RequestSample:
                        audioRequests.Writer.TryWrite(msg);
                        break;

                    case MessageType.EncodeComplete:
                        await StopPumpsAsync(videoRequests, audioRequests, loopCts, videoPump, audioPump);
                        HandleEncodeComplete(msg);
                        return;

                    case MessageType.Error:
                        throw new FFmpegWorkerException(
                            msg.Error ?? "Unknown error",
                            msg.ErrorStackTrace,
                            msg.ErrorCode
                        );

                    default:
                        break;
                }
            }

            if (Volatile.Read(ref pumpError) is { } err)
                ExceptionDispatchInfo.Capture(err).Throw();

            cancellationToken.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) when (Volatile.Read(ref pumpError) is { } err)
        {
            await StopPumpsAsync(videoRequests, audioRequests, loopCts, videoPump, audioPump);
            await NotifyWorkerCanceledAsync(connection);
            ExceptionDispatchInfo.Capture(err).Throw();
        }
        catch (OperationCanceledException)
        {
            await StopPumpsAsync(videoRequests, audioRequests, loopCts, videoPump, audioPump);
            // キャンセル時にWorkerへ通知
            await NotifyWorkerCanceledAsync(connection);

            throw;
        }
        catch
        {
            await StopPumpsAsync(videoRequests, audioRequests, loopCts, videoPump, audioPump);
            throw;
        }
    }

    private static async Task StopPumpsAsync(
        Channel<IpcMessage> videoRequests,
        Channel<IpcMessage> audioRequests,
        CancellationTokenSource loopCts,
        Task videoPump,
        Task audioPump
    )
    {
        videoRequests.Writer.TryComplete();
        audioRequests.Writer.TryComplete();
        try
        {
            loopCts.Cancel();
        }
        catch (ObjectDisposedException) { }

        // Wait for both pumps to finish any already-started ReadNextFrame/ReadNextSamples call before returning,
        // because the caller owns and disposes the providers (and underlying decoders/buffers) once Encode exits.
        try
        {
            await Task.WhenAll(videoPump, audioPump);
        }
        catch { }
    }

    // What the worker needs to read a frame from the shared buffer, its color space included.
    internal static ProvideFrameMessage CreateFrameMessage(Bitmap bitmap)
    {
        (float[] transferFn, float[] toXyzD50) = IpcColorSpace.ToArrays(bitmap.ColorSpace);
        return new ProvideFrameMessage
        {
            Width = bitmap.Width,
            Height = bitmap.Height,
            DataLength = bitmap.ByteCount,
            Premul = bitmap.AlphaType == BitmapAlphaType.Premul,
            ColorType = (int)bitmap.ColorType,
            TransferFn = transferFn,
            ToXyzD50 = toXyzD50,
        };
    }

    internal EncodeStartRequest CreateStartRequest(
        IFrameProvider frameProvider,
        ISampleProvider? sampleProvider,
        string? pixelFormatName = null
    )
    {
        var layout = sampleProvider?.ChannelLayout ?? AudioChannelLayout.Stereo;
        return new EncodeStartRequest
        {
            OutputFile = OutputFile,
            FrameCount = frameProvider.FrameCount,
            FrameRateNum = frameProvider.FrameRate.Numerator,
            FrameRateDen = frameProvider.FrameRate.Denominator,
            VideoOnly = sampleProvider is null,
            SampleCount = sampleProvider?.SampleCount ?? 0,
            // Older workers still initialize the audio codec with an empty provider.
            ProviderSampleRate = sampleProvider?.SampleRate ?? 44100,
            ProviderChannelCount = layout.ChannelCount,
            ProviderSpeakerMask = (uint)layout.Speakers,
            SourceWidth = VideoSettings.SourceSize.Value.Width,
            SourceHeight = VideoSettings.SourceSize.Value.Height,
            DestWidth = VideoSettings.DestinationSize.Value.Width,
            DestHeight = VideoSettings.DestinationSize.Value.Height,
            VideoBitrate = VideoSettings.Bitrate.Value,
            KeyframeRate = VideoSettings.KeyframeRate.Value,
            PixelFormat = VideoSettings.Format.Value,
            PixelFormatName = pixelFormatName ?? PixelFormatName,
            VideoCodecName = VideoSettings.Codec.Value.Name,
            ColorPrimaries = VideoSettings.ColorPrimaries.Value,
            ColorTrc = VideoSettings.ColorTrc.Value,
            ColorSpace = VideoSettings.ColorSpace.Value,
            ColorRange = VideoSettings.ColorRange.Value,
            VideoOptions = ToOptionDictionary(VideoSettings.Options.Value),
            ContainerOptions = ToOptionDictionary(VideoSettings.ContainerOptions.Value),
            RejectUnknownOptions = RejectUnknownOptions,
            ExplicitVideoOptions = [.. ExplicitVideoOptions],
            AudioSampleRate = AudioSettings.SampleRate.Value,
            AudioChannels = AudioSettings.Channels.Value,
            AudioBitrate = AudioSettings.Bitrate.Value,
            AudioFormat = (int)AudioSettings.Format.Value,
            AudioCodecName = AudioSettings.Codec.Value.Name,
            ThreadCount = settings.ThreadCount.Value,
            Acceleration = (int)settings.Acceleration.Value,
        };
    }

    private static Dictionary<string, string> ToOptionDictionary(IEnumerable<AdditionalOption> options)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (AdditionalOption option in options)
        {
            if (string.IsNullOrWhiteSpace(option.Name.Value))
                continue;
            result[option.Name.Value] = option.Value.Value;
        }

        return result;
    }

    internal void HandleEncodeComplete(IpcMessage msg)
    {
        var complete = msg.GetPayload<EncodeCompleteMessage>();
        if (complete != null && !complete.Success)
        {
            throw new FFmpegWorkerException(
                complete.Error ?? "Encoding failed",
                ffmpegErrorCode: complete.FFmpegErrorCode
            );
        }

        Warnings = complete?.Warnings ?? [];
        VideoCodecName = complete?.VideoCodecName;
        PixelFormatName = complete?.PixelFormatName;
        AudioCodecName = complete?.AudioCodecName;
        AudioBitrate = complete?.AudioBitrate;
        WrittenVideoOptions = complete?.VideoOptions;
        WrittenColorPrimaries = complete?.ColorPrimaries;
        WrittenColorTransfer = complete?.ColorTransfer;
        WrittenColorMatrix = complete?.ColorMatrix;
        WrittenColorRange = complete?.ColorRange;
    }

    private async ValueTask NotifyWorkerCanceledAsync(IpcConnection connection)
    {
        try
        {
            await connection.SendAsync(
                IpcMessage.CreateSimple(connection.NextId(), MessageType.CancelEncode),
                CancellationToken.None
            );
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to send cancel notification to FFmpeg worker");
        }
    }
}

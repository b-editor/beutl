using Beutl.FFmpegIpc;
using Beutl.FFmpegIpc.Protocol;
using Beutl.FFmpegIpc.Protocol.Messages;
using Beutl.FFmpegIpc.Transport;
using Beutl.Logging;
using Beutl.Media.Decoding;
using Beutl.Serialization;
using Microsoft.Extensions.Logging;

namespace Beutl.Extensions.FFmpeg.Decoding;

// A decoder priority in settings.json names this type as Beutl 1.x saved it (built in as Beutl.Embedding.FFmpeg up to
// v1.1.0), or as later versions did before it moved from Beutl.Extensions.FFmpeg to Beutl.Extensions.FFmpeg.Core.
[FormerPersistedName("[Beutl.Embedding.FFmpeg].Decoding:FFmpegDecoderInfo")]
[FormerPersistedName("[Beutl.Extensions.FFmpeg].Decoding:FFmpegDecoderInfo")]
public sealed class FFmpegDecoderInfo : IDecoderInfo
{
    private readonly ILogger _logger;
    private readonly FFmpegDecodingSettings _settings;
    private readonly Func<MediaOptions, IpcConnection> _connectToWorker;
    private readonly FFmpegReaderIdleTracker _idleTracker;
    private readonly TimeSpan _requestTimeout;

    public FFmpegDecoderInfo(FFmpegDecodingSettings settings)
        : this(settings, options => SelectWorker(options).EnsureStarted(), FFmpegReaderIdleTracker.Shared) { }

    internal FFmpegDecoderInfo(
        FFmpegDecodingSettings settings,
        Func<MediaOptions, IpcConnection> connectToWorker,
        FFmpegReaderIdleTracker idleTracker,
        TimeSpan? requestTimeout = null,
        ILogger? logger = null
    )
    {
        _logger = logger ?? Log.CreateLogger<FFmpegDecoderInfo>();
        _settings = settings;
        _connectToWorker = connectToWorker;
        _idleTracker = idleTracker;
        _requestTimeout = requestTimeout ?? FFmpegWorkerRequests.DefaultTimeout;
    }

    public string Name => "FFmpeg Decoder";

    public DecoderCapabilities Capabilities =>
        DecoderCapabilities.DeinterlaceAuto
        | DecoderCapabilities.DeinterlaceExplicit
        | DecoderCapabilities.DeinterlaceFieldOrderOverride
        | DecoderCapabilities.DeinterlaceDoubleRate
        | DecoderCapabilities.DeinterlaceYadif
        | DecoderCapabilities.DeinterlaceBwdif;

    public IEnumerable<string> AudioExtensions()
    {
        yield return ".mp3";
        yield return ".ogg";
        yield return ".wav";
        yield return ".aac";
        yield return ".adts";
        yield return ".wma";
        yield return ".m4a";
        yield return ".webm";
        yield return ".opus";
    }

    public MediaReader? Open(string file, MediaOptions options)
    {
        try
        {
            var (connection, response) = OpenOnWorker(file, options);

            // The worker opens a file without the requested streams too; returning null lets another decoder try.
            if (!response.HasVideo && !response.HasAudio)
            {
                FFmpegWorkerRequests.CloseReader(connection, response.ReaderId, _requestTimeout);
                return null;
            }

            return new FFmpegReaderProxy(
                connection,
                response.ReaderId,
                response,
                () => OpenOnWorker(file, options),
                _idleTracker
            )
            {
                RequestTimeout = _requestTimeout,
            };
        }
        catch (FFmpegLibrariesNotFoundException)
        {
            // Record the missing libraries (proxy generation reads it) and return null so another decoder can open
            // the file. Don't re-arm the cooldown, or the re-probe window would never elapse.
            FFmpegLibraryState.RecordMissingObserved();
            return null;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "FFmpeg could not open media file '{File}'", file);
            return null;
        }
    }

    // A file that crashes the background worker leaves the editor's readers running.
    internal static FFmpegWorkerProcess SelectWorker(MediaOptions options) =>
        options.IsBackground ? FFmpegWorkerProcess.BackgroundDecodingInstance : FFmpegWorkerProcess.DecodingInstance;

    // Also used to reopen a suspended reader, so it reads the current decoding settings.
    private (IpcConnection Connection, OpenFileResponse Response) OpenOnWorker(string file, MediaOptions options)
    {
        var connection = _connectToWorker(options);

        var request = new OpenFileRequest
        {
            FilePath = file,
            StreamsToLoad = (int)options.StreamsToLoad,
            ThreadCount = _settings.ThreadCount.Value,
            Acceleration = (int)_settings.Acceleration.Value,
            Deinterlace = options.Deinterlace.Normalize(),
            VideoThumbnailHeight = options.VideoThumbnailHeight,
        };

        // Nothing uses a reader the worker opens after the time limit, so close it rather than leave its decoder
        // in the worker.
        var response = FFmpegWorkerRequests.Send<OpenFileRequest, OpenFileResponse>(
            connection,
            MessageType.OpenFile,
            MessageType.OpenFileResult,
            request,
            _requestTimeout,
            late => FFmpegWorkerRequests.CloseReader(connection, late.ReaderId, _requestTimeout)
        );

        return (connection, response);
    }

    public IEnumerable<string> VideoExtensions()
    {
        yield return ".avi";
        yield return ".mov";
        yield return ".m4v";
        yield return ".wmv";
        yield return ".asf";
        yield return ".mp4";
        yield return ".3gp";
        yield return ".3g2";
        yield return ".3gp2";
        yield return ".3gpp";
        yield return ".webm";
        yield return ".mkv";
        yield return ".flv";
        yield return ".264";
        yield return ".mpeg";
        yield return ".ts";
        yield return ".mts";
        yield return ".m2ts";
    }
}

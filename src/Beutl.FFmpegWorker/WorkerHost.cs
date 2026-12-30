using Beutl.FFmpegIpc.Protocol;
using Beutl.FFmpegIpc.Transport;
using Beutl.FFmpegWorker.Handlers;

namespace Beutl.FFmpegWorker;

internal sealed class WorkerHost(IpcConnection connection) : IDisposable
{
    private readonly IpcConnection _connection = connection;
    private readonly DecodingHandler _decodingHandler = new();
    private readonly EncodingHandler _encodingHandler = new();
    private readonly CodecQueryHandler _codecQueryHandler = new();
    private readonly PreviewEncodingHandler _previewEncoder = new();
    private readonly PreviewDecodingHandler _previewDecoder = new();

    public async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            IpcMessage? message;
            try
            {
                message = await _connection.ReceiveAsync(ct).ConfigureAwait(false);
            }
            catch (IOException)
            {
                break;
            }
            catch (OperationCanceledException)
            {
                break;
            }

            if (message == null)
                break;

            // デコード系メッセージは並行処理可能（fire-and-forget で送信）
            if (IsParallelMessage(message.Type))
            {
                StartParallel(message, ct);
                continue;
            }

            // エンコード系・ライフサイクル系は逐次処理
            IpcMessage seqResponse = await HandleSequentialAsync(message, ct).ConfigureAwait(false);

            if (seqResponse.Type == MessageType.Shutdown)
                break;

            try
            {
                await _connection.SendAsync(seqResponse, ct).ConfigureAwait(false);
            }
            catch (IOException)
            {
                break;
            }

            if (_connection.IsMultiplexed)
            {
                // The encode connection switched to multiplexed receive; wait until Shutdown or EOF instead of
                // racing ReceiveAsync against the background receive loop.
                try
                {
                    await _connection.WaitForReceiveLoopAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }
                break;
            }
        }
    }

    private void StartParallel(IpcMessage msg, CancellationToken ct)
    {
        ThreadPool.UnsafeQueueUserWorkItem(new ParallelWorkItem(this, msg, ct), preferLocal: false);
    }

    private async Task<IpcMessage> HandleSequentialAsync(IpcMessage message, CancellationToken ct)
    {
        try
        {
            return message.Type switch
            {
                MessageType.StartEncode => await _encodingHandler.HandleStartAsync(message, _connection, ct).ConfigureAwait(false),
                MessageType.CancelEncode => _encodingHandler.HandleCancel(message),
                MessageType.StartPreviewEncoder => _previewEncoder.Start(message),
                MessageType.EncodePreviewFrame => _previewEncoder.Encode(message),
                MessageType.StartPreviewDecoder => _previewDecoder.Start(message),
                MessageType.DecodePreviewPacket => _previewDecoder.Decode(message),
                MessageType.Shutdown => HandleShutdown(message),
                _ => IpcMessage.CreateError(message.Id, $"Unknown message type: {message.Type}"),
            };
        }
        catch (Exception ex)
        {
            return CreateErrorResponse(message, ex);
        }
    }

    private static IpcMessage CreateErrorResponse(IpcMessage request, Exception ex)
    {
        return IpcMessage.CreateError(
            request.Id, ex.Message, ex.StackTrace,
            FFmpegErrorCodeExtractor.TryGetFFmpegErrorCode(ex));
    }

    private static bool IsParallelMessage(MessageType type) => type is
        MessageType.OpenFile
        or MessageType.ReadVideo
        or MessageType.ReadAudio
        or MessageType.CloseReader
        or MessageType.QueryCodecs
        or MessageType.QueryPixelFormats
        or MessageType.QuerySampleRates
        or MessageType.QueryAudioFormats
        or MessageType.QueryEncoderOptions;

    private IpcMessage DispatchParallel(IpcMessage message) => message.Type switch
    {
        MessageType.OpenFile => _decodingHandler.HandleOpen(message),
        MessageType.ReadVideo => _decodingHandler.HandleReadVideo(message),
        MessageType.ReadAudio => _decodingHandler.HandleReadAudio(message),
        MessageType.CloseReader => _decodingHandler.HandleClose(message),
        MessageType.QueryCodecs => _codecQueryHandler.HandleQueryCodecs(message),
        MessageType.QueryPixelFormats => _codecQueryHandler.HandleQueryPixelFormats(message),
        MessageType.QuerySampleRates => _codecQueryHandler.HandleQuerySampleRates(message),
        MessageType.QueryAudioFormats => _codecQueryHandler.HandleQueryAudioFormats(message),
        MessageType.QueryEncoderOptions => _codecQueryHandler.HandleQueryEncoderOptions(message),
        _ => IpcMessage.CreateError(message.Id, $"Unknown message type: {message.Type}"),
    };

    private sealed class ParallelWorkItem(WorkerHost host, IpcMessage message, CancellationToken ct) : IThreadPoolWorkItem
    {
        public void Execute()
        {
            if (ct.IsCancellationRequested)
                return;

            IpcMessage response;
            try
            {
                response = host.DispatchParallel(message);
            }
            catch (Exception ex)
            {
                response = CreateErrorResponse(message, ex);
            }

            try
            {
                ValueTask sendTask = host._connection.SendAsync(response, ct);
                if (sendTask.IsCompletedSuccessfully)
                {
                    sendTask.GetAwaiter().GetResult();
                }
                else
                {
                    _ = ObserveSendAsync(sendTask);
                }
            }
            catch (IOException) { }
            catch (OperationCanceledException) { }
        }

        private static async Task ObserveSendAsync(ValueTask sendTask)
        {
            try
            {
                await sendTask.ConfigureAwait(false);
            }
            catch (IOException) { }
            catch (OperationCanceledException) { }
        }
    }

    private static IpcMessage HandleShutdown(IpcMessage message)
    {
        return IpcMessage.CreateSimple(message.Id, MessageType.Shutdown);
    }

    public void Dispose()
    {
        _decodingHandler.Dispose();
        _previewEncoder.Dispose();
    }
}

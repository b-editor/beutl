using Beutl.FFmpegIpc.Protocol;
using Beutl.FFmpegIpc.Transport;
using Beutl.FFmpegWorker.Handlers;

namespace Beutl.FFmpegWorker;

internal sealed class WorkerHost(IpcConnection connection, TimeProvider? timeProvider = null) : IDisposable
{
    // Shorter than FFmpegWorkerProcess.s_gracefulExitTimeout (3 s) so handler disposal and process exit finish with headroom.
    private static readonly TimeSpan s_defaultParallelDrainTimeout = TimeSpan.FromSeconds(1);

    private readonly IpcConnection _connection = connection;
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private readonly DecodingHandler _decodingHandler = new();
    private readonly EncodingHandler _encodingHandler = new();
    private readonly CodecQueryHandler _codecQueryHandler = new();
    private readonly PreviewEncodingHandler _previewEncoder = new();
    private readonly PreviewDecodingHandler _previewDecoder = new();
    private readonly object _parallelGate = new();
    private readonly CancellationTokenSource _parallelCts = new();
    private int _inFlightParallel;
    private bool _stoppingParallel;
    private TaskCompletionSource? _parallelDrained;
    private long? _parallelDrainStartTimestamp;
    private int _disposed;
    private int _handlersDisposed;

    internal TimeSpan ParallelDrainTimeout { get; set; } = s_defaultParallelDrainTimeout;

    internal Func<IpcMessage, IpcMessage>? DispatchParallelOverride { get; set; }

    internal bool IsPreviewDecoderActiveForTest => _previewDecoder.IsActive;

    internal bool HandlersDisposedForTest => Volatile.Read(ref _handlersDisposed) != 0;

    internal int InFlightParallelCountForTest
    {
        get
        {
            lock (_parallelGate)
                return _inFlightParallel;
        }
    }

    public async Task RunAsync(CancellationToken ct)
    {
        using CancellationTokenRegistration ctRegistration = ct.UnsafeRegister(
            static state => ((WorkerHost)state!).CancelParallel(), this);

        try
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
                catch (ObjectDisposedException)
                {
                    break;
                }

                if (message == null)
                    break;

                // デコード系メッセージは並行処理可能（fire-and-forget で送信）
                if (IsParallelMessage(message.Type))
                {
                    StartParallel(message);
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
                catch (ObjectDisposedException)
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
        finally
        {
            await StopAndDrainParallelAsync().ConfigureAwait(false);
        }
    }

    private void StartParallel(IpcMessage msg)
    {
        CancellationToken parallelToken;
        lock (_parallelGate)
        {
            if (_stoppingParallel)
                return;
            _inFlightParallel++;
            parallelToken = _parallelCts.Token;
        }

        try
        {
            ThreadPool.UnsafeQueueUserWorkItem(new ParallelWorkItem(this, msg, parallelToken), preferLocal: false);
        }
        catch
        {
            CompleteParallel();
            throw;
        }
    }

    private void CancelParallel()
    {
        try
        {
            _parallelCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private (Task? WaitTask, long DrainStartTimestamp) BeginStoppingParallel()
    {
        Task? waitTask = null;
        long drainStartTimestamp;
        lock (_parallelGate)
        {
            _stoppingParallel = true;
            _parallelDrainStartTimestamp ??= _timeProvider.GetTimestamp();
            drainStartTimestamp = _parallelDrainStartTimestamp.Value;
            if (_inFlightParallel > 0)
            {
                _parallelDrained ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                waitTask = _parallelDrained.Task;
            }
        }

        CancelParallel();
        return (waitTask, drainStartTimestamp);
    }

    private TimeSpan GetRemainingDrainTime(long drainStartTimestamp)
    {
        TimeSpan timeout = ParallelDrainTimeout;
        if (timeout == Timeout.InfiniteTimeSpan)
            return Timeout.InfiniteTimeSpan;
        if (timeout <= TimeSpan.Zero)
            return TimeSpan.Zero;

        TimeSpan elapsed = _timeProvider.GetElapsedTime(drainStartTimestamp);
        TimeSpan remaining = timeout - elapsed;
        return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
    }

    private async Task<bool> StopAndDrainParallelAsync()
    {
        (Task? waitTask, long drainStartTimestamp) = BeginStoppingParallel();
        if (waitTask == null || waitTask.IsCompleted)
            return true;

        TimeSpan remaining = GetRemainingDrainTime(drainStartTimestamp);
        if (remaining <= TimeSpan.Zero && remaining != Timeout.InfiniteTimeSpan)
            return waitTask.IsCompleted;

        try
        {
            await waitTask.WaitAsync(remaining, _timeProvider).ConfigureAwait(false);
            return true;
        }
        catch (TimeoutException)
        {
            return waitTask.IsCompleted;
        }
    }

    private bool StopAndDrainParallelSync()
    {
        (Task? waitTask, long drainStartTimestamp) = BeginStoppingParallel();
        if (waitTask == null || waitTask.IsCompleted)
            return true;

        TimeSpan remaining = GetRemainingDrainTime(drainStartTimestamp);
        if (remaining <= TimeSpan.Zero && remaining != Timeout.InfiniteTimeSpan)
            return waitTask.IsCompleted;

        try
        {
            if (ReferenceEquals(_timeProvider, TimeProvider.System))
                return waitTask.Wait(remaining) || waitTask.IsCompleted;

            waitTask.WaitAsync(remaining, _timeProvider).GetAwaiter().GetResult();
            return true;
        }
        catch (TimeoutException)
        {
            return waitTask.IsCompleted;
        }
        catch (AggregateException)
        {
            return waitTask.IsCompleted;
        }
    }

    private void CompleteParallel()
    {
        TaskCompletionSource? drained = null;
        lock (_parallelGate)
        {
            if (--_inFlightParallel == 0 && _stoppingParallel)
            {
                drained = _parallelDrained;
            }
        }

        drained?.TrySetResult();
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

    private IpcMessage DispatchParallel(IpcMessage message)
    {
        if (DispatchParallelOverride is { } dispatchOverride)
            return dispatchOverride(message);

        return message.Type switch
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
    }

    private sealed class ParallelWorkItem(WorkerHost host, IpcMessage message, CancellationToken ct) : IThreadPoolWorkItem
    {
        public void Execute()
        {
            bool handedOff = false;
            try
            {
                if (ct.IsCancellationRequested)
                    return;

                IpcMessage response;
                try
                {
                    response = host.DispatchParallel(message);
                }
                catch (ObjectDisposedException)
                {
                    return;
                }
                catch (Exception ex)
                {
                    response = CreateErrorResponse(message, ex);
                }

                if (ct.IsCancellationRequested)
                    return;

                ValueTask sendTask = host._connection.SendAsync(response, ct);
                if (sendTask.IsCompletedSuccessfully)
                {
                    sendTask.GetAwaiter().GetResult();
                }
                else
                {
                    handedOff = true;
                    _ = ObserveSendAsync(host, sendTask);
                }
            }
            catch (IOException) { }
            catch (OperationCanceledException) { }
            catch (ObjectDisposedException) { }
            finally
            {
                if (!handedOff)
                    host.CompleteParallel();
            }
        }

        private static async Task ObserveSendAsync(WorkerHost host, ValueTask sendTask)
        {
            try
            {
                await sendTask.ConfigureAwait(false);
            }
            catch (IOException) { }
            catch (OperationCanceledException) { }
            catch (ObjectDisposedException) { }
            catch (Exception ex)
            {
                WorkerLog.Error("Unexpected error sending parallel IPC response.", ex);
            }
            finally
            {
                host.CompleteParallel();
            }
        }
    }

    private static IpcMessage HandleShutdown(IpcMessage message)
    {
        return IpcMessage.CreateSimple(message.Id, MessageType.Shutdown);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        bool drained = StopAndDrainParallelSync();
        if (!drained)
        {
            // Parallel work may still be touching native handler state; let process teardown reclaim it instead of racing with Dispose,
            // but unlink any remaining shared-memory backing names so unread reader buffers do not leak on Linux/macOS.
            WorkerLog.Warning(
                $"Skipping handler disposal on shutdown: parallel work did not drain within {ParallelDrainTimeout.TotalMilliseconds:0} ms (in-flight: {InFlightParallelCountForTest}).");
            _decodingHandler.UnlinkAllBackings();
            return;
        }

        DisposeHandlers();
    }

    internal void DisposeHandlersForTest()
    {
        DisposeHandlers();
    }

    private void DisposeHandlers()
    {
        if (Interlocked.Exchange(ref _handlersDisposed, 1) != 0)
            return;

        _decodingHandler.Dispose();
        _previewEncoder.Dispose();
        _previewDecoder.Dispose();
        _parallelCts.Dispose();
    }
}

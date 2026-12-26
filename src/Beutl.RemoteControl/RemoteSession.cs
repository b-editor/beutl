using System.Buffers;
using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text.Json;

namespace Beutl.RemoteControl;

// Called in arrival order on the session's reader, which waits until the handler first awaits; long work belongs
// after an await.
public delegate Task<JsonElement?> RemoteRequestHandler(
    RemoteSession session,
    string method,
    JsonElement? parameters,
    CancellationToken cancellationToken
);

public delegate void RemoteNotificationHandler(RemoteSession session, string method, JsonElement? parameters);

// Thrown by a request handler to answer with a JSON-RPC error, and by RequestAsync when the peer answered with one.
public sealed class RemoteRpcException(int code, string message, JsonElement? data = null) : Exception(message)
{
    public int Code { get; } = code;
    public JsonElement? ErrorData { get; } = data;
}

// A message would exceed RemoteProtocol.MaxMessageBytes. Nothing was sent.
public sealed class RemoteMessageTooLargeException(int size)
    : Exception($"The message is {size} bytes; the limit is {RemoteProtocol.MaxMessageBytes}.");

// The session ended before a response arrived. Its requests may or may not have run on the peer.
public sealed class RemoteSessionClosedException(string message) : Exception(message);

internal sealed record RemoteSessionOptions(TimeSpan ResumeWindow, int MaxUnackedMessages, TimeSpan AckDelay)
{
    internal const int AckEvery = 32;
}

// One logical conversation between a phone and a desktop. It outlives the transports under it: each message is
// numbered and kept until the peer acknowledges it, so after a reconnect, or a move from the relay to a DataChannel,
// both sides send again whatever the other has not received. JSON-RPC 2.0 runs on top.
public sealed class RemoteSession
{
    private readonly object _gate = new();
    private readonly RemoteSessionOptions _options;
    private readonly bool _isHost;
    private readonly Queue<RemoteDataMessage> _unacked = new();
    private readonly Dictionary<long, TaskCompletionSource<JsonElement>> _pending = [];
    private readonly Dictionary<string, CancellationTokenSource> _incoming = [];
    private RemoteLink? _link;
    private CancellationTokenSource? _expiry;
    private long _sent;
    private long _received;
    private int _unackedReceived;
    private bool _ackScheduled;
    private long _nextRequestId;
    private bool _closed;
    private IReadOnlyList<string> _capabilities = [];

    // Bodies in the order they were accepted, from whichever link. One reader dispatches them, so a move to another
    // link cannot let a later message overtake an earlier one.
    private readonly System.Threading.Channels.Channel<JsonElement> _dispatch =
        System.Threading.Channels.Channel.CreateUnbounded<JsonElement>(new() { SingleReader = true });
    private int _queued;

    internal RemoteSession(string id, RemotePublicKey peer, bool isHost, RemoteSessionOptions options)
    {
        Id = id;
        Peer = peer;
        _isHost = isHost;
        _options = options;
        _ = DispatchAsync();
    }

    public string Id { get; }

    // The other device's long-term key.
    public RemotePublicKey Peer { get; }

    public bool IsConnected
    {
        get
        {
            lock (_gate)
                return _link is not null;
        }
    }

    public bool IsClosed
    {
        get
        {
            lock (_gate)
                return _closed;
        }
    }

    public bool IsDirect
    {
        get
        {
            lock (_gate)
                return _link?.IsDirect ?? false;
        }
    }

    public bool IsInitialized { get; private set; }

    public int ProtocolVersion { get; private set; }

    public IReadOnlyList<string> Capabilities
    {
        get
        {
            lock (_gate)
                return _capabilities;
        }
    }

    public RemotePeerInfo? PeerInfo { get; private set; }

    public RemoteRequestHandler? RequestHandler { get; set; }

    public RemoteNotificationHandler? NotificationHandler { get; set; }

    // The transport under the session ended. A client should reconnect; a host waits for the client to resume.
    public event EventHandler? Disconnected;

    // The session ended for good. Requests in flight have failed with RemoteSessionClosedException.
    public event EventHandler<string?>? Closed;

    internal long Received
    {
        get
        {
            lock (_gate)
                return _received;
        }
    }

    internal int UnacknowledgedCount
    {
        get
        {
            lock (_gate)
                return _unacked.Count;
        }
    }

    internal Func<RemoteSession, RemoteInitializeParams, RemoteInitializeResult>? Initialize { get; set; }

    public bool Supports(string capability) => Capabilities.Contains(capability, StringComparer.Ordinal);

    internal static string NewId() => Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(16));

    public async Task<JsonElement> RequestAsync(
        string method,
        JsonElement? parameters,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        long id = Interlocked.Increment(ref _nextRequestId);
        var completion = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            if (_closed)
                throw new RemoteSessionClosedException("The session has closed.");
            _pending[id] = completion;
        }
        try
        {
            Send(JsonRpc.Request(id, method, parameters));
            return await completion.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            Notify(RemoteProtocol.CancelRequestMethod, RemoteJson.ToElement(new { id }));
            throw;
        }
        finally
        {
            lock (_gate)
                _pending.Remove(id);
        }
    }

    public async Task<TResult> RequestAsync<TParams, TResult>(
        string method,
        TParams parameters,
        CancellationToken cancellationToken = default
    )
    {
        JsonElement result = await RequestAsync(method, RemoteJson.ToElement(parameters), cancellationToken)
            .ConfigureAwait(false);
        return result.Deserialize<TResult>(RemoteJson.Options)
            ?? throw new RemoteRpcException(RemoteErrorCodes.InternalError, $"{method} returned null.");
    }

    public void Notify(string method, JsonElement? parameters)
    {
        lock (_gate)
        {
            if (_closed)
                return;
        }
        Send(JsonRpc.Notification(method, parameters));
    }

    // Skips the serialization once the session has closed.
    public void NotifyAs<TParams>(string method, TParams parameters)
    {
        if (IsClosed)
            return;
        Notify(method, RemoteJson.ToElement(parameters));
    }

    // Ends the session on both sides. Requests in flight on either side fail.
    public Task CloseAsync(string? reason = null) => CloseCoreAsync(reason, notifyPeer: true);

    internal async Task InitializeClientAsync(RemoteInitializeParams parameters, CancellationToken cancellationToken)
    {
        var result = await RequestAsync<RemoteInitializeParams, RemoteInitializeResult>(
                RemoteProtocol.InitializeMethod,
                parameters,
                cancellationToken
            )
            .ConfigureAwait(false);
        if (
            result.ProtocolVersion < parameters.MinProtocolVersion
            || result.ProtocolVersion > parameters.ProtocolVersion
        )
            throw new RemoteProtocolException(
                $"The host chose protocol version {result.ProtocolVersion}, which this client does not speak."
            );
        Initialized(
            result with
            {
                Capabilities = result.Capabilities.Where(parameters.Capabilities.Contains).ToArray(),
            },
            result.Host
        );
    }

    internal void ResetInitialization()
    {
        IsInitialized = false;
        lock (_gate)
            _capabilities = [];
    }

    internal void Initialized(RemoteInitializeResult result, RemotePeerInfo peer)
    {
        lock (_gate)
            _capabilities = result.Capabilities;
        ProtocolVersion = result.ProtocolVersion;
        PeerInfo = peer;
        IsInitialized = true;
    }

    // Moves the session onto a link. Messages the peer has acknowledged (peerReceived) are dropped and the rest are
    // sent again on the new link, after `opened` when the host attaches. Any earlier link is closed.
    internal void Attach(RemoteLink link, long peerReceived, bool? hostResumed = null)
    {
        RemoteLink? previous;
        lock (_gate)
        {
            if (_closed)
            {
                _ = link.DisposeAsync().AsTask();
                throw new RemoteSessionClosedException("The session has closed.");
            }
            if (peerReceived > _sent)
            {
                // The peer claims messages that were never sent. Refuse the link and leave the session as it was.
                _ = link.DisposeAsync().AsTask();
                throw new RemoteProtocolException("The peer acknowledged messages that were never sent.");
            }
            previous = _link;
            _link = link;
            _expiry?.Cancel();
            _expiry = null;
            if (hostResumed is { } resumed)
                link.Post(new RemoteOpenedMessage(Id, resumed, _received));
            DropAcknowledged(peerReceived);
            foreach (var message in _unacked)
                link.Post(message with { Ack = _received });
            _unackedReceived = 0;
        }
        if (previous is not null)
            _ = previous.DisposeAsync().AsTask();
        _ = PumpAsync(link);
    }

    // Stops using the current link without ending the session, as a client does before it reconnects.
    internal async Task DetachAsync()
    {
        RemoteLink? link;
        lock (_gate)
        {
            link = _link;
            _link = null;
        }
        if (link is not null)
            await link.DisposeAsync().ConfigureAwait(false);
    }

    // With expiry, closes only while that expiry is still the current one: a resume in the meantime keeps the session.
    internal Task CloseCoreAsync(string? reason, bool notifyPeer, CancellationTokenSource? expiry = null)
    {
        RemoteLink? link;
        TaskCompletionSource<JsonElement>[] pending;
        CancellationTokenSource[] incoming;
        lock (_gate)
        {
            if (_closed || (expiry is not null && _expiry != expiry))
                return Task.CompletedTask;
            _closed = true;
            link = _link;
            _link = null;
            if (notifyPeer)
                link?.Post(new RemoteCloseMessage(reason));
            pending = [.. _pending.Values];
            incoming = [.. _incoming.Values];
            _pending.Clear();
            _incoming.Clear();
            _unacked.Clear();
            _expiry?.Cancel();
            _expiry = null;
            _dispatch.Writer.TryComplete();
        }
        var error = new RemoteSessionClosedException(
            reason is null ? "The session has closed." : $"The session has closed: {reason}"
        );
        foreach (var completion in pending)
            completion.TrySetException(error);
        foreach (var cancellation in incoming)
            Cancel(cancellation);
        Task closing = link?.CloseAsync(TimeSpan.FromSeconds(2)) ?? Task.CompletedTask;
        try
        {
            Closed?.Invoke(this, reason);
        }
        catch (Exception)
        {
            // A subscriber's failure must not keep the session half closed.
        }
        return closing;
    }

    private void Send(JsonElement body)
    {
        int size = RemoteJson.Utf8Length(body);
        if (size > RemoteProtocol.MaxMessageBytes)
            throw new RemoteMessageTooLargeException(size);
        bool overflow;
        lock (_gate)
        {
            if (_closed)
                return;
            var message = new RemoteDataMessage(++_sent, _received, body);
            _unacked.Enqueue(message);
            _unackedReceived = 0;
            _link?.Post(message);
            overflow = _unacked.Count > _options.MaxUnackedMessages;
        }
        // The peer has been away so long that keeping everything for it would grow without bound. Ending the session
        // makes the client start a new one and fetch the state again.
        if (overflow)
            _ = CloseCoreAsync("Too many unacknowledged messages.", notifyPeer: true);
    }

    private void DropAcknowledged(long ack)
    {
        while (_unacked.TryPeek(out var message) && message.Seq <= ack)
            _unacked.Dequeue();
    }

    private async Task PumpAsync(RemoteLink link)
    {
        try
        {
            while (await link.ReceiveAsync().ConfigureAwait(false) is { } message)
            {
                string? closeReason = null;
                bool close = false;
                bool notifyPeer = false;
                lock (_gate)
                {
                    if (_link != link)
                        return;
                    switch (message)
                    {
                        case RemoteDataMessage data:
                            Acknowledge(data.Ack);
                            if (data.Seq <= _received)
                                break;
                            if (data.Seq != _received + 1)
                                throw new RemoteProtocolException($"Expected message {_received + 1}, got {data.Seq}.");
                            _received = data.Seq;
                            // Handlers that fall this far behind would let the queue grow without bound.
                            if (Interlocked.Increment(ref _queued) > _options.MaxUnackedMessages)
                            {
                                close = true;
                                closeReason = "Too many messages waiting for their handlers.";
                                notifyPeer = true;
                                break;
                            }
                            _dispatch.Writer.TryWrite(data.Body);
                            ScheduleAck();
                            break;
                        case RemoteAckMessage ack:
                            Acknowledge(ack.Ack);
                            break;
                        case RemoteCloseMessage peerClose:
                            close = true;
                            closeReason = peerClose.Reason;
                            break;
                        default:
                            throw new RemoteProtocolException(
                                $"Unexpected {message.GetType().Name} on an open session."
                            );
                    }
                }
                if (close)
                {
                    await CloseCoreAsync(closeReason ?? "Closed by the peer.", notifyPeer).ConfigureAwait(false);
                    return;
                }
            }
        }
        catch (Exception)
        {
            // A broken frame ends this link only. The session resumes on the next one.
        }
        finally
        {
            await OnLinkEndedAsync(link).ConfigureAwait(false);
        }
    }

    private void Acknowledge(long ack)
    {
        if (ack > _sent)
            throw new RemoteProtocolException("The peer acknowledged messages that were never sent.");
        DropAcknowledged(ack);
    }

    private void ScheduleAck()
    {
        if (++_unackedReceived >= RemoteSessionOptions.AckEvery)
        {
            _link?.Post(new RemoteAckMessage(_received));
            _unackedReceived = 0;
            return;
        }
        if (_ackScheduled)
            return;
        _ackScheduled = true;
        _ = FlushAckAsync();
    }

    private async Task FlushAckAsync()
    {
        await Task.Delay(_options.AckDelay).ConfigureAwait(false);
        lock (_gate)
        {
            _ackScheduled = false;
            if (_unackedReceived == 0 || _link is null)
                return;
            _link.Post(new RemoteAckMessage(_received));
            _unackedReceived = 0;
        }
    }

    private async Task OnLinkEndedAsync(RemoteLink link)
    {
        bool lost;
        CancellationTokenSource? expiry = null;
        lock (_gate)
        {
            lost = _link == link;
            if (lost)
            {
                _link = null;
                if (_isHost && !_closed)
                    _expiry = expiry = new CancellationTokenSource();
            }
        }
        if (expiry is not null)
            _ = ExpireAsync(expiry);
        try
        {
            await link.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception)
        {
            // The link is gone either way.
        }
        if (lost)
            RaiseDisconnected();
    }

    // Tells the application the session has no link, unless one was attached again meanwhile.
    internal void RaiseDisconnected()
    {
        lock (_gate)
        {
            if (_link is not null || _closed)
                return;
        }
        try
        {
            Disconnected?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception)
        {
            // A subscriber's failure must not stop the session from waiting for a resume.
        }
    }

    private async Task ExpireAsync(CancellationTokenSource expiry)
    {
        try
        {
            await Task.Delay(_options.ResumeWindow, expiry.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        await CloseCoreAsync("The client did not come back.", notifyPeer: false, expiry).ConfigureAwait(false);
    }

    private async Task DispatchAsync()
    {
        // A request handler runs until its first await before the next message.
        await foreach (JsonElement body in _dispatch.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            Interlocked.Decrement(ref _queued);
            // What was queued before a close, such as a revocation, never reaches the handlers; it is only drained.
            if (IsClosed)
                continue;
            try
            {
                Dispatch(body);
            }
            catch (Exception)
            {
                // Handlers report their own failures; one message must not stop the rest.
            }
        }
    }

    private void Dispatch(JsonElement body)
    {
        if (
            body.ValueKind != JsonValueKind.Object
            || !body.TryGetProperty("jsonrpc", out var version)
            || version.ValueKind != JsonValueKind.String
            || version.GetString() != "2.0"
        )
        {
            Send(JsonRpc.Error(null, RemoteErrorCodes.InvalidRequest, "Not a JSON-RPC 2.0 object."));
            return;
        }

        bool hasId = body.TryGetProperty("id", out var id);
        if (body.TryGetProperty("method", out var methodElement))
        {
            if (methodElement.ValueKind != JsonValueKind.String)
            {
                if (hasId)
                    Send(JsonRpc.Error(id, RemoteErrorCodes.InvalidRequest, "The method is not a string."));
                return;
            }
            string method = methodElement.GetString()!;
            JsonElement? parameters = body.TryGetProperty("params", out var p) ? p : null;
            if (hasId)
            {
                if (id.ValueKind is not (JsonValueKind.Number or JsonValueKind.String))
                {
                    Send(JsonRpc.Error(null, RemoteErrorCodes.InvalidRequest, "The id is not a number or a string."));
                    return;
                }
                _ = HandleRequestAsync(id, method, parameters);
            }
            else
            {
                HandleNotification(method, parameters);
            }
            return;
        }

        if (hasId && id.ValueKind == JsonValueKind.Number && id.TryGetInt64(out long responseId))
        {
            TaskCompletionSource<JsonElement>? completion;
            lock (_gate)
                _pending.Remove(responseId, out completion);
            if (completion is null)
                return;
            if (body.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object)
            {
                RemoteRpcError? parsed = null;
                try
                {
                    parsed = error.Deserialize<RemoteRpcError>(RemoteJson.Options);
                }
                catch (JsonException) { }
                completion.TrySetException(
                    parsed is null
                        ? new RemoteRpcException(RemoteErrorCodes.InternalError, "The peer sent a malformed error.")
                        : new RemoteRpcException(parsed.Code, parsed.Message, parsed.Data)
                );
            }
            else if (body.TryGetProperty("result", out var result))
            {
                completion.TrySetResult(result);
            }
            else
            {
                completion.TrySetException(
                    new RemoteRpcException(
                        RemoteErrorCodes.InternalError,
                        "The peer sent a response with neither result nor error."
                    )
                );
            }
        }
    }

    // A request can finish and dispose its source between the lookup and the cancel.
    private static void Cancel(CancellationTokenSource? cancellation)
    {
        try
        {
            cancellation?.Cancel();
        }
        catch (Exception)
        {
            // Disposed meanwhile, or a callback threw; neither may stop the other cancellations.
        }
    }

    private void HandleNotification(string method, JsonElement? parameters)
    {
        if (method == RemoteProtocol.CancelRequestMethod)
        {
            if (parameters is { ValueKind: JsonValueKind.Object } value && value.TryGetProperty("id", out var id))
            {
                CancellationTokenSource? cancellation;
                lock (_gate)
                    _incoming.TryGetValue(id.GetRawText(), out cancellation);
                Cancel(cancellation);
            }
            return;
        }
        // Before initialize, the host does not know which features the client may use.
        if (_isHost && !IsInitialized)
            return;
        try
        {
            NotificationHandler?.Invoke(this, method, parameters);
        }
        catch (Exception)
        {
            // A notification has no response to carry the failure; the handler logs its own errors.
        }
    }

    private async Task HandleRequestAsync(JsonElement id, string method, JsonElement? parameters)
    {
        if (_isHost && method == RemoteProtocol.InitializeMethod)
        {
            Send(HandleInitialize(id, parameters));
            return;
        }
        if (_isHost && !IsInitialized)
        {
            Send(JsonRpc.Error(id, RemoteErrorCodes.NotInitialized, "Call initialize first."));
            return;
        }
        RemoteRequestHandler? handler = RequestHandler;
        if (handler is null)
        {
            Send(JsonRpc.Error(id, RemoteErrorCodes.MethodNotFound, $"Unknown method: {method}"));
            return;
        }

        string key = id.GetRawText();
        using var cancellation = new CancellationTokenSource();
        bool duplicate;
        lock (_gate)
        {
            if (_closed)
                return;
            duplicate = !_incoming.TryAdd(key, cancellation);
        }
        if (duplicate)
        {
            Send(JsonRpc.Error(id, RemoteErrorCodes.InvalidRequest, "A request with this id is still running."));
            return;
        }
        JsonElement response;
        try
        {
            JsonElement? result = await handler(this, method, parameters, cancellation.Token).ConfigureAwait(false);
            response = JsonRpc.Result(id, result);
        }
        catch (RemoteRpcException ex)
        {
            response = JsonRpc.Error(id, ex.Code, ex.Message, ex.ErrorData);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            response = JsonRpc.Error(id, RemoteErrorCodes.RequestCancelled, "The request was cancelled.");
        }
        catch (Exception)
        {
            // Exception text can name local paths, so the peer gets only the code. The handler logs the details.
            response = JsonRpc.Error(id, RemoteErrorCodes.InternalError, "The request failed.");
        }
        finally
        {
            lock (_gate)
                if (_incoming.TryGetValue(key, out var current) && current == cancellation)
                    _incoming.Remove(key);
        }
        // A result, or an error's message and data, can be too large to send; the caller then gets a small error.
        if (RemoteJson.Utf8Length(response) > RemoteProtocol.MaxMessageBytes)
            response = JsonRpc.Error(id, RemoteErrorCodes.InternalError, "The response is too large.");
        Send(response);
    }

    private JsonElement HandleInitialize(JsonElement id, JsonElement? parameters)
    {
        if (IsInitialized)
            return JsonRpc.Error(id, RemoteErrorCodes.InvalidRequest, "The session is already initialized.");
        RemoteInitializeParams? request;
        try
        {
            request = RemoteJson.FromElement<RemoteInitializeParams>(parameters);
        }
        catch (JsonException)
        {
            request = null;
        }
        if (request is null)
            return JsonRpc.Error(id, RemoteErrorCodes.InvalidParams, "initialize needs RemoteInitializeParams.");
        if (Initialize is not { } initialize)
            return JsonRpc.Error(id, RemoteErrorCodes.InternalError, "The host cannot initialize sessions.");

        try
        {
            return JsonRpc.Result(id, RemoteJson.ToElement(initialize(this, request)));
        }
        catch (RemoteRpcException ex)
        {
            return JsonRpc.Error(id, ex.Code, ex.Message, ex.ErrorData);
        }
    }

    // Builds JSON-RPC 2.0 objects. A result is written even when it is null, which the specification requires.
    private static class JsonRpc
    {
        internal static JsonElement Request(long id, string method, JsonElement? parameters) =>
            Write(writer =>
            {
                writer.WriteNumber("id", id);
                writer.WriteString("method", method);
                if (parameters is { } value)
                {
                    writer.WritePropertyName("params");
                    value.WriteTo(writer);
                }
            });

        internal static JsonElement Notification(string method, JsonElement? parameters) =>
            Write(writer =>
            {
                writer.WriteString("method", method);
                if (parameters is { } value)
                {
                    writer.WritePropertyName("params");
                    value.WriteTo(writer);
                }
            });

        internal static JsonElement Result(JsonElement id, JsonElement? result) =>
            Write(writer =>
            {
                writer.WritePropertyName("id");
                id.WriteTo(writer);
                writer.WritePropertyName("result");
                if (result is { } value)
                    value.WriteTo(writer);
                else
                    writer.WriteNullValue();
            });

        internal static JsonElement Error(JsonElement? id, int code, string message, JsonElement? data = null) =>
            Write(writer =>
            {
                writer.WritePropertyName("id");
                if (id is { } value)
                    value.WriteTo(writer);
                else
                    writer.WriteNullValue();
                writer.WriteStartObject("error");
                writer.WriteNumber("code", code);
                writer.WriteString("message", message);
                if (data is { } extra)
                {
                    writer.WritePropertyName("data");
                    extra.WriteTo(writer);
                }
                writer.WriteEndObject();
            });

        private static JsonElement Write(Action<Utf8JsonWriter> members)
        {
            var buffer = new ArrayBufferWriter<byte>();
            using (var writer = new Utf8JsonWriter(buffer))
            {
                writer.WriteStartObject();
                writer.WriteString("jsonrpc", "2.0");
                members(writer);
                writer.WriteEndObject();
            }
            using var document = JsonDocument.Parse(buffer.WrittenMemory);
            return document.RootElement.Clone();
        }
    }
}

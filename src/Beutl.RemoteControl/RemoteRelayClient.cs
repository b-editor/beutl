using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;

namespace Beutl.RemoteControl;

// A device of the same account that the relay lists as online.
public sealed record RemoteRelayPeer(
    [property: JsonPropertyName("role")] string Role,
    [property: JsonPropertyName("key")] string Key,
    [property: JsonPropertyName("fingerprint")] string Fingerprint,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("platform")] string Platform,
    [property: JsonPropertyName("version")] string Version)
{
    // The role of a desktop. A phone has the role "client".
    public const string HostRole = "host";
}

// This device's socket to the Beutl Web relay. The relay forwards frames between the devices of one account and lists
// which of them are online (docs/remote-control/README.md, "Beutl Web relay"). Each (peer, connection ID) pair is one
// transport; a frame on a pair this side has not seen opens a new one, as a phone's hello does.
public sealed class RemoteRelayClient : IAsyncDisposable
{
    // Above this the relay closes the socket.
    internal const int MaxMessageBytes = 512 * 1024;
    // The relay closes an older socket with this when the same device key connects again.
    public const int ReplacedCloseCode = 4000;

    private readonly object _gate = new();
    private readonly WebSocket _socket;
    private readonly Channel<byte[]> _outgoing = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions { SingleReader = true });
    private readonly Dictionary<(string Peer, string Connection), RemoteRelayTransport> _transports = [];
    private readonly CancellationTokenSource _stop = new();
    // Connections of earlier sockets that their peers have not been told about yet. Only the sending loop uses it.
    private readonly Queue<(string Peer, string Connection)> _leftOpen;
    private IReadOnlyList<(string Peer, string Connection)> _lost;
    private IReadOnlyList<RemoteRelayPeer> _peers = [];
    // Messages posted and not yet handed to the socket.
    private int _unsent;
    private Task? _completion;
    private int? _closeStatus;

    public RemoteRelayClient(WebSocket socket) : this(socket, [])
    {
    }

    // leftOpen are the LostConnections of this device's socket before. Their peers are told first that they have ended.
    internal RemoteRelayClient(WebSocket socket, IReadOnlyList<(string Peer, string Connection)> leftOpen)
    {
        _socket = socket;
        _leftOpen = new(leftOpen);
        _lost = leftOpen;
    }

    public IReadOnlyList<RemoteRelayPeer> Peers { get { lock (_gate) return _peers; } }

    // Completes when the socket has closed, for whatever reason; a socket that has not been started is complete.
    public Task Completion { get { lock (_gate) return _completion ?? Task.CompletedTask; } }

    // The close code the relay sent, such as ReplacedCloseCode, or null when the socket was dropped.
    public int? CloseStatus { get { lock (_gate) return _closeStatus; } }

    // Once the socket has closed: the connections that were open then, whose peers may not know that they have ended.
    internal IReadOnlyList<(string Peer, string Connection)> LostConnections { get { lock (_gate) return _lost; } }

    // Starts receiving and sending. Subscribe to the events first; a socket that is not started receives nothing.
    public Task Start()
    {
        lock (_gate)
        {
            return _completion ??= RunAsync();
        }
    }

    // A peer sent the first frame of a new connection. The handler takes ownership of the transport.
    public event Action<RemoteRelayTransport>? TransportOpened;

    public event Action? PeersChanged;

    // Starts a connection to a peer, as a phone does and a computer that uses another one.
    public RemoteRelayTransport Open(string peerFingerprint)
    {
        var transport = new RemoteRelayTransport(this, peerFingerprint, RemoteSession.NewId());
        lock (_gate) _transports[(transport.Peer, transport.Connection)] = transport;
        return transport;
    }

    // Waits until what is queued has been handed to the socket, or the timeout passes.
    public async Task FlushAsync(TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (Volatile.Read(ref _unsent) > 0 && !Completion.IsCompleted
            && DateTime.UtcNow < deadline)
            await Task.Delay(10).ConfigureAwait(false);
    }

    internal bool Post(object envelope)
    {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(envelope);
        if (bytes.Length > MaxMessageBytes) return false;
        Interlocked.Increment(ref _unsent);
        if (_outgoing.Writer.TryWrite(bytes)) return true;
        Interlocked.Decrement(ref _unsent);
        return false;
    }

    internal void Forget(RemoteRelayTransport transport, bool notifyPeer)
    {
        bool removed;
        lock (_gate) removed = _transports.Remove((transport.Peer, transport.Connection), out var current) && current == transport;
        if (removed && notifyPeer) Post(CloseEnvelope(transport.Peer, transport.Connection));
    }

    private static object CloseEnvelope(string peer, string connection) => new { type = "close", to = peer, connection };

    private async Task RunAsync()
    {
        // Start holds the lock. What has arrived already would be received at once, and its handlers would run under it.
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        Task send = SendAsync();
        try
        {
            await ReceiveAsync().ConfigureAwait(false);
        }
        catch (Exception)
        {
            // The relay went away or sent something this client cannot read. Either way, this socket is done.
        }
        finally
        {
            _stop.Cancel();
            _outgoing.Writer.TryComplete();
            try { await send.ConfigureAwait(false); }
            catch (Exception) { }
            RemoteRelayTransport[] transports;
            lock (_gate)
            {
                transports = [.. _transports.Values];
                _lost = [.. _leftOpen, .. _transports.Keys];
                _transports.Clear();
                _peers = [];
            }
            foreach (var transport in transports) transport.Complete();
            _socket.Abort();
            _socket.Dispose();
        }
    }

    private async Task SendAsync()
    {
        try
        {
            while (_leftOpen.TryPeek(out var ended))
            {
                byte[] close = JsonSerializer.SerializeToUtf8Bytes(CloseEnvelope(ended.Peer, ended.Connection));
                await _socket.SendAsync(close, WebSocketMessageType.Text, true, _stop.Token).ConfigureAwait(false);
                _leftOpen.Dequeue();
            }
            await foreach (byte[] bytes in _outgoing.Reader.ReadAllAsync(_stop.Token).ConfigureAwait(false))
            {
                await _socket.SendAsync(bytes, WebSocketMessageType.Text, true, _stop.Token).ConfigureAwait(false);
                Interlocked.Decrement(ref _unsent);
            }
        }
        finally
        {
            // A failed send ends the socket, which ends the receive loop.
            _stop.Cancel();
        }
    }

    private async Task ReceiveAsync()
    {
        byte[] buffer = new byte[64 * 1024];
        using var message = new MemoryStream();
        while (!_stop.IsCancellationRequested)
        {
            message.SetLength(0);
            ValueWebSocketReceiveResult result;
            do
            {
                result = await _socket.ReceiveAsync(buffer.AsMemory(), _stop.Token).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    int? status = _socket.CloseStatus is { } closeStatus ? (int)closeStatus : null;
                    lock (_gate) _closeStatus = status;
                    return;
                }
                message.Write(buffer, 0, result.Count);
                if (message.Length > MaxMessageBytes * 2) throw new InvalidDataException("A relay message is too large.");
            } while (!result.EndOfMessage);
            if (result.MessageType != WebSocketMessageType.Text) continue;
            using JsonDocument document = JsonDocument.Parse(message.GetBuffer().AsMemory(0, (int)message.Length));
            Handle(document.RootElement);
        }
    }

    private void Handle(JsonElement envelope)
    {
        if (envelope.ValueKind != JsonValueKind.Object || !envelope.TryGetProperty("type", out var typeElement)) return;
        string? type = typeElement.ValueKind == JsonValueKind.String ? typeElement.GetString() : null;
        switch (type)
        {
            case "peers":
                OnPeers(envelope.GetProperty("peers").Deserialize<RemoteRelayPeer[]>() ?? []);
                break;
            case "frame" when Read(envelope, "from") is { } from && Read(envelope, "connection") is { } connection
                && Read(envelope, "frame") is { } frame:
                RemoteRelayTransport? transport;
                bool opened = false;
                lock (_gate)
                {
                    if (!_transports.TryGetValue((from, connection), out transport))
                    {
                        transport = new RemoteRelayTransport(this, from, connection);
                        _transports[(from, connection)] = transport;
                        opened = true;
                    }
                }
                transport.Deliver(frame);
                if (opened)
                {
                    if (TransportOpened is { } handler) handler(transport);
                    else _ = transport.DisposeAsync().AsTask();
                }
                break;
            case "close" when Read(envelope, "from") is { } from && Read(envelope, "connection") is { } connection:
                End(from, connection);
                break;
            case "unreachable" when Read(envelope, "to") is { } to && Read(envelope, "connection") is { } connection:
                End(to, connection);
                break;
        }
    }

    private void OnPeers(RemoteRelayPeer[] peers)
    {
        RemoteRelayTransport[] gone;
        lock (_gate)
        {
            _peers = peers;
            var online = peers.Select(peer => peer.Fingerprint).ToHashSet(StringComparer.Ordinal);
            gone = _transports.Values.Where(transport => !online.Contains(transport.Peer)).ToArray();
            foreach (var transport in gone) _transports.Remove((transport.Peer, transport.Connection));
        }
        // A peer that left cannot answer on its connections any more.
        foreach (var transport in gone) transport.Complete();
        PeersChanged?.Invoke();
    }

    private void End(string peer, string connection)
    {
        RemoteRelayTransport? transport;
        lock (_gate) _transports.Remove((peer, connection), out transport);
        transport?.Complete();
    }

    private static string? Read(JsonElement envelope, string name)
        => envelope.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        _socket.Abort();
        await Completion.ConfigureAwait(false);
    }
}

// One connection to one peer through the relay.
public sealed class RemoteRelayTransport : IRemoteTransport
{
    private readonly RemoteRelayClient _owner;
    private readonly Channel<string> _incoming = Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleWriter = true });
    private int _closed;

    internal RemoteRelayTransport(RemoteRelayClient owner, string peer, string connection)
    {
        _owner = owner;
        Peer = peer;
        Connection = connection;
    }

    // The peer's key fingerprint.
    public string Peer { get; }

    public string Connection { get; }

    public ValueTask SendAsync(string frame, CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _closed) != 0) throw new IOException("The relay connection is closed.");
        if (!_owner.Post(new { type = "frame", to = Peer, connection = Connection, frame }))
            throw new IOException("The relay connection cannot carry this frame.");
        return ValueTask.CompletedTask;
    }

    public async ValueTask<string?> ReceiveAsync(CancellationToken cancellationToken)
    {
        try { return await _incoming.Reader.ReadAsync(cancellationToken).ConfigureAwait(false); }
        catch (ChannelClosedException) { return null; }
    }

    internal void Deliver(string frame) => _incoming.Writer.TryWrite(frame);

    // The peer, the relay or the socket ended the connection.
    internal void Complete()
    {
        Interlocked.Exchange(ref _closed, 1);
        _incoming.Writer.TryComplete();
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _closed, 1) == 0)
        {
            _incoming.Writer.TryComplete();
            _owner.Forget(this, notifyPeer: true);
        }
        return ValueTask.CompletedTask;
    }
}

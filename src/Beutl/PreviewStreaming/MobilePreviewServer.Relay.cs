using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Beutl.Api;
using Beutl.Logging;
using Microsoft.Extensions.Logging;

namespace Beutl.PreviewStreaming;

internal sealed partial class MobilePreviewServer
{
    private (string Id, string Address)[] _relayClients = [];
    private Client? _relay;
    private Task _relayTask = Task.CompletedTask;
    internal event EventHandler? RelayDisconnected;

    internal static async Task<MobilePreviewServer> StartAsync(PreviewSessionResponse session,
        CancellationToken cancellationToken = default, Func<int, int, bool, StreamSettings, IPreviewEncoder>? createEncoder = null,
        Func<IPreviewEncoder>? createAudioEncoder = null)
    {
        var server = new MobilePreviewServer()
        {
            Endpoint = session.ViewerUrl,
            _pairingCode = session.PairingCode,
            _codeExpires = session.CodeExpires,
            _relayClients = []
        };
        if (createEncoder is not null) server._createEncoder = createEncoder;
        if (createAudioEncoder is not null) server._createAudioEncoder = createAudioEncoder;
        var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Authorization", "Bearer " + session.PublisherToken);
        socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(15);
        socket.Options.KeepAliveTimeout = TimeSpan.FromSeconds(15);
        try
        {
            await socket.ConnectAsync(session.PublisherUrl, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            var client = new Client(socket);
            server._relay = client;
            server._encoderTask = Task.Run(server.EncodeFramesAsync);
            server._audioTask = Task.Run(server.EncodeAudioAsync);
            server._relayTask = server.RunRelayAsync(client);
            return server;
        }
        catch
        {
            socket.Dispose();
            await server.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    // A server for one viewer that signals over the remote control channel (preview/offer): no Beutl Web room, no
    // pairing. The viewer is connected for as long as the server runs; signal receives what goes to it.
    internal static MobilePreviewServer StartDirect(string viewerId, Action<string, JsonElement> signal,
        Func<int, int, bool, StreamSettings, IPreviewEncoder>? createEncoder = null)
    {
        var server = new MobilePreviewServer
        {
            Endpoint = new Uri("beutl-remote:" + Uri.EscapeDataString(viewerId)),
            _directSignals = signal,
            _relayClients = [(viewerId, "")]
        };
        if (createEncoder is not null) server._createEncoder = createEncoder;
        server._paired[viewerId] = "";
        server._encoderTask = Task.Run(server.EncodeFramesAsync);
        server._audioTask = Task.Run(server.EncodeAudioAsync);
        return server;
    }

    private async Task RunRelayAsync(Client client)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        try { await RunClientAsync(client, cancellation).ConfigureAwait(false); }
        catch (Exception ex)
        {
            Log.CreateLogger<MobilePreviewServer>().LogWarning(ex, "Mobile preview relay disconnected.");
        }
        finally
        {
            client.Socket.Dispose();
            lock (_gate)
            {
                _relayClients = [];
                _peers.Clear();
                _relay = null;
                _paired.Clear();
            }
            if (UpdateHdrDemand()) HdrDemandChanged?.Invoke(this, EventArgs.Empty);
            ClientsChanged?.Invoke(this, EventArgs.Empty);
            if (!_stop.IsCancellationRequested) RelayDisconnected?.Invoke(this, EventArgs.Empty);
        }
    }

    private void SendRelayControl(object control)
    {
        lock (_gate)
        {
            if (_relay is { } client)
                client.Controls.Writer.TryWrite(JsonSerializer.Serialize(control));
        }
    }

    private async Task HandleRelayMessageAsync(JsonElement message, CancellationToken ct)
    {
        if (message.TryGetProperty("clients", out var clients))
        {
            var snapshot = clients.EnumerateArray().Select(c => (
                c.GetProperty("id").GetString()!, c.GetProperty("address").GetString()!)).ToArray();
            string[] removed;
            lock (_gate)
            {
                removed = _peers.Keys.Except(snapshot.Select(c => c.Item1)).ToArray();
                _relayClients = snapshot;
                if (snapshot.Length == 0)
                {
                    _latest?.Dispose();
                    _latest = null;
                }
                _paired.Clear();
                foreach (var device in message.TryGetProperty("paired", out var paired) ? paired.EnumerateArray() : clients.EnumerateArray())
                    _paired[device.GetProperty("id").GetString()!] = device.GetProperty("address").GetString()!;
            }
            foreach (string id in removed) await RemovePeerAsync(id).ConfigureAwait(false);
            ClientsChanged?.Invoke(this, EventArgs.Empty);
        }
        else if (message.TryGetProperty("signal", out var signal))
            await HandleSignalAsync(message.GetProperty("id").GetString()!, signal, ct).ConfigureAwait(false);
    }

    private async Task RunClientAsync(Client client, CancellationTokenSource cancellation)
    {
        var token = cancellation.Token;
        Task send = SendControlsAsync();
        Task receive = ReceiveAsync();
        try { await Task.WhenAny(send, receive); }
        finally
        {
            cancellation.Cancel();
            client.Socket.Abort();
            try { await Task.WhenAll(send, receive); }
            catch (Exception ex) when (ex is WebSocketException or OperationCanceledException) { }
        }

        async Task SendControlsAsync()
        {
            await foreach (string control in client.Controls.Reader.ReadAllAsync(token))
                await client.Socket.SendAsync(Encoding.UTF8.GetBytes(control).AsMemory(), WebSocketMessageType.Text, true, token);
        }

        async Task ReceiveAsync()
        {
            byte[] buffer = new byte[64 * 1024];
            while (!token.IsCancellationRequested)
            {
                int count = 0;
                ValueWebSocketReceiveResult message;
                do
                {
                    message = await client.Socket.ReceiveAsync(buffer.AsMemory(count), token);
                    if (message.MessageType != WebSocketMessageType.Text) return;
                    count += message.Count;
                    if (count == buffer.Length && !message.EndOfMessage) return;
                } while (!message.EndOfMessage);
                using var json = JsonDocument.Parse(buffer.AsMemory(0, count));
                await HandleRelayMessageAsync(json.RootElement, token);
            }
        }
    }

    private sealed record Client(WebSocket Socket)
    {
        internal Channel<string> Controls { get; } = Channel.CreateUnbounded<string>(new() { SingleReader = true });
    }
}

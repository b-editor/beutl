using System.Buffers.Text;
using System.IO.Pipelines;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Beutl.RemoteControl;

namespace Beutl.RemoteControl.Tests;

// Routes envelopes between in-memory WebSockets the way Beutl Web's RemoteRelayDurableObject does
// (beutl-web packages/api/src/remote/relay.ts): presence lists, frames by fingerprint, close and unreachable.
internal sealed class FakeRelay : IAsyncDisposable
{
    private readonly object _gate = new();
    private readonly List<Device> _devices = [];
    private readonly List<Task> _loops = [];

    public int Connections { get; private set; }

    public bool Refuse { get; set; }

    public async Task<WebSocket> ConnectAsync(string role, RemotePublicKey key, string name, string platform = "iOS")
    {
        if (Refuse)
            throw new WebSocketException("The relay refused the connection.");
        var (client, server) = CreatePair();
        var device = new Device(server, role, key.Value, key.Fingerprint, name, platform);
        Device[] replaced;
        lock (_gate)
        {
            replaced = _devices.Where(d => d.Fingerprint == device.Fingerprint).ToArray();
            foreach (var old in replaced)
                _devices.Remove(old);
            _devices.Add(device);
            Connections++;
            _loops.Add(Task.Run(() => RunAsync(device)));
        }
        foreach (var old in replaced)
        {
            try
            {
                await old.Socket.CloseOutputAsync(
                    (WebSocketCloseStatus)RemoteRelayClient.ReplacedCloseCode,
                    "Replaced by a newer connection",
                    default
                );
            }
            catch
            {
                old.Socket.Abort();
            }
        }
        await AnnounceAsync();
        return client;
    }

    // Drops every socket, as when Beutl Web restarts.
    public async Task DropAllAsync()
    {
        Device[] devices;
        lock (_gate)
        {
            devices = [.. _devices];
            _devices.Clear();
        }
        foreach (var device in devices)
            device.Socket.Abort();
        await Task.Yield();
    }

    public string[] Online()
    {
        lock (_gate)
            return _devices.Select(d => d.Name).ToArray();
    }

    private async Task RunAsync(Device device)
    {
        byte[] buffer = new byte[1024 * 1024];
        try
        {
            while (true)
            {
                int count = 0;
                ValueWebSocketReceiveResult result;
                do
                {
                    result = await device.Socket.ReceiveAsync(buffer.AsMemory(count), default);
                    if (result.MessageType == WebSocketMessageType.Close)
                        return;
                    count += result.Count;
                } while (!result.EndOfMessage);
                var envelope = JsonNode.Parse(buffer.AsSpan(0, count))!.AsObject();
                string type = envelope["type"]!.GetValue<string>();
                string to = envelope["to"]!.GetValue<string>();
                string connection = envelope["connection"]!.GetValue<string>();
                Device? target;
                lock (_gate)
                    target = _devices.Find(d => d.Fingerprint == to);
                if (target is null)
                {
                    if (type == "frame")
                        await device.SendAsync(
                            new
                            {
                                type = "unreachable",
                                to,
                                connection,
                            }
                        );
                    continue;
                }
                await target.SendAsync(
                    type == "frame"
                        ? new
                        {
                            type = "frame",
                            from = device.Fingerprint,
                            connection,
                            frame = envelope["frame"]!.GetValue<string>(),
                        }
                        : (object)
                            new
                            {
                                type = "close",
                                from = device.Fingerprint,
                                connection,
                            }
                );
            }
        }
        catch (Exception) { }
        finally
        {
            bool removed;
            lock (_gate)
                removed = _devices.Remove(device);
            if (removed)
                await AnnounceAsync();
        }
    }

    private async Task AnnounceAsync()
    {
        Device[] devices;
        lock (_gate)
            devices = [.. _devices];
        foreach (var device in devices)
        {
            var peers = devices
                .Where(d => d != device)
                .Select(d => new
                {
                    role = d.Role,
                    key = d.Key,
                    fingerprint = d.Fingerprint,
                    name = d.Name,
                    platform = d.Platform,
                    version = "1.0",
                });
            await device.SendAsync(new { type = "peers", peers });
        }
    }

    private static (WebSocket Client, WebSocket Server) CreatePair()
    {
        var toServer = new Pipe();
        var toClient = new Pipe();
        var client = WebSocket.CreateFromStream(
            new DuplexStream(toClient.Reader, toServer.Writer),
            new WebSocketCreationOptions { IsServer = false }
        );
        var server = WebSocket.CreateFromStream(
            new DuplexStream(toServer.Reader, toClient.Writer),
            new WebSocketCreationOptions { IsServer = true }
        );
        return (client, server);
    }

    public async ValueTask DisposeAsync()
    {
        await DropAllAsync();
        Task[] loops;
        lock (_gate)
            loops = [.. _loops];
        await Task.WhenAll(loops).WaitAsync(TimeSpan.FromSeconds(10));
    }

    private sealed record Device(
        WebSocket Socket,
        string Role,
        string Key,
        string Fingerprint,
        string Name,
        string Platform
    )
    {
        private readonly SemaphoreSlim _send = new(1);

        public async Task SendAsync(object message)
        {
            await _send.WaitAsync();
            try
            {
                if (Socket.State != WebSocketState.Open)
                    return;
                await Socket.SendAsync(
                    JsonSerializer.SerializeToUtf8Bytes(message),
                    WebSocketMessageType.Text,
                    true,
                    default
                );
            }
            catch (Exception) { }
            finally
            {
                _send.Release();
            }
        }
    }

    private sealed class DuplexStream(PipeReader reader, PipeWriter writer) : Stream
    {
        private readonly Stream _read = reader.AsStream();
        private readonly Stream _write = writer.AsStream();

        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => _read.Read(buffer, offset, count);

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            _read.ReadAsync(buffer, cancellationToken);

        public override Task<int> ReadAsync(
            byte[] buffer,
            int offset,
            int count,
            CancellationToken cancellationToken
        ) => _read.ReadAsync(buffer, offset, count, cancellationToken);

        public override void Write(byte[] buffer, int offset, int count) => _write.Write(buffer, offset, count);

        public override ValueTask WriteAsync(
            ReadOnlyMemory<byte> buffer,
            CancellationToken cancellationToken = default
        ) => _write.WriteAsync(buffer, cancellationToken);

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            _write.WriteAsync(buffer, offset, count, cancellationToken);

        public override void Flush() => _write.Flush();

        public override Task FlushAsync(CancellationToken cancellationToken) => _write.FlushAsync(cancellationToken);

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                // Ending both directions makes the other side's read return, as a dropped connection would.
                reader.Complete();
                writer.Complete();
            }
            base.Dispose(disposing);
        }
    }
}

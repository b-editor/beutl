using System.Collections.Concurrent;
using System.Text.Json;
using Beutl.RemoteControl;

namespace Beutl.RemoteControl.Tests;

// A host and a client over memory transports, with a few methods to call.
internal sealed class RemotePair : IAsyncDisposable
{
    internal static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private readonly List<MemoryTransport> _transports = [];
    private readonly bool _ownsHostIdentity;

    public RemotePair(
        IReadOnlyList<string>? hostCapabilities = null,
        IReadOnlyList<string>? clientCapabilities = null,
        Func<RemoteHostOptions, RemoteHostOptions>? configureHost = null,
        RemoteIdentity? hostIdentity = null
    )
    {
        _ownsHostIdentity = hostIdentity is null;
        HostIdentity = hostIdentity ?? RemoteIdentity.Create();
        ClientIdentity = RemoteIdentity.Create();
        Trusted.Add(ClientIdentity.PublicKey);
        var options = new RemoteHostOptions
        {
            Trust = key =>
                Trusted.Contains(key) ? RemoteTrust.Trusted
                : AskForApproval ? RemoteTrust.ApprovalRequired
                : RemoteTrust.Untrusted,
            Info = new RemotePeerInfo("Beutl", "test"),
            Capabilities = hostCapabilities ?? ["projects", "threads"],
            SessionInitialized = session =>
            {
                session.RequestHandler = HandleAsync;
                session.NotificationHandler = (s, method, parameters) => HostNotifications.Enqueue(method);
                InitializedSessions.Enqueue(session);
            },
        };
        Host = new RemoteHost(HostIdentity, configureHost?.Invoke(options) ?? options);
        Client = CreateClient(clientCapabilities);
    }

    public RemoteIdentity HostIdentity { get; }

    public RemoteIdentity ClientIdentity { get; }

    public RemoteHost Host { get; private set; }

    public RemoteClient Client { get; }

    public ConcurrentBag<RemotePublicKey> Trusted { get; } = [];

    public bool AskForApproval { get; set; }

    public ConcurrentQueue<RemoteSession> InitializedSessions { get; } = new();

    public ConcurrentQueue<string> HostNotifications { get; } = new();

    // What the client received from the host, in order.
    public ConcurrentQueue<int> ClientEvents { get; } = new();

    public TaskCompletionSource<CancellationToken> WaitStarted { get; private set; } = NewSource<CancellationToken>();

    public RemoteClient CreateClient(
        IReadOnlyList<string>? capabilities = null,
        RemoteIdentity? identity = null,
        Func<RemoteClientOptions, RemoteClientOptions>? configure = null
    )
    {
        var options = new RemoteClientOptions
        {
            Info = new RemotePeerInfo("Beutl for tests", "1.0"),
            Capabilities = capabilities ?? ["threads", "playback"],
            NotificationHandler = (_, method, parameters) =>
            {
                if (method == "event")
                    ClientEvents.Enqueue(parameters!.Value.GetProperty("n").GetInt32());
            },
        };
        return new RemoteClient(
            identity ?? ClientIdentity,
            HostIdentity.PublicKey,
            configure?.Invoke(options) ?? options
        );
    }

    // Replaces the host, as when the desktop restarts with the same key.
    public void RestartHost(Func<RemoteHostOptions, RemoteHostOptions>? configure = null)
    {
        var old = Host;
        var options = new RemoteHostOptions
        {
            Trust = key => Trusted.Contains(key) ? RemoteTrust.Trusted : RemoteTrust.Untrusted,
            Info = new RemotePeerInfo("Beutl", "test"),
            Capabilities = ["projects", "threads"],
            SessionInitialized = session =>
            {
                session.RequestHandler = HandleAsync;
                InitializedSessions.Enqueue(session);
            },
        };
        Host = new RemoteHost(HostIdentity, configure?.Invoke(options) ?? options);
        _ = old.DisposeAsync().AsTask();
    }

    public async Task<(RemoteConnection Connection, MemoryTransport Client, MemoryTransport Host)> ConnectAsync(
        RemoteClient? client = null
    )
    {
        var (clientEnd, hostEnd) = MemoryTransport.CreatePair();
        _transports.Add(clientEnd);
        Task<RemoteSession?> accept = Host.AcceptAsync(hostEnd);
        Task<RemoteConnection> connect = (client ?? Client).ConnectAsync(clientEnd);
        try
        {
            await Task.WhenAll(accept, connect).WaitAsync(Timeout);
        }
        catch
        {
            // Surface the client's error, which says more than the host's.
            if (connect.IsFaulted)
                await connect;
            throw;
        }
        return (await connect, clientEnd, hostEnd);
    }

    private async Task<JsonElement?> HandleAsync(
        RemoteSession session,
        string method,
        JsonElement? parameters,
        CancellationToken cancellationToken
    )
    {
        switch (method)
        {
            case "echo":
                return parameters;
            case "repeat":
                return JsonSerializer.SerializeToElement(
                    new { text = new string('x', parameters!.Value.GetProperty("length").GetInt32()) }
                );
            case "fail-large":
                throw new RemoteRpcException(-2, new string('x', RemoteProtocol.MaxMessageBytes));
            case "fail":
                throw new RemoteRpcException(-1, "Refused.", JsonSerializer.SerializeToElement(new { why = "test" }));
            case "crash":
                throw new InvalidOperationException("/Users/someone/secret/path");
            case "wait":
                WaitStarted.TrySetResult(cancellationToken);
                await Task.Delay(System.Threading.Timeout.Infinite, cancellationToken);
                return null;
            case "events":
                int count = parameters!.Value.GetProperty("count").GetInt32();
                for (int i = 1; i <= count; i++)
                    session.Notify("event", JsonSerializer.SerializeToElement(new { n = i }));
                return null;
            default:
                throw new RemoteRpcException(RemoteErrorCodes.MethodNotFound, $"Unknown method: {method}");
        }
    }

    internal static TaskCompletionSource<T> NewSource<T>() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    public async ValueTask DisposeAsync()
    {
        try
        {
            await Client.DisposeAsync();
            await Host.DisposeAsync();
            foreach (var transport in _transports)
                await transport.DisposeAsync();
        }
        finally
        {
            ClientIdentity.Dispose();
            if (_ownsHostIdentity)
                HostIdentity.Dispose();
        }
    }
}

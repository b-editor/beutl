namespace Beutl.RemoteControl;

public sealed class RemoteRejectedException(RemoteRejectReason reason)
    : Exception($"The host refused the connection: {reason}.")
{
    public RemoteRejectReason Reason { get; } = reason;
}

public sealed class RemoteClientOptions
{
    public required RemotePeerInfo Info { get; init; }

    // The features this client supports. The session gets the ones the host supports too.
    public IReadOnlyList<string> Capabilities { get; init; } = [];

    // Handle what the host sends to the client, such as events.
    public RemoteRequestHandler? RequestHandler { get; init; }

    public RemoteNotificationHandler? NotificationHandler { get; init; }

    public TimeSpan HandshakeTimeout { get; init; } = TimeSpan.FromSeconds(30);

    public int MaxUnackedMessages { get; init; } = 4096;

    internal int ProtocolVersion { get; init; } = RemoteProtocol.ProtocolVersion;

    internal int MinProtocolVersion { get; init; } = RemoteProtocol.MinimumProtocolVersion;

    internal TimeSpan AckDelay { get; init; } = TimeSpan.FromMilliseconds(200);
}

public readonly record struct RemoteConnection(RemoteSession Session, bool Resumed);

// The phone's side, here as the reference implementation the mobile apps follow and for tests. Each call to
// ConnectAsync runs the key exchange on a new transport and resumes the current session on it, so the same call
// reconnects after a drop and moves the session from the relay to a DataChannel.
public sealed class RemoteClient : IAsyncDisposable
{
    private readonly RemoteIdentity _identity;
    private readonly RemotePublicKey _host;
    private readonly RemoteClientOptions _options;
    private readonly SemaphoreSlim _connectGate = new(1);

    public RemoteClient(RemoteIdentity identity, RemotePublicKey host, RemoteClientOptions options)
    {
        _identity = identity;
        _host = host;
        _options = options;
    }

    public RemoteSession? Session { get; private set; }

    // Takes ownership of the transport. When Resumed is false the session is new and initialized: anything the app
    // showed from an earlier session must be fetched again.
    public async Task<RemoteConnection> ConnectAsync(IRemoteTransport transport, CancellationToken cancellationToken = default)
    {
        await _connectGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        RemoteLink? link = null;
        bool attached = false;
        try
        {
            RemoteSession? previous = Session is { IsClosed: false } current ? current : null;
            // Stop reading the old link first, so the position sent in open cannot move while the host answers.
            if (previous is not null) await previous.DetachAsync().ConfigureAwait(false);

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(_options.HandshakeTimeout);

            var (hello, state) = RemoteHandshake.CreateHello(_identity, _host);
            using (state)
            {
                await RemoteFrames.SendAsync(transport, hello, timeout.Token).ConfigureAwait(false);
                RemoteCipher cipher = await RemoteFrames.ReceiveAsync(transport, timeout.Token).ConfigureAwait(false) switch
                {
                    RemoteWelcomeFrame welcome => RemoteHandshake.CompleteClient(state, welcome),
                    RemoteRejectFrame reject => throw new RemoteRejectedException(reject.Reason),
                    _ => throw new RemoteProtocolException("Expected a welcome or a reject."),
                };
                link = new RemoteLink(transport, cipher);
            }

            RemoteResume? resume = previous is null ? null : new RemoteResume(previous.Id, previous.Received);
            link.Post(new RemoteOpenMessage(resume));
            if (await link.ReceiveAsync(timeout.Token).ConfigureAwait(false) is not RemoteOpenedMessage opened)
                throw new RemoteProtocolException("Expected opened.");

            if (opened.Resumed)
            {
                if (previous is null || opened.Session != previous.Id)
                    throw new RemoteProtocolException("The host resumed a session this client did not ask for.");
                attached = true;
                previous.Attach(link, opened.Received);
                return new RemoteConnection(previous, Resumed: true);
            }

            // The host no longer has the session, for example after a restart. Fail what was in flight and start over.
            if (previous is not null) await previous.CloseCoreAsync("The host started a new session.", notifyPeer: false).ConfigureAwait(false);
            var session = new RemoteSession(opened.Session, _host, isHost: false,
                new RemoteSessionOptions(TimeSpan.Zero, _options.MaxUnackedMessages, _options.AckDelay))
            {
                RequestHandler = _options.RequestHandler,
                NotificationHandler = _options.NotificationHandler,
            };
            Session = session;
            attached = true;
            session.Attach(link, opened.Received);
            try
            {
                await session.InitializeClientAsync(new RemoteInitializeParams(_options.ProtocolVersion, _options.MinProtocolVersion,
                    _options.Capabilities, _options.Info), timeout.Token).ConfigureAwait(false);
            }
            catch
            {
                await session.CloseAsync("initialize failed").ConfigureAwait(false);
                throw;
            }
            return new RemoteConnection(session, Resumed: false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Once attached, the session owns the link and has closed or will close it.
            if (!attached) await DisposeAsync(link, transport).ConfigureAwait(false);
            throw new RemoteProtocolException("The handshake timed out.");
        }
        catch
        {
            if (!attached) await DisposeAsync(link, transport).ConfigureAwait(false);
            throw;
        }
        finally
        {
            _connectGate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Session is { } session) await session.CloseAsync("The client stopped.").ConfigureAwait(false);
    }

    private static async Task DisposeAsync(RemoteLink? link, IRemoteTransport transport)
    {
        if (link is not null) await link.DisposeAsync().ConfigureAwait(false);
        else await transport.DisposeAsync().ConfigureAwait(false);
    }
}

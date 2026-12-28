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

// The side that starts the connection: a computer that uses another one, and the reference implementation that the
// mobile apps follow. Each call to ConnectAsync runs the key exchange on a new transport and resumes the current
// session on it, so the same call reconnects after a drop and moves the session from the relay to a DataChannel.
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
        try { await _connectGate.WaitAsync(cancellationToken).ConfigureAwait(false); }
        catch
        {
            await transport.DisposeAsync().ConfigureAwait(false);
            throw;
        }
        RemoteLink? link = null;
        bool attached = false;
        bool dropped = false;
        RemoteSession? previous = null;
        try
        {
            previous = Session is { IsClosed: false } current ? current : null;
            // Stop reading the old link first, so the position sent in open cannot move while the host answers.
            if (previous is not null) await previous.DetachAsync().ConfigureAwait(false);

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(_options.HandshakeTimeout);

            string code;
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
                code = cipher.VerificationCode;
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
                previous.Attach(link, opened.Received);
                attached = true;
                return new RemoteConnection(previous, Resumed: true);
            }

            // The host no longer has the session, for example after a restart. Fail what was in flight and start over.
            if (previous is not null) await previous.CloseCoreAsync("The host started a new session.", notifyPeer: false).ConfigureAwait(false);
            var session = new RemoteSession(opened.Session, _host, isHost: false,
                new RemoteSessionOptions(TimeSpan.Zero, _options.MaxUnackedMessages, _options.AckDelay))
            {
                VerificationCode = code,
                RequestHandler = _options.RequestHandler,
                NotificationHandler = _options.NotificationHandler,
            };
            attached = true;
            try { session.Attach(link, opened.Received); }
            catch
            {
                await session.CloseCoreAsync("The host sent a bad opened.", notifyPeer: false).ConfigureAwait(false);
                throw;
            }
            Session = session;
            // The session outlives its transport, but nobody resumes it before it has been initialized.
            EventHandler onDropped = (_, _) =>
            {
                dropped = true;
                timeout.Cancel();
            };
            session.Disconnected += onDropped;
            try
            {
                if (!session.IsConnected) onDropped(session, EventArgs.Empty);
                await session.InitializeClientAsync(new RemoteInitializeParams(_options.ProtocolVersion, _options.MinProtocolVersion,
                    _options.Capabilities, _options.Info), timeout.Token).ConfigureAwait(false);
            }
            catch
            {
                await session.CloseAsync("initialize failed").ConfigureAwait(false);
                throw;
            }
            finally { session.Disconnected -= onDropped; }
            return new RemoteConnection(session, Resumed: false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Once attached, the session owns the link and has closed or will close it.
            if (!attached) await FailAsync(link, transport, previous).ConfigureAwait(false);
            throw new RemoteProtocolException(dropped ? "The transport closed during the handshake." : "The handshake timed out.");
        }
        catch
        {
            if (!attached) await FailAsync(link, transport, previous).ConfigureAwait(false);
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

    // The old link was already let go, so the session is now without one: say so, as a dropped link would.
    private static async Task FailAsync(RemoteLink? link, IRemoteTransport transport, RemoteSession? previous)
    {
        await RemoteLink.DisposeEitherAsync(link, transport).ConfigureAwait(false);
        previous?.RaiseDisconnected();
    }
}

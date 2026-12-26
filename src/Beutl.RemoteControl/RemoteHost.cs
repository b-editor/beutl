namespace Beutl.RemoteControl;

public enum RemoteTrust
{
    Trusted,

    // Unknown key: the host asks its user, and the client is told to try again after approval.
    ApprovalRequired,
    Untrusted,

    // The desktop is running, but control from a phone is turned off.
    ControlOff,
}

public sealed class RemoteHostOptions
{
    // Decides whether a client key may connect. The desktop trusts a phone only after its user approves the key.
    public required Func<RemotePublicKey, RemoteTrust> Trust { get; init; }

    public required RemotePeerInfo Info { get; init; }

    // The features this host supports. A session gets the ones its client supports too.
    public IReadOnlyList<string> Capabilities { get; init; } = [];

    // Runs once per new session, during initialize and before the result is sent, so handlers set here see every
    // later request. The session's version and capabilities are already set.
    public Action<RemoteSession>? SessionInitialized { get; init; }

    // How long a session whose transport ended waits for its client to resume it.
    public TimeSpan ResumeWindow { get; init; } = TimeSpan.FromMinutes(10);

    public TimeSpan HandshakeTimeout { get; init; } = TimeSpan.FromSeconds(30);

    // A device that keeps starting sessions loses its oldest ones beyond this many.
    public int MaxSessionsPerPeer { get; init; } = 4;

    public int MaxUnackedMessages { get; init; } = 4096;

    internal int ProtocolVersion { get; init; } = RemoteProtocol.ProtocolVersion;

    internal int MinProtocolVersion { get; init; } = RemoteProtocol.MinimumProtocolVersion;

    internal TimeSpan AckDelay { get; init; } = TimeSpan.FromMilliseconds(200);
}

// The desktop's side. Each phone connection arrives as a transport whose first frame is a hello; the host checks the
// key, runs the key exchange, then starts or resumes that phone's session on it.
public sealed class RemoteHost : IAsyncDisposable
{
    private readonly object _gate = new();
    private readonly RemoteIdentity _identity;
    private readonly RemoteHostOptions _options;
    private readonly List<RemoteSession> _sessions = [];
    private readonly HashSet<RemotePublicKey> _revoked = [];
    private bool _disposed;

    public RemoteHost(RemoteIdentity identity, RemoteHostOptions options)
    {
        _identity = identity;
        _options = options;
    }

    public RemotePublicKey PublicKey => _identity.PublicKey;

    public IReadOnlyList<RemoteSession> Sessions
    {
        get
        {
            lock (_gate)
                return [.. _sessions];
        }
    }

    // Takes ownership of the transport. Returns the session now running on it, or null when the hello was refused;
    // a refused or failed transport is closed. Throws RemoteProtocolException when the client broke the protocol.
    public async Task<RemoteSession?> AcceptAsync(
        IRemoteTransport transport,
        CancellationToken cancellationToken = default
    )
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_options.HandshakeTimeout);
        RemoteLink? link = null;
        try
        {
            if (
                await RemoteFrames.ReceiveAsync(transport, timeout.Token).ConfigureAwait(false)
                is not RemoteHelloFrame hello
            )
                throw new RemoteProtocolException("The first frame is not a hello.");

            RemoteRejectReason? reason = Check(hello, out RemotePublicKey? client);
            if (reason is { } refused)
            {
                await RemoteFrames
                    .SendAsync(transport, new RemoteRejectFrame(refused), timeout.Token)
                    .ConfigureAwait(false);
                await transport.DisposeAsync().ConfigureAwait(false);
                return null;
            }

            var (welcome, cipher) = RemoteHandshake.AcceptHello(_identity, client!, hello);
            try
            {
                await RemoteFrames.SendAsync(transport, welcome, timeout.Token).ConfigureAwait(false);
            }
            catch
            {
                cipher.Dispose();
                throw;
            }
            link = new RemoteLink(transport, cipher);

            if (await link.ReceiveAsync(timeout.Token).ConfigureAwait(false) is not RemoteOpenMessage open)
                throw new RemoteProtocolException("The first sealed message is not open.");

            // Trust can be revoked while the handshake runs.
            if (!IsTrusted(client!))
                throw new RemoteProtocolException("The client's key is no longer trusted.");

            RemoteSession session = Resolve(client!, open.Resume, out bool resumed);
            // Checked again once the session is listed: a revocation either saw it in Sessions and closes it, or
            // removed the key before this check.
            if (!IsTrusted(client!))
            {
                await session.CloseAsync("The device was revoked.").ConfigureAwait(false);
                throw new RemoteProtocolException("The client's key is no longer trusted.");
            }
            session.Attach(link, resumed ? open.Resume!.Received : 0, hostResumed: resumed);
            return session;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            await RemoteLink.DisposeEitherAsync(link, transport).ConfigureAwait(false);
            throw new RemoteProtocolException("The handshake timed out.");
        }
        catch
        {
            await RemoteLink.DisposeEitherAsync(link, transport).ConfigureAwait(false);
            throw;
        }
    }

    // Ends every session of a device, as when its user revokes it. Its transports close at once. The peer is also
    // refused for new connections here, so a caller does not have to remove it from its trust list first; call
    // Allow once the user trusts the device again.
    public async Task RevokeAsync(RemotePublicKey peer)
    {
        RemoteSession[] sessions;
        lock (_gate)
        {
            _revoked.Add(peer);
            sessions = _sessions.Where(session => session.Peer.Equals(peer)).ToArray();
        }
        await Task.WhenAll(sessions.Select(session => session.CloseAsync("The device was revoked.")))
            .ConfigureAwait(false);
    }

    // Lets a revoked peer connect again once it is trusted again.
    public void Allow(RemotePublicKey peer)
    {
        lock (_gate)
            _revoked.Remove(peer);
    }

    public async ValueTask DisposeAsync()
    {
        RemoteSession[] sessions;
        lock (_gate)
        {
            _disposed = true;
            sessions = [.. _sessions];
        }
        await Task.WhenAll(sessions.Select(session => session.CloseAsync("The host stopped."))).ConfigureAwait(false);
    }

    private RemoteRejectReason? Check(RemoteHelloFrame hello, out RemotePublicKey? client)
    {
        client = null;
        if (hello.Version != RemoteProtocol.WireVersion)
            return RemoteRejectReason.UnsupportedVersion;
        if (hello.To != _identity.PublicKey.Value)
            return RemoteRejectReason.WrongHost;
        if (
            !RemotePublicKey.TryParse(hello.From, out client)
            || !RemotePublicKey.TryParse(hello.Ephemeral, out _)
            || !RemoteHandshake.IsValidNonce(hello.Nonce)
        )
            return RemoteRejectReason.Invalid;
        RemoteTrust trust = _options.Trust(client);
        if (trust == RemoteTrust.Trusted && IsRevoked(client))
            return RemoteRejectReason.Untrusted;
        return trust switch
        {
            RemoteTrust.Trusted => null,
            RemoteTrust.ApprovalRequired => RemoteRejectReason.ApprovalRequired,
            RemoteTrust.ControlOff => RemoteRejectReason.ControlOff,
            _ => RemoteRejectReason.Untrusted,
        };
    }

    private bool IsTrusted(RemotePublicKey key) => _options.Trust(key) == RemoteTrust.Trusted && !IsRevoked(key);

    private bool IsRevoked(RemotePublicKey key)
    {
        lock (_gate)
            return _revoked.Contains(key);
    }

    private RemoteSession Resolve(RemotePublicKey client, RemoteResume? resume, out bool resumed)
    {
        RemoteSession[] evicted = [];
        RemoteSession session;
        lock (_gate)
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(RemoteHost));
            // A session belongs to the key that started it; another device cannot take it over by naming its ID.
            RemoteSession? existing = resume is null
                ? null
                : _sessions.Find(s => s.Id == resume.Session && s.Peer.Equals(client) && !s.IsClosed);
            if (existing is not null)
            {
                resumed = true;
                return existing;
            }

            resumed = false;
            session = new RemoteSession(
                RemoteSession.NewId(),
                client,
                isHost: true,
                new RemoteSessionOptions(_options.ResumeWindow, _options.MaxUnackedMessages, _options.AckDelay)
            )
            {
                Initialize = Initialize,
            };
            session.Closed += (_, _) =>
            {
                lock (_gate)
                    _sessions.Remove(session);
            };
            _sessions.Add(session);
            var own = _sessions.Where(s => s.Peer.Equals(client)).ToList();
            if (own.Count > _options.MaxSessionsPerPeer)
                evicted = own.Take(own.Count - _options.MaxSessionsPerPeer).ToArray();
        }
        foreach (var old in evicted)
            _ = old.CloseAsync("The device started newer sessions.");
        return session;
    }

    private RemoteInitializeResult Initialize(RemoteSession session, RemoteInitializeParams request)
    {
        int version = Math.Min(request.ProtocolVersion, _options.ProtocolVersion);
        if (version < Math.Max(request.MinProtocolVersion, _options.MinProtocolVersion))
        {
            throw new RemoteRpcException(
                RemoteErrorCodes.UnsupportedProtocolVersion,
                "The client and the host have no protocol version in common.",
                RemoteJson.ToElement(new RemoteVersionRange(_options.MinProtocolVersion, _options.ProtocolVersion))
            );
        }
        string[] capabilities = _options.Capabilities.Where(request.Capabilities.Contains).ToArray();
        var result = new RemoteInitializeResult(version, capabilities, _options.Info);
        session.Initialized(result, request.Client);
        try
        {
            _options.SessionInitialized?.Invoke(session);
        }
        catch (RemoteRpcException)
        {
            session.ResetInitialization();
            throw;
        }
        catch (Exception)
        {
            // Without its handlers the session cannot serve anything; let the client try again.
            session.ResetInitialization();
            throw new RemoteRpcException(RemoteErrorCodes.InternalError, "The host could not start the session.");
        }
        return result;
    }
}

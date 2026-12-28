using System.Text.Json;

namespace Beutl.RemoteControl;

// Another computer that asks to be linked with this one. AllowLink or DenyLink answers it. The user allows it only when
// the other computer shows the same code.
public sealed record RemoteLinkRequest(RemotePublicKey Key, string Name, string Platform, string Code);

public enum RemoteLinkResult
{
    Linked,
    // The user of the other computer refused.
    Denied,
    // The other computer is not online, or went away before it answered.
    Unreachable,
    // The other computer runs a Beutl that links no computers.
    Unsupported,
}

// The account's other computers. One of them asks for the link and the user of the other one allows it there; from then
// on each trusts the other as it trusts an approved phone. Either side can end the link. Every connection goes over the
// relay socket that this desktop has open anyway.
public sealed partial class RemoteDesktopHost
{
    private const int MaxLabelLength = 100;
    private const int MaxReconnects = 3;
    private readonly Dictionary<RemotePublicKey, PendingLink> _linkRequests = [];
    // Computers that are being told right now that the link has ended.
    private readonly HashSet<RemotePublicKey> _telling = [];
    // Computers that took this one for a phone when they were told, and asked their user about it. They are left alone
    // until they come back to the relay, as after an update, or the user ends a link with them again.
    private readonly HashSet<RemotePublicKey> _tookForPhone = [];

    // The computers that wait for this one's user.
    public IReadOnlyList<RemoteLinkRequest> LinkRequests
    {
        get { lock (_gate) return [.. _linkRequests.Values.Select(pending => pending.Request)]; }
    }

    // A computer asked for the link, took its question back, or was answered.
    public event EventHandler? LinkRequestsChanged;

    // Asks the user of another computer for the link and waits for the answer, for as long as it takes. name and
    // platform are what that computer is kept as here, and self is what it shows about this one. waiting gets the code
    // to compare once the other computer has the question. Cancelling takes the question back.
    public async Task<RemoteLinkResult> LinkAsync(RemotePublicKey computer, string name, string platform,
        RemoteComputerLinkParams self, Action<string>? waiting = null, CancellationToken cancellationToken = default)
    {
        RemoteLinkResult result = await RequestLinkAsync(computer, self, waiting, cancellationToken).ConfigureAwait(false);
        if (result == RemoteLinkResult.Linked) Link(computer, name, platform);
        return result;
    }

    private async Task<RemoteLinkResult> RequestLinkAsync(RemotePublicKey computer, RemoteComputerLinkParams self,
        Action<string>? waiting, CancellationToken cancellationToken)
    {
        if (!IsOnline(computer)) return RemoteLinkResult.Unreachable;
        await using RemoteClient client = CreateClient(computer);
        Task<JsonElement>? answer = null;
        int failures = 0;
        try
        {
            while (true)
            {
                RemoteConnection connection;
                try { connection = await client.ConnectAsync(OpenTransport(computer), cancellationToken).ConfigureAwait(false); }
                catch (Exception ex) when (answer is not null && ex is RemoteProtocolException or IOException
                    && ++failures <= MaxReconnects)
                {
                    // One of the two is only just back on the relay.
                    await Task.Delay(_options.MinRetryDelay, cancellationToken).ConfigureAwait(false);
                    if (await WaitUntilOnlineAsync(computer, cancellationToken).ConfigureAwait(false)) continue;
                    return RemoteLinkResult.Unreachable;
                }
                failures = 0;
                RemoteSession session = connection.Session;
                if (!session.Supports(RemoteComputerMethods.LinkCapability)) return RemoteLinkResult.Unsupported;
                if (!connection.Resumed)
                {
                    // The other computer lost the question, as after a restart, and gets it again.
                    if (answer is not null) await ((Task)answer).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                    waiting?.Invoke(session.VerificationCode);
                    answer = session.RequestAsync(RemoteComputerMethods.Link, RemoteJson.ToElement(self), cancellationToken);
                }
                if (await IsAnsweredAsync(session, answer!).ConfigureAwait(false))
                {
                    await answer!.ConfigureAwait(false);
                    return RemoteLinkResult.Linked;
                }
                // The relay socket of one side dropped, as it does every hour. The session waits for it.
                if (!await WaitUntilOnlineAsync(computer, cancellationToken).ConfigureAwait(false))
                    return RemoteLinkResult.Unreachable;
            }
        }
        catch (RemoteRejectedException ex)
        {
            return ex.Reason == RemoteRejectReason.Untrusted ? RemoteLinkResult.Denied : RemoteLinkResult.Unsupported;
        }
        catch (RemoteRpcException ex)
        {
            return ex.Code == RemoteErrorCodes.LinkDenied ? RemoteLinkResult.Denied : RemoteLinkResult.Unsupported;
        }
        catch (Exception ex) when (ex is RemoteProtocolException or RemoteSessionClosedException or IOException)
        {
            _options.OnError?.Invoke(ex);
            return RemoteLinkResult.Unreachable;
        }
        finally
        {
            // A question that is given up fails when its session closes, and nobody waits for it any more.
            _ = answer?.ContinueWith(static unanswered => unanswered.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        }
    }

    // False when there is no such question any more: the computer took it back, or asks with another code by now.
    public bool AllowLink(RemoteLinkRequest request)
    {
        if (!IsPending(request)) return false;
        // Save first: when the write fails the question stays, so the user can try again.
        Link(request.Key, request.Name, request.Platform);
        return true;
    }

    // Refuses this question only: the computer may ask again.
    public void DenyLink(RemoteLinkRequest request)
    {
        if (IsPending(request)) Answer(request.Key, allowed: false);
    }

    // Ends the link and the computer's sessions here at once, and the link on the other computer when it is online,
    // now or later.
    public async Task UnlinkAsync(RemotePublicKey computer)
    {
        await EndLinkAsync(computer, tell: true).ConfigureAwait(false);
        lock (_gate) _tookForPhone.Remove(computer);
        TellUnlinkedComputers();
    }

    // As with a phone, the host refuses the computer before the saved list is written.
    private async Task EndLinkAsync(RemotePublicKey computer, bool tell)
    {
        RemoteHost? host;
        lock (_gate) host = _host;
        if (host is not null) await host.RevokeAsync(computer).ConfigureAwait(false);
        _store.Unlink(computer.Value, tell);
    }

    private void Link(RemotePublicKey computer, string name, string platform)
    {
        _store.Link(new RemoteTrustedDevice(computer.Value, name, platform, DateTimeOffset.UtcNow));
        RemoteHost? host;
        lock (_gate) host = _host;
        host?.Allow(computer);
        // Both users can ask at once. The answer to one question is the answer to the other.
        Answer(computer, allowed: true);
    }

    private bool IsPending(RemoteLinkRequest request)
    {
        lock (_gate) return _linkRequests.TryGetValue(request.Key, out PendingLink? pending) && pending.Request == request;
    }

    private void Answer(RemotePublicKey computer, bool allowed)
    {
        PendingLink? pending;
        lock (_gate) _linkRequests.Remove(computer, out pending);
        if (pending is null) return;
        pending.Answer.TrySetResult(allowed);
        LinkRequestsChanged?.Invoke(this, EventArgs.Empty);
    }

    private bool IsComputer(RemoteSession session) => session.IsLinkOnly || _store.IsLinked(session.Peer);

    // The application serves a session. The methods between computers are served here, in front of its own.
    private void InitializeSession(RemoteSession session)
    {
        _options.SessionInitialized?.Invoke(session);
        RemoteRequestHandler? application = session.RequestHandler;
        session.RequestHandler = (current, method, parameters, cancellationToken) =>
            application is null || method is RemoteComputerMethods.Link or RemoteComputerMethods.Unlink
                ? HandleComputerRequestAsync(current, method, parameters, cancellationToken)
                : application(current, method, parameters, cancellationToken);
    }

    private async Task<JsonElement?> HandleComputerRequestAsync(RemoteSession session, string method, JsonElement? parameters,
        CancellationToken cancellationToken)
    {
        string capability = method switch
        {
            RemoteComputerMethods.Link => RemoteComputerMethods.LinkCapability,
            RemoteComputerMethods.Unlink => RemoteComputerMethods.Capability,
            _ => throw new RemoteRpcException(RemoteErrorCodes.MethodNotFound, $"Unknown method: {method}"),
        };
        if (!session.Supports(capability) || !IsComputer(session))
            throw new RemoteRpcException(RemoteErrorCodes.CapabilityNotNegotiated, $"{method} needs the \"{capability}\" capability.");

        // Ends this session as well, which says as much as an answer.
        if (method == RemoteComputerMethods.Unlink) await EndLinkAsync(session.Peer, tell: false).ConfigureAwait(false);
        else await AskAsync(session, parameters, cancellationToken).ConfigureAwait(false);
        return null;
    }

    // Shows the question to this computer's user and waits for the answer.
    private async Task AskAsync(RemoteSession session, JsonElement? parameters, CancellationToken cancellationToken)
    {
        RemoteComputerLinkParams? asked;
        try { asked = RemoteJson.FromElement<RemoteComputerLinkParams>(parameters); }
        catch (JsonException) { asked = null; }
        if (asked is null)
            throw new RemoteRpcException(RemoteErrorCodes.InvalidParams, $"{RemoteComputerMethods.Link} needs RemoteComputerLinkParams.");

        var pending = new PendingLink(new RemoteLinkRequest(session.Peer, Label(asked.Name), Label(asked.Platform), session.VerificationCode));
        PendingLink? replaced;
        lock (_gate)
        {
            if (_store.IsLinked(session.Peer)) return;
            if (!_linkRequests.TryGetValue(session.Peer, out replaced)
                && _linkRequests.Count >= Math.Max(1, _options.MaxPendingApprovals))
                throw new RemoteRpcException(RemoteErrorCodes.LinkDenied, "Too many computers wait for an answer.");
            _linkRequests[session.Peer] = pending;
        }
        // The computer asks again with another code, as after it was restarted.
        replaced?.Answer.TrySetCanceled(CancellationToken.None);

        bool allowed;
        try
        {
            LinkRequestsChanged?.Invoke(this, EventArgs.Empty);
            allowed = await pending.Answer.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            bool withdrawn;
            lock (_gate)
            {
                withdrawn = _linkRequests.TryGetValue(session.Peer, out PendingLink? current) && current == pending;
                if (withdrawn) _linkRequests.Remove(session.Peer);
            }
            if (withdrawn) LinkRequestsChanged?.Invoke(this, EventArgs.Empty);
        }
        if (!allowed) throw new RemoteRpcException(RemoteErrorCodes.LinkDenied, "The user did not allow the link.");
    }

    // The computer wrote these about itself, and they are shown before anyone trusts it: one line, and not too long.
    private static string Label(string value)
    {
        value = string.Concat(value.Select(c => char.IsControl(c) ? ' ' : c)).Trim();
        if (value.Length <= MaxLabelLength) return value;
        int length = char.IsHighSurrogate(value[MaxLabelLength - 1]) ? MaxLabelLength - 1 : MaxLabelLength;
        return value[..length];
    }

    // Tells the computers whose link was ended here while they could not be told, as soon as each is online.
    private void TellUnlinkedComputers()
    {
        lock (_gate) _tookForPhone.RemoveWhere(computer => !IsOnline(computer));
        foreach (string value in _store.UnlinkedComputers)
        {
            if (!RemotePublicKey.TryParse(value, out RemotePublicKey? computer) || !IsOnline(computer)) continue;
            lock (_gate)
            {
                if (_run is null || _tookForPhone.Contains(computer) || !_telling.Add(computer)) continue;
            }
            _ = Task.Run(() => TellUnlinkedAsync(computer));
        }
    }

    private async Task TellUnlinkedAsync(RemotePublicKey computer)
    {
        try
        {
            using var timeout = new CancellationTokenSource(_options.PeerTimeout);
            // Told, and then asked: a session can end for other reasons than the end of the link, and the computer may
            // have failed to save it. Only one that is not linked any more stops offering what linked computers use.
            for (int i = 0; i < 2; i++)
            {
                await using RemoteClient client = CreateClient(computer);
                RemoteSession session = (await client.ConnectAsync(OpenTransport(computer), timeout.Token).ConfigureAwait(false)).Session;
                // The user may have linked the two again meanwhile.
                if (!_store.UnlinkedComputers.Contains(computer.Value)) return;
                if (!session.Supports(RemoteComputerMethods.Capability))
                {
                    _store.ForgetUnlinked(computer.Value);
                    return;
                }
                try { await session.RequestAsync(RemoteComputerMethods.Unlink, null, timeout.Token).ConfigureAwait(false); }
                catch (RemoteSessionClosedException)
                {
                    // It ends the session together with the link.
                }
            }
        }
        catch (RemoteRejectedException ex) when (ex.Reason == RemoteRejectReason.ApprovalRequired)
        {
            // It runs a Beutl from before there were links, and would ask its user each time.
            lock (_gate) _tookForPhone.Add(computer);
        }
        catch (Exception ex)
        {
            // Tried again when the computers on the relay next change. That goes for a refusal too: it is not
            // encrypted, so it could come from anyone on the way, and a computer that is just stopping refuses everyone.
            _options.OnError?.Invoke(ex);
        }
        finally
        {
            lock (_gate) _telling.Remove(computer);
        }
    }

    internal bool IsTelling { get { lock (_gate) return _telling.Count > 0; } }

    private bool IsOnline(RemotePublicKey computer) => OnlinePeers.Any(peer => peer.Key == computer.Value);

    private RemoteClient CreateClient(RemotePublicKey computer)
    {
        RemoteIdentity? identity;
        lock (_gate) identity = _identity;
        return new RemoteClient(identity ?? throw new InvalidOperationException("The relay has not run yet."), computer,
            new RemoteClientOptions
            {
                Info = _options.Info,
                Capabilities = [RemoteComputerMethods.Capability, RemoteComputerMethods.LinkCapability],
            });
    }

    private RemoteRelayTransport OpenTransport(RemotePublicKey computer)
    {
        RemoteRelayClient? relay;
        lock (_gate) relay = _relay;
        return relay?.Open(computer.Fingerprint) ?? throw new IOException("The relay is not connected.");
    }

    // Waits for the answer, or until the session has lost its transport, and tells whether there is an answer.
    private static async Task<bool> IsAnsweredAsync(RemoteSession session, Task answer)
    {
        var dropped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        EventHandler onDropped = (_, _) => dropped.TrySetResult();
        session.Disconnected += onDropped;
        try
        {
            if (!session.IsConnected) dropped.TrySetResult();
            await Task.WhenAny(answer, dropped.Task).ConfigureAwait(false);
            return answer.IsCompleted;
        }
        finally { session.Disconnected -= onDropped; }
    }

    // False when the computer has not come to the relay within PeerTimeout, or this one has left it for good.
    private async Task<bool> WaitUntilOnlineAsync(RemotePublicKey computer, CancellationToken cancellationToken)
    {
        var known = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        EventHandler check = (_, _) =>
        {
            bool running;
            lock (_gate) running = _run is not null;
            if (!running) known.TrySetResult(false);
            else if (IsOnline(computer)) known.TrySetResult(true);
        };
        PeersChanged += check;
        try
        {
            check(this, EventArgs.Empty);
            return await known.Task.WaitAsync(_options.PeerTimeout, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException) { return false; }
        finally { PeersChanged -= check; }
    }

    private sealed class PendingLink(RemoteLinkRequest request)
    {
        public RemoteLinkRequest Request { get; } = request;

        public TaskCompletionSource<bool> Answer { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}

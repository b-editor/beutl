using System.Text.Json;

namespace Beutl.RemoteControl;

// What a link that is being made waits for, seen from this computer.
public enum RemoteLinkStep
{
    // The other computer asks. AllowLink or DenyLink answers it.
    Allow,
    // The other computer's user has allowed what this one asked for. AllowLink confirms the code here as well, and
    // DenyLink, or cancelling LinkAsync, gives up.
    Confirm,
    // This user has allowed it. The code stays in view until the other computer's user has compared it there.
    Allowed,
}

// A link that is being made with another computer. Each user goes on only when both computers show the same code.
public sealed record RemoteLinkRequest(
    RemotePublicKey Key, string Name, string Platform, string Code, RemoteLinkStep Step = RemoteLinkStep.Allow);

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

// The account's other computers. One of them asks for the link, the user of the other one allows it there, and the user
// of the first one confirms the code; from then on each trusts the other as it trusts an approved phone. Either side can
// end the link. Every connection goes over the relay socket that this desktop has open anyway.
public sealed partial class RemoteDesktopHost
{
    private const int MaxReconnects = 3;
    private readonly List<PendingLink> _links = [];
    // Computers that this one is asking for the link. They are told nothing meanwhile, as that would end the question.
    private readonly List<RemotePublicKey> _asking = [];
    // Computers that are being told right now that the link has ended.
    private readonly Dictionary<RemotePublicKey, Task> _telling = [];
    // Those of them that are to be told anew after that, as when they came back to the relay meanwhile.
    private readonly HashSet<RemotePublicKey> _tellAgain = [];
    // Computers that took this one for a phone when they were told, and asked their user about it. They are left alone
    // until they come back to the relay, as after an update, or the user ends a link with them again.
    private readonly HashSet<RemotePublicKey> _tookForPhone = [];
    // What this computer uses other ones over.
    private readonly List<RemoteComputerConnection> _used = [];
    // By the key of the other computer, with the addresses that this one had then, and since when it is known.
    private readonly Dictionary<string, (RemoteContentWay Way, string Network, long Since)> _ways = [];

    // The links that are being made and have come to this computer's user.
    public IReadOnlyList<RemoteLinkRequest> LinkRequests
    {
        get { lock (_gate) return [.. _links.Select(link => link.Request)]; }
    }

    public event EventHandler? LinkRequestsChanged;

    // Asks the user of another computer for the link and waits for the answer, and then for this user to confirm the
    // code (RemoteLinkStep.Confirm), for as long as it takes. name and platform are what that computer is kept as here,
    // and self is what it shows about this one. waiting gets the code once the other computer has the question.
    // Cancelling takes the question back. Whenever no link is made, a computer that may count on one is told so.
    public async Task<RemoteLinkResult> LinkAsync(RemotePublicKey computer, string name, string platform,
        RemoteComputerLinkParams self, Action<string>? waiting = null, CancellationToken cancellationToken = default)
    {
        Task? telling;
        lock (_gate)
        {
            _asking.Add(computer);
            telling = _telling.GetValueOrDefault(computer);
        }
        try
        {
            if (telling is not null) await telling.WaitAsync(cancellationToken).ConfigureAwait(false);
            if (!IsOnline(computer)) return RemoteLinkResult.Unreachable;
            // Stays open until this user has compared the code, as the other computer shows it for as long.
            await using RemoteClient client = CreateClient(computer);
            RemoteLinkResult result = await RequestLinkAsync(client, computer, self, waiting, cancellationToken).ConfigureAwait(false);
            if (result != RemoteLinkResult.Linked) return result;
            RemoteSession session = client.Session!;
            var confirm = new RemoteLinkRequest(computer, name, platform, session.VerificationCode, RemoteLinkStep.Confirm);
            return await ConfirmAsync(session, confirm, cancellationToken).ConfigureAwait(false)
                ? RemoteLinkResult.Linked : RemoteLinkResult.Unreachable;
        }
        finally
        {
            lock (_gate) _asking.Remove(computer);
            TellUnlinked(computer);
        }
    }

    // Someone between the two computers could have given the answer, and this one would then trust the wrong key. So it
    // makes the link only after its own user has compared the code too. False when they gave up, or when the other
    // computer ended the session first, as when its user took the link back: it does not show the code any more.
    private async Task<bool> ConfirmAsync(RemoteSession session, RemoteLinkRequest request, CancellationToken cancellationToken)
    {
        var confirm = new PendingLink(request);
        lock (_gate)
        {
            // This user has compared a code of that computer already, as when both users ask at once.
            if (_store.IsLinked(request.Key)) return true;
            _links.Add(confirm);
        }
        try
        {
            LinkRequestsChanged?.Invoke(this, EventArgs.Empty);
            session.Closed += (_, _) => confirm.Answer.TrySetResult(false);
            if (session.IsClosed) confirm.Answer.TrySetResult(false);
            return await confirm.Answer.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally { Withdraw(confirm); }
    }

    // Asks the other computer's user. Linked means that the answer was yes.
    private async Task<RemoteLinkResult> RequestLinkAsync(RemoteClient client, RemotePublicKey computer,
        RemoteComputerLinkParams self, Action<string>? waiting, CancellationToken cancellationToken)
    {
        Task<JsonElement>? answer = null;
        int failures = 0;
        bool isSaving = false;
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
                    // Its user can allow the link from now on. Unless it is made here, that computer is told that there is
                    // none, even if Beutl is closed before the answer comes or before this user has confirmed the code.
                    isSaving = true;
                    _store.RememberUnlinked(computer.Value);
                    isSaving = false;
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
        catch (Exception ex) when (!isSaving && ex is RemoteProtocolException or RemoteSessionClosedException or IOException)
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

    // Allows the link, or confirms its code. False when there is nothing to answer any more: the other computer took its
    // question back, or asks with another code by now.
    public bool AllowLink(RemoteLinkRequest request)
    {
        lock (_gate)
        {
            if (request.Step == RemoteLinkStep.Allowed || !_links.Exists(link => link.Request == request)) return false;
        }
        // Save first: when the write fails the request stays, so the user can try again.
        Link(request.Key, request.Name, request.Platform);
        return true;
    }

    // Refuses a computer that asks, or does not confirm the code of one that allowed the link. That goes for this question
    // only: the computers may try again.
    public void DenyLink(RemoteLinkRequest request)
    {
        PendingLink? denied;
        lock (_gate)
        {
            denied = _links.Find(link => link.Request == request && request.Step != RemoteLinkStep.Allowed);
            if (denied is null) return;
            _links.Remove(denied);
        }
        denied.Answer.TrySetResult(false);
        LinkRequestsChanged?.Invoke(this, EventArgs.Empty);
    }

    // Ends the link and the computer's sessions here at once, and the link on the other computer when it is online,
    // now or later.
    public async Task UnlinkAsync(RemotePublicKey computer)
    {
        await EndLinkAsync(computer, tell: true).ConfigureAwait(false);
        lock (_gate) _tookForPhone.Remove(computer);
        TellUnlinked(computer);
    }

    // Refused first, so that a failed write does not let the computer in again. Its sessions end last: it looks whether
    // the link is gone as soon as they do.
    private async Task EndLinkAsync(RemotePublicKey computer, bool tell)
    {
        RemoteHost? host;
        RemoteComputerConnection[] used;
        lock (_gate)
        {
            host = _host;
            used = [.. _used.Where(connection => connection.Computer.Equals(computer))];
        }
        host?.Refuse(computer);
        try { _store.Unlink(computer.Value, tell); }
        finally
        {
            await Task.WhenAll(used.Select(connection => connection.LoseAsync(RemoteComputerError.NotLinked))).ConfigureAwait(false);
            if (host is not null) await host.RevokeAsync(computer).ConfigureAwait(false);
        }
    }

    private void Link(RemotePublicKey computer, string name, string platform)
    {
        _store.Link(new RemoteTrustedDevice(computer.Value, name, platform, DateTimeOffset.UtcNow));
        RemoteHost? host;
        PendingLink[] answered;
        lock (_gate)
        {
            host = _host;
            // Both users can ask at once. The answer to one question is the answer to the other.
            answered = [.. _links.Where(link => link.Request.Key.Equals(computer) && link.Request.Step != RemoteLinkStep.Allowed)];
            foreach (PendingLink link in answered)
            {
                if (link.Request.Step == RemoteLinkStep.Confirm) _links.Remove(link);
                else link.Request = link.Request with { Step = RemoteLinkStep.Allowed };
            }
        }
        host?.Allow(computer);
        foreach (PendingLink link in answered) link.Answer.TrySetResult(true);
        if (answered.Length > 0) LinkRequestsChanged?.Invoke(this, EventArgs.Empty);
    }

    private void Withdraw(PendingLink link)
    {
        lock (_gate)
        {
            if (!_links.Remove(link)) return;
        }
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
                or RemoteContentMethods.Check or RemoteContentMethods.Connect or RemoteContentMethods.Receive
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
            RemoteContentMethods.Check or RemoteContentMethods.Connect or RemoteContentMethods.Receive => RemoteContentMethods.Capability,
            _ => throw new RemoteRpcException(RemoteErrorCodes.MethodNotFound, $"Unknown method: {method}"),
        };
        if (!session.Supports(capability) || !IsComputer(session))
            throw new RemoteRpcException(RemoteErrorCodes.CapabilityNotNegotiated, $"{method} needs the \"{capability}\" capability.");

        if (capability == RemoteContentMethods.Capability)
            return await HandleContentRequestAsync(_options.Contents!, session, method, parameters, cancellationToken).ConfigureAwait(false);
        // Ends this session as well, which says as much as an answer.
        if (method == RemoteComputerMethods.Unlink) await EndLinkAsync(session.Peer, tell: false).ConfigureAwait(false);
        else await AskAsync(session, parameters, cancellationToken).ConfigureAwait(false);
        return null;
    }

    // Shows the question to this computer's user and waits for the answer. A computer that is still linked here asks
    // because it has no link any more, and its user needs the code on this screen as well.
    private async Task AskAsync(RemoteSession session, JsonElement? parameters, CancellationToken cancellationToken)
    {
        RemoteComputerLinkParams? asked;
        try { asked = RemoteJson.FromElement<RemoteComputerLinkParams>(parameters); }
        catch (JsonException) { asked = null; }
        if (asked is null)
            throw new RemoteRpcException(RemoteErrorCodes.InvalidParams, $"{RemoteComputerMethods.Link} needs RemoteComputerLinkParams.");

        var question = new PendingLink(
            new RemoteLinkRequest(session.Peer, RemoteLabel.Clean(asked.Name), RemoteLabel.Clean(asked.Platform), session.VerificationCode));
        PendingLink? replaced;
        lock (_gate)
        {
            replaced = _links.Find(link => link.Request.Key.Equals(session.Peer) && link.Request.Step != RemoteLinkStep.Confirm);
            if (replaced is not null) _links.Remove(replaced);
            else if (_links.Count(link => link.Request.Step == RemoteLinkStep.Allow) >= Math.Max(1, _options.MaxPendingApprovals))
                throw new RemoteRpcException(RemoteErrorCodes.LinkDenied, "Too many computers wait for an answer.");
            _links.Add(question);
        }
        // The computer asks again with another code, as after it was restarted.
        replaced?.Answer.TrySetCanceled(CancellationToken.None);

        bool allowed = false;
        try
        {
            LinkRequestsChanged?.Invoke(this, EventArgs.Empty);
            allowed = await question.Answer.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (!allowed) Withdraw(question);
        }
        if (!allowed) throw new RemoteRpcException(RemoteErrorCodes.LinkDenied, "The user did not allow the link.");
        // The computer closes the session once its user has compared the code.
        session.Closed += (_, _) => Withdraw(question);
        if (session.IsClosed) Withdraw(question);
    }

    // Tells the computers whose link was ended here while they could not be told, as soon as each is online.
    private void TellUnlinkedComputers()
    {
        lock (_gate) _tookForPhone.RemoveWhere(computer => !IsOnline(computer));
        foreach (string value in _store.UnlinkedComputers)
        {
            if (RemotePublicKey.TryParse(value, out RemotePublicKey? computer)) TellUnlinked(computer);
        }
    }

    private void TellUnlinked(RemotePublicKey computer)
    {
        if (!_store.UnlinkedComputers.Contains(computer.Value)) return;
        lock (_gate)
        {
            if (_run is null || !IsOnline(computer) || _tookForPhone.Contains(computer) || _asking.Contains(computer)) return;
            if (_telling.ContainsKey(computer))
            {
                // What is under way may fail with a connection that is gone by now.
                _tellAgain.Add(computer);
                return;
            }
            CancellationToken stopping = _run.Token;
            _telling[computer] = Task.Run(() => TellUnlinkedAsync(computer, stopping), CancellationToken.None);
        }
    }

    private async Task TellUnlinkedAsync(RemotePublicKey computer, CancellationToken stopping)
    {
        using var ending = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        bool again = false;
        try
        {
            ending.CancelAfter(_options.PeerTimeout);
            // Told, and then asked: a session can end for other reasons than the end of the link, and the computer may
            // have failed to save it. Only one that is not linked any more stops offering what linked computers use.
            for (int i = 0; i < 2; i++)
            {
                await using RemoteClient client = CreateClient(computer);
                RemoteSession session = (await client.ConnectAsync(OpenTransport(computer), ending.Token).ConfigureAwait(false)).Session;
                // The user may have linked the two again meanwhile.
                if (!_store.UnlinkedComputers.Contains(computer.Value)) return;
                if (!session.Supports(RemoteComputerMethods.Capability))
                {
                    _store.ForgetUnlinked(computer.Value);
                    return;
                }
                // The session outlives its connection, but nobody resumes this one.
                session.Disconnected += (_, _) => ending.Cancel();
                if (!session.IsConnected) ending.Cancel();
                try { await session.RequestAsync(RemoteComputerMethods.Unlink, null, ending.Token).ConfigureAwait(false); }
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
        catch (OperationCanceledException) when (ending.IsCancellationRequested)
        {
            // This computer has left the relay, the connection dropped, or there was no answer in time.
        }
        catch (Exception ex)
        {
            // Tried again when the computers on the relay next change. That goes for a refusal too: it is not
            // encrypted, so it could come from anyone on the way, and a computer that is just stopping refuses everyone.
            _options.OnError?.Invoke(ex);
        }
        finally
        {
            lock (_gate)
            {
                _telling.Remove(computer);
                again = _tellAgain.Remove(computer);
            }
        }
        // Without a change on the relay, only a computer that did not answer is tried again. When this one is the reason,
        // the list that it gets once it is back on the relay starts this anew.
        if (!again && (stopping.IsCancellationRequested || !ending.IsCancellationRequested)) return;
        await Task.Delay(_options.MinRetryDelay, stopping).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        TellUnlinked(computer);
    }

    internal bool IsTelling { get { lock (_gate) return _telling.Count > 0; } }

    private bool IsOnline(RemotePublicKey computer) => OnlinePeers.Any(peer => peer.Key == computer.Value);

    // Opens a session with a linked computer. It supports the capabilities that the other computer has as well. notified gets
    // what the other computer tells by itself.
    public async Task<RemoteComputerConnection> ConnectAsync(RemotePublicKey computer, IReadOnlyList<string> capabilities,
        RemoteNotificationHandler? notified = null, CancellationToken cancellationToken = default)
    {
        if (!_store.IsLinked(computer)) throw new RemoteComputerException(RemoteComputerError.NotLinked);
        if (!IsOnline(computer)) throw new RemoteComputerException(RemoteComputerError.Offline);
        RemoteClient client = CreateClient(computer, capabilities, notified);
        try
        {
            RemoteConnection opened = await client.ConnectAsync(OpenTransport(computer), cancellationToken).ConfigureAwait(false);
            if (!opened.Session.Supports(RemoteComputerMethods.Capability)) throw new RemoteComputerException(RemoteComputerError.NotLinked);
            var connection = new RemoteComputerConnection(this, computer, client, _options);
            bool isRunning;
            lock (_gate)
            {
                _used.Add(connection);
                isRunning = _run is not null;
            }
            // The link can have ended meanwhile, or this computer left the relay, and nobody knew of the connection.
            if (!_store.IsLinked(computer)) await connection.LoseAsync(RemoteComputerError.NotLinked).ConfigureAwait(false);
            else if (!isRunning) await connection.LoseAsync(RemoteComputerError.Offline).ConfigureAwait(false);
            return connection;
        }
        catch (Exception ex)
        {
            await client.DisposeAsync().ConfigureAwait(false);
            if (RemoteComputerConnection.Explain(ex) is { } error) throw new RemoteComputerException(error, ex);
            throw;
        }
    }

    internal void Forget(RemoteComputerConnection connection)
    {
        lock (_gate) _used.Remove(connection);
    }

    // How this computer has reached another one the last time. Trying the ways that do not work takes some seconds.
    internal RemoteContentWay? RecallWay(RemotePublicKey computer)
    {
        (RemoteContentWay Way, string Network, long Since) known;
        lock (_ways)
        {
            if (!_ways.TryGetValue(computer.Value, out known)) return null;
        }
        // From another network, that says nothing. The faster ways may work after a while, as once the user has allowed Beutl in the firewall.
        return known.Network != GetNetwork()
            || (known.Way == RemoteContentWay.Peers && Environment.TickCount64 - known.Since >= _options.ContentRoute.PeersMemory.TotalMilliseconds)
            ? null : known.Way;
    }

    internal void RememberWay(RemotePublicKey computer, RemoteContentWay way)
    {
        if (RecallWay(computer) == way) return;
        string network = GetNetwork();
        lock (_ways) _ways[computer.Value] = (way, network, Environment.TickCount64);
    }

    // One that leaves the relay can come back in another network.
    private void ForgetWays()
    {
        HashSet<string> online = [.. OnlinePeers.Select(peer => peer.Key)];
        lock (_ways)
        {
            foreach (string gone in _ways.Keys.Where(key => !online.Contains(key)).ToArray()) _ways.Remove(gone);
        }
    }

    private static string GetNetwork() => string.Join(' ', RemoteContentRoute.GetAddresses());

    private RemoteClient CreateClient(RemotePublicKey computer, IReadOnlyList<string>? capabilities = null, RemoteNotificationHandler? notified = null)
    {
        RemoteIdentity? identity;
        lock (_gate) identity = _identity;
        return new RemoteClient(identity ?? throw new InvalidOperationException("The relay has not run yet."), computer,
            new RemoteClientOptions
            {
                Info = _options.Info,
                Capabilities = [RemoteComputerMethods.Capability, RemoteComputerMethods.LinkCapability, .. capabilities ?? []],
                NotificationHandler = notified,
                HandshakeTimeout = _options.HandshakeTimeout,
            });
    }

    internal RemoteRelayTransport OpenTransport(RemotePublicKey computer)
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
    internal async Task<bool> WaitUntilOnlineAsync(RemotePublicKey computer, CancellationToken cancellationToken)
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
        // Changes under _gate, when the user has allowed it.
        public RemoteLinkRequest Request { get; set; } = request;

        public TaskCompletionSource<bool> Answer { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}

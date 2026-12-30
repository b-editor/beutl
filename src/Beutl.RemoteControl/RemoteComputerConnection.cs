using System.Buffers.Text;
using System.ComponentModel;
using System.Text.Json;

namespace Beutl.RemoteControl;

public enum RemoteComputerError
{
    // The other computer is not online, or did not come back.
    Offline,
    // There is no link with it, or there is none any more on its side.
    NotLinked,
    // It runs a Beutl that cannot do this.
    Unsupported,
    // The two computers do not reach each other directly. They always do in one network or in a VPN, and from most others.
    NoDirectConnection,
    // The drive of the other computer has no room.
    StorageFull,
    // Files were changed or deleted while they were being sent.
    ContentsChanged,
}

// Another computer cannot be used for what was asked of it.
public sealed class RemoteComputerException(RemoteComputerError error, Exception? innerException = null)
    : Exception($"The other computer cannot be used: {error}.", innerException)
{
    public RemoteComputerError Error { get; } = error;

    // For StorageFull.
    public RemoteStorageShortage? Shortage { get; init; }

    // For ContentsChanged.
    public IReadOnlyList<string> Contents { get; init; } = [];
}

// How many bytes of those that were missing have arrived. Reported in order, from the threads that send and receive: what
// takes the reports must not hold them up.
public readonly record struct RemoteContentProgress(long Done, long Total);

// A session with a linked computer that lasts for as long as something uses it. The relay socket of either computer drops
// now and then, as it does every hour, and the session goes on on the next one. The contents of files go to and from the
// other computer directly.
public sealed class RemoteComputerConnection : IAsyncDisposable
{
    // Direct connections in a row over which nothing arrived.
    private const int MaxFailures = 6;
    private readonly RemoteDesktopHost _owner;
    private readonly RemoteClient _client;
    private readonly RemoteDesktopHostOptions _options;
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _directGate = new(1);
    private readonly List<Sending> _sendings = [];
    private readonly TaskCompletionSource _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Task _keeping;
    // Completes when another session has taken the place of one that has closed.
    private TaskCompletionSource _renewed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private (string Id, RemoteContentChannel Channel)? _direct;

    internal RemoteComputerConnection(RemoteDesktopHost owner, RemotePublicKey computer, RemoteClient client, RemoteDesktopHostOptions options)
    {
        _owner = owner;
        _client = client;
        _options = options;
        Computer = computer;
        Session = client.Session!;
        _keeping = Task.Run(KeepAsync);
    }

    public RemotePublicKey Computer { get; }

    // Another one after the other computer has been restarted. What was asked on the one before has failed then. The client
    // already has its next session while the two computers still agree on what it supports.
    public RemoteSession Session { get; private set; }

    // Offline when the other computer did not come back in time, NotLinked when the link has ended, or null while it is there.
    public RemoteComputerError? LostReason { get; private set; }

    public event EventHandler? Lost;

    // Another session has taken the place of the one before. The other computer may have been restarted, and what it told
    // meanwhile has not arrived.
    public event EventHandler? Renewed;

    private async Task KeepAsync()
    {
        try
        {
            while (true)
            {
                RemoteSession previous = Session;
                await WaitForDropAsync(previous).WaitAsync(_stop.Token).ConfigureAwait(false);
                if (await ReconnectAsync().ConfigureAwait(false) is { } reason)
                {
                    await LoseAsync(reason).ConfigureAwait(false);
                    return;
                }
                Interlocked.Exchange(ref _renewed, new(TaskCreationOptions.RunContinuationsAsynchronously)).SetResult();
                if (Session != previous) Renewed?.Invoke(this, EventArgs.Empty);
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
    }

    private static async Task WaitForDropAsync(RemoteSession session)
    {
        var dropped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        EventHandler onDropped = (_, _) => dropped.TrySetResult();
        EventHandler<string?> onClosed = (_, _) => dropped.TrySetResult();
        session.Disconnected += onDropped;
        session.Closed += onClosed;
        try
        {
            if (!session.IsConnected) dropped.TrySetResult();
            await dropped.Task.ConfigureAwait(false);
        }
        finally
        {
            session.Disconnected -= onDropped;
            session.Closed -= onClosed;
        }
    }

    // Null once Session is connected again, or else why there is none. A computer that is being restarted is on the relay for
    // a while before it leaves it, and refuses everyone meanwhile.
    private async Task<RemoteComputerError?> ReconnectAsync()
    {
        RemoteComputerError reason = RemoteComputerError.Offline;
        long end = Environment.TickCount64 + (long)_options.PeerTimeout.TotalMilliseconds;
        for (TimeSpan delay = _options.MinRetryDelay; Environment.TickCount64 < end; delay *= 2)
        {
            if (!await _owner.WaitUntilOnlineAsync(Computer, _stop.Token).ConfigureAwait(false)) return RemoteComputerError.Offline;
            try
            {
                RemoteSession session = (await _client.ConnectAsync(_owner.OpenTransport(Computer), _stop.Token).ConfigureAwait(false)).Session;
                if (!session.Supports(RemoteComputerMethods.Capability)) return RemoteComputerError.NotLinked;
                Session = session;
                return null;
            }
            // An earlier Beutl, from before there were links. It would ask its user each time.
            catch (RemoteRejectedException ex) when (ex.Reason == RemoteRejectReason.ApprovalRequired) { return RemoteComputerError.NotLinked; }
            catch (Exception ex) when (Explain(ex) is { } error)
            {
                reason = error;
                _options.OnError?.Invoke(ex);
            }
            await Task.Delay(delay < _options.MaxRetryDelay ? delay : _options.MaxRetryDelay, _stop.Token).ConfigureAwait(false);
        }
        return reason;
    }

    // Why there is no session, or null when it is not for the other computer. A refusal is not encrypted and proves nothing
    // about the link, so it only counts when it stays with it.
    internal static RemoteComputerError? Explain(Exception exception) => exception switch
    {
        RemoteRejectedException { Reason: RemoteRejectReason.ControlOff } => RemoteComputerError.Offline,
        RemoteRejectedException { Reason: RemoteRejectReason.UnsupportedVersion } => RemoteComputerError.Unsupported,
        RemoteRejectedException => RemoteComputerError.NotLinked,
        RemoteRpcException { Code: RemoteErrorCodes.UnsupportedProtocolVersion } => RemoteComputerError.Unsupported,
        RemoteProtocolException or RemoteSessionClosedException or RemoteRpcException or IOException => RemoteComputerError.Offline,
        _ => null
    };

    // Ends it for good, and what is being sent over it with that. No file is written any more afterwards.
    internal async Task LoseAsync(RemoteComputerError reason)
    {
        bool isEnding;
        lock (_sendings)
        {
            isEnding = LostReason is not null;
            LostReason ??= reason;
        }
        if (isEnding)
        {
            await _ended.Task.ConfigureAwait(false);
            return;
        }
        try
        {
            await _stop.CancelAsync().ConfigureAwait(false);
            await _client.DisposeAsync().ConfigureAwait(false);
            await DisconnectDirectlyAsync().ConfigureAwait(false);
        }
        finally
        {
            // Listed until then, so that a host that stops waits for it.
            _owner.Forget(this);
            _ended.SetResult();
        }
        Lost?.Invoke(this, EventArgs.Empty);
    }

    // Asks the other computer something that may be asked twice: when the session closes before the answer, the next one asks
    // again. Unsupported when the other computer does not have the capability.
    public Task<TResult> RequestAsync<TParams, TResult>(string capability, string method, TParams parameters, CancellationToken cancellationToken = default)
        => RunAsync(ending => AskAsync<TParams, TResult>(capability, method, parameters, ending), cancellationToken);

    // The same for a method without a result.
    public Task RequestAsync<TParams>(string capability, string method, TParams parameters, CancellationToken cancellationToken = default)
        => RunAsync(ending => AskAsync(capability, method, parameters, ending), cancellationToken);

    // Opens the direct connection that sending and receiving need, or throws NoDirectConnection when the two computers do not
    // reach each other. Tells how many bits a second the network can carry that it goes through on this computer, or null
    // where the system does not say.
    public Task<long?> ReachAsync(CancellationToken cancellationToken = default)
        => RunAsync(async ending => (await ConnectDirectlyAsync(ending).ConfigureAwait(false)).Channel.LinkSpeed, cancellationToken);

    // Tells how many bytes of each of the contents the other computer does not have, null for those it has in full, and how
    // many it has room for.
    public Task<RemoteContentNeeds> CheckAsync(IReadOnlyList<RemoteContent> contents, CancellationToken cancellationToken = default)
        => RunAsync(ending => CheckCoreAsync(contents, ending), cancellationToken);

    private async Task<RemoteContentNeeds> CheckCoreAsync(IReadOnlyList<RemoteContent> contents, CancellationToken cancellationToken)
    {
        var missing = new List<long?>(contents.Count);
        long room = 0;
        // Without contents, the other computer still tells how much room it has.
        IEnumerable<RemoteContent[]> messages = contents.Count == 0 ? [[]] : contents.Chunk(RemoteContentList.MaxCount);
        foreach (RemoteContent[] some in messages)
        {
            RemoteContentNeeds needs = await AskAsync<RemoteContentList, RemoteContentNeeds>(
                RemoteContentMethods.Capability, RemoteContentMethods.Check, new(some), cancellationToken)
                .ConfigureAwait(false);
            missing.AddRange(needs.Missing);
            room = needs.FreeSpace;
        }
        return new RemoteContentNeeds(missing, room);
    }

    // Has the other computer get what it does not have of these files. It keeps them under the hash of their contents
    // (RemoteContentStore). When the connection drops, the rest goes on over the next one; when this gives up, it does so
    // the next time.
    public Task SendAsync(IReadOnlyList<RemoteContentFile> files, IProgress<RemoteContentProgress>? progress = null,
        CancellationToken cancellationToken = default)
        => RunAsync(ending => SendCoreAsync([.. files.DistinctBy(file => file.Content.Sha256)], progress, ending), cancellationToken);

    private async Task<bool> SendCoreAsync(RemoteContentFile[] files, IProgress<RemoteContentProgress>? progress, CancellationToken cancellationToken)
    {
        RemoteContentNeeds needs = await CheckCoreAsync([.. files.Select(file => file.Content)], cancellationToken).ConfigureAwait(false);
        (RemoteContentFile File, long Missing)[] missing = [.. files.Zip(needs.Missing).Where(pair => pair.Second is not null)
            .Select(pair => (pair.First, pair.Second!.Value))];
        if (missing.Length == 0) return true;
        var sending = new Sending(missing, progress);
        if (sending.Total > needs.FreeSpace)
            throw new RemoteComputerException(RemoteComputerError.StorageFull) { Shortage = new(sending.Total, needs.FreeSpace) };
        lock (_sendings) _sendings.Add(sending);
        try
        {
            var left = new Queue<RemoteContent[]>(missing.Select(pair => pair.File.Content).Chunk(RemoteContentList.MaxCount));
            var changed = new List<string>();
            await TransferAsync(async (session, id, _) =>
            {
                while (left.TryPeek(out RemoteContent[]? some))
                {
                    try
                    {
                        await session.RequestAsync(RemoteContentMethods.Receive, RemoteJson.ToElement(new RemoteContentReceiveParams(id, some)), cancellationToken)
                            .ConfigureAwait(false);
                    }
                    catch (RemoteRpcException ex) when (ex.Code == RemoteErrorCodes.ContentsChanged)
                    {
                        // The others have arrived, and the rest is still to come.
                        changed.AddRange(RemoteJson.FromElement<RemoteContentsChanged>(ex.ErrorData)?.Contents ?? []);
                    }
                    left.Dequeue();
                }
            }, () => sending.Done, cancellationToken).ConfigureAwait(false);
            if (changed.Count > 0) throw new RemoteComputerException(RemoteComputerError.ContentsChanged) { Contents = changed };
            sending.Finish();
            return true;
        }
        finally
        {
            lock (_sendings) _sendings.Remove(sending);
        }
    }

    // Gets contents that the other computer offers into these files.
    public Task ReceiveAsync(IReadOnlyList<RemoteContentFile> files, IProgress<RemoteContentProgress>? progress = null,
        CancellationToken cancellationToken = default)
        => RunAsync(async ending =>
        {
            var receiving = new Receiving(files, progress);
            await TransferAsync(async (_, _, channel) =>
            {
                IReadOnlyList<RemoteContent> changed = await channel.GetAsync(files, receiving, ending).ConfigureAwait(false);
                if (changed.Count > 0)
                    throw new RemoteComputerException(RemoteComputerError.ContentsChanged) { Contents = [.. changed.Select(content => content.Sha256)] };
            }, () => receiving.Done, ending).ConfigureAwait(false);
            return true;
        }, cancellationToken);

    // Ends with the connection, and then says why that has ended.
    private async Task<T> RunAsync<T>(Func<CancellationToken, Task<T>> action, CancellationToken cancellationToken)
    {
        using var ending = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stop.Token);
        try { return await action(ending.Token).ConfigureAwait(false); }
        catch (OperationCanceledException ex) when (LostReason is not null && !cancellationToken.IsCancellationRequested)
        {
            throw new RemoteComputerException(LostReason.Value, ex);
        }
    }

    // The session that is there, or the next one when it has closed.
    private async Task<RemoteSession> GetSessionAsync(string capability, CancellationToken cancellationToken)
    {
        while (true)
        {
            Task renewed = Volatile.Read(ref _renewed).Task;
            cancellationToken.ThrowIfCancellationRequested();
            RemoteSession session = Session;
            if (session.IsClosed)
            {
                await renewed.WaitAsync(cancellationToken).ConfigureAwait(false);
                continue;
            }
            return session.Supports(capability) ? session : throw new RemoteComputerException(RemoteComputerError.Unsupported);
        }
    }

    private async Task<TResult> AskAsync<TParams, TResult>(string capability, string method, TParams parameters, CancellationToken cancellationToken)
        => RemoteJson.FromElement<TResult>(await AskAsync(capability, method, parameters, cancellationToken).ConfigureAwait(false))
            ?? throw new RemoteRpcException(RemoteErrorCodes.InternalError, $"{method} returned null.");

    private async Task<JsonElement> AskAsync<TParams>(string capability, string method, TParams parameters, CancellationToken cancellationToken)
    {
        while (true)
        {
            RemoteSession session = await GetSessionAsync(capability, cancellationToken).ConfigureAwait(false);
            try { return await session.RequestAsync(method, RemoteJson.ToElement(parameters), cancellationToken).ConfigureAwait(false); }
            catch (RemoteSessionClosedException) { }
            catch (RemoteRpcException ex) { throw ExplainAnswer(ex); }
        }
    }

    private static Exception ExplainAnswer(RemoteRpcException error) => error.Code switch
    {
        // The link has just ended there, and the session is about to.
        RemoteErrorCodes.CapabilityNotNegotiated => new RemoteComputerException(RemoteComputerError.NotLinked, error),
        RemoteErrorCodes.NoDirectConnection => new RemoteComputerException(RemoteComputerError.NoDirectConnection, error),
        RemoteErrorCodes.StorageFull => new RemoteComputerException(RemoteComputerError.StorageFull, error)
        {
            Shortage = RemoteJson.FromElement<RemoteStorageShortage>(error.ErrorData)
        },
        _ => error
    };

    // Repeats the transfer on another direct connection for as long as it gets on, as when the network of one of the
    // computers has changed.
    private async Task TransferAsync(Func<RemoteSession, string, RemoteContentChannel, Task> transfer, Func<long> getDone, CancellationToken cancellationToken)
    {
        RemoteContentChannel? used = null;
        int failures = 0;
        long done = getDone();
        while (true)
        {
            try
            {
                if (failures > 0) await Task.Delay(_options.MinRetryDelay * failures, cancellationToken).ConfigureAwait(false);
                (string id, used) = await ConnectDirectlyAsync(cancellationToken).ConfigureAwait(false);
                RemoteSession session = await GetSessionAsync(RemoteContentMethods.Capability, cancellationToken).ConfigureAwait(false);
                try { await transfer(session, id, used).ConfigureAwait(false); }
                catch (RemoteRpcException ex) { throw ExplainAnswer(ex); }
                // The direct connection ends with the session.
                catch (Exception ex) when (ex is RemoteContentConnectionException or RemoteSessionClosedException)
                {
                    throw new RemoteComputerException(RemoteComputerError.NoDirectConnection, ex);
                }
                return;
            }
            catch (RemoteComputerException ex) when (ex.Error == RemoteComputerError.NoDirectConnection && used is not null)
            {
                failures = getDone() > done ? 1 : failures + 1;
                done = Math.Max(done, getDone());
                if (failures > MaxFailures) throw;
                // The other computer can know before this one that the connection has ended, as when this one was asleep.
                await used.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    // The direct connection that is there, or a new one. First one computer listens, then the other, and then both look for each other.
    private async Task<(string Id, RemoteContentChannel Channel)> ConnectDirectlyAsync(CancellationToken cancellationToken)
    {
        await _directGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_direct is { Channel.IsClosed: false } current) return current;
            if (_direct is { } ended) await ended.Channel.DisposeAsync().ConfigureAwait(false);
            _direct = null;
            foreach (RemoteContentWay way in GetWays())
            {
                if (await TryConnectAsync(way, cancellationToken).ConfigureAwait(false) is not { } direct) continue;
                _owner.RememberWay(Computer, way);
                _direct = direct;
                return direct;
            }
            throw new RemoteComputerException(RemoteComputerError.NoDirectConnection);
        }
        finally { _directGate.Release(); }
    }

    // Once this has been stopped, no other one takes its place.
    private async Task DisconnectDirectlyAsync()
    {
        await _directGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_direct is { } direct) await direct.Channel.DisposeAsync().ConfigureAwait(false);
        }
        finally { _directGate.Release(); }
    }

    // The one that worked the last time comes first. A TCP connection is faster than what the peers make, so it is looked for before that.
    private IEnumerable<RemoteContentWay> GetWays()
    {
        bool hostListens = _owner.OnlinePeers.FirstOrDefault(peer => peer.Key == Computer.Value) is { } host
            && RemoteContentRoute.HostListensFirst(OperatingSystem.IsWindows(), host.Platform);
        RemoteContentWay[] ways = hostListens
            ? [RemoteContentWay.HostListens, RemoteContentWay.ClientListens, RemoteContentWay.Peers]
            : [RemoteContentWay.ClientListens, RemoteContentWay.HostListens, RemoteContentWay.Peers];
        RemoteContentWay? last = _owner.RecallWay(Computer);
        return ways.Where(way => way != RemoteContentWay.Peers || _options.Peers is not null).OrderBy(way => way != last);
    }

    private async Task<(string, RemoteContentChannel)?> TryConnectAsync(RemoteContentWay way, CancellationToken cancellationToken)
    {
        RemoteContentRoute route = _options.ContentRoute;
        if (way == RemoteContentWay.Peers) return await TryMeetAsync(route, _options.Peers!, cancellationToken).ConfigureAwait(false);

        RemoteContentRoute.Listener? listener = null;
        if (way == RemoteContentWay.ClientListens)
        {
            try { listener = route.Listen(); }
            catch (Win32Exception ex)
            {
                _options.OnError?.Invoke(ex);
                return null;
            }
        }
        using (listener)
        {
            if (await AgreeAsync(new(listener?.Addresses, listener?.Port ?? 0), cancellationToken).ConfigureAwait(false) is not var (agreed, secret)) return null;
            RemoteContentStream? stream = listener is not null
                ? await listener.AcceptAsync(secret, isHost: false, route.ListenTimeout, cancellationToken).ConfigureAwait(false)
                : await route.DialAsync(agreed.Addresses ?? [], agreed.Port, secret, isHost: false, cancellationToken).ConfigureAwait(false);
            return stream is null ? null : (agreed.Id, new RemoteContentChannel(stream, Find, Serve));
        }
    }

    private async Task<(string, RemoteContentChannel)?> TryMeetAsync(RemoteContentRoute route, IRemotePeers peers, CancellationToken cancellationToken)
    {
        IRemotePeer? peer = null;
        try
        {
            peer = await peers.OfferAsync(cancellationToken).ConfigureAwait(false);
            if (await AgreeAsync(new(Offer: peer.Description), cancellationToken).ConfigureAwait(false) is not var (agreed, secret)) return null;
            IRemotePeer mine = peer;
            peer = null;
            RemoteContentStream? stream = await route.MeetAsync(mine, agreed.Answer, secret, isHost: false, route.PeerTimeout, cancellationToken)
                .ConfigureAwait(false);
            return stream is null ? null : (agreed.Id, new RemoteContentChannel(stream, Find, Serve));
        }
        catch (IOException ex)
        {
            _options.OnError?.Invoke(ex);
            return null;
        }
        finally
        {
            if (peer is not null) await peer.DisposeAsync().ConfigureAwait(false);
        }
    }

    // Null when the other computer cannot connect this way.
    private async Task<(RemoteContentConnectResult Agreed, RemoteContentSecret Secret)?> AgreeAsync(RemoteContentConnectParams parameters,
        CancellationToken cancellationToken)
    {
        try
        {
            RemoteContentConnectResult agreed = await AskAsync<RemoteContentConnectParams, RemoteContentConnectResult>(
                RemoteContentMethods.Capability, RemoteContentMethods.Connect, parameters, cancellationToken).ConfigureAwait(false);
            return (agreed, new RemoteContentSecret(Base64Url.DecodeFromChars(agreed.Id), Base64Url.DecodeFromChars(agreed.Secret)));
        }
        catch (RemoteComputerException ex) when (ex.Error == RemoteComputerError.NoDirectConnection) { return null; }
    }

    private string? Find(string sha256)
    {
        lock (_sendings) return _sendings.Select(sending => sending.Find(sha256)).FirstOrDefault(path => path is not null);
    }

    private void Serve(string sha256, long there)
    {
        Sending[] sendings;
        lock (_sendings) sendings = [.. _sendings];
        foreach (Sending sending in sendings) sending.Report(sha256, there);
    }

    public async ValueTask DisposeAsync()
    {
        _owner.Forget(this);
        await _stop.CancelAsync().ConfigureAwait(false);
        await _keeping.ConfigureAwait(false);
        await _client.DisposeAsync().ConfigureAwait(false);
        await DisconnectDirectlyAsync().ConfigureAwait(false);
    }

    private sealed class Sending
    {
        private readonly Dictionary<string, (string Path, long Before, long Now)> _files;
        private readonly IProgress<RemoteContentProgress>? _progress;
        private long _done;

        internal Sending(IReadOnlyList<(RemoteContentFile File, long Missing)> files, IProgress<RemoteContentProgress>? progress)
        {
            _files = files.ToDictionary(pair => pair.File.Content.Sha256,
                pair => (pair.File.Path, pair.File.Content.Size - pair.Missing, pair.File.Content.Size - pair.Missing));
            _progress = progress;
            Total = files.Sum(pair => pair.Missing);
        }

        internal long Total { get; }

        // Of those that were missing. What was on its way when a connection dropped is sent again, and does not count twice.
        internal long Done { get { lock (_files) return _done; } }

        internal string? Find(string sha256)
        {
            lock (_files) return _files.TryGetValue(sha256, out var file) ? file.Path : null;
        }

        internal void Report(string sha256, long there)
        {
            lock (_files)
            {
                if (_done == Total || !_files.TryGetValue(sha256, out var file) || there <= file.Now) return;
                _files[sha256] = file with { Now = there };
                _done += there - file.Now;
                _progress?.Report(new RemoteContentProgress(_done, Total));
            }
        }

        // The other computer can say that it has everything before this one has counted the last bytes that it sent.
        internal void Finish()
        {
            lock (_files)
            {
                if (_done == Total) return;
                _done = Total;
                _progress?.Report(new RemoteContentProgress(Total, Total));
            }
        }
    }

    private sealed class Receiving(IReadOnlyList<RemoteContentFile> files, IProgress<RemoteContentProgress>? progress) : IRemoteContentTarget
    {
        private readonly long _total = files.Sum(file => file.Content.Size);
        private readonly HashSet<string> _here = [];
        private readonly Dictionary<string, long> _there = [];
        private long _sum;

        internal long Done { get; private set; }

        Task<bool> IRemoteContentTarget.BeginAsync(RemoteContentFile file, CancellationToken cancellationToken)
        {
            lock (_here) return Task.FromResult(!_here.Contains(file.Path));
        }

        void IRemoteContentTarget.Arrive(RemoteContentFile file, long there)
        {
            lock (_here)
            {
                _sum += there - _there.GetValueOrDefault(file.Path);
                _there[file.Path] = there;
                if (_sum <= Done) return;
                Done = _sum;
                progress?.Report(new RemoteContentProgress(Done, _total));
            }
        }

        void IRemoteContentTarget.End(RemoteContentFile file, bool isHere)
        {
            if (!isHere) return;
            lock (_here) _here.Add(file.Path);
        }
    }
}

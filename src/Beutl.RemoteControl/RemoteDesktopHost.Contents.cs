using System.Buffers.Text;
using System.ComponentModel;
using System.Text.Json;

namespace Beutl.RemoteControl;

// The contents of files for the account's other computers, on the side that they connect to. A linked computer asks what
// this one is missing, opens a direct connection, and has this one get it there. On the same connection it gets what this
// one offers.
public sealed partial class RemoteDesktopHost
{
    // Stays free on the drive, so that the rest of the computer goes on working.
    private const long ReservedSpace = 1024L * 1024 * 1024;
    // How long this computer listens for the other one, which first has to learn where.
    private static readonly TimeSpan s_listening = TimeSpan.FromSeconds(30);
    private readonly List<Offer> _offers = [];
    private readonly Dictionary<RemoteSession, DirectConnection> _connections = [];

    // Whether linked computers have a direct connection to this one, on which they send and get files. Theirs would break off if this
    // computer went to sleep.
    public bool HasDirectConnections { get { lock (_gate) return _connections.Values.Any(connection => connection.IsOpen); } }

    // Raised on any thread.
    public event EventHandler? DirectConnectionsChanged;

    // Lets a linked computer get these contents until the result is disposed. served tells how many bytes of the contents of a
    // hash have been sent, counted from their start, on the thread that sends them.
    public IDisposable OfferContents(RemotePublicKey computer, IReadOnlyList<RemoteContentFile> files, Action<string, long>? served = null)
    {
        var offer = new Offer(this, computer, files, served);
        lock (_offers) _offers.Add(offer);
        return offer;
    }

    private string? FindOffered(RemotePublicKey computer, string sha256)
    {
        lock (_offers)
            return _offers.Where(offer => offer.Computer.Equals(computer)).Select(offer => offer.Find(sha256)).FirstOrDefault(path => path is not null);
    }

    private void Serve(RemotePublicKey computer, string sha256, long there)
    {
        Offer[] offers;
        lock (_offers) offers = [.. _offers.Where(offer => offer.Served is not null && offer.Computer.Equals(computer) && offer.Find(sha256) is not null)];
        foreach (Offer offer in offers) offer.Served!(sha256, there);
    }

    private async Task<JsonElement?> HandleContentRequestAsync(RemoteContentStore store, RemoteSession session, string method,
        JsonElement? parameters, CancellationToken cancellationToken)
    {
        // Reads the drive, and the session waits until then.
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        switch (method)
        {
            case RemoteContentMethods.Check:
                IReadOnlyList<RemoteContent> asked = Validate(Read<RemoteContentList>(method, parameters).Contents);
                return RemoteJson.ToElement(new RemoteContentNeeds([.. asked.Select(store.GetMissing)], GetRoom(store)));
            case RemoteContentMethods.Connect:
                return RemoteJson.ToElement(await ConnectDirectlyAsync(session, Read<RemoteContentConnectParams>(method, parameters), cancellationToken)
                    .ConfigureAwait(false));
            default:
                var receive = Read<RemoteContentReceiveParams>(method, parameters);
                await ReceiveContentsAsync(store, session, receive.Connection, Validate(receive.Contents), cancellationToken).ConfigureAwait(false);
                return null;
        }
    }

    private static T Read<T>(string method, JsonElement? parameters) where T : class
    {
        T? value;
        try { value = RemoteJson.FromElement<T>(parameters); }
        catch (JsonException) { value = null; }
        return value ?? throw new RemoteRpcException(RemoteErrorCodes.InvalidParams, $"{method} needs {typeof(T).Name}.");
    }

    private static IReadOnlyList<RemoteContent> Validate(IReadOnlyList<RemoteContent> contents)
        => contents.Count <= RemoteContentList.MaxCount && contents.All(content => content.IsValid)
            ? contents : throw new RemoteRpcException(RemoteErrorCodes.InvalidParams, "The contents are not valid, or too many at once.");

    private static long GetRoom(RemoteContentStore store) => Math.Max(0, store.GetFreeSpace() - ReservedSpace);

    // Answers at once, or as soon as this computer knows how it can be reached. The connection comes about while the client reads the answer.
    private async Task<RemoteContentConnectResult> ConnectDirectlyAsync(RemoteSession session, RemoteContentConnectParams parameters,
        CancellationToken cancellationToken)
    {
        RemoteContentRoute route = _options.ContentRoute;
        var secret = RemoteContentSecret.Create();
        RemoteContentRoute.Listener? listener = null;
        IRemotePeer? peer = parameters.Offer is { } offer ? await AnswerAsync(offer, cancellationToken).ConfigureAwait(false) : null;
        if (peer is null && parameters.Addresses is null)
        {
            try { listener = route.Listen(); }
            catch (Win32Exception ex)
            {
                _options.OnError?.Invoke(ex);
                throw new RemoteRpcException(RemoteErrorCodes.NoDirectConnection, "This computer cannot listen.");
            }
        }
        var connection = new DirectConnection(Base64Url.EncodeToString(secret.Id));
        connection.Open(async stopping =>
        {
            using (listener)
            {
                RemoteContentStream? stream = peer is not null
                    ? await route.MeetAsync(peer, answer: null, secret, isHost: true, s_listening, stopping).ConfigureAwait(false)
                    : listener is not null
                    ? await listener.AcceptAsync(secret, isHost: true, s_listening, stopping).ConfigureAwait(false)
                    : await route.DialAsync(parameters.Addresses!, parameters.Port, secret, isHost: true, stopping).ConfigureAwait(false);
                return stream is null ? null : new RemoteContentChannel(
                    stream, sha256 => FindOffered(session.Peer, sha256), (sha256, there) => Serve(session.Peer, sha256, there));
            }
        });

        DirectConnection? previous;
        lock (_gate)
        {
            _connections.Remove(session, out previous);
            _connections[session] = connection;
        }
        _ = TellAsync(connection);
        if (previous is null) session.Closed += (_, _) => _ = DisconnectAsync(session);
        else await previous.DisposeAsync().ConfigureAwait(false);
        if (session.IsClosed) await DisconnectAsync(session).ConfigureAwait(false);
        return new RemoteContentConnectResult(
            connection.Id, Base64Url.EncodeToString(secret.Key), listener?.Addresses, listener?.Port ?? 0, peer?.Description);
    }

    private async Task<IRemotePeer> AnswerAsync(string offer, CancellationToken cancellationToken)
    {
        if (offer.Length > RemoteContentConnectParams.MaxOfferLength)
            throw new RemoteRpcException(RemoteErrorCodes.InvalidParams, "The offer is too long.");
        try
        {
            if (_options.Peers is { } peers) return await peers.AnswerAsync(offer, cancellationToken).ConfigureAwait(false);
        }
        catch (IOException ex) { _options.OnError?.Invoke(ex); }
        throw new RemoteRpcException(RemoteErrorCodes.NoDirectConnection, "This computer cannot be reached this way.");
    }

    private async Task DisconnectAsync(RemoteSession session)
    {
        DirectConnection? connection;
        lock (_gate) connection = _connections.GetValueOrDefault(session);
        if (connection is null) return;
        // Listed until it has ended, so that DisposeAsync waits for that.
        await connection.DisposeAsync().ConfigureAwait(false);
        lock (_gate)
        {
            if (_connections.GetValueOrDefault(session) == connection) _connections.Remove(session);
        }
    }

    // Tells when the connection is there and when it has ended, or nothing when the two computers do not reach each other.
    private async Task TellAsync(DirectConnection connection)
    {
        await ((Task)connection.Channel).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        if (connection.Channel is not { IsCompletedSuccessfully: true, Result: { } channel }) return;
        DirectConnectionsChanged?.Invoke(this, EventArgs.Empty);
        await channel.Closed.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        DirectConnectionsChanged?.Invoke(this, EventArgs.Empty);
    }

    private async Task ReceiveContentsAsync(RemoteContentStore store, RemoteSession session, string id, IReadOnlyList<RemoteContent> contents,
        CancellationToken cancellationToken)
    {
        DirectConnection? connection;
        lock (_gate) connection = _connections.GetValueOrDefault(session);
        try
        {
            if (connection?.Id != id || await connection.Channel.WaitAsync(cancellationToken).ConfigureAwait(false) is not { } channel)
                throw new RemoteContentConnectionException();
            RemoteContentFile[] files = [.. contents.DistinctBy(content => content.Sha256).Select(content => new RemoteContentFile(content, store.GetPath(content)))];
            if (GetNeeded(store, contents) > GetRoom(store)) throw GetShortage(store, contents);
            IReadOnlyList<RemoteContent> changed = await channel.GetAsync(files, store, cancellationToken).ConfigureAwait(false);
            if (changed.Count > 0)
            {
                throw new RemoteRpcException(RemoteErrorCodes.ContentsChanged, "The contents are not what they were said to be.",
                    RemoteJson.ToElement(new RemoteContentsChanged([.. changed.Select(content => content.Sha256)])));
            }
        }
        catch (RemoteContentConnectionException ex)
        {
            if (ex.InnerException is { } cause) _options.OnError?.Invoke(cause);
            throw new RemoteRpcException(RemoteErrorCodes.NoDirectConnection, ex.Message);
        }
        catch (IOException ex) when (IsDriveFull(ex)) { throw GetShortage(store, contents); }
    }

    private static long GetNeeded(RemoteContentStore store, IReadOnlyList<RemoteContent> contents)
        => contents.DistinctBy(content => content.Sha256).Sum(content => store.GetMissing(content) ?? 0);

    private static RemoteRpcException GetShortage(RemoteContentStore store, IReadOnlyList<RemoteContent> contents)
        => new(RemoteErrorCodes.StorageFull, "There is no room for the contents.",
            RemoteJson.ToElement(new RemoteStorageShortage(GetNeeded(store, contents), GetRoom(store))));

    internal static bool IsDriveFull(IOException exception)
        => OperatingSystem.IsWindows() ? (exception.HResult & 0xFFFF) is 0x70 or 0x27 : exception.HResult == 28;

    // From the moment it is agreed on until the session ends, or another one takes its place.
    private sealed class DirectConnection(string id) : IAsyncDisposable
    {
        private readonly CancellationTokenSource _stop = new();

        public string Id { get; } = id;

        // Null when the two computers do not reach each other this way.
        public Task<RemoteContentChannel?> Channel { get; private set; } = Task.FromResult<RemoteContentChannel?>(null);

        public bool IsOpen => Channel is { IsCompletedSuccessfully: true, Result.IsClosed: false };

        public void Open(Func<CancellationToken, Task<RemoteContentChannel?>> open) => Channel = Task.Run(() => open(_stop.Token));

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync().ConfigureAwait(false);
            await ((Task)Channel).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (Channel.IsCompletedSuccessfully && Channel.Result is { } channel) await channel.DisposeAsync().ConfigureAwait(false);
        }
    }

    private sealed class Offer(RemoteDesktopHost host, RemotePublicKey computer, IReadOnlyList<RemoteContentFile> files, Action<string, long>? served) : IDisposable
    {
        public RemotePublicKey Computer => computer;

        public Action<string, long>? Served => served;

        private readonly Dictionary<string, string> _paths = files.DistinctBy(file => file.Content.Sha256)
            .ToDictionary(file => file.Content.Sha256, file => file.Path);

        public string? Find(string sha256) => _paths.GetValueOrDefault(sha256);

        public void Dispose()
        {
            lock (host._offers) host._offers.Remove(this);
        }
    }
}

using System.Net.WebSockets;

namespace Beutl.RemoteControl;

public enum RemoteRelayStatus
{
    Stopped,
    Connecting,
    Online,
    // The last attempt failed; another follows after a delay.
    Retrying,
    // Another Beutl connected with this computer's key; this one stopped reconnecting until control is turned on again.
    Replaced,
}

// A phone whose key the desktop does not trust yet. Approve or Deny answers it.
public sealed record RemoteApprovalRequest(RemotePublicKey Key, string Name, string Platform);

public sealed class RemoteDesktopHostOptions
{
    // Opens this desktop's relay socket. The desktop passes its key, name and platform to Beutl Web.
    public required Func<RemotePublicKey, CancellationToken, Task<WebSocket>> ConnectRelay { get; init; }

    public required RemotePeerInfo Info { get; init; }

    public IReadOnlyList<string> Capabilities { get; init; } = [];

    public Action<RemoteSession>? SessionInitialized { get; init; }

    // Waits between relay attempts: doubles from the first value up to the second.
    public TimeSpan MinRetryDelay { get; init; } = TimeSpan.FromSeconds(1);

    public TimeSpan MaxRetryDelay { get; init; } = TimeSpan.FromMinutes(1);

    // Unknown phones waiting for approval. Further unknown keys are refused until one is answered, so a phone that
    // opens many keys cannot pile up notifications.
    public int MaxPendingApprovals { get; init; } = 8;

    public Action<Exception>? OnError { get; init; }
}

// The desktop's side of remote control: keeps the relay socket open while control from a phone is allowed, accepts
// each phone connection on it or on a DataChannel, and asks the user about phones it does not know. A phone is
// trusted only after its user approves it here; Beutl Web only tells the desktop which keys exist.
public sealed class RemoteDesktopHost : IAsyncDisposable
{
    private readonly object _gate = new();
    private readonly RemoteDeviceStore _store;
    private readonly RemoteDesktopHostOptions _options;
    // Made when control is first turned on, so that a desktop that never uses it keeps no key, and a key file that
    // cannot be read or written only keeps the relay from connecting.
    private RemoteIdentity? _identity;
    private RemoteHost? _host;
    private readonly Dictionary<RemotePublicKey, RemoteApprovalRequest> _pending = [];
    private readonly HashSet<RemotePublicKey> _denied = [];
    private CancellationTokenSource? _run;
    private Task _runTask = Task.CompletedTask;
    private RemoteRelayClient? _relay;
    private RemoteRelayStatus _status;

    public RemoteDesktopHost(RemoteDeviceStore store, RemoteDesktopHostOptions options)
    {
        _store = store;
        _options = options;
    }

    // This desktop's key, or null until control has been turned on.
    public RemotePublicKey? PublicKey { get { lock (_gate) return _identity?.PublicKey; } }

    public RemoteRelayStatus Status { get { lock (_gate) return _status; } }

    public IReadOnlyList<RemoteApprovalRequest> PendingApprovals { get { lock (_gate) return [.. _pending.Values]; } }

    public IReadOnlyList<RemoteRelayPeer> OnlinePeers { get { lock (_gate) return _relay?.Peers ?? []; } }

    public event EventHandler? StatusChanged;

    // A new phone asked to connect. Raised once per key until it is approved or denied.
    public event EventHandler<RemoteApprovalRequest>? ApprovalRequested;

    public event EventHandler? PeersChanged;

    // The pending approvals changed: a phone asked, or one was approved or denied.
    public event EventHandler? PendingChanged;

    // Starts keeping the relay socket open. Does nothing while it already runs.
    public void Start()
    {
        lock (_gate)
        {
            if (_run is not null) return;
            _run = new CancellationTokenSource();
            try { EnsureHost(); }
            catch (Exception)
            {
                // The run loop tries again before each connection, and reports the error there.
            }
            _runTask = RunAsync(_run.Token);
        }
    }

    // Loads or creates the key on first use. Throws when the key file cannot be read or written.
    private RemoteHost EnsureHost()
    {
        lock (_gate)
        {
            if (_host is not null) return _host;
            _identity = _store.LoadOrCreateIdentity();
            _host = new RemoteHost(_identity, new RemoteHostOptions
            {
                Trust = Trust,
                Info = _options.Info,
                Capabilities = _options.Capabilities,
                SessionInitialized = _options.SessionInitialized,
            });
            return _host;
        }
    }

    // Closes the relay socket and ends every session; phones must connect again once it starts again.
    public async Task StopAsync()
    {
        CancellationTokenSource? run;
        Task task;
        lock (_gate)
        {
            run = _run;
            _run = null;
            task = _runTask;
        }
        if (run is null) return;
        RemoteHost? host;
        lock (_gate) host = _host;
        // Tell the phones first, while the relay socket can still carry the close.
        if (host is not null)
            await Task.WhenAll(host.Sessions.Select(session => session.CloseAsync("Control from a phone was turned off.")))
            .ConfigureAwait(false);
        RemoteRelayClient? relay;
        lock (_gate) relay = _relay;
        // The closes are queued on the relay socket; let them leave before it closes.
        if (relay is not null) await relay.FlushAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        run.Cancel();
        await task.ConfigureAwait(false);
        run.Dispose();
        lock (_gate) _pending.Clear();
        PendingChanged?.Invoke(this, EventArgs.Empty);
        SetStatus(RemoteRelayStatus.Stopped);
    }

    // A transport that carries a phone's frames outside the relay, such as the preview's DataChannel.
    public async Task AcceptAsync(IRemoteTransport transport)
    {
        RemoteHost? host;
        lock (_gate) host = _host;
        try
        {
            // Control has never been on, so no phone can be trusted.
            if (host is null) await transport.DisposeAsync().ConfigureAwait(false);
            else await host.AcceptAsync(transport).ConfigureAwait(false);
        }
        catch (Exception ex) { _options.OnError?.Invoke(ex); }
    }

    public void Approve(RemotePublicKey key)
    {
        RemoteApprovalRequest? request;
        lock (_gate) _pending.TryGetValue(key, out request);
        // Save first: when the write fails the phone stays pending so the user can retry.
        _store.Trust(new RemoteTrustedDevice(key.Value, request?.Name ?? "", request?.Platform ?? "", DateTimeOffset.UtcNow));
        lock (_gate)
        {
            _pending.Remove(key);
            _denied.Remove(key);
            if (_host is not null) _host.Allow(key);
        }
        PendingChanged?.Invoke(this, EventArgs.Empty);
    }

    // Refuses the phone until Beutl restarts; it may ask again then.
    public void Deny(RemotePublicKey key)
    {
        lock (_gate)
        {
            _pending.Remove(key);
            _denied.Add(key);
        }
        PendingChanged?.Invoke(this, EventArgs.Empty);
    }

    // Forgets an approved phone and ends its sessions at once. The host refuses it before the saved list is written,
    // so a failed write leaves the phone refused instead of letting a new connection slip in.
    public async Task RevokeAsync(RemotePublicKey key)
    {
        RemoteHost? host;
        lock (_gate) host = _host;
        if (host is not null) await host.RevokeAsync(key).ConfigureAwait(false);
        _store.Remove(key.Value);
    }

    private RemoteTrust Trust(RemotePublicKey key)
    {
        RemoteApprovalRequest? request = null;
        lock (_gate)
        {
            // Turning control off refuses every phone, approved or not, on every transport. A phone that reaches a
            // desktop while it turns control off is asked to retry rather than told to forget the desktop.
            if (_run is null) return _host is null ? RemoteTrust.Untrusted : RemoteTrust.ApprovalRequired;
            if (_store.IsTrusted(key)) return RemoteTrust.Trusted;
            if (_denied.Contains(key)) return RemoteTrust.Untrusted;
            if (!_pending.ContainsKey(key))
            {
                if (_pending.Count >= Math.Max(1, _options.MaxPendingApprovals))
                    return RemoteTrust.Untrusted;
                // The relay's list names the device; a phone that is not listed is still asked about, by its key.
                RemoteRelayPeer? peer = _relay?.Peers.FirstOrDefault(p => p.Key == key.Value);
                request = new RemoteApprovalRequest(key, peer?.Name ?? "", peer?.Platform ?? "");
                _pending[key] = request;
            }
        }
        if (request is not null)
        {
            ApprovalRequested?.Invoke(this, request);
            PendingChanged?.Invoke(this, EventArgs.Empty);
        }
        return RemoteTrust.ApprovalRequired;
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        await Task.Yield();
        TimeSpan delay = _options.MinRetryDelay;
        while (!cancellationToken.IsCancellationRequested)
        {
            SetStatus(RemoteRelayStatus.Connecting);
            DateTimeOffset connectedAt = default;
            bool replaced = false;
            try
            {
                EnsureHost();
                RemotePublicKey key;
                lock (_gate) key = _identity!.PublicKey;
                WebSocket socket = await _options.ConnectRelay(key, cancellationToken).ConfigureAwait(false);
                await using var relay = new RemoteRelayClient(socket);
                relay.TransportOpened += transport => _ = AcceptAsync(transport);
                relay.PeersChanged += () => PeersChanged?.Invoke(this, EventArgs.Empty);
                lock (_gate) _relay = relay;
                Task completion = relay.Start();
                connectedAt = DateTimeOffset.UtcNow;
                SetStatus(RemoteRelayStatus.Online);
                await completion.WaitAsync(cancellationToken).ConfigureAwait(false);
                replaced = relay.CloseStatus == RemoteRelayClient.ReplacedCloseCode;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _options.OnError?.Invoke(ex);
            }
            finally
            {
                lock (_gate) _relay = null;
                PeersChanged?.Invoke(this, EventArgs.Empty);
            }

            // Another Beutl took this computer's key (relay close 4000). Reconnecting would take it back and start a
            // loop between the two, so stop here until control is turned off and on.
            if (replaced)
            {
                SetStatus(RemoteRelayStatus.Replaced);
                return;
            }

            // A socket that stayed up a while was a working connection; start the back-off over.
            if (connectedAt != default && DateTimeOffset.UtcNow - connectedAt > TimeSpan.FromSeconds(30))
                delay = _options.MinRetryDelay;
            SetStatus(RemoteRelayStatus.Retrying);
            try { await Task.Delay(delay, cancellationToken).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
            delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, _options.MaxRetryDelay.Ticks));
        }
    }

    private void SetStatus(RemoteRelayStatus status)
    {
        lock (_gate)
        {
            if (_status == status) return;
            _status = status;
        }
        StatusChanged?.Invoke(this, EventArgs.Empty);
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        RemoteHost? host;
        RemoteIdentity? identity;
        lock (_gate)
        {
            host = _host;
            identity = _identity;
        }
        if (host is not null) await host.DisposeAsync().ConfigureAwait(false);
        identity?.Dispose();
    }
}

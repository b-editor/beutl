using Beutl.RemoteControl;

namespace Beutl.Services.ComputerExports;

// The connections with other computers that exports need, one for each. Whoever needs one shares it with the others, and it
// closes a while after the last use, as the next check of the export panel comes soon.
internal sealed class ComputerConnections(RemoteDesktopHost host) : IAsyncDisposable
{
    private static readonly string[] s_capabilities = [RemoteContentMethods.Capability, RemoteComputerExportMethods.Capability];
    private static readonly TimeSpan s_linger = TimeSpan.FromSeconds(30);

    private readonly object _gate = new();
    private readonly Dictionary<RemotePublicKey, Entry> _entries = [];
    private readonly CancellationTokenSource _stop = new();

    // What another computer tells of an export by itself. Raised on any thread.
    public event Action<RemotePublicKey, RemoteComputerExport>? Told;

    // Throws a RemoteComputerException when there is no connection.
    public async Task<Lease> OpenAsync(RemotePublicKey computer, CancellationToken cancellationToken)
    {
        Entry entry;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_stop.IsCancellationRequested, this);
            if (!_entries.TryGetValue(computer, out Entry? known) || known.HasEnded)
                _entries[computer] = known = new Entry(computer, Task.Run(() => ConnectAsync(computer)));
            entry = known;
            entry.Uses++;
        }

        try
        {
            return new Lease(this, entry, await entry.Connecting.WaitAsync(cancellationToken).ConfigureAwait(false));
        }
        catch
        {
            Release(entry);
            throw;
        }
    }

    private Task<RemoteComputerConnection> ConnectAsync(RemotePublicKey computer)
        => host.ConnectAsync(computer, s_capabilities, (session, method, parameters) =>
        {
            if (method == RemoteComputerExportMethods.Changed && RemoteJson.FromElement<RemoteComputerExport>(parameters) is { } export)
                Told?.Invoke(session.Peer, export);
        }, _stop.Token);

    private async void Release(Entry entry)
    {
        int release;
        lock (_gate)
        {
            if (--entry.Uses > 0) return;

            release = ++entry.Releases;
        }

        if (!entry.HasEnded) await Task.Delay(s_linger, _stop.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        lock (_gate)
        {
            // Somebody needs it again or has needed it since, or has closed it.
            if (entry.Uses > 0 || entry.Releases != release || entry.IsClosing) return;

            entry.IsClosing = true;
            if (_entries.GetValueOrDefault(entry.Computer) == entry) _entries.Remove(entry.Computer);
        }

        await CloseAsync(entry).ConfigureAwait(false);
    }

    private static async Task CloseAsync(Entry entry)
    {
        await ((Task)entry.Connecting).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        if (entry.Connecting.IsCompletedSuccessfully) await entry.Connecting.Result.DisposeAsync().ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        Entry[] entries;
        lock (_gate)
        {
            if (_stop.IsCancellationRequested) return;

            _stop.Cancel();
            entries = [.. _entries.Values.Where(entry => !entry.IsClosing)];
            _entries.Clear();
            foreach (Entry entry in entries) entry.IsClosing = true;
        }

        await Task.WhenAll(entries.Select(CloseAsync)).ConfigureAwait(false);
    }

    // The connection for one user of it.
    internal sealed class Lease(ComputerConnections owner, Entry entry, RemoteComputerConnection connection) : IDisposable
    {
        private bool _isDisposed;

        public RemoteComputerConnection Connection => connection;

        public void Dispose()
        {
            if (_isDisposed) return;

            _isDisposed = true;
            owner.Release(entry);
        }
    }

    internal sealed class Entry(RemotePublicKey computer, Task<RemoteComputerConnection> connecting)
    {
        public RemotePublicKey Computer => computer;

        public Task<RemoteComputerConnection> Connecting => connecting;

        public int Uses { get; set; }

        // How often the last one who used it has let go of it.
        public int Releases { get; set; }

        public bool IsClosing { get; set; }

        // There was none, or it has been lost. The next one who needs it connects again.
        public bool HasEnded => IsClosing || connecting.IsFaulted || connecting.IsCanceled
            || (connecting.IsCompletedSuccessfully && connecting.Result.LostReason is not null);
    }
}

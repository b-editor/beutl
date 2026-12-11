using Beutl.RemoteControl;

namespace Beutl.Services;

// A project loaded for a phone, and the lease that keeps it loaded while the phone has it open.
internal sealed record RemoteLoadedProject(
    bool Joined, IReadOnlyList<RemoteSceneInfo> Scenes, string? PreviewScene, IDisposable Lease);

// Loads projects for phones. The app's implementation loads them in the background of the current window.
internal interface IRemoteProjectLoader
{
    // Loads the project, or joins it when it is loaded already, and takes a lease on it. Throws RemoteRpcException
    // when the file is missing, another window has it, or it cannot be read.
    Task<RemoteLoadedProject> LoadAsync(string projectFile, CancellationToken cancellationToken);
}

// projects/open and projects/close (#5526). A project stays loaded while a phone holds it, and its lease ends when the
// phone closes it or its session ends; the idle unloader then saves and unloads it after its timeout, unless the window
// shows it or an agent turn runs in it.
internal sealed class RemoteProjectOpener
{
    private readonly IRemoteProjectLoader _loader;
    private readonly RemoteProjectCatalog _catalog;
    private readonly object _gate = new();
    private readonly Dictionary<RemoteSession, Dictionary<string, IDisposable>> _leases = [];

    public RemoteProjectOpener(IRemoteProjectLoader loader, RemoteProjectCatalog catalog)
    {
        _loader = loader;
        _catalog = catalog;
    }

    public async Task<RemoteProjectOpened> OpenAsync(RemoteSession session, RemoteProjectOpenParams parameters,
        CancellationToken cancellationToken)
    {
        string file = await _catalog.FindAsync(parameters.Id, cancellationToken).ConfigureAwait(false)
            ?? throw new RemoteRpcException(RemoteErrorCodes.ProjectNotFound, "The project is not in the list.");
        RemoteLoadedProject loaded = await _loader.LoadAsync(file, cancellationToken).ConfigureAwait(false);
        Keep(session, parameters.Id, loaded.Lease);

        RemoteProject project = await _catalog.DescribeAsync(file, cancellationToken).ConfigureAwait(false);
        IReadOnlyList<RemoteThreadSummary> threads = await _catalog.ListThreadsAsync(file, cancellationToken).ConfigureAwait(false);
        return new RemoteProjectOpened(project, loaded.Joined, loaded.Scenes, threads, loaded.PreviewScene);
    }

    public Task<object?> CloseAsync(RemoteSession session, RemoteProjectCloseParams parameters)
    {
        IDisposable? lease = null;
        lock (_gate)
        {
            if (_leases.TryGetValue(session, out var held))
                held.Remove(parameters.Id, out lease);
        }
        lease?.Dispose();
        return Task.FromResult<object?>(null);
    }

    // The projects a session holds, for tests.
    internal IReadOnlyList<string> HeldBy(RemoteSession session)
    {
        lock (_gate) return _leases.TryGetValue(session, out var held) ? [.. held.Keys] : [];
    }

    private void Keep(RemoteSession session, string id, IDisposable lease)
    {
        bool closed = false;
        bool first = false;
        IDisposable? extra = null;
        lock (_gate)
        {
            if (session.IsClosed)
            {
                closed = true;
            }
            else
            {
                if (!_leases.TryGetValue(session, out var held))
                {
                    _leases[session] = held = [];
                    first = true;
                }
                // A phone that opens the project again keeps the lease it has.
                if (!held.TryAdd(id, lease))
                    extra = lease;
            }
        }
        if (closed)
        {
            lease.Dispose();
            throw new RemoteSessionClosedException("The session ended.");
        }
        extra?.Dispose();
        if (first)
        {
            session.Closed += (_, _) => ReleaseAll(session);
            // It may have ended before the handler was added.
            if (session.IsClosed)
                ReleaseAll(session);
        }
    }

    // A phone whose session ended (its resume window passed, or it was revoked) has left its projects.
    private void ReleaseAll(RemoteSession session)
    {
        Dictionary<string, IDisposable>? held;
        lock (_gate) _leases.Remove(session, out held);
        foreach (IDisposable lease in held?.Values ?? Enumerable.Empty<IDisposable>())
            lease.Dispose();
    }
}

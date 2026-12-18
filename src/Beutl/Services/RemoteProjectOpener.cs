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

// Clones a hosted repository of the signed-in account on the host, when needed, and returns its project file.
internal interface IRemoteHostedRepositoryLoader
{
    Task<string> CloneHostedRepositoryAsync(string repositoryId, CancellationToken cancellationToken);

    Task<string> CloneHostedRepositoryAsync(string repositoryId, Beutl.Api.Objects.AuthenticatedUser? expectedUser,
        CancellationToken cancellationToken)
        => CloneHostedRepositoryAsync(repositoryId, cancellationToken);

    // Makes a cloned project's file discoverable as a listed project before it is described, so its returned ID can be
    // resolved by later requests.
    Task IncludeProjectAsync(string projectFile, CancellationToken cancellationToken) => Task.CompletedTask;
}

// projects/open and projects/close (#5526). A project stays loaded while a phone holds it, and its lease ends when the
// phone closes it or its session ends; the idle unloader then saves and unloads it after its timeout, unless the window
// shows it or an agent turn runs in it.
internal sealed class RemoteProjectOpener
{
    private readonly IRemoteProjectLoader _loader;
    private readonly RemoteProjectCatalog _catalog;
    private readonly IRemoteHostedRepositoryLoader? _hostedLoader;
    private readonly object _gate = new();
    // The threads an open result lists; a phone with more asks for the list.
    internal const int MaxOpenedThreads = 100;

    private readonly Dictionary<RemoteSession, Dictionary<string, LeaseGroup>> _leases = [];
    // Counts each session's closes of a project, so an open that was still loading when the phone left keeps nothing.
    private readonly Dictionary<RemoteSession, Dictionary<string, long>> _closes = [];
    private readonly HashSet<RemoteSession> _tracked = [];

    public RemoteProjectOpener(IRemoteProjectLoader loader, RemoteProjectCatalog catalog,
        IRemoteHostedRepositoryLoader? hostedLoader = null)
    {
        _loader = loader;
        _catalog = catalog;
        _hostedLoader = hostedLoader;
    }

    public async Task<RemoteProjectOpened> OpenAsync(RemoteSession session, RemoteProjectOpenParams parameters,
        CancellationToken cancellationToken)
    {
        Dictionary<string, long> closesBefore = ClosesSnapshot(session);
        string file = await _catalog.GetFileAsync(parameters.Id, cancellationToken).ConfigureAwait(false);
        RemoteLoadedProject loaded = await _loader.LoadAsync(file, cancellationToken).ConfigureAwait(false);
        RemoteProject project;
        try
        {
            project = await _catalog.DescribeAsync(file, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            loaded.Lease.Dispose();
            throw;
        }

        string projectId = project.Id;
        bool kept = Keep(session, projectId, file, loaded.Lease, closesBefore, parameters.Id, out LeaseGroup? keptGroup);
        try
        {
            RemoteThreadList page = await _catalog.ListThreadsAsync(file, cancellationToken, MaxOpenedThreads,
                boundBytes: session.Supports(RemoteThreadMethods.PagingCapability), includeArchived: false).ConfigureAwait(false);
            return new RemoteProjectOpened(project, loaded.Joined, loaded.Scenes, page.Threads,
                loaded.PreviewScene, MoreThreads: page.Next is not null);
        }
        catch
        {
            // A failed or cancelled open leaves nothing held, but keeps the lease of an earlier open of the project.
            if (kept)
            {
                Release(session, projectId, keptGroup);
            }
            throw;
        }
    }

    // projects/hosted/open (#5563): clone the hosted repository when it is not cloned yet, then open its project in
    // the background as projects/open does.
    public async Task<RemoteProjectOpened> OpenHostedAsync(RemoteSession session, RemoteHostedRepositoryOpenParams parameters,
        CancellationToken cancellationToken)
        => await OpenHostedAsync(session, parameters, null, cancellationToken).ConfigureAwait(false);

    public async Task<RemoteProjectOpened> OpenHostedAsync(RemoteSession session, RemoteHostedRepositoryOpenParams parameters,
        Beutl.Api.Objects.AuthenticatedUser? expectedUser, CancellationToken cancellationToken)
    {
        if (_hostedLoader is null)
            throw new RemoteRpcException(RemoteErrorCodes.CapabilityNotNegotiated,
                "Opening hosted repositories needs the \"projects.hosted\" capability.");
        Dictionary<string, long> closesBefore = ClosesSnapshot(session);
        string file = await _hostedLoader.CloneHostedRepositoryAsync(parameters.RepositoryId, expectedUser, cancellationToken)
            .ConfigureAwait(false);
        RemoteLoadedProject loaded = await _loader.LoadAsync(file, cancellationToken).ConfigureAwait(false);
        RemoteProject project;
        try
        {
            await _hostedLoader.IncludeProjectAsync(file, cancellationToken).ConfigureAwait(false);
            // Read the ID after loading added the clone to the recent list, since the list may assign it a path-based ID
            // when another listed project already has the project file's own ID.
            project = await _catalog.DescribeAsync(file, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            loaded.Lease.Dispose();
            throw;
        }

        string projectId = project.Id;
        bool kept = Keep(session, projectId, file, loaded.Lease, closesBefore, null, out LeaseGroup? keptGroup);
        try
        {
            RemoteThreadList page = await _catalog.ListThreadsAsync(file, cancellationToken, MaxOpenedThreads,
                boundBytes: session.Supports(RemoteThreadMethods.PagingCapability), includeArchived: false).ConfigureAwait(false);
            return new RemoteProjectOpened(project, loaded.Joined, loaded.Scenes, page.Threads,
                loaded.PreviewScene, MoreThreads: page.Next is not null);
        }
        catch
        {
            if (kept)
            {
                Release(session, projectId, keptGroup);
            }
            throw;
        }
    }

    private long ClosesOf(RemoteSession session, string id)
    {
        lock (_gate) return ClosesOfLocked(session, id);
    }

    private Dictionary<string, long> ClosesSnapshot(RemoteSession session)
    {
        lock (_gate)
        {
            return _closes.TryGetValue(session, out var counts)
                ? new Dictionary<string, long>(counts, StringComparer.Ordinal)
                : new Dictionary<string, long>(StringComparer.Ordinal);
        }
    }

    private void Release(RemoteSession session, string id, LeaseGroup? group)
    {
        if (group is null)
            return;
        IDisposable? toDispose = null;
        lock (_gate)
        {
            if (group.OpenCount > 0)
                group.OpenCount--;
            if (group.OpenCount == 0
                && _leases.TryGetValue(session, out var leases)
                && leases.TryGetValue(id, out LeaseGroup? current)
                && ReferenceEquals(current, group))
            {
                leases.Remove(id);
                toDispose = group.PhysicalLease;
            }
        }
        toDispose?.Dispose();
    }

    public Task<object?> CloseAsync(RemoteSession session, RemoteProjectCloseParams parameters)
    {
        IDisposable? lease = null;
        lock (_gate)
        {
            if (_leases.TryGetValue(session, out var held))
            {
                if (held.Remove(parameters.Id, out LeaseGroup? group))
                    lease = group.PhysicalLease;
            }
            if (!session.IsClosed)
            {
                if (!_closes.TryGetValue(session, out var counts))
                    _closes[session] = counts = [];
                counts[parameters.Id] = counts.GetValueOrDefault(parameters.Id) + 1;
            }
        }
        lease?.Dispose();
        Track(session);
        return Task.FromResult<object?>(null);
    }

    // The projects a session holds, for tests.
    internal IReadOnlyList<string> HeldBy(RemoteSession session)
    {
        lock (_gate) return _leases.TryGetValue(session, out var held) ? [.. held.Keys] : [];
    }

    // True when this lease is now the one held; false when the session already held the project, or the phone closed
    // it after the open began (closes is the count of closes then).
    private bool Keep(RemoteSession session, string id, string file, IDisposable lease,
        Dictionary<string, long> closesBefore, string? alsoId, out LeaseGroup? keptGroup)
    {
        bool kept = false;
        bool conflict = false;
        LeaseGroup? openedGroup = null;
        IDisposable? disposeAfter = null;
        lock (_gate)
        {
            bool closed = ClosesOfLocked(session, id) != closesBefore.GetValueOrDefault(id)
                || (alsoId is not null && alsoId != id
                    && ClosesOfLocked(session, alsoId) != closesBefore.GetValueOrDefault(alsoId));
            if (!session.IsClosed && !closed)
            {
                if (!_leases.TryGetValue(session, out var held))
                    _leases[session] = held = [];
                if (held.TryGetValue(id, out LeaseGroup? group))
                {
                    if (string.Equals(group.File, file, StringComparison.Ordinal))
                    {
                        // Overlapping opens share the held activity, so one failed open must not release another's.
                        group.OpenCount++;
                        disposeAfter = lease;
                        openedGroup = group;
                        kept = true;
                    }
                    else
                    {
                        // Never replace an earlier open's activity when the catalog reassigns this ID to another file.
                        conflict = true;
                    }
                }
                else
                {
                    openedGroup = new LeaseGroup(file, lease);
                    held[id] = openedGroup;
                    kept = true;
                }
            }
        }
        disposeAfter?.Dispose();
        keptGroup = kept ? openedGroup : null;
        if (!kept)
            lease.Dispose();
        // Track before throwing so a session that closed after the lease was recorded still releases it.
        Track(session);
        if (session.IsClosed)
            throw new RemoteSessionClosedException("The session ended.");
        if (conflict)
            throw new RemoteRpcException(RemoteErrorCodes.ProjectNotFound,
                "The project ID now refers to a different file. Refresh the list and close the earlier open.");
        return kept;
    }

    private long ClosesOfLocked(RemoteSession session, string id)
        => _closes.TryGetValue(session, out var counts) ? counts.GetValueOrDefault(id) : 0;

    // Releases what a session holds once it ends.
    private void Track(RemoteSession session)
    {
        lock (_gate)
        {
            if (!_tracked.Add(session))
                return;
        }
        session.Closed += (_, _) => ReleaseAll(session);
        // It may have ended before the handler was added.
        if (session.IsClosed)
            ReleaseAll(session);
    }

    // A phone whose session ended (its resume window passed, or it was revoked) has left its projects.
    private void ReleaseAll(RemoteSession session)
    {
        Dictionary<string, LeaseGroup>? held;
        lock (_gate)
        {
            _leases.Remove(session, out held);
            _closes.Remove(session);
            _tracked.Remove(session);
        }
        foreach (LeaseGroup group in held?.Values ?? Enumerable.Empty<LeaseGroup>())
            group.PhysicalLease.Dispose();
    }

    private sealed class LeaseGroup(string file, IDisposable physicalLease)
    {
        public string File { get; } = file;
        public IDisposable PhysicalLease { get; } = physicalLease;
        public int OpenCount { get; set; } = 1;
    }
}

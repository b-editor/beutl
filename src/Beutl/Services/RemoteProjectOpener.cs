using Beutl.RemoteControl;

namespace Beutl.Services;

// A project loaded for a phone, and the lease that keeps it loaded while the phone has it open.
internal sealed record RemoteLoadedProject(
    bool Joined, IReadOnlyList<RemoteSceneInfo> Scenes, string? PreviewScene, IDisposable Lease);

// Loads projects for phones. The app's implementation loads them in the background of the current window, unless a window has them.
internal interface IRemoteProjectLoader
{
    // Loads the project, or joins it when it is loaded already, and takes a lease on it. Throws RemoteRpcException
    // when the file is missing, another window is just opening it, or it cannot be read.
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
    private readonly RemoteSessionProjects<LeaseGroup> _projects;
    // The threads an open result lists; a phone with more asks for the list.
    internal const int MaxOpenedThreads = 100;

    public RemoteProjectOpener(IRemoteProjectLoader loader, RemoteProjectCatalog catalog,
        IRemoteHostedRepositoryLoader? hostedLoader = null)
    {
        _loader = loader;
        _catalog = catalog;
        _hostedLoader = hostedLoader;
        _projects = new RemoteSessionProjects<LeaseGroup>(group =>
        {
            group.PhysicalLease.Dispose();
            return ValueTask.CompletedTask;
        });
    }

    public async Task<RemoteProjectOpened> OpenAsync(RemoteSession session, RemoteProjectOpenParams parameters,
        CancellationToken cancellationToken)
    {
        Dictionary<string, long> closesBefore = _projects.CloseCountsSnapshot(session);
        string file = await _catalog.GetFileAsync(parameters.Id, cancellationToken).ConfigureAwait(false);
        return await OpenFileAsync(session, file, closesBefore, parameters.Id, includeWith: null, cancellationToken)
            .ConfigureAwait(false);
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
        Dictionary<string, long> closesBefore = _projects.CloseCountsSnapshot(session);
        string file = await _hostedLoader.CloneHostedRepositoryAsync(parameters.RepositoryId, expectedUser, cancellationToken)
            .ConfigureAwait(false);
        return await OpenFileAsync(session, file, closesBefore, requestedId: null, _hostedLoader, cancellationToken)
            .ConfigureAwait(false);
    }

    // includeWith adds a cloned project to the list before it is described.
    private async Task<RemoteProjectOpened> OpenFileAsync(RemoteSession session, string file,
        Dictionary<string, long> closesBefore, string? requestedId, IRemoteHostedRepositoryLoader? includeWith,
        CancellationToken cancellationToken)
    {
        RemoteLoadedProject loaded = await _loader.LoadAsync(file, cancellationToken).ConfigureAwait(false);
        RemoteProject project;
        try
        {
            if (includeWith is not null)
                await includeWith.IncludeProjectAsync(file, cancellationToken).ConfigureAwait(false);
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
        LeaseGroup? kept = Keep(session, projectId, file, loaded.Lease, closesBefore, requestedId);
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
            Release(session, projectId, kept);
            throw;
        }
    }

    private void Release(RemoteSession session, string id, LeaseGroup? group)
    {
        if (group is null)
            return;
        bool removed = _projects.TryRelease(session, id, group, existing =>
        {
            if (existing.OpenCount > 0)
                existing.OpenCount--;
            return existing.OpenCount == 0;
        });
        if (removed) group.PhysicalLease.Dispose();
    }

    public Task<object?> CloseAsync(RemoteSession session, RemoteProjectCloseParams parameters)
    {
        LeaseGroup? group = _projects.Close(session, parameters.Id);
        group?.PhysicalLease.Dispose();
        return Task.FromResult<object?>(null);
    }

    // The projects a session holds, for tests.
    internal IReadOnlyList<string> HeldBy(RemoteSession session)
    {
        return _projects.ProjectIdsOf(session);
    }

    // The group now held for the project: a new one with this lease, or the one the session already had. Null when the
    // phone closed the project after the open began (closesBefore has the counts of closes then).
    private LeaseGroup? Keep(RemoteSession session, string id, string file, IDisposable lease,
        Dictionary<string, long> closesBefore, string? alsoId)
    {
        var created = new LeaseGroup(file, lease);
        RemoteSessionInsertOutcome outcome = _projects.TryAddOrJoin(session, id, alsoId, closesBefore, created,
            existing =>
            {
                if (!string.Equals(existing.File, file, StringComparison.Ordinal))
                    return false;
                // Overlapping opens share the held activity, so one failed open must not release another's.
                existing.OpenCount++;
                return true;
            },
            out LeaseGroup? kept);
        if (outcome != RemoteSessionInsertOutcome.Added)
            lease.Dispose();
        // Track before throwing so a session that closed after the lease was recorded still releases it.
        _projects.Track(session);
        if (session.IsClosed)
            throw new RemoteSessionClosedException("The session ended.");
        if (outcome == RemoteSessionInsertOutcome.Conflict)
            throw new RemoteRpcException(RemoteErrorCodes.ProjectNotFound,
                "The project ID now refers to a different file. Refresh the list and close the earlier open.");
        return kept;
    }

    private sealed class LeaseGroup(string file, IDisposable physicalLease)
    {
        public string File { get; } = file;
        public IDisposable PhysicalLease { get; } = physicalLease;
        public int OpenCount { get; set; } = 1;
    }
}

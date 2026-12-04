using Microsoft.Extensions.Logging;

namespace Beutl.Services;

// What keeps the windows apart on disk. Within a window the project transitions do (ProjectService.Transitions.cs), and
// each window has its own. Between the windows:
// - A window reserves the file of a project it is about to open, and that of one a transition closes to open it again,
//   so the file belongs to one window at every moment, not only while a session holds it.
// - While a window reads a project from its files, or writes those of a new one, no other window replaces files around
//   them, as restoring a version does (TryKeepFiles). Such a worktree mutation in turn keeps a project from being
//   opened.
// - A change to files that any project could use, as moving unused assets aside, first looks at what the loaded
//   projects use. It holds the openings of the other windows back, and waits for those that have begun
//   (HoldOpeningsAsync).
//
// Nobody waits in a circle, because of the order in which a window takes these:
// - Its own transition comes first. No window waits for the transition of another one.
// - A window that holds openings back waits for the openings that run in the others, and from then on for nothing of
//   theirs: it took its project-file write before, or keeps its files, and it only tries for a worktree mutation.
// - An opening that has begun waits for no window that could be waiting for it. A request that cannot begin gives its
//   transition up before it waits.
// - A worktree mutation that is about to close its project waits for a window that holds openings back, and for nothing
//   else of another window.
internal sealed partial class LoadedProjects
{
    // All of these are guarded by WorkspaceSync.
    private readonly List<ProjectFileReservation> _files = [];
    private readonly List<WindowFileWork> _openings = [];
    private readonly List<WindowFileWork> _openingHolds = [];
    // Completed, and replaced, when one of the above ends.
    private TaskCompletionSource _fileWorkEnded = CreateCompletion();

    private Task FileWorkEnded
    {
        get
        {
            lock (WorkspaceSync)
            {
                return _fileWorkEnded.Task;
            }
        }
    }

    // The window other than asking that has the project at file: loaded, being opened, or closed to be opened again.
    internal ProjectSessionRegistry? FindHolder(string file, ProjectSessionRegistry asking)
    {
        foreach (ProjectSessionRegistry registry in _registries)
        {
            if (!ReferenceEquals(registry, asking) && registry.Find(file) is not null)
                return registry;
        }

        return GetFilesOfOthers(asking)
            .FirstOrDefault(reservation => FilePathComparison.AreSameCanonicalPath(reservation.File, file))
            ?.Registry;
    }

    // Whether a window other than asking is opening a project, or has closed one to open it again.
    internal bool IsOpeningElsewhere(ProjectSessionRegistry asking) => GetFilesOfOthers(asking).Length != 0;

    // The projects of the windows other than asking. One that a transition has closed to open it again goes on using
    // the files it used when it closed.
    internal IEnumerable<Project> GetProjectsOfOthers(ProjectSessionRegistry asking)
        => _registries.Where(registry => !ReferenceEquals(registry, asking))
            .SelectMany(static registry => registry.Sessions)
            .Select(static session => session.Project)
            .Concat(GetFilesOfOthers(asking).Select(static reservation => reservation.ClosedProject).OfType<Project>())
            .Distinct<Project>(ReferenceEqualityComparer.Instance);

    private ProjectFileReservation[] GetFilesOfOthers(ProjectSessionRegistry asking)
    {
        lock (WorkspaceSync)
        {
            return [.. _files.Where(reservation => !ReferenceEquals(reservation.Registry, asking))];
        }
    }

    // Null when another window has the file, or when the one of registry has gone.
    internal ProjectFileReservation? TryReserve(string file, ProjectSessionRegistry registry)
    {
        if (!Contains(registry) || FindHolder(file, registry) is not null)
            return null;

        var reservation = new ProjectFileReservation(this, registry, file);
        lock (WorkspaceSync)
        {
            _files.Add(reservation);
        }

        return reservation;
    }

    internal void Release(ProjectFileReservation reservation) => End(_files, reservation);

    // Tells whoever owns the windows which one has the file that the window of asking was asked for.
    internal void RequestElsewhere(string file, ProjectSessionRegistry asking)
    {
        if (FindHolder(file, asking) is not { } holder)
            return;

        _logger.LogInformation("Another window has the project. File: {File}", file);
        try
        {
            RequestedElsewhere?.Invoke(holder, file);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to show the window that has a project. File: {File}", file);
        }
    }

    // False while a worktree mutation of another window can replace files around the project.
    internal bool TryKeepFiles(ProjectFileReservation reservation)
    {
        string directory = reservation.Directory;
        lock (WorkspaceSync)
        {
            if (FindMutationOfOthers(directory, reservation.Registry) is not null)
                return false;

            reservation.KeepsFiles = true;
            return true;
        }
    }

    internal void StopKeepingFiles(ProjectFileReservation reservation)
    {
        lock (WorkspaceSync)
        {
            reservation.KeepsFiles = false;
        }
    }

    // Whether a worktree mutation of workspace could replace files that another window reads or writes to open a
    // project. Called holding WorkspaceSync.
    internal bool AreFilesKeptByOthers(EditorWorkspace workspace)
        => _files.Exists(reservation => reservation.KeepsFiles
                                        && !ReferenceEquals(reservation.Registry, workspace.Owner.Sessions)
                                        && workspace.OverlapsDirectory(reservation.Directory));

    private EditorWorkspace? FindMutationOfOthers(string directory, ProjectSessionRegistry registry)
        => Workspaces.FirstOrDefault(workspace => workspace.HasMutationAround(directory)
                                                  && !ReferenceEquals(workspace.Owner.Sessions, registry));

    // Completes once no other window keeps the project of reservation from being opened, at once when none does.
    // readsFiles is false for a project that is loaded already. The answer can be out of date by the time the window
    // has its transition, so TryKeepFiles and TryBeginOpening decide.
    internal async Task WaitForOthersAsync(
        ProjectFileReservation reservation, bool readsFiles, CancellationToken cancellationToken)
    {
        // Nothing to wait for, and no folder to look up, with a single window.
        while (_registries.Count > 1)
        {
            string directory = readsFiles ? reservation.Directory : string.Empty;
            Task blocking;
            lock (WorkspaceSync)
            {
                if (readsFiles && FindMutationOfOthers(directory, reservation.Registry) is { } mutating)
                    blocking = mutating.WorktreeMutationEnded;
                else if (AreOpeningsHeldFrom(reservation.Registry))
                    blocking = _fileWorkEnded.Task;
                else
                    return;
            }

            await blocking.WaitAsync(cancellationToken);
        }
    }

    // Begins to open a project in the window of registry, or to close one that is opened again. Until the returned
    // handle is disposed, the loaded projects are not all that use files. Null while another window holds openings
    // back.
    internal IDisposable? TryBeginOpening(ProjectSessionRegistry registry)
    {
        var opening = new WindowFileWork(registry);
        lock (WorkspaceSync)
        {
            if (AreOpeningsHeldFrom(registry))
                return null;

            _openings.Add(opening);
        }

        return Disposable.Create(() => End(_openings, opening));
    }

    // The same, once no other window holds openings back.
    internal async ValueTask<IDisposable> BeginOpeningAsync(
        ProjectSessionRegistry registry, CancellationToken cancellationToken)
    {
        while (true)
        {
            // Taken before the attempt, so that a hold ending right after it is not missed.
            Task ended = FileWorkEnded;
            if (TryBeginOpening(registry) is { } opening)
                return opening;

            await ended.WaitAsync(cancellationToken);
        }
    }

    // Keeps the other windows from beginning to open a project, or to close one that is opened again, until the
    // returned handle is disposed. Completes once none of them is at it, at once when none is. The caller holds the
    // transition of its own window, which keeps that window's projects as they are.
    internal async ValueTask<IDisposable> HoldOpeningsAsync(
        ProjectSessionRegistry registry, CancellationToken cancellationToken)
    {
        // Counts before it is granted, so that it does not wait for one opening after the other. Those of two windows
        // take turns.
        var hold = new WindowFileWork(registry);
        lock (WorkspaceSync)
        {
            _openingHolds.Add(hold);
        }

        try
        {
            while (true)
            {
                Task ended;
                lock (WorkspaceSync)
                {
                    ObjectDisposedException.ThrowIf(!_openingHolds.Contains(hold), registry);
                    if (ReferenceEquals(_openingHolds[0], hold)
                        && _openings.TrueForAll(opening => ReferenceEquals(opening.Registry, registry)))
                    {
                        return Disposable.Create(() => End(_openingHolds, hold));
                    }

                    ended = _fileWorkEnded.Task;
                }

                await ended.WaitAsync(cancellationToken);
            }
        }
        catch
        {
            End(_openingHolds, hold);
            throw;
        }
    }

    // A window goes on while the hold whose turn it is is its own, or while it is opening a project already: a hold of
    // another window then waits for it. Called holding WorkspaceSync.
    private bool AreOpeningsHeldFrom(ProjectSessionRegistry registry)
        => _openingHolds is [WindowFileWork turn, ..]
           && !ReferenceEquals(turn.Registry, registry)
           && !_openings.Exists(opening => ReferenceEquals(opening.Registry, registry));

    private void End<T>(List<T> running, T ended)
    {
        lock (WorkspaceSync)
        {
            if (!running.Remove(ended))
                return;
        }

        PublishFileWorkEnded();
    }

    private void ReleaseFilesOf(ProjectSessionRegistry registry)
    {
        lock (WorkspaceSync)
        {
            _files.RemoveAll(reservation => ReferenceEquals(reservation.Registry, registry));
            _openings.RemoveAll(opening => ReferenceEquals(opening.Registry, registry));
            _openingHolds.RemoveAll(hold => ReferenceEquals(hold.Registry, registry));
        }

        PublishFileWorkEnded();
    }

    private void PublishFileWorkEnded()
    {
        TaskCompletionSource ended;
        lock (WorkspaceSync)
        {
            ended = _fileWorkEnded;
            _fileWorkEnded = CreateCompletion();
        }

        ended.TrySetResult();
    }

    private static TaskCompletionSource CreateCompletion() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed class WindowFileWork(ProjectSessionRegistry registry)
    {
        public ProjectSessionRegistry Registry { get; } = registry;
    }
}

// A project file that belongs to a window although no session of it holds the file: its project is about to be opened,
// or a transition has closed it to open it again. A window can hold several for one file, as for two requests to open
// it. Taken on the UI thread; it can be disposed from any thread, and disposing it again does nothing.
internal sealed class ProjectFileReservation : IDisposable
{
    private readonly LoadedProjects _ledger;
    private string? _directory;

    internal ProjectFileReservation(LoadedProjects ledger, ProjectSessionRegistry registry, string file)
    {
        _ledger = ledger;
        Registry = registry;
        File = file;
    }

    public ProjectSessionRegistry Registry { get; }

    public string File { get; }

    // The folder of the project, canonical. Looked up the first time, which reads the folders on the way to it.
    internal string Directory => _directory ??= ResolveDirectory(File);

    // Whether no other window may replace files around the project. Guarded by the ledger's WorkspaceSync.
    internal bool KeepsFiles { get; set; }

    // The model of a project closed to be opened again.
    internal Project? ClosedProject { get; set; }

    // Keeps the other windows from replacing files around the project until the reservation ends. False while one does.
    public bool TryKeepFiles() => _ledger.TryKeepFiles(this);

    // For a reservation that goes on waiting.
    public void StopKeepingFiles() => _ledger.StopKeepingFiles(this);

    public void Dispose() => _ledger.Release(this);

    internal static string ResolveDirectory(string file)
    {
        string directory = Path.GetDirectoryName(Path.GetFullPath(file)) ?? Path.GetFullPath(file);
        try
        {
            directory = FilePathComparison.ResolveCanonicalPath(directory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // As for a repository root: the path as it is given is the best there is.
        }

        return Path.TrimEndingDirectorySeparator(directory);
    }
}

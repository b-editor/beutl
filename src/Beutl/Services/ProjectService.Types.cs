using Microsoft.Extensions.Logging;

namespace Beutl.Services;

public partial class ProjectService
{
    internal enum ProjectCloseIntent
    {
        SaveChanges,
        DiscardChanges,
    }

    // What the close chain does to its session once every handler has run.
    internal enum ProjectCloseKind
    {
        // The session stays loaded with its edits, tabs and history, and the editor stops showing it. Handlers
        // record what they would record on a close (selected scene, thumbnail, version-control snapshot) but
        // release nothing the session needs to come back.
        Deactivate,

        // The session is unloaded, and handlers release what belongs to it.
        Close,
    }

    // How the editor's sessions changed when a transition committed.
    internal enum ProjectSessionChange
    {
        // The session became the one the editor shows.
        Activated,

        // The session stays loaded, and the editor no longer shows it.
        Deactivated,

        // The session was unloaded after its changes were saved or released.
        Closed,

        // The session was unloaded and its unsaved changes were thrown away.
        Discarded,

        // The session was loaded without becoming the one the editor shows.
        Loaded,
    }

    // Published once a transition has changed a session.
    internal sealed record ProjectTransitionCommit(ProjectSessionChange Change, ProjectSession Session)
    {
        internal Project Project => Session.Project;

        // The computer whose version of the project the user sees for the first time, when the project became the one the editor shows.
        internal RemoteControl.RemotePublicKey? TakenInFrom { get; init; }
    }

    // A close no user asked for, such as an idle unload. Where a close would prompt, it is aborted instead.
    internal sealed record UnattendedClose(
        // Called with what failed; answers whether to show it.
        Func<string, bool> ReportFailure)
    {
        // Decides, once the transition is held, whether the close still goes ahead.
        public Func<ProjectSession, bool>? CanClose { get; init; }

        // Asked after the Closing handlers: ClosingFinalizing releases what the session cannot get back.
        public Func<bool>? BeforeFinalizing { get; init; }

        public bool YieldsToTransitions { get; init; }
    }

    internal sealed class ProjectCloseContext(
        ProjectSession session,
        ProjectCloseKind kind,
        ProjectCloseIntent closeIntent)
    {
        private readonly object _gate = new();
        private readonly List<Func<bool, Task>> _completions = [];
        private bool _completed;

        // The session the chain deactivates or closes, which need not be the active one when it is closed.
        internal ProjectSession Session { get; } = session ?? throw new ArgumentNullException(nameof(session));

        internal ProjectCloseKind Kind { get; } = kind;

        internal ProjectCloseIntent CloseIntent { get; } = closeIntent;

        // Set for a close no user asked for, such as an idle unload. It never asks the user anything: where
        // a close would prompt, it is aborted instead. Called with what failed, it answers whether to show that.
        internal Func<string, bool>? ReportAutomaticCloseFailure { get; init; }

        internal bool IsAutomatic => ReportAutomaticCloseFailure is not null;

        // The snapshot phase may have saved these editors or obtained permission to discard them.
        internal EditorService? PreparedEditorService { get; set; }

        // A completion learns whether the chain committed: the session was deactivated or closed as asked.
        internal void RegisterCompletion(Func<bool, Task> completion)
        {
            ArgumentNullException.ThrowIfNull(completion);
            lock (_gate)
            {
                if (_completed)
                {
                    throw new InvalidOperationException(
                        "The project-close transition has already completed.");
                }

                _completions.Add(completion);
            }
        }

        internal async Task CompleteAsync(bool committed, ILogger logger)
        {
            Func<bool, Task>[] completions;
            lock (_gate)
            {
                if (_completed)
                {
                    return;
                }

                _completed = true;
                completions = _completions.ToArray();
                _completions.Clear();
            }

            foreach (Func<bool, Task> completion in completions)
            {
                try
                {
                    await completion(committed);
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "A project-close completion callback failed.");
                }
            }
        }
    }

    // Owns the transition that creates a project, so observers can tell a new project from an opened one.
    internal sealed class ProjectCreation
    {
        private readonly CancellationTokenSource _preparationCancellation = new();

        // Canceled when another transition is requested while this creation still prepares its project,
        // so a step that waits on Git or on the user does not hold that request back.
        internal CancellationToken PreparationCancellation => _preparationCancellation.Token;

        internal void CancelPreparation()
        {
            _preparationCancellation.Cancel();
        }
    }

    // Owns the transition held by RunExclusiveOfTransitionsAsync, which opens and closes nothing.
    internal sealed class ProjectFileChange
    {
    }

    // Owns the transition that loads a project without showing it (LoadSessionInBackgroundAsync).
    internal sealed class ProjectBackgroundLoad
    {
    }

    // Owns an automatic background close (such as an idle unload) that yields before finalizing
    // when a foreground transition is requested.
    internal sealed class BackgroundClose : IDisposable
    {
        private readonly CancellationTokenSource _yieldCancellation = new();

        internal CancellationToken YieldCancellation => _yieldCancellation.Token;

        internal bool IsYieldRequested => _yieldCancellation.IsCancellationRequested;

        internal void RequestYield()
        {
            try
            {
                _yieldCancellation.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        public void Dispose()
        {
            _yieldCancellation.Dispose();
        }
    }

    // One request to open a project file. A newer request for the same file supersedes it; a newer request for
    // another file only takes the activation from it, so both projects end up loaded.
    internal sealed class ProjectOpenAttempt(string file, long sequence)
    {
        private readonly CancellationTokenSource _cancellation = new();
        private readonly object _gate = new();
        private ProjectOpenAttemptState _state;
        private bool _cancellationInProgress;
        private bool _disposeCancellationWhenCancelCompletes;

        internal CancellationToken CancellationToken => _cancellation.Token;

        internal bool IsCancellationRequested => _cancellation.IsCancellationRequested;

        internal string File { get; } = file;

        // Orders the attempts of one ProjectService: a larger number was requested later.
        internal long Sequence { get; } = sequence;

        internal bool IsFor(string file) => FilePathComparison.AreSameCanonicalPath(File, file);

        internal bool TryBeginApply()
        {
            lock (_gate)
            {
                if (_state != ProjectOpenAttemptState.Pending
                    || _cancellation.IsCancellationRequested)
                {
                    return false;
                }

                _state = ProjectOpenAttemptState.Applying;
                return true;
            }
        }

        internal void CancelIfPending()
        {
            bool cancel;
            lock (_gate)
            {
                cancel = _state == ProjectOpenAttemptState.Pending;
                if (cancel)
                {
                    _state = ProjectOpenAttemptState.Cancelled;
                    _cancellationInProgress = true;
                }
            }

            if (cancel)
            {
                bool disposeCancellation;
                try
                {
                    _cancellation.Cancel();
                }
                finally
                {
                    lock (_gate)
                    {
                        _cancellationInProgress = false;
                        disposeCancellation = _disposeCancellationWhenCancelCompletes;
                    }

                    if (disposeCancellation)
                    {
                        _cancellation.Dispose();
                    }
                }
            }
        }

        internal void Complete()
        {
            bool disposeCancellation;
            lock (_gate)
            {
                _state = ProjectOpenAttemptState.Completed;
                disposeCancellation = !_cancellationInProgress;
                _disposeCancellationWhenCancelCompletes = !disposeCancellation;
            }

            if (disposeCancellation)
            {
                _cancellation.Dispose();
            }
        }
    }

    internal sealed class ProjectTransitionScope : IAsyncDisposable
    {
        private ProjectService? _owner;

        internal ProjectTransitionScope(ProjectService owner, ProjectTransitionContext context)
        {
            _owner = owner;
            Context = context;
        }

        internal ProjectTransitionContext Context { get; }

        // Closes the active session inside this transition. Its file stays with the window until the transition ends,
        // as the transition opens the project again.
        internal Task CloseProjectAsync(CancellationToken cancellationToken = default)
        {
            ProjectService owner = _owner
                                   ?? throw new ObjectDisposedException(nameof(ProjectTransitionScope));
            return owner.CloseToOpenAgainAsync(
                owner.Sessions.ActiveSession.Value,
                Context,
                ProjectCloseIntent.SaveChanges,
                cancellationToken);
        }

        // Closes the specified loaded session (active or background) inside this transition, which keeps its file as
        // above.
        internal Task CloseSessionAsync(
            ProjectSession session,
            ProjectCloseIntent closeIntent = ProjectCloseIntent.SaveChanges,
            CancellationToken cancellationToken = default)
        {
            ProjectService owner = _owner
                                   ?? throw new ObjectDisposedException(nameof(ProjectTransitionScope));
            return owner.CloseToOpenAgainAsync(
                session,
                Context,
                closeIntent,
                cancellationToken);
        }

        // Gives the project file to the window until this transition ends, whether or not it exists yet, and keeps the
        // other windows from replacing files around it. False when another window has the file or is replacing files
        // there.
        internal bool TryKeepFile(string file)
        {
            ProjectService owner = _owner
                                   ?? throw new ObjectDisposedException(nameof(ProjectTransitionScope));
            if (owner.Sessions.TryReserve(file) is not { } reservation)
                return false;

            Context.HoldUntilEnd(reservation);
            return reservation.TryKeepFiles();
        }

        // Keeps the other windows from opening a project, or closing one to open it again, until this transition ends,
        // and waits for those that are at it. Taken before this transition closes a project, as it would otherwise wait
        // for a window that waits for it.
        internal async Task HoldOpeningsAsync(CancellationToken cancellationToken = default)
        {
            ProjectService owner = _owner
                                   ?? throw new ObjectDisposedException(nameof(ProjectTransitionScope));
            Context.HoldUntilEnd(await owner.Sessions.Ledger.HoldOpeningsAsync(owner.Sessions, cancellationToken));
        }

        internal Task OpenProjectAsync(string file)
        {
            ProjectService owner = _owner
                                   ?? throw new ObjectDisposedException(nameof(ProjectTransitionScope));
            return owner.OpenProjectCoreAsync(file, Context);
        }

        public ValueTask DisposeAsync()
        {
            ProjectService? owner = Interlocked.Exchange(ref _owner, null);
            owner?.EndTransition(Context);
            return ValueTask.CompletedTask;
        }
    }

    private enum ProjectOpenAttemptState
    {
        Pending,
        Applying,
        Cancelled,
        Completed,
    }
}

internal enum ProjectTransitionPurpose
{
    Normal,
    VersionControlMutation,
}

internal sealed record ProjectTransitionContext(
    ProjectTransitionPurpose Purpose,
    object Owner,
    Project? ScopedProject = null)
{
    private readonly List<IDisposable> _held = [];

    // The session the transition loads, activates, deactivates or closes, once it is known.
    internal ProjectSession? TargetSession { get; set; }

    // What the window keeps from the other windows until the transition ends.
    internal void HoldUntilEnd(IDisposable held) => _held.Add(held);

    internal void ReleaseHeld()
    {
        foreach (IDisposable held in _held)
            held.Dispose();

        _held.Clear();
    }

    // True when this transition can affect project (either global or scoped to that project).
    internal bool Affects(Project? project)
        => ScopedProject is null || ReferenceEquals(ScopedProject, project);
}

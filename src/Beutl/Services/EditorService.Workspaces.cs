using System.Collections.Immutable;
using System.Collections.Specialized;
using Avalonia.Threading;
using Beutl.Editor;
using Beutl.Editor.Components.OutputTab;
using Beutl.Editor.VersionControl;
using Reactive.Bindings;

namespace Beutl.Services;

// The workspaces of the projects this service edits, one per project file, and the members that act on the one the
// editor shows. Code that works on a particular project, such as a scene editor or the version control tracking a
// project, uses that project's workspace (WorkspaceFor) instead.
public sealed partial class EditorService
{
    private readonly object _workspacesSync = new();

    // Guards the reservations of every workspace of the application, so a workspace checks the ones whose files it
    // overlaps atomically, whichever window they belong to. Never held while taking _workspacesSync.
    internal object WorkspaceOperationSync => _sessions.Ledger.WorkspaceSync;
    private readonly List<EditorWorkspace> _workspaces = [];
    private readonly object _allRunningOutputsSync = new();
    private readonly ReactivePropertySlim<ImmutableArray<IRunningOutput>> _allRunningOutputs = new([]);
    private readonly ProjectSessionRegistry _sessions;
    private readonly EditorWorkspace _shellWorkspace;
    private readonly ReactivePropertySlim<EditorWorkspace> _activeWorkspace;

    // The loaded projects whose editors this service holds, which are those of its window.
    internal ProjectSessionRegistry Sessions => _sessions;

    // This service and those of the other windows, for what must not miss an editor of any of them. Used on the UI
    // thread.
    internal IEnumerable<EditorService> EditorsOfEveryWindow
        => _sessions.Ledger.GetServicesOfOthers(_sessions).Select(services => services.Editors).Prepend(this);

    // The tabs of every window, open or put aside, for what must reach every editor, such as reloading an extension.
    // Used on the UI thread.
    internal EditorTabItem[] TabItemsOfEveryWindow
        =>
        [
            .. EditorsOfEveryWindow
                .SelectMany(service => service.Workspaces)
                .SelectMany(workspace => workspace.TabItems)
                .Distinct()
        ];

    // The service's own workspace, for work that concerns no loaded project, such as creating one; also the workspace
    // of the editor while no project is active.
    internal EditorWorkspace ShellWorkspace => _shellWorkspace;

    // The workspace of the active session, or the service's own one while no session is active.
    internal IReadOnlyReactiveProperty<EditorWorkspace> ActiveWorkspace => _activeWorkspace;

    // The workspace of a loaded project. A project no session holds, such as a model a test made, has its editors
    // among the open tabs, so it shares the active workspace.
    internal EditorWorkspace WorkspaceFor(Project project)
    {
        ArgumentNullException.ThrowIfNull(project);
        return _sessions.Find(project) is { } session ? WorkspaceFor(session) : ActiveWorkspace.Value;
    }

    // The workspace of the project's file whether or not the project is still loaded, for the tabs of a session that
    // outlive its unloading until they are disposed.
    private EditorWorkspace WorkspaceOfFile(Project project)
        => project.Uri is { IsFile: true } uri ? WorkspaceForFile(uri.LocalPath) : WorkspaceForUnfiled(project);

    internal EditorWorkspace WorkspaceFor(ProjectSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        return session.FilePath is { } file ? WorkspaceForFile(file) : WorkspaceForUnfiled(session.Project);
    }

    // A loaded project that is not in a file has a workspace of its own, keyed by the model, so two of them never
    // share tabs put aside.
    private EditorWorkspace WorkspaceForUnfiled(Project project)
    {
        lock (_workspacesSync)
        {
            foreach (EditorWorkspace workspace in _workspaces)
            {
                if (ReferenceEquals(workspace.UnfiledProject, project))
                    return workspace;
            }

            var created = new EditorWorkspace(this, projectFile: null) { UnfiledProject = project };
            created.RefreshProject(_sessions);
            _workspaces.Add(created);
            return created;
        }
    }

    // The workspace of the project an editor context edits, or the active one for an object outside any project.
    internal EditorWorkspace WorkspaceFor(CoreObject? obj)
        => (obj as Project ?? (obj as IHierarchical)?.FindHierarchicalParent<Project>()) is { } project
            ? WorkspaceFor(project)
            : ActiveWorkspace.Value;

    // The workspace of a project file, loaded or not, such as one of a project still being created.
    internal EditorWorkspace WorkspaceForFile(string file)
    {
        lock (_workspacesSync)
        {
            foreach (EditorWorkspace workspace in _workspaces)
            {
                if (string.Equals(workspace.ProjectFile, file, StringComparison.Ordinal))
                    return workspace;
            }

            foreach (EditorWorkspace workspace in _workspaces)
            {
                if (workspace.IsAt(file))
                    return workspace;
            }

            var created = new EditorWorkspace(this, file);
            created.RefreshProject(_sessions);
            _workspaces.Add(created);
            _sessions.Ledger.AddWorkspace(created);
            return created;
        }
    }

    // The activity of the session of the project at file, for work keyed by the project file rather than by a loaded
    // model, such as an agent thread. A lease keeps the workspace, so the project finds it again if it is reloaded
    // while the work runs.
    internal SessionActivityTracker ActivityOfFile(string file)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(file);
        return WorkspaceForFile(file).Activity;
    }

    // The workspaces of the projects this service has edited and still holds.
    internal EditorWorkspace[] Workspaces
    {
        get
        {
            lock (_workspacesSync)
            {
                return [_shellWorkspace, .. _workspaces];
            }
        }
    }

    private static void FollowSessions(ProjectSessionRegistry sessions, EditorService service)
    {
        var target = new WeakReference<EditorService>(service);
        IDisposable? subscription = null;
        bool collected = false;
        subscription = sessions.ActiveSession.Subscribe(session =>
        {
            if (target.TryGetTarget(out EditorService? alive))
            {
                alive.OnActiveSessionChanged(session);
            }
            else
            {
                collected = true;
                subscription?.Dispose();
            }
        });
        if (collected)
            subscription.Dispose();

        var loaded = (INotifyCollectionChanged)sessions.Sessions;
        NotifyCollectionChangedEventHandler? handler = null;
        handler = (_, _) =>
        {
            if (target.TryGetTarget(out EditorService? alive))
                alive.OnSessionsChanged();
            else
                loaded.CollectionChanged -= handler;
        };
        loaded.CollectionChanged += handler;
    }

    // A project was loaded or unloaded, so every loaded project has a workspace, and the workspace of its file has a
    // model again or none. A project gets its workspace when it is loaded, not when it is first shown: the reservation
    // checks ask the ledger for the files every loaded project uses, and a project a newer request left in the
    // background would otherwise be missing. An unloaded project's workspace can go now, the session having left the
    // registry after the active one changed.
    private void OnSessionsChanged()
    {
        foreach (ProjectSession session in _sessions.Sessions)
            WorkspaceFor(session);
        foreach (EditorWorkspace workspace in Workspaces)
            workspace.RefreshProject(_sessions);
        CloseSharedMediaFolderNoticesOfUnloadedProjects();
        ReleaseUnusedWorkspaces();
    }

    private int _workspaceReleaseScheduled;

    // Something that held a workspace let go of it, possibly from another thread: the tabs put aside, a reservation,
    // an activity or the version control tracking the project. The release runs on the UI thread, where the
    // sessions are.
    internal void ScheduleWorkspaceRelease()
    {
        if (Interlocked.Exchange(ref _workspaceReleaseScheduled, 1) != 0)
            return;

        Dispatcher.UIThread.Post(() =>
        {
            Volatile.Write(ref _workspaceReleaseScheduled, 0);
            ReleaseUnusedWorkspaces();
        }, DispatcherPriority.Background);
    }

    private void OnActiveSessionChanged(ProjectSession? session)
    {
        EditorWorkspace workspace = session is not null ? WorkspaceFor(session) : _shellWorkspace;
        _activeWorkspace.Value = workspace;
        RefreshProjectVersionControlService(workspace);
        if (Dispatcher.UIThread.CheckAccess())
            RefreshLifecycleActivity();
        else
            Dispatcher.UIThread.Post(RefreshLifecycleActivity);
        ReleaseUnusedWorkspaces();
    }

    // Lets go of the workspaces of unloaded projects that nothing holds any more.
    private void ReleaseUnusedWorkspaces()
    {
        lock (_workspacesSync)
        {
            _workspaces.RemoveAll(workspace =>
            {
                bool unused = !ReferenceEquals(workspace, _activeWorkspace.Value)
                              && (workspace.ProjectFile is { } file
                                  ? _sessions.Find(file) is null
                                  : workspace.UnfiledProject is { } project && _sessions.Find(project) is null)
                              && workspace.IsIdle;
                if (unused)
                    _sessions.Ledger.RemoveWorkspace(workspace);
                return unused;
            });
        }
    }

    // Reserves the files of own for a change on disk, such as a deletion or a rename, as a worktree mutation does. The
    // editors go on working meanwhile, in every window, except that they open no file, which could be one that is about
    // to go. A window that shows no project gives its own workspace up instead: an export of a scene outside any
    // project keeps its output lease there once no editor holds its files any more. A workspace that overlaps own
    // shares its reservation already. Null while an export, a save, a file open or a version-control operation that
    // concerns any of them runs.
    internal IDisposable? TryReserveForFileChange(EditorWorkspace own)
    {
        Dispatcher.UIThread.VerifyAccess();
        if (own.TryBeginWorktreeMutation() is not { } mutation)
            return null;

        var reservations = new CompositeDisposable(mutation);
        foreach (EditorService editors in EditorsOfEveryWindow)
        {
            EditorWorkspace active = editors.ActiveWorkspace.Value;
            if (own.SharesReservationsWith(active))
                continue;

            IDisposable? reservation = ReferenceEquals(active, editors.ShellWorkspace)
                ? active.TryBeginWorktreeMutation()
                : active.TryHoldEditorFileOpens();
            if (reservation is null)
            {
                reservations.Dispose();
                return null;
            }

            reservations.Add(reservation);
        }

        return reservations;
    }

    // The tabs of workspace: those put aside for it, and the open tabs while it is the active one.
    internal EditorTabItem[] GetTabItems(EditorWorkspace workspace)
    {
        EditorTabItem[] inactive = workspace.InactiveTabs?.Items ?? [];
        return ReferenceEquals(workspace, ActiveWorkspace.Value) ? [.. _tabItems, .. inactive] : inactive;
    }

    // Every output running on a project of this service, of an output profile or of an agent. Published from whichever
    // thread the output runs on, so subscribers must marshal to the UI thread themselves.
    internal IReadOnlyReactiveProperty<ImmutableArray<IRunningOutput>> RunningOutputs => _allRunningOutputs;

    internal IDisposable TrackRunningOutputOfAnyProject(IRunningOutput output)
    {
        lock (_allRunningOutputsSync)
        {
            _allRunningOutputs.Value = _allRunningOutputs.Value.Add(output);
        }

        return Disposable.Create(() =>
        {
            lock (_allRunningOutputsSync)
            {
                _allRunningOutputs.Value = _allRunningOutputs.Value.Remove(output);
            }
        });
    }

    /// <summary>
    /// The slow work shown in place of the editor area, or <see cref="ProjectLifecycleActivity.None"/> while the
    /// editor area is available: work that concerns no loaded project, such as creating one, else the work on the
    /// active project. Work on a project in the background covers nothing.
    /// </summary>
    internal IReadOnlyReactiveProperty<ProjectLifecycleActivity> LifecycleActivity { get; }

    private readonly ReactivePropertySlim<ProjectLifecycleActivity> _lifecycleActivity = new();
    private readonly ReactivePropertySlim<IProjectVersionControlService?> _projectVersionControlService = new();

    // Called on the UI thread whenever the activity of a workspace or the active workspace changes. Plain properties
    // rather than an operator chain, so a subscriber that throws cannot detach the editor from its workspaces.
    internal void RefreshLifecycleActivity()
    {
        Dispatcher.UIThread.VerifyAccess();
        _lifecycleActivity.Value = GetDisplayedLifecycleActivity();
    }

    private ProjectLifecycleActivity GetDisplayedLifecycleActivity()
    {
        if (_shellWorkspace.LifecycleActivity.Value is var shell and not ProjectLifecycleActivity.None)
            return shell;

        EditorWorkspace active = ActiveWorkspace.Value;
        if (!ReferenceEquals(active, _shellWorkspace))
            return active.LifecycleActivity.Value;

        // No project is active, as while an operation closes a project to reopen it: the editor area shows that
        // operation rather than an editor area that looks free.
        foreach (EditorWorkspace workspace in Workspaces)
        {
            if (workspace.LifecycleActivity.Value is var activity and not ProjectLifecycleActivity.None)
                return activity;
        }

        return ProjectLifecycleActivity.None;
    }

    internal void RefreshProjectVersionControlService(EditorWorkspace workspace)
    {
        if (ReferenceEquals(workspace, ActiveWorkspace.Value))
            _projectVersionControlService.Value = workspace.ProjectVersionControlService.Value;
    }

    // Shows activity in place of the editor area, whichever project is active, until the returned handle is disposed.
    // Work on a particular project begins its activity in that project's workspace instead.
    internal IDisposable BeginLifecycleActivity(ProjectLifecycleActivity activity)
        => _shellWorkspace.BeginLifecycleActivity(activity);

    // The members below act on the project the editor shows: they reserve its files or save its open editors.
    internal IDisposable? TryBeginEditorFileOpen() => ActiveWorkspace.Value.TryBeginEditorFileOpen();

    // The wait can span a switch to another project, so the lease is taken again on the workspace the editor shows
    // once it is held; a version-control operation that closes and reopens the project keeps its workspace.
    internal async ValueTask<IProjectFileWriteLease> BeginProjectFileWriteAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            EditorWorkspace workspace = ActiveWorkspace.Value;
            IProjectFileWriteLease lease = await workspace.BeginProjectFileWriteAsync(cancellationToken);
            if (ReferenceEquals(workspace, ActiveWorkspace.Value))
                return lease;

            lease.Dispose();
        }
    }

    // Saves the scene editors of items, open tabs of the active project, before their tabs close.
    internal Task<bool> SaveSceneEditorsBeforeCloseAsync(IEnumerable<EditorTabItem> items)
    {
        if (!Dispatcher.UIThread.CheckAccess())
            return Dispatcher.UIThread.InvokeAsync(() => SaveSceneEditorsBeforeCloseAsync(items));

        return ActiveWorkspace.Value.SaveSceneEditorsBeforeCloseAsync(items);
    }
}

using System.Reactive.Linq;
using Avalonia.Threading;
using Beutl.Configuration;
using Beutl.Editor;
using Beutl.Editor.Components.Helpers;
using Beutl.Logging;
using Beutl.Models;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.Services;
using Beutl.Services.Tutorials;
using Beutl.Utilities;
using Beutl.ViewModels;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;

namespace Beutl.Services;

public sealed partial class ProjectService : IDisposable
{
    private readonly INotificationService _notifications;
    private readonly EditorService? _editorService;
    internal INotificationService Notifications => _notifications;

    private readonly ReadOnlyReactivePropertySlim<bool> _isOpened;
    private readonly ILogger _logger = Log.CreateLogger<ProjectService>();
    // Dismisses the notices about the open project once it closes.
    private CancellationTokenSource? _projectNoticeDismissal;

    private readonly ViewConfig _configuration;
    private SharedMediaFolderService? _sharedMediaFolders;
    private bool _sharedMediaFoldersDisposed;

    internal SharedMediaFolderService? SharedMediaFolders
    {
        get => _sharedMediaFolders;
        init
        {
            _sharedMediaFolders = value;
            if (value is not null)
            {
                value.Changed += OnSharedMediaFoldersChanged;
                value.FolderArrived += OnSharedMediaFolderArrived;
            }
        }
    }

    // Keeps projects the same with other computers. Null when this computer has nothing to do with others.
    internal ProjectSync.ProjectSynchronizer? Synchronizer { get; set; }

    // For whoever renames or deletes a project, or a folder in it, right after its window has left it. See HoldFilesAsync.
    internal async Task<IDisposable?> HoldSyncedFilesAsync(string projectFile)
        => Synchronizer is { } synchronizer ? await synchronizer.HoldFilesAsync(projectFile) : null;

    private Beutl.Serialization.SharedMediaFolders CurrentSharedMediaFolders
        => _sharedMediaFolders?.Current ?? Beutl.Serialization.SharedMediaFolders.Default;

    private Beutl.Serialization.SharedMediaFolders.Scope OpenSharedMediaFoldersScope()
        => Beutl.Serialization.SharedMediaFolders.Use(CurrentSharedMediaFolders);

    // Loaded references are moved on the UI thread, where the sessions and editors live.
    private void OnSharedMediaFoldersChanged(object? sender, SharedMediaFoldersChangedEventArgs e)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => OnSharedMediaFoldersChanged(sender, e));
            return;
        }

        if (_sharedMediaFoldersDisposed) return;
        // A change of the remotes alone, which the service learns after the locations, moves no media.
        bool moved = !SameLocations(e.Previous, e.Current);
        foreach (ProjectSession session in Sessions.Sessions.ToArray())
        {
            Project project = session.Project;
            project.SharedMediaFolders = e.Current;
            if (!moved)
            {
                CheckSharedMediaFolderRemoteMismatches(project);
                continue;
            }

            UpdateLoadedMedia(
                session, history => SharedMediaFolderRelocation.Relocate(project, e.Previous, e.Current, history),
                "Could not move the media references of the project at {File}.");
            CheckSharedMediaFolderRemoteMismatches(project);
        }
    }

    // A folder cloned from its remote arrives where the project's references already point, so the open editors read
    // their media again instead of moving references, as a changed location does.
    private void OnSharedMediaFolderArrived(object? sender, SharedMediaFolderArrivedEventArgs e)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => OnSharedMediaFolderArrived(sender, e));
            return;
        }

        if (_sharedMediaFoldersDisposed) return;
        foreach (ProjectSession session in Sessions.Sessions.ToArray())
        {
            Project project = session.Project;
            UpdateLoadedMedia(
                session, history => SharedMediaFolderRelocation.Reload(project, e.Location, history),
                "Could not reload the media references of the project at {File}.");
        }
    }

    // Files of a loaded project are there now that were missing, or are other ones than before. Fonts among them are used from now on.
    internal void ReadAgain(ProjectSession session, IReadOnlyList<string> files)
    {
        Dispatcher.UIThread.VerifyAccess();
        if (_sharedMediaFoldersDisposed || !Sessions.Sessions.Contains(session)) return;

        var arrived = files.Select(Path.GetFullPath).ToHashSet(StringComparer.FromComparison(PathBoundary.Comparison));
        session.ProjectFonts.RefreshOwn();
        UpdateLoadedMedia(
            session, history => SharedMediaFolderRelocation.ReadAgain(session.Project, HasArrived, history),
            "Could not read the files again that have arrived for the project at {File}.");

        // A page or a model can have been there before the files that it needs around it.
        bool HasArrived(string path) => arrived.Contains(Path.GetFullPath(path))
            || ((WebPageFiles.IsPage(path) || ProjectAssetService.IsModel(path)) && arrived.Any(file => Beutl.Serialization.SharedMediaFolders.IsBelow(Path.GetDirectoryName(path)!, file)));
    }

    // Runs update with the history of the project's open editors, which then read their media again.
    private void UpdateLoadedMedia(ProjectSession session, Action<HistoryManager?> update, string failureMessage)
    {
        Project project = session.Project;
        EditViewModel[] editors = EditorsOf(session, project);
        HistoryManager? history = editors.Select(editor => editor.HistoryManager).FirstOrDefault();
        try
        {
            update(history);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, failureMessage, project.Uri);
        }

        foreach (EditViewModel editor in editors)
        {
            if (editor.IsDisposingOrDisposed) continue;
            ((Beutl.Editor.Components.MissingMediaTab.IMediaRepairHost)editor).ClearRenderCaches();
            editor.NotifyMissingMedia();
        }
    }

    private EditViewModel[] EditorsOf(ProjectSession session, Project project)
        => _editorService is { } editorService
            ? [.. editorService.WorkspaceFor(session).TabItems
                .Select(item => item.Context.Value).OfType<EditViewModel>()
                .Where(editor => !editor.IsDisposingOrDisposed
                    && ReferenceEquals(editor.Scene.FindHierarchicalParent<Project>(), project))]
            : [];

    // This computer's folder wins over the remote the project lists. Tell the user once for each folder of a project
    // where the two differ, so the next save keeps the folder this computer uses.
    private void CheckSharedMediaFolderRemoteMismatches(Project project)
    {
        foreach ((string name, string? listed) in project.ListedSharedMediaFolders)
        {
            if (string.IsNullOrWhiteSpace(listed))
                continue;
            string? remote = project.SharedMediaFolders.GetRemote(name);
            if (remote is null || string.Equals(remote, listed, StringComparison.Ordinal))
                continue;
            if (_editorService is not null
                && !_editorService.TryClaimSharedMediaFolderRemoteMismatch(project, name))
                continue;

            _notifications.ShowWarning(
                Strings.SharedMediaFolder,
                string.Format(MissingMediaStrings.RemoteMismatch, name, remote, listed));
        }
    }

    private static bool SameLocations(
        Beutl.Serialization.SharedMediaFolders left, Beutl.Serialization.SharedMediaFolders right)
    {
        if (!string.Equals(left.DefaultRoot, right.DefaultRoot, StringComparison.Ordinal)
            || left.Locations.Count != right.Locations.Count)
        {
            return false;
        }

        foreach ((string name, string location) in left.Locations)
        {
            if (!right.Locations.TryGetValue(name, out string? other)
                || !string.Equals(location, other, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    public void Dispose()
    {
        if (_sharedMediaFoldersDisposed) return;
        _sharedMediaFoldersDisposed = true;
        if (_sharedMediaFolders is not null)
        {
            _sharedMediaFolders.Changed -= OnSharedMediaFoldersChanged;
            _sharedMediaFolders.FolderArrived -= OnSharedMediaFolderArrived;
        }
    }

    // The host's fonts, which every project's fonts fork.
    public Media.FontManager Fonts { get; }

    // The open project's fork of Fonts, which holds its bundled fonts; null while no project is open.
    public Media.FontManager? ProjectFonts => Sessions.ActiveSession.Value?.ProjectFonts;

    // The fonts the scenes of a project resolve: the fork of its session while it is loaded, else the host's.
    internal Media.FontManager GetFonts(Project? project)
        => project is not null && Sessions.Find(project) is { } session
            ? session.ProjectFonts
            : Fonts;

    // editorService holds the editors of the same projects.
    internal ProjectService(ViewConfig configuration, Media.FontManager fonts, INotificationService notifications,
        EditorService editorService) : this(configuration, fonts, notifications, editorService.Sessions)
    {
        _editorService = editorService;
    }

    internal ProjectService(ViewConfig configuration, Media.FontManager fonts, INotificationService notifications,
        ProjectSessionRegistry sessions)
    {
        _notifications = notifications;
        Fonts = fonts;
        _configuration = configuration;
        Sessions = sessions;
        _isOpened = CurrentProject.Select(v => v != null).ToReadOnlyReactivePropertySlim();
    }

    // The loaded projects of the window. Those of the other windows are only in its ledger.
    internal ProjectSessionRegistry Sessions { get; }

    /// <summary>
    /// Raised before <see cref="Closing"/>, while the editors of the session are still open. Anything that has to
    /// read or persist live editor state has to run here: <see cref="Closing"/> is where the editor host puts the
    /// tabs of a deactivated session aside, or disposes those of a closed one.
    /// </summary>
    /// <remarks>
    /// The chain runs both to deactivate a session (<see cref="ProjectCloseKind.Deactivate"/>), which keeps it
    /// loaded, and to close one (<see cref="ProjectCloseKind.Close"/>). A handler releases resources only on a close.
    /// A close can concern a session the editor does not show.
    /// </remarks>
    internal event Func<ProjectCloseContext, CancellationToken, Task>? ClosingPreparing;

    internal event Func<ProjectCloseContext, CancellationToken, Task>? Closing;

    internal event Func<ProjectCloseContext, CancellationToken, Task>? ClosingFinalizing;

    // Raised for every request to open a project file, before the file is read or a loaded session is reused. A request
    // for a project that another window has opens nothing here and raises nothing.
    internal event Func<string, Task>? Opening;

    // Raised once a session becomes the active one, whether it was just read from its file or was loaded already.
    internal event Func<Project, Task>? Opened;

    internal event Action<ProjectTransitionCommit>? TransitionCommitted;

    // The project of the active session.
    public IReadOnlyReactiveProperty<Project?> CurrentProject => Sessions.ActiveProject;

    public IReadOnlyReactiveProperty<bool> IsOpened => _isOpened;

    public async Task OpenProject(string file)
    {
        _ = await EnsureSessionAsync(file);
    }

    // Shows the project at file: activates its session when it is loaded already, and reads it from the file
    // otherwise. The session that was active stays loaded with its edits. Returns the session, or null when the
    // request was superseded or failed; a newer request for another file takes the activation, and this one
    // then only loads its project. It is null too when another window has the project, or is opening it: that window is
    // shown then (LoadedProjects.RequestedElsewhere), and nothing changes in this one.
    internal async Task<ProjectSession?> EnsureSessionAsync(string file,
        Action<UnsupportedFileVersionException>? onUnsupportedVersion = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(file);
        // The file belongs to this window from the request on. The read of it takes a while, and another window that
        // opened it meanwhile would load it a second time.
        using ProjectFileReservation? reservation = Sessions.TryReserve(file);
        if (reservation is null)
        {
            Sessions.Ledger.RequestElsewhere(file, Sessions);
            return null;
        }

        ProjectOpenAttempt attempt = BeginOpenAttempt(file);
        bool failed = false;
        try
        {
            try
            {
                await WaitForExistingTransitionAsync(attempt);
            }
            catch (OperationCanceledException) when (attempt.IsCancellationRequested)
            {
                return null;
            }

            // Reported before taking a transition, so a deleted project holds up no other project change. A loaded
            // session needs no file to become active; the transition looks it up again.
            if (!File.Exists(file) && Sessions.Find(file) is null)
            {
                ReportUnavailableProjectFile(file);
                failed = true;
                return null;
            }

            ProjectTransitionScope transition;
            try
            {
                transition = await BeginOpeningTransitionAsync(attempt, reservation);
            }
            catch (OperationCanceledException) when (attempt.IsCancellationRequested)
            {
                return null;
            }

            await using (transition)
            {
                if (!attempt.TryBeginApply())
                {
                    return null;
                }

                ProjectSession? session = await OpenProjectCoreAsync(
                    file,
                    transition.Context,
                    activate: IsNewestOpenAttempt(attempt),
                    showsOpening: true,
                    onUnsupportedVersion: onUnsupportedVersion);
                RecordOpenOutcome(attempt, session);
                failed = session is null;
                return session;
            }
        }
        finally
        {
            // The session of the project has the file by now. Without one the file is free again, before a deferred
            // project takes the place of this one below.
            reservation.Dispose();
            CompleteOpenAttempt(attempt);
            if (failed && !attempt.IsCancellationRequested)
            {
                try
                {
                    await ActivateDeferredSessionAsync();
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Unable to activate a project loaded in the background.");
                }
            }
        }
    }

    // Loads the project at file without showing it, for work the user did not ask to look at, such as an agent's. The
    // project the editor shows stays shown, and the user's own open requests are left alone. A loaded session is returned as
    // it is. Null when the project could not be read, or another window has it or is opening it. onUnsupportedVersion gets
    // the refusal when the project needs a newer Beutl, for the caller to say why.
    internal async Task<ProjectSession?> LoadSessionInBackgroundAsync(string file,
        Action<UnsupportedFileVersionException>? onUnsupportedVersion = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(file);
        if (Sessions.Find(file) is { } loaded)
            return loaded;

        using ProjectFileReservation? reservation = Sessions.TryReserve(file);
        if (reservation is null)
            return null;

        var owner = new ProjectBackgroundLoad();
        while (true)
        {
            await Sessions.Ledger.WaitForOthersAsync(reservation, readsFiles: Sessions.Find(file) is null, cancellationToken);
            await using ProjectTransitionScope transition = await BeginTransitionAsync(
                ProjectTransitionPurpose.Normal, owner, cancellationToken, cancelPendingOpens: false);
            if (Sessions.Find(file) is not null || reservation.TryKeepFiles())
            {
                if (Sessions.Ledger.TryBeginOpening(Sessions) is { } opening)
                {
                    transition.Context.HoldUntilEnd(opening);
                    ProjectSession? session = await OpenProjectCoreAsync(file, transition.Context, activate: false,
                        onUnsupportedVersion: onUnsupportedVersion);
                    if (session is not null)
                        TryListRecentProject(file);
                    return session;
                }

                reservation.StopKeepingFiles();
            }
        }
    }

    // Closes every loaded session, the inactive ones first, for shutdown. A veto or failed save stops it with the
    // remaining sessions loaded.
    internal void CloseAllProjectsOrThrow()
    {
        Task close = CloseAllProjectsAsync(closeProjectsOpenedWhileWaiting: true);
        MainViewModel.WaitOnUiThread(close);
        close.GetAwaiter().GetResult();
    }

    // Closes the active session; the other sessions stay loaded.
    internal async Task CloseProjectAsync(CancellationToken cancellationToken = default)
    {
        // The session the request targets, which can stop being the active one while its export finishes, and the
        // open requests made before this close. One requested meanwhile still shows its own project.
        ProjectSession? target = Sessions.ActiveSession.Value;
        string? targetFile = target?.FilePath;
        // A close requested while a project is still being created finds no session to target; the creation it
        // cancels brings its project up in the transition this waits for.
        bool creationWasRunning = target is null && CurrentTransition?.Owner is ProjectCreation;
        long openAttemptsBefore = GetLastOpenRequest();
        // Cancel the opens that predate this close before the barrier wait: one can finish while the close waits,
        // and the later cancellation cannot remove an open that has already loaded its project.
        CancelPendingOpenAttemptExcept(this, cancelPendingOpens: true, cancelOpenAttemptsThrough: openAttemptsBefore);
        await using ProjectTransitionScope transition = await BeginCloseTransitionAsync(
            target is null ? [] : [target],
            this,
            cancellationToken,
            cancelOpenAttemptsThrough: openAttemptsBefore);
        // A version-control cycle can have closed the project and opened it again from the same file meanwhile.
        target = ResolveCloseTarget(target, targetFile, creationWasRunning);
        await CloseSessionCoreAsync(
            target,
            transition.Context,
            cancellationToken);
    }

    // Stops showing the active project, which stays loaded with its edits, for something else that the window shows in its place: show
    // runs before a project can be opened. False when the project stays, and when another one was asked for meanwhile.
    internal async Task<bool> PutAsideAsync(Action show, CancellationToken cancellationToken = default)
    {
        long asked = GetLastOpenRequest();
        await using ProjectTransitionScope transition = await BeginTransitionAsync(
            ProjectTransitionPurpose.Normal, this, cancellationToken, cancelOpenAttemptsThrough: asked);
        if (GetLastOpenRequest() != asked) return false;

        try
        {
            if (Sessions.ActiveSession.Value is { } active) await DeactivateSessionCoreAsync(active, transition.Context);
        }
        catch (ProjectCloseAbortedException ex)
        {
            _logger.LogInformation(ex, "The project that is shown was not put aside.");
            return false;
        }

        show();
        return true;
    }

    // The session a close still targets once it holds the transition: the one it captured, the session the same
    // project was reopened as, or the project the creation it canceled brought up.
    private ProjectSession? ResolveCloseTarget(
        ProjectSession? captured,
        string? capturedFile,
        bool creationWasRunning)
    {
        if (captured is not null && Sessions.Sessions.Contains(captured))
            return captured;

        if (capturedFile is not null && Sessions.Find(capturedFile) is { } reopened)
            return reopened;

        return creationWasRunning ? Sessions.ActiveSession.Value : null;
    }

    // Closes every session loaded when it begins; beforeCommit runs before the last one, the active session of that
    // set, is unloaded. A project opened while the close waits for the others is not one of them, unless the caller
    // asks for it: shutdown has to save and close every project, including one a creation or reopen brought up while
    // the close waited.
    internal async Task CloseAllProjectsAsync(
        Func<Task<bool>>? beforeCommit = null,
        CancellationToken cancellationToken = default,
        bool closeProjectsOpenedWhileWaiting = false)
    {
        ProjectSession[] targets = Sessions.Sessions.ToArray();
        long openAttemptsBefore = GetLastOpenRequest();
        // Cancel the opens that predate this close before the barrier wait, as in CloseProjectAsync.
        CancelPendingOpenAttemptExcept(this, cancelPendingOpens: true, cancelOpenAttemptsThrough: openAttemptsBefore);
        await using ProjectTransitionScope transition = await BeginCloseTransitionAsync(
            targets,
            this,
            cancellationToken,
            cancelOpenAttemptsThrough: openAttemptsBefore);

        // No open can begin while the transition is held, so this is the final set. For shutdown, include what a
        // creation or reopen loaded while the close waited; the later cleanup cannot save those projects.
        if (closeProjectsOpenedWhileWaiting)
            targets = Sessions.Sessions.ToArray();

        // The transition keeps the sessions as they are, so the active one is decided once it is held.
        ProjectSession? active = Sessions.ActiveSession.Value;
        if (active is null || !targets.Contains(active))
            active = null;
        ProjectSession? last = active ?? targets.LastOrDefault();
        foreach (ProjectSession session in targets)
        {
            if (!ReferenceEquals(session, last))
            {
                await CloseSessionCoreAsync(session, transition.Context, cancellationToken);
            }
        }

        if (last is not null)
        {
            await CloseSessionCoreAsync(
                last,
                transition.Context,
                cancellationToken,
                beforeCommit: beforeCommit);
        }
        else if (beforeCommit is not null && !await beforeCommit())
        {
            throw new ProjectCloseAbortedException(MessageStrings.OperationFailed);
        }
    }

    // Closes the session of expectedProject, active or not, as the user asked, unless the close is vetoed. False when
    // the project is not loaded or the close was aborted.
    internal Task<bool> TryCloseProjectAsync(
        Project expectedProject,
        ProjectCloseIntent closeIntent,
        CancellationToken cancellationToken = default)
        => TryCloseSessionAsync(expectedProject, closeIntent, unattended: null, cancellationToken);

    // The same for a close no user asked for, which saves the edits and never drops them.
    internal Task<bool> TryCloseUnattendedAsync(
        Project expectedProject,
        UnattendedClose unattended,
        CancellationToken cancellationToken = default)
        => TryCloseSessionAsync(expectedProject, ProjectCloseIntent.SaveChanges, unattended, cancellationToken);

    private async Task<bool> TryCloseSessionAsync(
        Project expectedProject,
        ProjectCloseIntent closeIntent,
        UnattendedClose? unattended,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(expectedProject);
        using BackgroundClose? backgroundClose = unattended?.YieldsToTransitions == true ? new BackgroundClose() : null;
        using CancellationTokenSource? linked = backgroundClose is not null
            ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, backgroundClose.YieldCancellation)
            : null;
        CancellationToken closeToken = linked?.Token ?? cancellationToken;
        object owner = backgroundClose is not null ? backgroundClose : this;
        try
        {
            // The session the request targets, which can go away while its export finishes, and the open requests
            // made before this close; one requested meanwhile still shows its own project.
            ProjectSession? target = Sessions.Find(expectedProject);
            long openAttemptsBefore = GetLastOpenRequest();

            // Unloading a session the editor does not show must not cancel a request to open another project. Which
            // one it is can change while the close waits, as a switch running meanwhile deactivates the active
            // session, so that is decided once the transition is held.
            await using ProjectTransitionScope transition = await BeginCloseTransitionAsync(
                target is null ? [] : [target],
                owner,
                closeToken,
                cancelPendingOpens: false,
                scopedProject: expectedProject,
                cancelOpenAttemptsThrough: openAttemptsBefore);
            if (Sessions.Find(expectedProject) is not { } session
                || (unattended?.CanClose is { } canClose && !canClose(session)))
            {
                return false;
            }

            if (ReferenceEquals(Sessions.ActiveSession.Value, session))
            {
                CancelPendingOpenAttemptExcept(
                    owner,
                    cancelPendingOpens: true,
                    cancelOpenAttemptsThrough: openAttemptsBefore);
            }

            Func<bool>? beforeFinalizing = unattended?.BeforeFinalizing;
            Func<bool>? combinedBeforeFinalizing = backgroundClose is null
                ? beforeFinalizing
                : () => !backgroundClose.IsYieldRequested && (beforeFinalizing is null || beforeFinalizing());

            await CloseSessionCoreAsync(
                session,
                transition.Context,
                closeToken,
                closeIntent,
                beforeFinalizing: combinedBeforeFinalizing,
                reportAutomaticFailure: unattended?.ReportFailure);
            return true;
        }
        catch (ProjectCloseAbortedException)
        {
            return false;
        }
        catch (OperationCanceledException) when (backgroundClose is { IsYieldRequested: true } && !cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }

    public Task<Project?> CreateProject(int width, int height, Rational framerate, int samplerate, string name, string location)
    {
        return CreateProject(width, height, framerate, samplerate, name, location, beforeOpening: null);
    }

    // beforeOpening runs once the project files are written and before the project opens, inside the same
    // transition, so the editor opens only after it completes. Its token is canceled when another project
    // transition is requested meanwhile; the project then opens without waiting for the rest of the step.
    internal async Task<Project?> CreateProject(
        int width,
        int height,
        Rational framerate,
        int samplerate,
        string name,
        string location,
        Func<Project, CancellationToken, Task>? beforeOpening,
        SpeakerLayout channelLayout = SpeakerLayout.Stereo)
    {
        var creation = new ProjectCreation();
        await using ProjectTransitionScope? transition = await BeginCreationTransitionAsync(creation);
        if (transition is null)
            return null;

        return await CreateProjectCoreAsync(
            width,
            height,
            framerate,
            samplerate,
            name,
            location,
            beforeOpening,
            channelLayout,
            creation.PreparationCancellation,
            transition.Context);
    }

    // Makes a project named name in location as a copy of the project in a template package, and opens it. As in
    // CreateProject, the copy, beforeOpening and the open run inside one creation transition: version control can
    // record the first version only there, and a project switch requested meanwhile comes after the new project.
    // Failures are shown to the user.
    internal async Task<Project?> CreateProjectFromTemplate(
        string packagePath,
        string name,
        string location,
        Func<Project, CancellationToken, Task>? beforeOpening)
    {
        var creation = new ProjectCreation();
        await using ProjectTransitionScope? transition = await BeginCreationTransitionAsync(creation);
        if (transition is null)
            return null;

        VerifyTransition(transition.Context);
        await App.WaitLoadingExtensions();

        return await CreateAndActivateAsync(
            name,
            location,
            async () =>
            {
                string file = await ProjectPackageService.Current.CreateFromTemplateAsync(packagePath, location, name);
                using (OpenSharedMediaFoldersScope())
                    return CoreSerializer.RestoreFromUri<Project>(UriHelper.CreateFromPath(file));
            },
            beforeOpening,
            creation.PreparationCancellation,
            transition.Context,
            () => _logger.LogInformation("Created a project from the template {Template}. Name: {Name}, Location: {Location}",
                packagePath, name, location),
            ex => _logger.LogError(ex, "Unable to create a project from the template {Template}. Name: {Name}, Location: {Location}",
                packagePath, name, location));
    }

    // Loads the project at file unless a session holds it already, and activates it when activate is set. A switch
    // deactivates the active session instead of closing it. On failure the previous session is active again, with
    // the very model, tabs and history it had, and a project read here is unloaded again. showsOpening covers the
    // editor area while a project is read to become active; an operation that shows its own activity, as a
    // version-control reopen does, leaves it unset. Only an interactive activation shows a version mismatch dialog.
    // Agent and background loads report it through a notification and the optional callback.
    private async Task<ProjectSession?> OpenProjectCoreAsync(
        string file,
        ProjectTransitionContext transition,
        bool activate = true,
        bool showsOpening = false,
        Action<UnsupportedFileVersionException>? onUnsupportedVersion = null)
    {
        VerifyTransition(transition);
        await App.WaitLoadingExtensions();

        using Activity? activity = Telemetry.StartActivity();
        using UsageTelemetry.Operation? usage = UsageTelemetry.Current?.Begin("project.open");
        ProjectSession? previous = null;
        ProjectSession? loaded = null;
        // Covers the editor area while a project is read from its file to become active, which can take long for a
        // large project and leaves no project to show once the previous one is deactivated.
        IDisposable? openingActivity = null;
        try
        {
            if (Opening is { } opening)
            {
                foreach (Func<string, Task> handler in opening.GetInvocationList())
                {
                    await handler(file);
                }
            }

            if (Synchronizer is { } synchronizer && synchronizer.Find(file) is not null)
            {
                if (activate && showsOpening) openingActivity = _editorService?.BeginLifecycleActivity(ProjectLifecycleActivity.OpeningProject);
                string asked = file;
                file = await synchronizer.BringUpToDateAsync(file, () => TryLetGoAsync(asked, transition));
            }

            ProjectSession? target = Sessions.Find(file);
            // A loaded session is activated as it is, even when its file has gone meanwhile.
            if (target is null && !File.Exists(file))
            {
                ReportUnavailableProjectFile(file);
                usage?.Complete("skipped");
                return null;
            }

            // Selecting the active project from Recents must not replace in-memory edits with a snapshot read from
            // its file, and neither may selecting any other loaded project: its session is reused as it is.
            if (target is not null && ReferenceEquals(target, Sessions.ActiveSession.Value))
            {
                TryAddToRecentProjects(file);
                usage?.Complete("skipped");
                return target;
            }

            Uri projectUri = UriHelper.CreateFromPath(file);
            if (!activate)
            {
                // A newer request takes the activation. This one still loads its project, which stays in the
                // background.
                if (target is null)
                {
                    target = ReadSession(projectUri);
                    _logger.LogInformation("Loaded project without activating it. File: {File}", file);
                    PublishTransitionCommitted(new ProjectTransitionCommit(ProjectSessionChange.Loaded, target));
                }

                usage?.Complete("skipped");
                return target;
            }

            previous = Sessions.ActiveSession.Value;
            if (target is null)
            {
                if (showsOpening)
                {
                    openingActivity ??= _editorService?.BeginLifecycleActivity(ProjectLifecycleActivity.OpeningProject);
                    // The file is read on this thread, so let the overlay render first; otherwise it would only
                    // appear once the read is over.
                    if (openingActivity is not null)
                        await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Background);
                }

                // Loaded before the active project is left, so one that is invalid, or needs a newer Beutl, leaves it
                // active.
                loaded = target = ReadSession(projectUri);
                Project project = target.Project;
                activity?.SetTag("appVersion", project.AppVersion);
                activity?.SetTag("minVersion", project.MinAppVersion);
                if (previous is not null)
                    await DeactivateSessionCoreAsync(previous, transition);
            }
            else if (previous is not null)
            {
                await DeactivateSessionCoreAsync(previous, transition);
            }

            transition.TargetSession = target;
            await ActivateSessionCoreAsync(target, freshlyLoaded: loaded is not null);

            _logger.LogInformation(
                "Opened project. File: {File}, AppVersion: {AppVersion}, MinVersion: {MinVersion}, Reused: {Reused}",
                file,
                target.Project.AppVersion,
                target.Project.MinAppVersion,
                loaded is null);
            usage?.Complete();
            return target;
        }
        catch (Exception ex)
        {
            // The project file, or a file it references, needs a newer Beutl.
            UnsupportedFileVersionException? unsupported = ExceptionHelpers.Find<UnsupportedFileVersionException>(ex);
            if (unsupported is null)
            {
                activity?.SetStatus(ActivityStatusCode.Error);
                _logger.LogError(ex, "Unable to open the project. File: {File}", file);
            }
            else
            {
                _logger.LogInformation("Skipping project open: {Message}", unsupported.Message);
            }

            // A project read for this request goes again; one that was loaded before stays loaded.
            if (loaded is not null && !ReferenceEquals(Sessions.ActiveSession.Value, loaded))
            {
                Sessions.Remove(loaded);
            }

            // A restore or activation can fail after the previous session was deactivated.
            await RestorePreviousSessionAsync(previous);

            // The editor area is free again before the failure is reported.
            openingActivity?.Dispose();
            if (unsupported is not null)
            {
                string content = string.Format(MessageStrings.ProjectVersionMismatch_Content, unsupported.RequiredVersion);
                if (activate && onUnsupportedVersion is null)
                {
                    var dialog = new FAContentDialog
                    {
                        Title = MessageStrings.ProjectVersionMismatch_Title,
                        Content = content,
                        PrimaryButtonText = Strings.Close
                    };
                    // In the window of this project, as its transition waits for the answer, and another window can close.
                    await (_editorService is { } editors ? dialog.ShowForAsync(editors) : dialog.ShowAsync());
                }
                else
                {
                    // A dialog would block every other project in the window until somebody answered.
                    _notifications.ShowError(MessageStrings.ProjectVersionMismatch_Title, content);
                    onUnsupportedVersion?.Invoke(unsupported);
                }

                usage?.Complete("skipped");
            }
            else
            {
                _notifications.ShowError(Strings.Project, MessageStrings.FailedToOpenProject);
            }

            return null;
        }
        finally
        {
            openingActivity?.Dispose();
        }
    }

    // Unloads the project of the file when it is loaded in the background, so that its files can change before it is shown. False
    // when it stays loaded.
    private async Task<bool> TryLetGoAsync(string file, ProjectTransitionContext transition)
    {
        if (Sessions.Find(file) is not { } session) return true;
        if (ReferenceEquals(Sessions.ActiveSession.Value, session) || _editorService?.WorkspaceFor(session).Activity.HasActiveLeases == true) return false;

        try
        {
            await CloseToOpenAgainAsync(session, transition, ProjectCloseIntent.SaveChanges, CancellationToken.None);
        }
        catch (ProjectCloseAbortedException)
        {
            return false;
        }

        // The next one is what the transition is about.
        transition.TargetSession = null;
        return Sessions.Find(file) is null;
    }

    // Runs the close chain as a deactivation: the session stays loaded with its edits and the editor stops showing
    // it. A handler can veto it with ProjectCloseAbortedException, which leaves the session active.
    private async Task DeactivateSessionCoreAsync(ProjectSession session, ProjectTransitionContext transition)
    {
        VerifyTransition(transition);
        if (!ReferenceEquals(Sessions.ActiveSession.Value, session))
        {
            return;
        }

        var closeContext = new ProjectCloseContext(session, ProjectCloseKind.Deactivate, ProjectCloseIntent.SaveChanges);
        try
        {
            await InvokeCloseHandlersAsync(ClosingPreparing, closeContext, CancellationToken.None);
            await InvokeCloseHandlersAsync(Closing, closeContext, CancellationToken.None);
            await NotifyClosingFinalizingAsync(closeContext);
            if (ReferenceEquals(Sessions.ActiveSession.Value, session))
            {
                Sessions.Activate(null);
                session.FileChangeNotice?.Cancel();
                session.FileChangeNotice = null;
                Interlocked.Exchange(ref _projectNoticeDismissal, null)?.Cancel();
                _logger.LogInformation("Deactivated project. Project: {Project}", session.Project.Uri);
                PublishTransitionCommitted(new ProjectTransitionCommit(ProjectSessionChange.Deactivated, session));
            }
        }
        finally
        {
            bool deactivated = !ReferenceEquals(Sessions.ActiveSession.Value, session);
            await closeContext.CompleteAsync(deactivated, _logger);
        }
    }

    // Runs the close chain for session, the active one or any other, and unloads it. Nothing happens for a session
    // that is not loaded, or null, except that beforeCommit still has to agree.
    private async Task CloseSessionCoreAsync(
        ProjectSession? session,
        ProjectTransitionContext transition,
        CancellationToken cancellationToken,
        ProjectCloseIntent closeIntent = ProjectCloseIntent.SaveChanges,
        Func<Task<bool>>? beforeCommit = null,
        Func<bool>? beforeFinalizing = null,
        Func<string, bool>? reportAutomaticFailure = null)
    {
        VerifyTransition(transition);
        if (session is null || !Sessions.Sessions.Contains(session))
        {
            if (beforeCommit is not null && !await beforeCommit())
                throw new ProjectCloseAbortedException(MessageStrings.OperationFailed);
            return;
        }

        transition.TargetSession ??= session;
        // A package export or asset apply reads or rewrites the project's model and files until it ends, and a
        // discarding close takes no write lease that would wait for it. Both take their barrier inside a transition,
        // so none begins while this waits.
        if (_editorService is { } editors)
            await editors.WorkspaceFor(session).WaitForCloseBarriersAsync(cancellationToken);

        var closeContext = new ProjectCloseContext(session, ProjectCloseKind.Close, closeIntent)
        {
            ReportAutomaticCloseFailure = reportAutomaticFailure,
        };
        try
        {
            await InvokeCloseHandlersAsync(ClosingPreparing, closeContext, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            await InvokeCloseHandlersAsync(Closing, closeContext, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (beforeFinalizing is not null && !beforeFinalizing())
                throw new ProjectCloseAbortedException(MessageStrings.OperationFailed);
            await NotifyClosingFinalizingAsync(closeContext);
            // Keep the project published until the updater accepts the handoff. On failure, the aborted-close
            // completions restore its editor tabs and the version control.
            if (beforeCommit is not null && !await beforeCommit())
                throw new ProjectCloseAbortedException(MessageStrings.OperationFailed);
            CloseProjectImmediately(session, closeIntent);
        }
        finally
        {
            bool projectClosed = !Sessions.Sessions.Contains(session);
            await closeContext.CompleteAsync(projectClosed, _logger);
        }
    }

    // Takes the transition for a close of sessions once none of them runs a package export or an asset apply. One can
    // begin between the wait outside the transition and the transition itself, so the close releases it and waits
    // outside again then; it never waits for one while holding the transition, which would hold up other projects.
    private async Task<ProjectTransitionScope> BeginCloseTransitionAsync(
        ProjectSession[] sessions,
        object owner,
        CancellationToken cancellationToken,
        bool cancelPendingOpens = true,
        Project? scopedProject = null,
        long? cancelOpenAttemptsThrough = null)
    {
        while (true)
        {
            await WaitForCloseBarriersOutsideTransitionAsync(sessions, cancellationToken);
            ProjectTransitionScope transition = await BeginTransitionAsync(
                ProjectTransitionPurpose.Normal,
                owner,
                cancellationToken,
                cancelPendingOpens,
                scopedProject,
                cancelOpenAttemptsThrough);
            if (!HasActiveCloseBarrier(sessions))
                return transition;

            await transition.DisposeAsync();
        }
    }

    // Whether these sessions are still running a package export or an asset apply. No such work begins while the
    // transition is held, so the close can wait for none once this answers false.
    private bool HasActiveCloseBarrier(ProjectSession[] sessions)
    {
        if (_editorService is not { } editors)
            return false;

        foreach (ProjectSession session in sessions)
        {
            if (editors.WorkspaceFor(session).HasActiveCloseBarriers)
                return true;
        }

        return false;
    }

    // A close waits for the package exports and asset applies of the sessions it targets before it takes the
    // transition, so other projects can be shown meanwhile. No export starts once the transition is held, and
    // CloseSessionCoreAsync checks again inside it.
    private async Task WaitForCloseBarriersOutsideTransitionAsync(
        ProjectSession[] sessions,
        CancellationToken cancellationToken)
    {
        if (_editorService is not { } editors)
            return;

        var barriers = new List<Task>(sessions.Length);
        var activities = new List<IDisposable>();
        try
        {
            foreach (ProjectSession session in sessions)
            {
                EditorWorkspace workspace = editors.WorkspaceFor(session);
                Task waiting = workspace.WaitForCloseBarriersAsync(cancellationToken);
                barriers.Add(waiting);
                if (!waiting.IsCompleted)
                    activities.Add(workspace.BeginLifecycleActivity(ProjectLifecycleActivity.ClosingProject));
            }

            await Task.WhenAll(barriers);
        }
        finally
        {
            foreach (IDisposable activity in activities)
                activity.Dispose();
        }
    }

    // Closes session for a transition that opens it again, or its file under a new name. The file belongs to this
    // window until the transition ends: another window would otherwise open the project in the middle.
    private async Task CloseToOpenAgainAsync(
        ProjectSession? session,
        ProjectTransitionContext transition,
        ProjectCloseIntent closeIntent,
        CancellationToken cancellationToken)
    {
        if (session is not null && Sessions.Sessions.Contains(session))
        {
            // Another window that changes files looks at the loaded projects, and this one is about to be none of them.
            transition.HoldUntilEnd(await Sessions.Ledger.BeginOpeningAsync(Sessions, cancellationToken));
            if (session.FilePath is { } file && Sessions.TryReserve(file) is { } reservation)
            {
                reservation.ClosedProject = session.Project;
                transition.HoldUntilEnd(reservation);
            }
        }

        await CloseSessionCoreAsync(session, transition, cancellationToken, closeIntent);
    }

    // Unloads session without running the close chain. Every close path ends here, while the project is still whole.
    internal void CloseProjectImmediately(
        ProjectSession session,
        ProjectCloseIntent closeIntent = ProjectCloseIntent.SaveChanges)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (!Sessions.Sessions.Contains(session))
        {
            return;
        }

        Project project = session.Project;
        bool wasActive = ReferenceEquals(Sessions.ActiveSession.Value, session);
        bool wasRecoveryTarget = wasActive
            || string.Equals(_configuration.LastOpenedProjectFile.Value, session.FilePath, StringComparison.Ordinal);
        DuplicateIds.Report(project, "close");
        Sessions.Remove(session);
        if (wasActive)
            Interlocked.Exchange(ref _projectNoticeDismissal, null)?.Cancel();

        if (wasRecoveryTarget)
        {
            try
            {
                // Crash recovery then offers a project still loaded, if any, rather than none.
                _configuration.LastOpenedProjectFile.Value = FindMostRecentLoadedFile();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to update the last-opened project setting.");
            }
        }

        RememberWindowProjects();
        _logger.LogInformation("Closed project. Project: {Project}", project.Uri);
        PublishTransitionCommitted(new ProjectTransitionCommit(
            closeIntent == ProjectCloseIntent.DiscardChanges ? ProjectSessionChange.Discarded : ProjectSessionChange.Closed,
            session));
    }

    // The file of the loaded session shown most recently, as the recent projects order them, or null when none is. A
    // crash ends every window, so it can be one of another window.
    private string? FindMostRecentLoadedFile()
    {
        string[] loaded = [.. Sessions.Ledger.Sessions.Select(session => session.FilePath).OfType<string>()];
        if (loaded.Length == 0)
            return null;

        return _configuration.RecentProjects.FirstOrDefault(recent => loaded.Contains(recent, StringComparer.Ordinal))
               ?? loaded[^1];
    }

    private async Task<Project?> CreateProjectCoreAsync(
        int width,
        int height,
        Rational framerate,
        int samplerate,
        string name,
        string location,
        Func<Project, CancellationToken, Task>? beforeOpening,
        SpeakerLayout channelLayout,
        CancellationToken preparationCancellation,
        ProjectTransitionContext transition)
    {
        VerifyTransition(transition);
        await App.WaitLoadingExtensions();

        using Activity? activity = Telemetry.StartActivity();
        using UsageTelemetry.Operation? usage = UsageTelemetry.Current?.Begin("project.create");
        activity?.SetTag(nameof(width), width);
        activity?.SetTag(nameof(height), height);
        activity?.SetTag(nameof(framerate), framerate.ToDouble());
        activity?.SetTag(nameof(samplerate), samplerate);
        return await CreateAndActivateAsync(
            name,
            location,
            () =>
            {
                // The logs below read the project's folder from here on.
                location = Path.Combine(location, name);
                var scene = new Scene(width, height, name)
                {
                    Uri = UriHelper.CreateFromPath(Path.Combine(location, name, $"{name}.{EditorConstants.SceneFileExtension}")),
                    FrameRate = { Value = framerate },
                    SampleRate = { Value = samplerate },
                    ChannelLayout = { Value = channelLayout },
                };
                var project = new Project()
                {
                    Items = { scene },
                    Uri = UriHelper.CreateFromPath(Path.Combine(location, $"{name}.{EditorConstants.ProjectFileExtension}")),
                    SharedMediaFolders = CurrentSharedMediaFolders,
                };

                CoreSerializer.StoreToUri(scene, scene.Uri);
                ProjectPersistence.PersistOrRollback(
                    () => CoreSerializer.StoreToUri(project, project.Uri),
                    () =>
                    {
                        // The project write failed, so the scene file just saved is orphaned. Delete it
                        // (best-effort); any directories created are left in place.
                        try
                        {
                            File.Delete(scene.Uri.LocalPath);
                        }
                        catch (Exception deleteEx)
                        {
                            _logger.LogWarning(deleteEx, "Failed to delete orphaned scene file: {Uri}", scene.Uri);
                        }
                    });

                return Task.FromResult(project);
            },
            beforeOpening,
            preparationCancellation,
            transition,
            () =>
            {
                _logger.LogInformation("Created new project. Name: {Name}, Location: {Location}, Width: {Width}, Height: {Height}, Framerate: {Framerate}, Samplerate: {Samplerate}", name, location, width, height, framerate, samplerate);

                usage?.Complete();
            },
            ex =>
            {
                if (ex is OperationCanceledException) usage?.Complete("cancelled");
                activity?.SetStatus(ActivityStatusCode.Error);
                _logger.LogError(ex, "Unable to create the project. Name: {Name}, Location: {Location}", name, location);
            });
    }

    // The steps both ways of creating a project share, inside its creation transition. writeProject writes the files
    // once the active session is deactivated; onCreated and onFailed log, onFailed before the rollback.
    private async Task<Project?> CreateAndActivateAsync(
        string name,
        string location,
        Func<Task<Project>> writeProject,
        Func<Project, CancellationToken, Task>? beforeOpening,
        CancellationToken preparationCancellation,
        ProjectTransitionContext transition,
        Action onCreated,
        Action<Exception> onFailed)
    {
        ProjectSession? previous = null;
        ProjectSession? created = null;
        try
        {
            string projectFile = Path.Combine(location, name, $"{name}.{EditorConstants.ProjectFileExtension}");
            // Writing the new files would pull them from under a project that is loaded from them, in this window or in
            // another one.
            if (Sessions.Find(projectFile) is not null || Sessions.TryReserve(projectFile) is not { } reservation)
                throw new InvalidOperationException(MessageStrings.AlreadyExists);

            // The new files belong to this window until their project is loaded, and no other window restores or
            // switches versions over them meanwhile.
            transition.HoldUntilEnd(reservation);
            if (!reservation.TryKeepFiles())
                throw new InvalidOperationException(MessageStrings.ProjectFilesBeingChanged);

            previous = Sessions.ActiveSession.Value;
            if (previous is not null)
                await DeactivateSessionCoreAsync(previous, transition);

            Project project = await writeProject();
            // Baseline of the bytes this write produced. Taken before any await, so a later external edit differs.
            string? writtenFingerprint = project.Uri is { IsFile: true } written
                ? ProjectFileGuard.Fingerprint(written.LocalPath)
                : null;
            if (beforeOpening is not null)
            {
                try
                {
                    await beforeOpening(project, preparationCancellation);
                }
                catch (OperationCanceledException) when (preparationCancellation.IsCancellationRequested)
                {
                    // The request that canceled the step is waiting for this transition; the project
                    // it created still opens for that request to act on.
                }
            }

            transition.HoldUntilEnd(await Sessions.Ledger.BeginOpeningAsync(Sessions, CancellationToken.None));
            created = LoadSession(project, fingerprint: writtenFingerprint);
            transition.TargetSession = created;
            await ActivateSessionCoreAsync(created, freshlyLoaded: true);
            onCreated();
            return project;
        }
        catch (Exception ex)
        {
            onFailed(ex);
            if (created is not null && !ReferenceEquals(Sessions.ActiveSession.Value, created))
                Sessions.Remove(created);

            await RestorePreviousSessionAsync(previous);

            // Surface the actual failure (disk full, permission denied, ...) instead of a generic message.
            _notifications.ShowError(Strings.Error, ex.Message);
            return null;
        }
    }

    private void TryAddToRecentProjects(string file)
    {
        try
        {
            ViewConfig viewConfig = _configuration;
            viewConfig.UpdateRecentProject(file);
            viewConfig.UpdateRecentFile(file);
            viewConfig.LastOpenedProjectFile.Value = file;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to update recent-project settings. File: {File}", file);
        }

        RememberWindowProjects();
    }

    // Puts a project loaded in the background in the project list, which marks it loaded, so the user can find it and switch
    // to it. It does not become the project to open at the next start: the user has not opened it.
    private void TryListRecentProject(string file)
    {
        try
        {
            _configuration.UpdateRecentProject(file);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to list a project loaded in the background. File: {File}", file);
        }
    }

    // Writes down the projects that the windows show now, for crash recovery to open each in a window again. Only when one
    // of them changes, and not when the user only goes to another window, as each change saves the settings file. The
    // order is that of the windows then, followed by those that a recovery has yet to open.
    internal void RememberWindowProjects()
    {
        try
        {
            string[] shown = [.. Sessions.Ledger.ShownProjectFiles];
            _configuration.WindowProjectFiles.Replace(
            [
                .. shown,
                .. Sessions.Ledger.RecoveringProjectFiles.Where(file => !shown.Any(other => FilePathComparison.AreSameCanonicalPath(other, file))),
            ]);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to update the projects of the windows to recover after a crash.");
        }
    }

    private void ReportUnavailableProjectFile(string file)
    {
        _logger.LogInformation("Skipping project open: file is unavailable. File: {File}", file);
        _notifications.ShowInformation(Strings.File, MessageStrings.FileDoesNotExist);
    }

    private ProjectSession ReadSession(Uri uri)
    {
        string? fingerprint = ProjectFileGuard.Fingerprint(uri.LocalPath);
        DateTime readSince = DateTime.UtcNow;
        Project project;
        using (OpenSharedMediaFoldersScope())
            project = CoreSerializer.RestoreFromUri<Project>(uri);
        return LoadSession(project, readSince, fingerprint);
    }

    // Loads project into a new session without activating it.
    // readSince is when the project began to be read from its files, or null for one this process has just written.
    private ProjectSession LoadSession(Project project, DateTime? readSince = null, string? fingerprint = null)
    {
        Media.FontManager projectFonts = Fonts.Fork();
        projectFonts.LoadProjectFonts(project);
        // The scene files as this copy has read them, to find what other writers save while it is loaded.
        foreach (Scene scene in project.Items.OfType<Scene>())
            SceneDiskChanges.Remember(scene, readSince);
        ProjectSession session = Sessions.Add(project, projectFonts);
        if (session.FilePath is { } path)
            project.FileGuard = new ProjectFileGuard(path, fingerprint, current => ReportProjectChange(session, current));
        return session;
    }

    // Makes session the active one and publishes it. On failure the session is deactivated again, and unloaded too
    // when freshlyLoaded says it was just read for this transition; the caller then restores what was active.
    private async Task ActivateSessionCoreAsync(ProjectSession session, bool freshlyLoaded)
    {
        Project project = session.Project;
        try
        {
            Sessions.Activate(session);
            await NotifyOpenedAsync(project);
        }
        catch
        {
            await RollBackFailedActivationAsync(
                session,
                freshlyLoaded ? ProjectCloseKind.Close : ProjectCloseKind.Deactivate);
            throw;
        }

        // The notices concern what the file held, so a session shows them once, when it first becomes active.
        if (!session.NoticesShown)
        {
            session.NoticesShown = true;
            ShowProjectNotices(project);
            CheckSharedMediaFolderRemoteMismatches(project);
        }

        if (session.FilePath is { } file)
            TryAddToRecentProjects(file);

        PublishTransitionCommitted(new ProjectTransitionCommit(ProjectSessionChange.Activated, session));
    }

    private void ShowProjectNotices(Project project)
    {
        Action? showDetails = _editorService is { } editorService ? () =>
        {
            if (ReferenceEquals(CurrentProject.Value, project))
                editorService.OpenUndisplayableData(project);
        }
        : null;
        Notification[] notices = new[]
            {
                Beutl.Editor.Services.UnmigratedNodeTreeNotice.Create(project, showDetails),
                Beutl.Editor.Services.KeptUnknownDataNotice.Create(project, showDetails),
            }
            .OfType<Notification>()
            .ToArray();
        if (notices.Length == 0) return;

        var dismissal = new CancellationTokenSource();
        Interlocked.Exchange(ref _projectNoticeDismissal, dismissal)?.Cancel();
        foreach (Notification notice in notices)
        {
            _notifications.Show(notice with { CancellationToken = dismissal.Token });
        }
    }

    // Activates previous again after a switch away from it failed, so even its unsaved edits, tabs and history survive
    // the failure. When that fails too, nothing is active: the start screen takes the editor area once the transition
    // ends, and the user learns that the project could not be shown again, so they can pick it, or another, again.
    private async Task RestorePreviousSessionAsync(ProjectSession? previous)
    {
        if (previous is null
            || Sessions.ActiveSession.Value is not null
            || !Sessions.Sessions.Contains(previous))
        {
            return;
        }

        try
        {
            await ActivateSessionCoreAsync(previous, freshlyLoaded: false);
        }
        catch (Exception recoveryFailure)
        {
            _logger.LogError(recoveryFailure, "Unable to restore the previous project. Project: {Project}", previous.Project.Uri);
            string name = previous.FilePath is { } file ? Path.GetFileNameWithoutExtension(file) : previous.Project.Name.Value;
            _notifications.ShowError(
                Strings.Project,
                string.Format(MessageStrings.CouldNotReturnToPreviousProject, name));
        }
    }

    // Takes back an activation whose Opened handlers failed: the close chain runs as a deactivation for a session
    // that was loaded before, which keeps its tabs and edits, and as a close for one just read from its file.
    private async Task RollBackFailedActivationAsync(ProjectSession session, ProjectCloseKind kind)
    {
        if (!ReferenceEquals(Sessions.ActiveSession.Value, session))
        {
            if (kind == ProjectCloseKind.Close)
                Sessions.Remove(session);
            return;
        }

        var closeContext = new ProjectCloseContext(session, kind, ProjectCloseIntent.SaveChanges);
        try
        {
            foreach (Func<ProjectCloseContext, CancellationToken, Task> handler
                     in EnumerateRollbackCloseHandlers())
            {
                try
                {
                    await handler(closeContext, CancellationToken.None);
                }
                catch (Exception ex)
                {
                    _logger.LogError(
                        ex,
                        "A project-closing handler failed while rolling back project activation.");
                }
            }

            await NotifyClosingFinalizingAsync(closeContext);

            if (kind == ProjectCloseKind.Close)
                Sessions.Remove(session);
            else if (ReferenceEquals(Sessions.ActiveSession.Value, session))
                Sessions.Activate(null);
        }
        finally
        {
            bool rolledBack = !ReferenceEquals(Sessions.ActiveSession.Value, session);
            await closeContext.CompleteAsync(rolledBack, _logger);
        }
    }
}

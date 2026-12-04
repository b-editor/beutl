using Beutl.Editor.VersionControl;
using Beutl.Services;
using Microsoft.Extensions.Logging;

namespace Beutl.Services;

internal partial class VersionControlCoordinator
{
    private Task PrepareProjectClosingAsync(
        ProjectService.ProjectCloseContext closeContext,
        CancellationToken cancellationToken)
    {
        return RunOnUiThreadAsync(
            () => PrepareProjectClosingCoreAsync(closeContext, cancellationToken),
            () => TracksSession(closeContext.Session));
    }

    // From here until the close completes or is aborted, no operation can start: the one running is
    // canceled, and the close holds the operation gate once that operation has let go of it.
    private async Task PrepareProjectClosingCoreAsync(
        ProjectService.ProjectCloseContext closeContext,
        CancellationToken cancellationToken)
    {
        // Only the coordinator of the closing project takes part, whether the project is active or in the
        // background. A deactivation leaves the project loaded and tracked, so the snapshot waits for the close,
        // which decides it from the settings at that moment.
        if (!TracksSession(closeContext.Session)
            || !ReferenceEquals(closeContext.Session.Project, TrackedProject))
        {
            return;
        }

        if (IsInternalVersionControlTransition())
        {
            AdvanceProjectServiceEpoch();
            return;
        }

        if (closeContext.Kind == ProjectService.ProjectCloseKind.Deactivate)
        {
            return;
        }

        if (_disposed || _close is not null)
        {
            return;
        }

        var close = new PreparedClose(closeContext, BeginWork());
        _close = close;
        bool completionRegistered = false;
        try
        {
            // The close can wait on Git for a while, first for work already running and then for the
            // close snapshot, and the project's editors cannot be used meanwhile. They show the close
            // instead of looking usable, until the close completes or is aborted; a project in the background
            // covers nothing the user sees.
            if (HasVersionControlWorkToFinish())
            {
                close.Presentation = Workspace.BeginLifecycleActivity(
                    ProjectLifecycleActivity.ClosingProject);
            }

            try
            {
                _operationEpochCancellation.Cancel();
            }
            catch (Exception ex)
            {
                _logger.LogError(
                    ex,
                    "An operation cancellation callback failed while closing the project.");
            }

            AdvanceProjectServiceEpoch();
            // An inline decision must not keep the project close waiting for activation.
            PendingRepositoryAdoption?.Respond(false);
            using (var gateCancellation = CancellationTokenSource.CreateLinkedTokenSource(
                       cancellationToken,
                       _lifetimeCancellation.Token))
            {
                await _operationGate.WaitAsync(gateCancellation.Token);
            }

            close.HoldsOperationGate = true;
            if (closeContext.CloseIntent == ProjectService.ProjectCloseIntent.SaveChanges
                && _config.AutoCommitOnClose.Value
                && _state.OwnedService?.Repository is not null
                && TrackedProject is not null)
            {
                close.EditorSuspension = Workspace.SuspendEditors();
            }

            closeContext.RegisterCompletion(projectClosed => RunOnUiThreadAsync(() =>
            {
                CompletePreparedClose(close, projectClosed);
                return Task.CompletedTask;
            }));
            completionRegistered = true;
        }
        finally
        {
            if (!completionRegistered)
            {
                CompletePreparedClose(close, projectClosed: false);
            }
        }

        if (closeContext.CloseIntent == ProjectService.ProjectCloseIntent.SaveChanges)
        {
            await TrySaveForCloseSnapshotAsync(close, cancellationToken);
        }
    }

    // What an automatic close reports when the project could not be saved for its close snapshot, followed by the
    // exception when the save threw one.
    private const string CloseSnapshotSaveFailure = "The project could not be saved for the close snapshot.";

    // Whether the close of the tracked project records a snapshot, for which it saves the project file too.
    internal bool SnapshotsOnClose
        => _config.AutoCommitOnClose.Value && _state.OwnedService?.Repository is not null && TrackedProject is not null;

    // Saves what the close snapshot would record, without closing. False when that fails.
    internal async Task<bool> TrySaveProjectAsync()
    {
        // The close ends an operation that is at work on the files, which can take a while, and saves after it.
        if (Workspace.IsWorktreeMutationActive || TrackedProject is not { } project)
            return true;

        using IProjectFileWriteLease write = await Workspace.BeginProjectFileWriteAsync(CancellationToken.None);
        return await TrySaveOpenProjectAsync(project, CancellationToken.None);
    }

    internal Task<bool> AskToCloseWithoutSnapshotAsync(ProjectSession session)
        => ConfirmCloseWithoutSnapshotAsync(GetProjectFile(session), CancellationToken.None);

    // The close snapshot runs from ClosingFinalizing, by which point the editor host has disposed
    // every tab, so in-memory edits can only reach disk from this earlier ClosingPreparing phase.
    private async Task TrySaveForCloseSnapshotAsync(
        PreparedClose close,
        CancellationToken cancellationToken)
    {
        if (!SnapshotsOnClose || TrackedProject is not { } project)
        {
            return;
        }

        // Continuing disposes the tabs, so only the user can accept losing the edits that did not save.
        // That close records no snapshot, because the half-saved project must not become the version to
        // come back to. Declining aborts the close and keeps the edits.
        using IProjectFileWriteLease closeWrite =
            await Workspace.BeginProjectFileWriteAsync(cancellationToken);
        Exception? saveError = null;
        if (!await TrySaveOpenProjectAsync(project, cancellationToken, ex => saveError = ex))
        {
            // A close no user asked for asks nothing: it keeps the project loaded with its edits, still tracked, as a
            // declined close does, and leaves showing the failure to the one that started it.
            if (close.Context.ReportAutomaticCloseFailure is { } report)
            {
                _logger.LogInformation("Aborted an automatic close: the project could not be saved for the close snapshot.");
                // Names the cause, so a retry that fails for another reason is shown again.
                string reason = saveError is null
                    ? CloseSnapshotSaveFailure
                    : $"{CloseSnapshotSaveFailure} {saveError.GetType().FullName}: {saveError.Message}";
                if (report(reason))
                {
                    PublishNotification(() =>
                        _notifications.ShowWarning(
                            Strings.VersionControl,
                            $"{MessageStrings.OperationFailed}\n{GetProjectFile(close)}"));
                }

                throw new ProjectCloseAbortedException(MessageStrings.OperationFailed);
            }

            if (close.Context.Session.MayCloseWithoutSaving
                || await ConfirmCloseWithoutSnapshotAsync(GetProjectFile(close), cancellationToken))
            {
                close.SnapshotDeclined = true;
                close.Context.PreparedEditorService = _editorService;
                return;
            }

            PublishNotification(() =>
                _notifications.ShowWarning(
                    Strings.VersionControl,
                    MessageStrings.OperationFailed));
            throw new ProjectCloseAbortedException(MessageStrings.OperationFailed);
        }

        close.Context.PreparedEditorService = _editorService;
    }

    // The file of the closing project, or its name when it has none, for the messages about its close.
    private static string GetProjectFile(PreparedClose close) => GetProjectFile(close.Context.Session);

    private static string GetProjectFile(ProjectSession session) => session.FilePath ?? session.Project.Name.Value;

    // Runs once the close finishes or is aborted: the editors come back before operations can start
    // again, and the close stays on screen until both are done.
    private void CompletePreparedClose(PreparedClose close, bool projectClosed)
    {
        try
        {
            close.EditorSuspension?.Dispose();
        }
        finally
        {
            if (ReferenceEquals(_close, close))
            {
                _close = null;
            }

            if (projectClosed)
            {
                _rediscoveryRequested = false;
            }
            else if (close.RetiredService && !_disposed && TrackedProject is not null && _state.OwnedService is null)
            {
                // The close was aborted after ClosingFinalizing let go of the backend, as an update that refuses the
                // handover does once the project is finalized. The project stays loaded, so it is tracked
                // again as it was: the activation below finds its repository once the operation gate is free.
                _rediscoveryRequested = true;
            }

            if (!_disposed && _operationEpochCancellation.IsCancellationRequested)
            {
                _operationEpochCancellation.Dispose();
                _operationEpochCancellation = new CancellationTokenSource();
            }

            if (close.HoldsOperationGate)
            {
                close.HoldsOperationGate = false;
                _operationGate.Release();
            }

            close.Presentation?.Dispose();
            close.Work.Dispose();
            StartConfigurationActivation();
        }
    }

    private Task NotifyProjectClosingAsync(
        ProjectService.ProjectCloseContext closeContext,
        CancellationToken cancellationToken)
    {
        return RunOnUiThreadAsync(async () =>
        {
            if (IsInternalVersionControlTransition()
                || _close is not { } close
                || !ReferenceEquals(close.Context, closeContext))
            {
                return;
            }

            await NotifyClosingCoreAsync(
                close,
                closeContext.CloseIntent,
                allowCloseSnapshot: !close.SnapshotDeclined,
                cancellationToken);
        }, () => TracksSession(closeContext.Session));
    }

    private async Task NotifyClosingCoreAsync(
        PreparedClose close,
        ProjectService.ProjectCloseIntent closeIntent,
        bool allowCloseSnapshot,
        CancellationToken closeCancellation)
    {
        bool closeSnapshotRequested = false;
        if (_disposed)
        {
            return;
        }

        ActivationContext? activation = _activation;
        string? projectRoot = _state.ProjectRoot;
        if (activation is not null)
        {
            await activation.Completion.WaitAsync(closeCancellation);
        }

        closeCancellation.ThrowIfCancellationRequested();
        try
        {
            if (!IsClosingProjectCurrent(projectRoot, activation)
                || _state.OwnedService is not { } service)
            {
                return;
            }

            // A discard close saves nothing, so it must not commit what autosave or another
            // tool already wrote either. Nor may a close the user continued after its save
            // failed, since the project on disk may be half-saved.
            bool finalSnapshotRequested = _config.AutoCommitOnClose.Value
                                          && closeIntent == ProjectService.ProjectCloseIntent.SaveChanges
                                          && allowCloseSnapshot;

            bool snapshotRequiresReservation =
                finalSnapshotRequested && service.Repository is not null;
            closeSnapshotRequested = snapshotRequiresReservation;
            using IDisposable? snapshotMutation = snapshotRequiresReservation
                ? await TryBeginWorktreeMutationAsync(closeCancellation)
                : null;
            bool snapshotReserved = !snapshotRequiresReservation || snapshotMutation is not null;
            if (!snapshotReserved)
            {
                _logger.LogInformation(
                    "Skipped the {SnapshotKind} project snapshot because the workspace is reserved.",
                    SnapshotKind.Close);
            }

            if (!IsClosingProjectCurrent(projectRoot, activation)
                || !ReferenceEquals(_state.OwnedService, service))
            {
                return;
            }

            ProjectVersionControlFinalSnapshot? finalSnapshot =
                finalSnapshotRequested
                && snapshotReserved
                    ? new ProjectVersionControlFinalSnapshot(
                        CloseSnapshotMessage,
                        SnapshotKind.Close)
                    : null;
            // From here the backend is let go of, even if retiring it fails.
            close.RetiredService = true;
            if (ReferenceEquals(_state.VisibleService, service))
            {
                SetState(_state with
                {
                    VisibleService = null,
                    IsTracked = false,
                });
            }

            closeCancellation.ThrowIfCancellationRequested();

            try
            {
                CommitResult? result = await service.RetireAsync(finalSnapshot);
                if (result is CommitResult.SkippedNoIdentity)
                {
                    PublishNotification(() =>
                        _notifications.ShowWarning(
                            Strings.VersionControl,
                            Strings.VersionControl_MissingIdentityNotice));
                }
            }
            finally
            {
                DetachRetiredService(service);
            }
        }
        catch (OperationCanceledException) when (closeCancellation.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to retire version control while closing the project.");
            if (closeSnapshotRequested)
            {
                PublishNotification(() =>
                    _notifications.ShowWarning(
                        Strings.VersionControl,
                        FormatSnapshotFailure(ex)));
            }
        }
    }

    // Whether closing the tracked project waits on version control: an operation still running, an
    // activation still deciding how the project is tracked, or a tracked backend to retire.
    private bool HasVersionControlWorkToFinish()
    {
        return !_disposed
               && TrackedProject is not null
               && (_operationGate.CurrentCount == 0
                   || _activation is not null
                   || _state.OwnedService?.Repository is not null);
    }

    // The close still concerns the project it captured before it waited, and no other activation has
    // started deciding how that project is tracked.
    private bool IsClosingProjectCurrent(string? projectRoot, ActivationContext? awaitedActivation)
    {
        return !_disposed
               && projectRoot is not null
               && (_activation is null || ReferenceEquals(_activation, awaitedActivation))
               && _state.ProjectRoot is { } currentRoot
               && PathsEqual(currentRoot, projectRoot);
    }

    // A close of the open project that version control takes part in, from ClosingPreparing until the
    // close completes or is aborted.
    private sealed class PreparedClose(
        ProjectService.ProjectCloseContext context,
        IDisposable work)
    {
        public ProjectService.ProjectCloseContext Context { get; } = context;

        // Counts the close as running work, which disposal waits for.
        public IDisposable Work { get; } = work;

        public bool HoldsOperationGate { get; set; }

        // Set when the user continued a close whose save failed, which then records no snapshot.
        public bool SnapshotDeclined { get; set; }

        // Set once ClosingFinalizing has begun letting go of the backend, which an aborted close then tracks again.
        public bool RetiredService { get; set; }

        public IDisposable? EditorSuspension { get; set; }

        public IDisposable? Presentation { get; set; }
    }
}

using Beutl.Editor.VersionControl;
using Beutl.Services;
using Microsoft.Extensions.Logging;

namespace Beutl.Services;

internal partial class VersionControlCoordinator
{
    private const string CombinedFailureMessage =
        "The version-control operation and recovery both failed.";

    // Shows the activity and suspends the editors together, and the returned handle undoes both in the
    // reverse order, so a render never shows the editors disabled without the activity over them.
    private IDisposable SuspendEditorsBehindActivity(ProjectLifecycleActivity activity)
    {
        IDisposable presentation = Workspace.BeginLifecycleActivity(activity);
        try
        {
            return new PresentedEditorSuspension(Workspace.SuspendEditors(), presentation);
        }
        catch
        {
            presentation.Dispose();
            throw;
        }
    }

    // The backend starts an exclusive operation from its own gate continuation, which runs on the thread
    // pool whenever another Git command held the gate. The operations suspend the editors and close and
    // reopen the project, so they are brought back to the UI thread first.
    private Task<TResult> ExecuteExclusiveOnUiThreadAsync<TResult>(
        IProjectVersionControlBackend service,
        Func<IProjectVersionControlTransaction, Task<TResult>> operation,
        CancellationToken cancellationToken)
    {
        return service.ExecuteExclusiveAsync(
            transaction => RunOnUiThreadAsync(() => operation(transaction)),
            cancellationToken);
    }

    private static bool BranchTipsEqual(CheckedOutBranchTip left, CheckedOutBranchTip right)
    {
        return string.Equals(left.RefName, right.RefName, StringComparison.Ordinal)
               && string.Equals(left.Commit, right.Commit, StringComparison.OrdinalIgnoreCase);
    }

    private static CheckedOutBranchTip GetExpectedTipAfterCommit(
        CheckedOutBranchTip previousTip,
        CommitResult result)
    {
        return result switch
        {
            CommitResult.Committed committed
                => new CheckedOutBranchTip(
                    previousTip.RefName,
                    committed.Sha),
            CommitResult.NoChanges or CommitResult.SkippedNoIdentity => previousTip,
            _ => throw new ArgumentOutOfRangeException(nameof(result)),
        };
    }

    private void EnsureProjectReopened(string projectFile)
    {
        string? reopenedPath = TrackedProject?.Uri?.LocalPath;
        if (reopenedPath is null || !PathsEqual(reopenedPath, projectFile))
        {
            throw new InvalidOperationException(
                "The project could not be reopened after restoring files.");
        }
    }

    private IProjectVersionControlBackend GetTrackedBackend()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        IProjectVersionControlBackend service = GetOperationReadyBackend()
                                                ?? throw new VersionControlLifecycleUnavailableException(
                                                    "Version control is not available.");
        if (service.Repository is null)
        {
            throw new VersionControlLifecycleUnavailableException(
                "The open project is not tracked with Git.");
        }

        return service;
    }

    private IProjectVersionControlBackend? GetOperationReadyBackend()
    {
        return ReferenceEquals(_state.OwnedService, _state.VisibleService)
            ? _state.OwnedService
            : null;
    }

    // Restoring, switching branches and pulling close and reopen the project, which only the active one can.
    private Project GetOpenProject()
    {
        return IsTrackedProjectActive(TrackedProject)
            ? TrackedProject!
            : throw new VersionControlLifecycleUnavailableException("No project is open.");
    }

    private bool IsTrackedProjectActive(Project? project)
        => project is not null
           && ReferenceEquals(TrackedProject, project)
           && ReferenceEquals(_projectService.CurrentProject.Value, project);

    private static string GetProjectFile(Project project)
    {
        return project.Uri?.LocalPath
               ?? throw new InvalidOperationException("The project has no file path.");
    }

    // workspace is the one whose files the mutation replaces, the tracked project's unless given.
    private async ValueTask<IDisposable?> TryBeginWorktreeMutationAsync(
        CancellationToken cancellationToken,
        IProjectFileWriteLease? completedWrite = null,
        EditorWorkspace? workspace = null)
    {
        workspace ??= Workspace;
        // Let an in-flight save finish, then hand its reservation over without leaving a gap
        // in which another writer could start. Exports and file opens still prevent mutation.
        using IProjectFileWriteLease? fileWrite = completedWrite
            ?? await workspace.TryBeginProjectFileWriteAsync(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        IDisposable? mutation = fileWrite is not null
            ? workspace.TryBeginWorktreeMutation(fileWrite)
            : null;
        if (mutation is not null)
        {
            return mutation;
        }

        PublishNotification(() =>
            _notifications.ShowWarning(
                Strings.VersionControl,
                Strings.VersionControl_WorkspaceBusy));
        return null;
    }

    // failed, when given, learns the exception a save that failed by throwing threw.
    private async Task<bool> TrySaveOpenProjectAsync(
        Project project,
        CancellationToken cancellationToken,
        Action<Exception>? failed = null)
    {
        try
        {
            return await _editorService.SaveProjectFilesAsync(project, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // OnSave runs third-party editor code and real file I/O, and this runs outside the
            // cycle's own error handling, so a throw here must not escape as a raw message.
            _logger.LogError(
                ex,
                "Failed to save the open project before changing version-controlled files.");
            failed?.Invoke(ex);
            return false;
        }
    }

    // Returns null when the requested safety point could not be established. The caller observed a
    // dirty workspace before invoking this method, so NoChanges is safe only if a fresh status says
    // the workspace became clean; a hook can otherwise empty only the temporary index while leaving
    // the worktree dirty.
    private async Task<CommitResult?> CommitSafetySnapshotAsync(
        IProjectVersionControlTransaction service,
        string message,
        CancellationToken cancellationToken)
    {
        CommitResult result = await service.CommitAllAsync(
            message,
            SnapshotKind.Safety,
            cancellationToken);
        if (result is CommitResult.SkippedNoIdentity)
        {
            PublishNotification(() =>
                _notifications.ShowWarning(
                    Strings.VersionControl,
                    Strings.VersionControl_MissingIdentityNotice));
            return null;
        }

        if (result is CommitResult.NoChanges)
        {
            WorkspaceStatus status = await service.GetStatusAsync(cancellationToken);
            if (!status.IsClean)
            {
                PublishNotification(() =>
                    _notifications.ShowWarning(
                        Strings.VersionControl,
                        Strings.VersionControl_SaveSnapshotFailed));
                return null;
            }
        }

        return result;
    }

    // Returns the tip the branch switch or restore starts from: the checked-out tip, moved past a safety
    // snapshot when the workspace is dirty. Returns null when that snapshot could not be recorded.
    private async Task<CheckedOutBranchTip?> GetTipAfterSafetySnapshotAsync(
        IProjectVersionControlTransaction service,
        WorkspaceStatus status,
        string snapshotMessage,
        string tipChangedMessage)
    {
        CheckedOutBranchTip originalTip = await service.GetCheckedOutBranchTipAsync(
            CancellationToken.None);
        if (!status.IsClean)
        {
            CommitResult? result = await CommitSafetySnapshotAsync(
                service,
                snapshotMessage,
                CancellationToken.None);
            if (result is null)
            {
                return null;
            }

            CheckedOutBranchTip committedTip = await service.GetCheckedOutBranchTipAsync(
                CancellationToken.None);
            originalTip = GetExpectedTipAfterCommit(originalTip, result);
            if (!BranchTipsEqual(committedTip, originalTip))
            {
                throw new InvalidOperationException(tipChangedMessage);
            }
        }

        return originalTip;
    }

    // A restore, branch switch or pull rewrites files that another loaded project in the same worktree keeps open in
    // its editors, and that project would later save its stale copies over them; it has to be closed first.
    private bool EnsureNoOtherProjectInWorktree()
    {
        if (Workspace.FindOverlappingLoadedProject() is null)
        {
            return true;
        }

        PublishNotification(() =>
            _notifications.ShowWarning(
                Strings.VersionControl,
                Strings.VersionControl_OtherProjectInWorktree));
        return false;
    }

    private bool EnsureRepositoryIsNotConflicted(WorkspaceStatus status)
    {
        if (!status.HasConflicts)
        {
            return true;
        }

        PublishNotification(() =>
            _notifications.ShowWarning(
                Strings.VersionControl,
                Strings.VersionControl_ConflictGuidance));
        return false;
    }

    private async Task CloseProjectForOperationAsync(
        ProjectService.ProjectTransitionScope transition,
        CancellationToken cancellationToken)
    {
        // ReopenProjectAsync checks this as well. Refused here, the project stays open.
        if (TrackedProject?.Uri is { IsFile: true } projectUri && _state.OwnedService?.Repository is { } repository)
            EnsureProjectFileIsPhysicallyContained(repository, projectUri.LocalPath);

        await transition.CloseProjectAsync(cancellationToken);

        if (TrackedProject is not null)
        {
            throw new InvalidOperationException(
                "The project could not be closed before changing version-controlled files.");
        }
    }

    private async Task ReopenProjectAsync(
        ProjectService.ProjectTransitionScope transition,
        string projectFile)
    {
        RepositoryInfo repository = _state.OwnedService?.Repository
                                    ?? throw new InvalidOperationException(
                                        "The repository is unavailable before reopening the project.");
        EnsureProjectFileIsPhysicallyContained(repository, projectFile);
        await transition.OpenProjectAsync(projectFile);
        EnsureProjectReopened(projectFile);
    }

    private bool HandleCycleFailure(
        Exception exception,
        Exception? recoveryFailure,
        string operation,
        CancellationToken cancellationToken)
    {
        if (recoveryFailure is not null)
        {
            var combined = new AggregateException(
                CombinedFailureMessage,
                exception,
                recoveryFailure);
            _logger.LogError(
                combined,
                "Failed to complete version-control operation {Operation}, and the original state could not be recovered.",
                operation);
            PublishNotification(() =>
                _notifications.ShowError(
                    Strings.VersionControl_ErrorTitle,
                    string.Format(
                        Strings.VersionControl_RecoveryFailed,
                        GetErrorText(exception),
                        GetErrorText(recoveryFailure))));
            return false;
        }

        if (exception is OperationCanceledException && cancellationToken.IsCancellationRequested)
        {
            cancellationToken.ThrowIfCancellationRequested();
        }

        _logger.LogError(
            exception,
            "Failed to complete version-control operation {Operation}.",
            operation);
        PublishNotification(() =>
            _notifications.ShowError(
                Strings.VersionControl_ErrorTitle,
                GetErrorText(exception)));
        return false;
    }

    private static void EnsureAutomaticSnapshotWasNotSkipped(CommitResult result)
    {
        if (result is CommitResult.SkippedNoIdentity)
        {
            throw new GitIdentityRequiredException();
        }
    }

    private static string GetShortSha(string sha)
    {
        return sha[..Math.Min(7, sha.Length)];
    }

    private static string GetErrorText(Exception exception)
    {
        return exception is GitOperationException { Stderr.Length: > 0 } gitException
            ? gitException.Stderr
            : exception.Message;
    }

    private static string GetProjectRoot(Project project)
    {
        return GetProjectDirectory(GetProjectFile(project));
    }

    private static string GetProjectDirectory(string projectFile)
    {
        return Path.GetDirectoryName(projectFile)
               ?? throw new InvalidOperationException("The project file has no parent directory.");
    }

    // Enables the editors again before hiding the activity that covers them.
    private sealed class PresentedEditorSuspension(
        IDisposable suspension,
        IDisposable presentation) : IDisposable
    {
        public void Dispose()
        {
            try
            {
                suspension.Dispose();
            }
            finally
            {
                presentation.Dispose();
            }
        }
    }
}

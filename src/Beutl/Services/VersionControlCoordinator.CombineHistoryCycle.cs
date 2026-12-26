using Beutl.Editor.Components.VersionControlTab.ViewModels;
using Beutl.Editor.VersionControl;
using Microsoft.Extensions.Logging;

namespace Beutl.Services;

internal partial class VersionControlCoordinator
{
    private const string CombineSafetySnapshotMessage = "beutl: safety snapshot before combining history";
    private const string CombineProjectChangedMessage =
        "The open project changed while combining the history was being prepared.";

    // What combining the history up to sha would do. Only the first preview of a combine fetches;
    // moving the picked snapshot afterwards reads the refs that fetch left.
    public Task<CombineHistoryPreview> PreviewCombineHistoryAsync(
        string sha,
        bool fetch,
        CancellationToken cancellationToken = default
    )
    {
        GitRevisionValidator.ValidateCommitId(sha, nameof(sha));
        return RunOnUiThreadAsync(async () =>
        {
            using OperationLease operation = await BeginOperationAsync(cancellationToken);
            return await GetTrackedBackend()
                .ExecuteExclusiveAsync(
                    service => service.PreviewCombineHistoryAsync(sha, fetch, null, operation.CancellationToken),
                    operation.CancellationToken
                );
        });
    }

    // The history list's combine mode is the confirmation, so this combines at once.
    public Task<RemoteOpResult> CombineHistoryAsync(
        string sha,
        IProgress<string>? progress,
        CancellationToken cancellationToken = default
    )
    {
        GitRevisionValidator.ValidateCommitId(sha, nameof(sha));
        return RunOnUiThreadAsync(() => RunCombineHistoryCycleAsync(sha, progress, cancellationToken));
    }

    // The local rewrite runs with the project closed and nothing that can stall; the pushes run after
    // it has reopened, and they fetch first.
    private async Task<RemoteOpResult> RunCombineHistoryCycleAsync(
        string sha,
        IProgress<string>? progress,
        CancellationToken cancellationToken
    )
    {
        try
        {
            // Without a fetch, this only tells whether an earlier combine still has pushes to finish.
            CombineHistoryPreview preview;
            using (OperationLease operation = await BeginOperationAsync(cancellationToken, lifecycle: true))
            {
                preview = await GetTrackedBackend()
                    .ExecuteExclusiveAsync(
                        service => service.PreviewCombineHistoryAsync(sha, false, null, operation.CancellationToken),
                        operation.CancellationToken
                    );
            }

            if (!preview.HasChanges)
            {
                return new RemoteOpResult.Failed(Strings.VersionControl_CombineHistoryNothingToCombine);
            }

            bool rewrote = false;
            if (!preview.ResumesPendingPush)
            {
                progress?.Report(Strings.VersionControl_CombiningHistory);
                if (await RunCombineMutationCycleAsync(sha, cancellationToken) is { } failure)
                {
                    return failure;
                }

                rewrote = true;
            }

            // Closing the project for the rewrite cancels the caller's token: the tab that started the
            // combine is rebound or disposed. A token cancelled by now was cancelled by that, not by
            // the user, and the pushes still have to run. A cancellation after this point stops them,
            // and the next combine resumes them.
            using CancellationTokenSource publishCancellation =
                rewrote && cancellationToken.IsCancellationRequested
                    ? new CancellationTokenSource()
                    : CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            RemoteOpResult result;
            string? origin;
            using (OperationLease publish = await BeginOperationAsync(publishCancellation.Token))
            {
                IProjectVersionControlBackend backend = GetTrackedBackend();
                origin = (await backend.GetRemotesAsync(publish.CancellationToken)).FirstOrDefault()?.Url;
                result = await backend.ExecuteExclusiveAsync(
                    service => service.PublishCombinedHistoryAsync(progress, publish.CancellationToken),
                    publish.CancellationToken
                );
            }

            if (result is RemoteOpResult.Success)
            {
                PublishCombinedHistoryNotice(origin);
            }
            else
            {
                // Every failed push is reported here, with how to send the rest, whether or not the
                // project closed on the way. After a close, the tab that started this combine is gone
                // and drops the result; a tab still open gets one it shows nothing for, so the failure
                // shows once either way.
                PublishCombinedHistoryFailure(result);
                return new RemoteOpResult.Failed(string.Empty);
            }

            return result;
        }
        catch (Exception ex) when (ex is ObjectDisposedException or VersionControlLifecycleUnavailableException)
        {
            _logger.LogInformation(ex, "Combining the history stopped because the project changed.");
            return new RemoteOpResult.Failed(CombineProjectChangedMessage);
        }
        catch (InvalidOperationException ex) when (ex is not VersionControlConflictedException)
        {
            _logger.LogWarning(ex, "Combining the history failed.");
            return new RemoteOpResult.Failed(ex.Message);
        }
    }

    // The tab that started the combine does not outlive the project's close, so the coordinator says
    // what became of the freed media, which depends on where the history went.
    private void PublishCombinedHistoryNotice(string? origin)
    {
        string message =
            origin is null ? Strings.VersionControl_CombineHistoryDoneLocal
            : GitCliVersionControlService.IsHostedRemote(origin) ? Strings.VersionControl_CombineHistoryDoneHosted
            : Strings.VersionControl_CombineHistoryDoneRemote;
        PublishNotification(() => _notifications.ShowSuccess(Strings.VersionControl, message));
    }

    // The local history is combined but not all of it reached origin; running Combine again sends the
    // rest, which the message says after what went wrong.
    private void PublishCombinedHistoryFailure(RemoteOpResult result)
    {
        string reason = VersionControlTabViewModel.GetRemoteResultMessage(result);
        string message = string.IsNullOrWhiteSpace(reason)
            ? Strings.VersionControl_CombineHistoryResume
            : $"{reason.Trim()}\n{Strings.VersionControl_CombineHistoryResume}";
        _logger.LogWarning("Sending the combined history to origin failed: {Reason}", reason);
        PublishNotification(() => _notifications.ShowError(Strings.VersionControl_ErrorTitle, message));
    }

    // Returns null once the local history is combined and the project is open again.
    private async Task<RemoteOpResult?> RunCombineMutationCycleAsync(string sha, CancellationToken cancellationToken)
    {
        ThrowIfOperationUnavailable(lifecycle: true);
        Project project = GetOpenProject();
        string projectFile = GetProjectFile(project);
        IProjectVersionControlBackend ownedService = GetTrackedBackend();
        cancellationToken.ThrowIfCancellationRequested();
        await using ProjectService.ProjectTransitionScope transition =
            await _projectService.BeginVersionControlTransitionAsync(this, cancellationToken);
        using OperationLease operation = await BeginOperationAsync(cancellationToken, lifecycle: true);
        using IDisposable? worktreeMutation = await TryBeginWorktreeMutationAsync(operation.CancellationToken);
        if (worktreeMutation is null)
        {
            return new RemoteOpResult.Failed(Strings.VersionControl_WorkspaceBusy);
        }

        try
        {
            if (!IsTrackedProjectActive(project) || !ReferenceEquals(_state.OwnedService, ownedService))
            {
                return new RemoteOpResult.Failed(CombineProjectChangedMessage);
            }

            return await ExecuteExclusiveOnUiThreadAsync(
                ownedService,
                service =>
                    CombineWithinTransactionAsync(service, sha, project, projectFile, transition, cancellationToken),
                cancellationToken
            );
        }
        finally
        {
            FinishInternalTransition();
        }
    }

    private async Task<RemoteOpResult?> CombineWithinTransactionAsync(
        IProjectVersionControlTransaction service,
        string sha,
        Project project,
        string projectFile,
        ProjectService.ProjectTransitionScope transition,
        CancellationToken cancellationToken
    )
    {
        if (Workspace.FindOverlappingLoadedProject() is not null)
        {
            return new RemoteOpResult.Failed(Strings.VersionControl_OtherProjectInWorktree);
        }

        await Workspace.WaitForEditSessionsAsync();
        // Held until the project is closed further down, so an edit made while the pending changes
        // are recorded is not lost when the editors close.
        using IDisposable editorSuspension = SuspendEditorsBehindActivity(ProjectLifecycleActivity.CombiningHistory);
        if (!await TrySaveOpenProjectAsync(project, cancellationToken))
        {
            return new RemoteOpResult.Failed("The open project could not be saved before combining its history.");
        }

        WorkspaceStatus status = await service.GetStatusAsync(cancellationToken);
        if (!EnsureRepositoryIsNotConflicted(status))
        {
            return new RemoteOpResult.Failed(Strings.VersionControl_ConflictGuidance);
        }

        // The pending changes become a snapshot of their own, so they stay in the combined history.
        if (
            await GetTipAfterSafetySnapshotAsync(
                service,
                status,
                CombineSafetySnapshotMessage,
                "The branch ref changed while the snapshot before combining the history was committed."
            )
            is null
        )
        {
            return new RemoteOpResult.Failed(string.Empty);
        }

        try
        {
            await CloseProjectForOperationAsync(transition, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to close the project before combining its history.");
            return new RemoteOpResult.Failed(GetErrorText(ex));
        }

        // Whatever happens, the project reopens; its files do not change.
        RemoteOpResult? result = null;
        try
        {
            await service.CombineHistoryAsync(sha, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to combine the history up to {Commit}.", sha);
            result = new RemoteOpResult.Failed(GetErrorText(ex));
        }

        try
        {
            await ReopenProjectAsync(transition, projectFile);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to reopen the project after combining its history.");
            // A rewrite that went through still has its pushes waiting, and running Combine again
            // sends them; a rewrite that failed left nothing to send.
            result = new RemoteOpResult.Failed(
                result is null
                    ? $"{GetErrorText(ex)}\n{Strings.VersionControl_CombineHistoryResume}"
                    : string.Format(
                        Strings.VersionControl_RecoveryFailed,
                        VersionControlTabViewModel.GetRemoteResultMessage(result),
                        GetErrorText(ex)
                    )
            );
        }

        if (result is null)
        {
            return null;
        }

        // The close cancelled the operation of the tab that started the combine, so that tab drops
        // what is returned. The failure is shown from here, once.
        PublishRemoteFailureAfterReopen(result);
        return new RemoteOpResult.Failed(string.Empty);
    }
}

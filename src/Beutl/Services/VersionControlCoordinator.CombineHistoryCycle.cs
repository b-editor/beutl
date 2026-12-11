using Beutl.Editor.Components.VersionControlTab.ViewModels;
using Beutl.Editor.VersionControl;
using Microsoft.Extensions.Logging;

namespace Beutl.Services;

internal partial class VersionControlCoordinator
{
    private const string CombineSafetySnapshotMessage = "beutl: safety snapshot before combining history";
    private const string CombineProjectChangedMessage =
        "The open project changed while combining the history was being prepared.";

    // Asks with the preview still being computed: the confirmation shows it once it is ready, and
    // only then can it be accepted.
    internal Func<Task<CombineHistoryPreview>, CancellationToken, Task<bool>> ConfirmCombineHistoryAsync
    {
        get;
        set;
    }

    public Task<RemoteOpResult> CombineHistoryAsync(
        string sha,
        IProgress<string>? progress,
        CancellationToken cancellationToken = default)
    {
        GitRevisionValidator.ValidateCommitId(sha, nameof(sha));
        return RunOnUiThreadAsync(() => RunCombineHistoryCycleAsync(sha, progress, cancellationToken));
    }

    // The preview fetches and the confirmation waits with the project open. The local rewrite runs
    // with the project closed and nothing that can stall; the pushes run after it has reopened.
    private async Task<RemoteOpResult> RunCombineHistoryCycleAsync(
        string sha,
        IProgress<string>? progress,
        CancellationToken cancellationToken)
    {
        CombineHistoryPreview preview;
        CancellationTokenSource? confirmationCancellation = null;
        try
        {
            confirmationCancellation = CreateProjectServiceEpochCancellation(cancellationToken);
            CombineHistoryPreview? confirmed = await ConfirmCombineHistoryWithPreviewAsync(
                sha,
                progress,
                confirmationCancellation.Token);
            if (confirmed is null)
            {
                return new RemoteOpResult.Failed(string.Empty);
            }

            preview = confirmed;
        }
        catch (GitOperationException ex)
        {
            _logger.LogWarning(ex, "Fetching before combining the history failed.");
            return GitCliVersionControlService.MapRemoteFailure(ex);
        }
        catch (OperationCanceledException)
            when (confirmationCancellation?.IsCancellationRequested == true
                  && !cancellationToken.IsCancellationRequested)
        {
            return new RemoteOpResult.Failed(CombineProjectChangedMessage);
        }
        catch (Exception ex) when (ex is ObjectDisposedException or VersionControlLifecycleUnavailableException)
        {
            _logger.LogInformation(ex, "Skipped combining the history because the project changed before confirmation.");
            return new RemoteOpResult.Failed(CombineProjectChangedMessage);
        }
        catch (InvalidOperationException ex) when (ex is not VersionControlConflictedException)
        {
            _logger.LogWarning(ex, "Combining the history failed before confirmation.");
            return new RemoteOpResult.Failed(ex.Message);
        }
        finally
        {
            confirmationCancellation?.Dispose();
        }

        if (!preview.HasChanges)
        {
            return new RemoteOpResult.Failed(Strings.VersionControl_CombineHistoryNothingToCombine);
        }

        try
        {
            if (!preview.ResumesPendingPush)
            {
                progress?.Report(Strings.VersionControl_CombiningHistory);
                if (await RunCombineMutationCycleAsync(sha, cancellationToken) is { } failure)
                {
                    return failure;
                }
            }

            using OperationLease operation = await BeginOperationAsync(cancellationToken);
            return await GetTrackedBackend().ExecuteExclusiveAsync(
                service => service.PublishCombinedHistoryAsync(progress, operation.CancellationToken),
                operation.CancellationToken);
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

    // Returns the preview the user accepted, or null when they declined. A preview that failed ends
    // the confirmation and is reported by throwing.
    private async Task<CombineHistoryPreview?> ConfirmCombineHistoryWithPreviewAsync(
        string sha,
        IProgress<string>? progress,
        CancellationToken cancellationToken)
    {
        using var previewCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task<CombineHistoryPreview> preview = PreviewCombineHistoryAsync(sha, progress, previewCancellation.Token);
        bool confirmed;
        try
        {
            confirmed = await ConfirmCombineHistoryAsync(preview, cancellationToken);
        }
        catch
        {
            await previewCancellation.CancelAsync();
            await ObserveAsync(preview);
            throw;
        }

        if (confirmed)
        {
            return await preview;
        }

        if (!preview.IsCompleted)
        {
            await previewCancellation.CancelAsync();
            await ObserveAsync(preview);
            return null;
        }

        // The confirmation closes when the preview fails, and the failure is the reason.
        await preview;
        return null;

        static async Task ObserveAsync(Task task)
        {
            try
            {
                await task;
            }
            catch
            {
            }
        }
    }

    private async Task<CombineHistoryPreview> PreviewCombineHistoryAsync(
        string sha,
        IProgress<string>? progress,
        CancellationToken cancellationToken)
    {
        using OperationLease operation = await BeginOperationAsync(cancellationToken, lifecycle: true);
        IProjectVersionControlBackend ownedService = GetTrackedBackend();
        return await ownedService.ExecuteExclusiveAsync(
            service => service.PreviewCombineHistoryAsync(sha, progress, cancellationToken),
            cancellationToken);
    }

    // Returns null once the local history is combined and the project is open again.
    private async Task<RemoteOpResult?> RunCombineMutationCycleAsync(
        string sha,
        CancellationToken cancellationToken)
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
            if (!IsTrackedProjectActive(project)
                || !ReferenceEquals(_state.OwnedService, ownedService))
            {
                return new RemoteOpResult.Failed(CombineProjectChangedMessage);
            }

            return await ExecuteExclusiveOnUiThreadAsync(
                ownedService,
                service => CombineWithinTransactionAsync(
                    service,
                    sha,
                    project,
                    projectFile,
                    transition,
                    cancellationToken),
                cancellationToken);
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
        CancellationToken cancellationToken)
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
            return new RemoteOpResult.Failed(
                "The open project could not be saved before combining its history.");
        }

        WorkspaceStatus status = await service.GetStatusAsync(cancellationToken);
        if (!EnsureRepositoryIsNotConflicted(status))
        {
            return new RemoteOpResult.Failed(Strings.VersionControl_ConflictGuidance);
        }

        // The pending changes become a snapshot of their own, so they stay in the combined history.
        if (await GetTipAfterSafetySnapshotAsync(
                service,
                status,
                CombineSafetySnapshotMessage,
                "The branch ref changed while the snapshot before combining the history was committed.") is null)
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
            return new RemoteOpResult.Failed(
                result is null
                    ? GetErrorText(ex)
                    : string.Format(
                        Strings.VersionControl_RecoveryFailed,
                        VersionControlTabViewModel.GetRemoteResultMessage(result),
                        GetErrorText(ex)));
        }

        return result;
    }
}

using Beutl.Editor.Components.VersionControlTab.ViewModels;
using Beutl.Editor.VersionControl;
using Microsoft.Extensions.Logging;

namespace Beutl.Services;

internal partial class VersionControlCoordinator
{
    private const string PullProjectChangedMessage =
        "The open project changed while the pull was being prepared.";

    // With pushAdoption, the cycle only takes over a history another copy combined, as a push that
    // met it needs; any other preflight result comes back as Diverged without a transition. The push
    // reports the take-over itself once it has sent the snapshots, so the cycle leaves that out.
    private async Task<RemoteOpResult> RunPullCycleAsync(
        IProgress<string>? progress,
        CancellationToken cancellationToken,
        PushAdoption? pushAdoption = null)
    {
        CancellationTokenSource? confirmationCancellation = null;
        try
        {
            confirmationCancellation =
                CreateProjectServiceEpochCancellation(cancellationToken);
            RemoteOpResult? preliminaryResult =
                await RunPullPreflightCycleAsync(progress, pushAdoption is not null, confirmationCancellation.Token);
            if (preliminaryResult is not null)
            {
                return preliminaryResult;
            }

            if (!await ConfirmPullAsync(confirmationCancellation.Token))
            {
                return new RemoteOpResult.Failed(string.Empty);
            }
        }
        catch (OperationCanceledException)
            when (confirmationCancellation?.IsCancellationRequested == true
                  && !cancellationToken.IsCancellationRequested)
        {
            return new RemoteOpResult.Failed(
                "The open project changed while the pull was awaiting confirmation.");
        }
        catch (ObjectDisposedException ex)
        {
            _logger.LogInformation(
                ex,
                "Skipped pull because its project/service epoch was unavailable before confirmation.");
            return new RemoteOpResult.Failed(PullProjectChangedMessage);
        }
        catch (VersionControlLifecycleUnavailableException ex)
        {
            _logger.LogInformation(
                ex,
                "Skipped pull because the project lifecycle changed before confirmation.");
            return new RemoteOpResult.Failed(PullProjectChangedMessage);
        }
        catch (InvalidOperationException ex) when (ex is not VersionControlConflictedException)
        {
            _logger.LogWarning(ex, "The pull failed before confirmation.");
            return new RemoteOpResult.Failed(ex.Message);
        }
        finally
        {
            confirmationCancellation?.Dispose();
        }

        try
        {
            progress?.Report(Strings.VersionControl_Pulling);
            return await RunPullMutationCycleAsync(progress, pushAdoption, cancellationToken);
        }
        catch (ObjectDisposedException ex)
        {
            _logger.LogInformation(
                ex,
                "Skipped pull because its backend retired after confirmation.");
            return new RemoteOpResult.Failed(PullProjectChangedMessage);
        }
        catch (VersionControlLifecycleUnavailableException ex)
        {
            _logger.LogInformation(
                ex,
                "Skipped pull because the project lifecycle changed after confirmation.");
            return new RemoteOpResult.Failed(PullProjectChangedMessage);
        }
        catch (InvalidOperationException ex) when (ex is not VersionControlConflictedException)
        {
            // Every version-control domain failure derives from InvalidOperationException, such as a
            // missing Git LFS or a missing identity for the safety snapshot. Its own reason is what the
            // user can act on.
            _logger.LogWarning(ex, "The pull failed after confirmation.");
            return new RemoteOpResult.Failed(ex.Message);
        }
    }

    // The token follows the project/service epoch, so a close stops the preflight while it holds the
    // operation gate.
    private async Task<RemoteOpResult?> RunPullPreflightCycleAsync(
        IProgress<string>? progress,
        bool adoptOnly,
        CancellationToken cancellationToken)
    {
        using OperationLease operation = await BeginOperationAsync(
            cancellationToken,
            lifecycle: true);
        IProjectVersionControlBackend ownedService = GetTrackedBackend();
        return await ExecuteExclusiveOnUiThreadAsync(
            ownedService,
            async service =>
            {
                WorkspaceStatus status = await service.GetStatusAsync(cancellationToken);
                if (!EnsureRepositoryIsNotConflicted(status))
                {
                    return new RemoteOpResult.Failed(
                        Strings.VersionControl_ConflictGuidance);
                }

                CheckedOutBranchTip originalHead =
                    await service.GetCheckedOutBranchTipAsync(cancellationToken);
                PullPreflightResult preflight = await service.PreflightPullAsync(
                    originalHead,
                    cancellationToken,
                    progress);
                if (adoptOnly && preflight.Adoption is null)
                {
                    return NotAdoptable(preflight);
                }

                return preflight.Result is RemoteOpResult.Success
                       && preflight.RequiresTransition
                    ? null
                    : preflight.Result;
            },
            cancellationToken);
    }

    // Like the restore and the branch switch, the pull takes its project transition before the operation
    // gate.
    private async Task<RemoteOpResult> RunPullMutationCycleAsync(
        IProgress<string>? progress,
        PushAdoption? pushAdoption,
        CancellationToken cancellationToken)
    {
        ThrowIfOperationUnavailable(lifecycle: true);
        Project project = GetOpenProject();
        string projectFile = GetProjectFile(project);
        IProjectVersionControlBackend ownedService = GetTrackedBackend();
        cancellationToken.ThrowIfCancellationRequested();
        await using ProjectService.ProjectTransitionScope transition =
            await _projectService.BeginVersionControlTransitionAsync(
                this,
                cancellationToken);
        using OperationLease operation = await BeginOperationAsync(
            cancellationToken,
            lifecycle: true);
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
                return new RemoteOpResult.Failed(PullProjectChangedMessage);
            }

            return await ExecuteExclusiveOnUiThreadAsync(
                ownedService,
                service => PullWithinTransactionAsync(
                    service,
                    project,
                    projectFile,
                    transition,
                    progress,
                    pushAdoption,
                    cancellationToken),
                cancellationToken);
        }
        finally
        {
            FinishInternalTransition();
        }
    }

    private async Task<RemoteOpResult> PullWithinTransactionAsync(
        IProjectVersionControlTransaction service,
        Project project,
        string projectFile,
        ProjectService.ProjectTransitionScope transition,
        IProgress<string>? progress,
        PushAdoption? pushAdoption,
        CancellationToken cancellationToken)
    {
        if (Workspace.FindOverlappingLoadedProject() is not null)
        {
            return new RemoteOpResult.Failed(Strings.VersionControl_OtherProjectInWorktree);
        }

        // Held until the project is closed further down, so an edit made while the preflight and
        // the prefetch run is neither lost nor left out of the files the pull sets aside.
        using IDisposable editorSuspension = Workspace.SuspendEditors();
        if (!await TrySaveOpenProjectAsync(project, cancellationToken))
        {
            return new RemoteOpResult.Failed(
                "The open project could not be saved before pulling.");
        }

        WorkspaceStatus status = await service.GetStatusAsync(cancellationToken);
        if (!EnsureRepositoryIsNotConflicted(status))
        {
            return new RemoteOpResult.Failed(Strings.VersionControl_ConflictGuidance);
        }

        CheckedOutBranchTip originalHead =
            await service.GetCheckedOutBranchTipAsync(cancellationToken);
        PullPreflightResult preflight = await service.PreflightPullAsync(
            originalHead,
            cancellationToken,
            progress);
        if (preflight.Adoption is { } adoption)
        {
            return await AdoptCombinedHistoryWithinTransactionAsync(
                service,
                adoption,
                projectFile,
                transition,
                progress,
                pushAdoption,
                cancellationToken);
        }

        if (pushAdoption is not null)
        {
            return NotAdoptable(preflight);
        }

        if (preflight.Result is not RemoteOpResult.Success
            || !preflight.RequiresTransition
            || preflight.UpstreamCommit is not { } upstreamCommit)
        {
            return preflight.Result;
        }

        // The merge runs uncancellable with the project closed, so its LFS objects are fetched first.
        // Only the remote-tracking ref has moved, so name the fetched commit rather than the branch.
        await service.PrefetchCommitLfsObjectsAsync(
            upstreamCommit,
            LfsPrefetchScope.RepositoryWide,
            cancellationToken,
            progress);
        using IDisposable presentation = Workspace.BeginLifecycleActivity(ProjectLifecycleActivity.ApplyingPull);
        try
        {
            await CloseProjectForOperationAsync(transition, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to close the project before pulling.");
            return new RemoteOpResult.Failed(GetErrorText(ex));
        }

        // Whatever Git reports, the project reopens on the files Git left.
        RemoteOpResult result;
        try
        {
            result = await service.PullFastForwardAsync(upstreamCommit, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to pull project versions.");
            result = new RemoteOpResult.Failed(GetErrorText(ex));
        }

        try
        {
            await ReopenProjectAsync(transition, projectFile);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to reopen the project after pulling.");
            return new RemoteOpResult.Failed(
                result is RemoteOpResult.Success
                    ? GetErrorText(ex)
                    : string.Format(
                        Strings.VersionControl_RecoveryFailed,
                        VersionControlTabViewModel.GetRemoteResultMessage(result),
                        GetErrorText(ex)));
        }

        return result;
    }
}

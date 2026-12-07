using Beutl.Editor.Components.VersionControlTab.ViewModels;
using Beutl.Editor.VersionControl;
using Beutl.Language;
using Beutl.Services;
using Microsoft.Extensions.Logging;

namespace Beutl.Services;

internal partial class VersionControlCoordinator
{
    private const string ResetRewriteSafetySnapshotMessage =
        "beutl: local changes before resetting to the rewritten remote";
    private static readonly TimeSpan UpstreamRewriteCheckTimeout = TimeSpan.FromSeconds(10);

    private (string LocalRef, string UpstreamRef, string UpstreamCommit)? _dismissedRewrite;
    private int _upstreamRewriteCheckRunning;

    private async Task CheckUpstreamRewriteQuietlyAsync(CancellationToken cancellationToken)
    {
        try
        {
            await CheckUpstreamRewriteAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "Could not check whether the remote branch was rewritten.");
        }
    }

    public Task<bool> CheckUpstreamRewriteAsync(CancellationToken cancellationToken)
    {
        return RunOnUiThreadAsync(async () =>
        {
            if (_disposed || _state.VisibleService?.Repository is null)
            {
                return true;
            }

            if (!IsTrackedProjectActive(TrackedProject)
                || Interlocked.CompareExchange(ref _upstreamRewriteCheckRunning, 1, 0) != 0)
            {
                return false;
            }

            try
            {
                UpstreamRewriteCheck check;
                using (OperationLease? operation = TryBeginOperation(cancellationToken))
                {
                    if (operation is null)
                    {
                        return false;
                    }

                    try
                    {
                        IProjectVersionControlBackend backend = GetTrackedBackend();
                        WorkspaceStatus status = await backend.GetStatusAsync(
                            operation.CancellationToken);
                        if (status.HasConflicts || status.IsDetachedHead)
                        {
                            return true;
                        }

                        using var checkCancellation =
                            CancellationTokenSource.CreateLinkedTokenSource(
                                operation.CancellationToken);
                        checkCancellation.CancelAfter(UpstreamRewriteCheckTimeout);
                        check = await backend.CheckUpstreamRewriteAsync(
                            checkCancellation.Token);
                    }
                    catch (OperationCanceledException)
                        when (!operation.CancellationToken.IsCancellationRequested)
                    {
                        // The automatic check must not hold the operation gate on a stalled remote.
                        _logger.LogInformation(
                            "The background upstream check timed out.");
                        return false;
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(
                            ex,
                            "Could not check whether the remote branch was rewritten.");
                        return false;
                    }
                }

                if (!check.Succeeded)
                {
                    return false;
                }

                if (check.Rewritten is not { } rewritten)
                {
                    return true;
                }

                if (_dismissedRewrite == (
                        rewritten.LocalRef,
                        rewritten.UpstreamRef,
                        rewritten.UpstreamCommit))
                {
                    return true;
                }

                if (!await ConfirmRewrittenUpstreamAsync(rewritten, cancellationToken))
                {
                    _dismissedRewrite = (
                        rewritten.LocalRef,
                        rewritten.UpstreamRef,
                        rewritten.UpstreamCommit);
                    await MarkRewriteHandledQuietlyAsync(rewritten);
                    return true;
                }

                RemoteOpResult result = await RunResetToRewrittenUpstreamAsync(
                    rewritten,
                    progress: null,
                    CancellationToken.None);
                if (result is RemoteOpResult.Success)
                {
                    if (_dismissedRewrite?.LocalRef == rewritten.LocalRef)
                    {
                        _dismissedRewrite = null;
                    }

                    await MarkRewriteHandledQuietlyAsync(rewritten);
                }
                else if (result is not RemoteOpResult.Failed { Stderr.Length: 0 })
                {
                    // A failed reset stays eligible for another check; only declining dismisses it.
                    PublishNotification(() =>
                        _notifications.ShowError(
                            Strings.VersionControl_ErrorTitle,
                            VersionControlTabViewModel.GetRemoteResultMessage(result)));
                }

                return true;
            }
            finally
            {
                Volatile.Write(ref _upstreamRewriteCheckRunning, 0);
            }
        });
    }

    private async Task<RemoteOpResult> HandleRewrittenUpstreamAsync(
        RemoteOpResult.HistoryRewritten rewritten,
        IProgress<string>? progress,
        CancellationToken cancellationToken)
    {
        if (!await ConfirmRewrittenUpstreamAsync(rewritten, cancellationToken))
        {
            _dismissedRewrite = (
                rewritten.LocalRef,
                rewritten.UpstreamRef,
                rewritten.UpstreamCommit);
            await MarkRewriteHandledQuietlyAsync(rewritten);
            return new RemoteOpResult.Failed(string.Empty);
        }

        if (_dismissedRewrite?.LocalRef == rewritten.LocalRef)
        {
            _dismissedRewrite = null;
        }
        RemoteOpResult result = await RunResetToRewrittenUpstreamAsync(
            rewritten,
            progress,
            CancellationToken.None);
        if (result is RemoteOpResult.Success)
        {
            await MarkRewriteHandledQuietlyAsync(rewritten);
        }

        return result;
    }

    private async Task<RemoteOpResult> RunResetToRewrittenUpstreamAsync(
        RemoteOpResult.HistoryRewritten rewritten,
        IProgress<string>? progress,
        CancellationToken cancellationToken)
    {
        ThrowIfOperationUnavailable(lifecycle: true);
        await using ProjectService.ProjectTransitionScope transition =
            await _projectService.BeginVersionControlTransitionAsync(
                this,
                cancellationToken);
        using OperationLease operation = await BeginOperationAsync(
            cancellationToken,
            lifecycle: true);
        using IDisposable? worktreeMutation = await TryBeginWorktreeMutationAsync(
            operation.CancellationToken);
        if (worktreeMutation is null)
        {
            return new RemoteOpResult.Failed(Strings.VersionControl_WorkspaceBusy);
        }

        try
        {
            Project project = GetOpenProject();
            string projectFile = GetProjectFile(project);
            IProjectVersionControlBackend service = GetTrackedBackend();
            return await ExecuteExclusiveOnUiThreadAsync(
                service,
                transaction => ResetToRewrittenUpstreamWithinTransactionAsync(
                    transaction,
                    project,
                    projectFile,
                    transition,
                    rewritten,
                    progress,
                    operation.CancellationToken),
                operation.CancellationToken);
        }
        finally
        {
            FinishInternalTransition();
        }
    }

    private async Task<RemoteOpResult> ResetToRewrittenUpstreamWithinTransactionAsync(
        IProjectVersionControlTransaction service,
        Project project,
        string projectFile,
        ProjectService.ProjectTransitionScope transition,
        RemoteOpResult.HistoryRewritten rewritten,
        IProgress<string>? progress,
        CancellationToken cancellationToken)
    {
        if (Workspace.FindOverlappingLoadedProject() is not null)
        {
            return new RemoteOpResult.Failed(Strings.VersionControl_OtherProjectInWorktree);
        }

        if (!await service.RevisionContainsProjectFileAsync(
                rewritten.UpstreamCommit,
                projectFile,
                cancellationToken))
        {
            PublishNotification(() =>
                _notifications.ShowWarning(
                    Strings.VersionControl,
                    string.Format(
                        CultureInfo.CurrentCulture,
                        Strings.VersionControl_RewrittenUpstreamMissingProjectFormat,
                        GitRefName.GetShortName(rewritten.UpstreamRef))));
            return new RemoteOpResult.Failed(string.Empty);
        }

        CheckedOutBranchTip checkedBranch = await service.GetCheckedOutBranchTipAsync(
            cancellationToken);
        if (!string.Equals(checkedBranch.RefName, rewritten.LocalRef, StringComparison.Ordinal)
            || !string.Equals(
                checkedBranch.Commit,
                rewritten.LocalCommit,
                StringComparison.OrdinalIgnoreCase))
        {
            PublishNotification(() =>
                _notifications.ShowWarning(
                    Strings.VersionControl,
                    Strings.VersionControl_RewrittenUpstreamBranchChanged));
            return new RemoteOpResult.Failed(string.Empty);
        }

        if (!await service.IsOutsideProjectCleanAsync(cancellationToken))
        {
            PublishNotification(() =>
                _notifications.ShowWarning(
                    Strings.VersionControl,
                    Strings.VersionControl_RewrittenUpstreamOutsideProjectChanges));
            return new RemoteOpResult.Failed(string.Empty);
        }

        using IDisposable editorSuspension = Workspace.SuspendEditors();
        if (!await TrySaveOpenProjectAsync(project, cancellationToken))
        {
            return new RemoteOpResult.Failed(
                "The open project could not be saved before resetting to the remote.");
        }

        WorkspaceStatus status = await service.GetStatusAsync(cancellationToken);
        if (!EnsureRepositoryIsNotConflicted(status))
        {
            return new RemoteOpResult.Failed(Strings.VersionControl_ConflictGuidance);
        }

        CheckedOutBranchTip? originalTip = await GetTipAfterSafetySnapshotAsync(
            service,
            status,
            ResetRewriteSafetySnapshotMessage,
            "The branch ref changed while the reset safety snapshot was committed.");
        if (originalTip is null)
        {
            return new RemoteOpResult.Failed(string.Empty);
        }

        string? recoveryBranch = null;
        if (!string.Equals(
                originalTip.Commit,
                rewritten.UpstreamCommit,
                StringComparison.OrdinalIgnoreCase))
        {
            recoveryBranch = await CreateRewriteRecoveryBranchAsync(
                service,
                originalTip.Commit,
                cancellationToken);
            if (recoveryBranch is null)
            {
                PublishNotification(() =>
                    _notifications.ShowWarning(
                        Strings.VersionControl,
                        Strings.VersionControl_RewrittenUpstreamRecoveryBranchFailed));
                return new RemoteOpResult.Failed(string.Empty);
            }
        }

        // The project is closed for the reset, so fetch the media its reopened files need first.
        await service.PrefetchCommitLfsObjectsAsync(
            rewritten.UpstreamCommit,
            LfsPrefetchScope.RepositoryWide,
            cancellationToken,
            progress);

        using IDisposable presentation = Workspace.BeginLifecycleActivity(
            ProjectLifecycleActivity.ResettingVersion);
        try
        {
            await CloseProjectForOperationAsync(transition, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to close the project before resetting to the remote.");
            return new RemoteOpResult.Failed(GetErrorText(ex));
        }

        // A switch by another Git client after the prompt must not reset the wrong branch.
        CheckedOutBranchTip branchAfterClose;
        try
        {
            branchAfterClose = await service.GetCheckedOutBranchTipAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to read the checked-out branch before resetting to the remote.");
            return await ReopenAfterResetFailureAsync(
                transition,
                projectFile,
                GetErrorText(ex));
        }

        if (!string.Equals(
                branchAfterClose.RefName,
                rewritten.LocalRef,
                StringComparison.Ordinal)
            || !string.Equals(
                branchAfterClose.Commit,
                originalTip.Commit,
                StringComparison.OrdinalIgnoreCase))
        {
            PublishNotification(() =>
                _notifications.ShowWarning(
                    Strings.VersionControl,
                    Strings.VersionControl_RewrittenUpstreamBranchChanged));
            return await ReopenAfterResetFailureAsync(
                transition,
                projectFile,
                string.Empty);
        }

        bool outsideProjectClean;
        try
        {
            outsideProjectClean = await service.IsOutsideProjectCleanAsync(
                CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "Failed to check for uncommitted changes outside the project before resetting.");
            return await ReopenAfterResetFailureAsync(
                transition,
                projectFile,
                GetErrorText(ex));
        }

        if (!outsideProjectClean)
        {
            PublishNotification(() =>
                _notifications.ShowWarning(
                    Strings.VersionControl,
                    Strings.VersionControl_RewrittenUpstreamOutsideProjectChanges));
            return await ReopenAfterResetFailureAsync(
                transition,
                projectFile,
                string.Empty);
        }

        RemoteOpResult result;
        try
        {
            result = await service.ResetCheckedOutBranchAsync(
                rewritten.LocalRef,
                originalTip.Commit,
                rewritten.UpstreamCommit,
                CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to reset the project to the rewritten remote.");
            result = new RemoteOpResult.Failed(GetErrorText(ex));
        }

        try
        {
            await ReopenProjectAsync(transition, projectFile);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to reopen the project after resetting to the remote.");
            return new RemoteOpResult.Failed(
                result is RemoteOpResult.Success
                    ? GetErrorText(ex)
                    : string.Format(
                        Strings.VersionControl_RecoveryFailed,
                        VersionControlTabViewModel.GetRemoteResultMessage(result),
                        GetErrorText(ex)));
        }

        if (result is RemoteOpResult.Success)
        {
            PublishResetToRewrittenUpstreamSuccess(recoveryBranch);
        }

        return result;
    }

    private async Task<RemoteOpResult> ReopenAfterResetFailureAsync(
        ProjectService.ProjectTransitionScope transition,
        string projectFile,
        string message)
    {
        try
        {
            await ReopenProjectAsync(transition, projectFile);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to reopen the project after a reset precondition changed.");
            return new RemoteOpResult.Failed(
                string.IsNullOrEmpty(message)
                    ? GetErrorText(ex)
                    : string.Format(
                        Strings.VersionControl_RecoveryFailed,
                        message,
                        GetErrorText(ex)));
        }

        return new RemoteOpResult.Failed(message);
    }

    private async Task MarkRewriteHandledQuietlyAsync(
        RemoteOpResult.HistoryRewritten rewritten)
    {
        try
        {
            await GetTrackedBackend().MarkUpstreamRewriteHandledAsync(
                rewritten.UpstreamRef,
                rewritten.LocalRef,
                rewritten.UpstreamCommit,
                CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not clear the pending remote rewrite.");
        }
    }

    private async Task<string?> CreateRewriteRecoveryBranchAsync(
        IProjectVersionControlTransaction service,
        string commit,
        CancellationToken cancellationToken)
    {
        string timestamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        for (int attempt = 0; attempt < 20; attempt++)
        {
            string name = attempt == 0
                ? $"beutl/rewrite-{timestamp}"
                : $"beutl/rewrite-{timestamp}-{attempt}";
            if (!await service.CanCreateBranchAsync(name, cancellationToken))
            {
                continue;
            }

            await service.CreateBranchAsync(name, commit, cancellationToken);
            return name;
        }

        return null;
    }

    private void PublishResetToRewrittenUpstreamSuccess(string? recoveryBranch)
    {
        string message = recoveryBranch is null
            ? Strings.VersionControl_RewrittenUpstreamResetNoBackup
            : string.Format(
                CultureInfo.CurrentCulture,
                Strings.VersionControl_RewrittenUpstreamResetFormat,
                recoveryBranch);
        PublishNotification(() =>
            _notifications.Show(
                Strings.VersionControl,
                message,
                NotificationType.Success));
    }
}

using System.Globalization;
using Beutl.Editor.Components.VersionControlTab.ViewModels;
using Beutl.Editor.VersionControl;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Beutl.Services;

// Another copy combined the history and sent it to origin (#5537). Pull takes it over within the
// pull's own close/reopen cycle; a push that meets it does the same first and then pushes, so the
// old history never goes back.
internal partial class VersionControlCoordinator
{
    // Filled in when a push's take-over succeeds, so the push can report it after sending.
    private sealed class PushAdoption
    {
        public CombinedHistoryAdoption? Adopted { get; set; }
    }

    private static RemoteOpResult NotAdoptable(PullPreflightResult preflight) =>
        preflight.Result is RemoteOpResult.Success ? new RemoteOpResult.Diverged(string.Empty) : preflight.Result;

    // The tab that started the pull or push does not outlive the close, so from there on this reports
    // the outcome itself and returns a failure the tab shows nothing for.
    private async Task<RemoteOpResult> AdoptCombinedHistoryWithinTransactionAsync(
        IProjectVersionControlTransaction service,
        CombinedHistoryAdoption adoption,
        string projectFile,
        ProjectService.ProjectTransitionScope transition,
        IProgress<string>? progress,
        PushAdoption? pushAdoption,
        CancellationToken cancellationToken
    )
    {
        // The move runs uncancellable with the project closed, so the new tip's LFS objects come first.
        await service.PrefetchCommitLfsObjectsAsync(
            adoption.RemoteTip,
            LfsPrefetchScope.RepositoryWide,
            cancellationToken,
            progress
        );
        using IDisposable presentation = Workspace.BeginLifecycleActivity(ProjectLifecycleActivity.ApplyingPull);
        try
        {
            await CloseProjectForOperationAsync(transition, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to close the project before taking over the combined history.");
            return new RemoteOpResult.Failed(GetErrorText(ex));
        }

        RemoteOpResult result;
        try
        {
            result = await service.AdoptCombinedHistoryAsync(adoption, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to take over the combined history.");
            result = new RemoteOpResult.Failed(GetErrorText(ex));
        }

        try
        {
            await ReopenProjectAsync(transition, projectFile);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to reopen the project after taking over the combined history.");
            PublishRemoteFailureAfterReopen(
                result is RemoteOpResult.Success
                    ? new RemoteOpResult.Failed(GetErrorText(ex))
                    : new RemoteOpResult.Failed(
                        string.Format(
                            Strings.VersionControl_RecoveryFailed,
                            VersionControlTabViewModel.GetRemoteResultMessage(result),
                            GetErrorText(ex)
                        )
                    )
            );
            return new RemoteOpResult.Failed(string.Empty);
        }

        if (result is not RemoteOpResult.Success)
        {
            PublishRemoteFailureAfterReopen(result);
            return new RemoteOpResult.Failed(string.Empty);
        }

        if (pushAdoption is not null)
        {
            pushAdoption.Adopted = adoption;
        }
        else
        {
            PublishCombinedHistoryAdoptedNotice(adoption);
        }

        return result;
    }

    private void PublishCombinedHistoryAdoptedNotice(CombinedHistoryAdoption adoption)
    {
        string message =
            adoption.UnpushedSnapshots.Count == 0
                ? Strings.VersionControl_CombinedHistoryAdopted
                : string.Format(
                    CultureInfo.CurrentCulture,
                    Strings.VersionControl_CombinedHistoryAdoptedWithSnapshotsFormat,
                    adoption.UnpushedSnapshots.Count
                );
        PublishNotification(() => _notifications.ShowSuccess(Strings.VersionControl, message));
    }

    private void PublishRemoteFailureAfterReopen(RemoteOpResult result)
    {
        string message = VersionControlTabViewModel.GetRemoteResultMessage(result);
        if (string.IsNullOrWhiteSpace(message))
        {
            return;
        }

        _logger.LogWarning("A version-control operation failed after the project reopened: {Reason}", message);
        PublishNotification(() => _notifications.ShowError(Strings.VersionControl_ErrorTitle, message));
    }

    // A push that meets a history another copy combined takes it over through the pull's cycle,
    // confirmation included, and then pushes the snapshots this copy still has to send.
    private async Task<RemoteOpResult> RunPushCycleAsync(
        IProgress<string>? progress,
        CancellationToken cancellationToken
    )
    {
        (
            SharedMediaRepositoryService? sharedMediaService,
            string? projectName,
            string? projectRepositoryRoot,
            IReadOnlyList<SharedMediaPushFailure> sharedMediaFailures
        ) = await PublishSharedMediaAsync(progress, cancellationToken);
        RemoteOpResult result;
        try
        {
            result = await RunProjectPushCycleAsync(progress, cancellationToken);
        }
        finally
        {
            if (sharedMediaService is not null)
            {
                foreach (SharedMediaPushFailure failure in sharedMediaFailures)
                {
                    PublishSharedMediaPushFailure(sharedMediaService, failure, projectName, projectRepositoryRoot);
                }
            }
        }

        return result;
    }

    private async Task<(
        SharedMediaRepositoryService? Service,
        string? ProjectName,
        string? ProjectRepositoryRoot,
        IReadOnlyList<SharedMediaPushFailure> Failures
    )> PublishSharedMediaAsync(IProgress<string>? progress, CancellationToken cancellationToken)
    {
        if (
            _editorService.AppServices.GetService<SharedMediaRepositoryService>() is not { } service
            || TrackedProject is not { } project
        )
        {
            return (null, null, null, []);
        }

        try
        {
            string? projectRepositoryRoot = _state.OwnedService?.Repository?.RepoRoot;
            string projectName = Path.GetFileNameWithoutExtension(GetProjectFile(project));
            IReadOnlyList<SharedMediaFileGroup> groups = SharedMediaFiles.Collect(project);
            if (groups.Count == 0)
            {
                return (service, projectName, projectRepositoryRoot, []);
            }

            IReadOnlyList<SharedMediaPushFailure> failures = await service.PublishAsync(
                groups,
                projectRepositoryRoot,
                progress,
                cancellationToken,
                projectName
            );
            return (service, projectName, projectRepositoryRoot, failures);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The project is pushed whatever happens to its media.
            _logger.LogWarning(ex, "Could not push the shared media of the project before the project.");
            return (null, null, null, []);
        }
    }

    private void PublishSharedMediaPushFailure(
        SharedMediaRepositoryService service,
        SharedMediaPushFailure failure,
        string? projectName,
        string? projectRepositoryRoot
    )
    {
        string files = FormatSharedMediaFailureFiles(failure.Files);
        string message = string.Format(
            CultureInfo.CurrentCulture,
            Strings.SharedMediaFolder_PushFailed,
            failure.Name,
            files
        );
        if (!string.IsNullOrWhiteSpace(failure.Reason))
        {
            message = $"{message}\n{failure.Reason.Trim()}";
        }

        PublishNotification(() =>
            _notifications.ShowWarning(
                Strings.SharedMediaFolder,
                message,
                actions:
                [
                    new NotificationAction(Strings.SharedMediaFolder_Retry, () =>
                        _ = RetrySharedMediaPushAsync(service, failure, projectName, projectRepositoryRoot)
                    ),
                ]
            )
        );
    }

    private async Task RetrySharedMediaPushAsync(
        SharedMediaRepositoryService service,
        SharedMediaPushFailure failure,
        string? projectName,
        string? projectRepositoryRoot
    )
    {
        try
        {
            IReadOnlyList<SharedMediaPushFailure> failures = await service.PublishAsync(
                [new SharedMediaFileGroup(failure.Name, failure.Location, failure.Files)],
                projectRepositoryRoot,
                progress: null,
                CancellationToken.None,
                projectName
            );
            foreach (SharedMediaPushFailure result in failures)
            {
                PublishSharedMediaPushFailure(service, result, projectName, projectRepositoryRoot);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Retrying the shared media push failed.");
        }
    }

    private static string FormatSharedMediaFailureFiles(IReadOnlyList<string> files)
    {
        const int ShownFiles = 3;
        string listed = string.Join(", ", files.Take(ShownFiles).Select(file => Path.GetFileName(file)));
        if (files.Count > ShownFiles)
        {
            listed =
                $"{listed}, {string.Format(
                CultureInfo.CurrentCulture,
                Strings.SharedMediaFolder_MoreFiles,
                files.Count - ShownFiles)}";
        }

        return listed;
    }

    private async Task<RemoteOpResult> RunProjectPushCycleAsync(
        IProgress<string>? progress,
        CancellationToken cancellationToken
    )
    {
        RemoteOpResult result = await PushOnceAsync(progress, cancellationToken);
        if (result is not RemoteOpResult.Diverged)
        {
            return result;
        }

        var pushAdoption = new PushAdoption();
        RemoteOpResult adopted = await RunPullCycleAsync(progress, cancellationToken, pushAdoption);
        if (adopted is not RemoteOpResult.Success || pushAdoption.Adopted is not { } adoption)
        {
            // Not a combined history: the push's own Diverged says what happened.
            return adopted is RemoteOpResult.Diverged ? result : adopted;
        }

        // The close cancelled the caller's token: the tab that started the push is rebound or
        // disposed. The snapshots still have to go.
        using CancellationTokenSource pushCancellation = cancellationToken.IsCancellationRequested
            ? new CancellationTokenSource()
            : CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        try
        {
            result = await PushOnceAsync(progress, pushCancellation.Token);
        }
        catch (Exception ex) when (ex is ObjectDisposedException or VersionControlLifecycleUnavailableException)
        {
            _logger.LogInformation(
                ex,
                "The push after taking over the combined history stopped because the project changed."
            );
            return new RemoteOpResult.Failed(string.Empty);
        }
        catch (InvalidOperationException ex) when (ex is not VersionControlConflictedException)
        {
            result = new RemoteOpResult.Failed(ex.Message);
        }

        if (result is RemoteOpResult.Success)
        {
            PublishCombinedHistoryAdoptedNotice(adoption);
            return result;
        }

        // The history was switched here but the snapshots did not reach origin: one error, which says
        // both and how to send them.
        string reason = VersionControlTabViewModel.GetRemoteResultMessage(result);
        string message = string.IsNullOrWhiteSpace(reason)
            ? Strings.VersionControl_CombinedHistoryAdoptedPushFailed
            : $"{Strings.VersionControl_CombinedHistoryAdoptedPushFailed}\n{reason.Trim()}";
        _logger.LogWarning("Sending the snapshots after taking over the combined history failed: {Reason}", reason);
        PublishNotification(() => _notifications.ShowError(Strings.VersionControl_ErrorTitle, message));
        return new RemoteOpResult.Failed(string.Empty);
    }

    private async Task<RemoteOpResult> PushOnceAsync(IProgress<string>? progress, CancellationToken cancellationToken)
    {
        RemoteOpResult result;
        using (OperationLease operation = await BeginOperationAsync(cancellationToken))
        {
            result = await GetTrackedBackend().PushAsync(progress, operation.CancellationToken);
        }

        if (result is RemoteOpResult.Success { PushUrls: { Count: > 0 } pushUrls })
        {
            PushSucceeded?.Invoke(this, new PushSucceededEventArgs(pushUrls));
        }

        return result;
    }
}

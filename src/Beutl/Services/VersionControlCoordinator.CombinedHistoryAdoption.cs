using System.Globalization;
using Beutl.Editor.Components.VersionControlTab.ViewModels;
using Beutl.Editor.VersionControl;
using Microsoft.Extensions.Logging;

namespace Beutl.Services;

// Another copy combined the history and sent it to origin (#5537). Pull takes it over within the
// pull's own close/reopen cycle; a push that meets it does the same first and then pushes, so the
// old history never goes back.
internal partial class VersionControlCoordinator
{
    private static RemoteOpResult NotAdoptable(PullPreflightResult preflight)
        => preflight.Result is RemoteOpResult.Success ? new RemoteOpResult.Diverged(string.Empty) : preflight.Result;

    // The tab that started the pull or push does not outlive the close, so from there on this reports
    // the outcome itself and returns a failure the tab shows nothing for.
    private async Task<RemoteOpResult> AdoptCombinedHistoryWithinTransactionAsync(
        IProjectVersionControlTransaction service,
        CombinedHistoryAdoption adoption,
        string projectFile,
        ProjectService.ProjectTransitionScope transition,
        IProgress<string>? progress,
        CancellationToken cancellationToken)
    {
        // The move runs uncancellable with the project closed, so the new tip's LFS objects come first.
        await service.PrefetchCommitLfsObjectsAsync(
            adoption.RemoteTip,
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
                    : new RemoteOpResult.Failed(string.Format(
                        Strings.VersionControl_RecoveryFailed,
                        VersionControlTabViewModel.GetRemoteResultMessage(result),
                        GetErrorText(ex))));
            return new RemoteOpResult.Failed(string.Empty);
        }

        if (result is not RemoteOpResult.Success)
        {
            PublishRemoteFailureAfterReopen(result);
            return new RemoteOpResult.Failed(string.Empty);
        }

        string message = adoption.UnpushedSnapshots.Count == 0
            ? Strings.VersionControl_CombinedHistoryAdopted
            : string.Format(
                CultureInfo.CurrentCulture,
                Strings.VersionControl_CombinedHistoryAdoptedWithSnapshotsFormat,
                adoption.UnpushedSnapshots.Count);
        PublishNotification(() => _notifications.ShowSuccess(Strings.VersionControl, message));
        return result;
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
        CancellationToken cancellationToken)
    {
        RemoteOpResult result = await PushOnceAsync(progress, cancellationToken);
        if (result is not RemoteOpResult.Diverged)
        {
            return result;
        }

        RemoteOpResult adopted = await RunPullCycleAsync(progress, cancellationToken, adoptOnly: true);
        if (adopted is not RemoteOpResult.Success)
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
            _logger.LogInformation(ex, "The push after taking over the combined history stopped because the project changed.");
            return new RemoteOpResult.Failed(string.Empty);
        }
        catch (InvalidOperationException ex) when (ex is not VersionControlConflictedException)
        {
            result = new RemoteOpResult.Failed(ex.Message);
        }

        if (result is RemoteOpResult.Success)
        {
            return result;
        }

        PublishRemoteFailureAfterReopen(result);
        return new RemoteOpResult.Failed(string.Empty);
    }

    private async Task<RemoteOpResult> PushOnceAsync(
        IProgress<string>? progress,
        CancellationToken cancellationToken)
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

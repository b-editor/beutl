using Beutl.Editor.VersionControl;
using Beutl.Services;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;

namespace Beutl.Editor.Components.VersionControlTab.ViewModels;

internal partial class VersionControlTabViewModel
{
    private void InitializeCompactHistoryCommand(IObservable<bool> canMutate)
    {
        // Rewriting history only makes sense on a clean worktree, and the rewrite closes and reopens
        // the project, so the tab must not be in the middle of a conflict or a detached HEAD.
        CompactHistoryCommand = new AsyncReactiveCommand(
                canMutate.CombineLatest(
                    IsLfsAvailable,
                    HasRemote,
                    HasWorkingChanges,
                    static (canRun, lfsAvailable, hasRemote, hasChanges) =>
                        canRun && lfsAvailable && hasRemote && !hasChanges))
            .WithSubscribe(CompactHistoryAsync)
            .DisposeWith(_disposables);
    }

    public Task PruneLfsFilesAsync()
    {
        return RunLfsMaintenanceAsync(
            Strings.VersionControl_DeletingUnusedLfsFiles,
            "Deleting unused LFS files failed.",
            static (coordinator, progress, cancellationToken) =>
                coordinator.PruneLfsFilesAsync(progress, cancellationToken),
            result =>
            {
                StatusMessage.Value = result.DeletedObjectCount switch
                {
                    null => Strings.VersionControl_UnusedLfsFilesDeleted,
                    0 => Strings.VersionControl_NoUnusedLfsFiles,
                    int count => string.Format(
                        CultureInfo.CurrentCulture,
                        Strings.VersionControl_UnusedLfsFilesDeletedFormat,
                        count),
                };
                Notifications.Show(
                    Strings.VersionControl,
                    StatusMessage.Value,
                    NotificationType.Success);
                return Task.CompletedTask;
            });
    }

    public Task CompactHistoryAsync()
    {
        return RunLfsMaintenanceAsync<bool>(
            Strings.VersionControl_PurgingLfsHistory,
            "Deleting unused LFS files from the remote failed.",
            async (coordinator, progress, cancellationToken) =>
                await coordinator.CompactHistoryAsync(
                    progress,
                    cancellationToken));
    }

    // Runs a maintenance action that only reports through the in-tab banner and the notification
    // service. Both LFS actions need the same context capture, progress callback and error handling.
    private async Task RunLfsMaintenanceAsync<T>(
        string initialMessage,
        string logMessage,
        Func<IProjectVersionControlCoordinator, IProgress<string>, CancellationToken, Task<T?>> operation,
        Func<T, Task>? onSuccess = null)
    {
        if (!TryCaptureServiceContext(
                out IProjectVersionControlCoordinator? coordinator,
                out IProjectVersionControlService? service,
                out int revision,
                out CancellationToken cancellationToken))
        {
            return;
        }

        var progress = new CallbackProgress<string>(message => _postToUi(() =>
        {
            if (IsCurrentService(service, revision, cancellationToken))
            {
                StatusMessage.Value = message;
                LfsMaintenanceMessage.Value = message;
            }
        }));

        IsLfsMaintenanceRunning.Value = true;
        LfsMaintenanceMessage.Value = initialMessage;
        try
        {
            T? result = await operation(coordinator, progress, cancellationToken);
            if (result is not null
                && onSuccess is not null
                && IsCurrentService(service, revision, cancellationToken))
            {
                await onSuccess(result);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (ObjectDisposedException) when (!IsCurrentService(service, revision, cancellationToken))
        {
        }
        catch (Exception ex)
        {
            if (!IsCurrentService(service, revision, cancellationToken))
            {
                return;
            }

            _logger.LogError(ex, logMessage);
            Notifications.ShowError(Strings.VersionControl_ErrorTitle, ex.Message);
        }
        finally
        {
            if (!_disposed)
            {
                IsLfsMaintenanceRunning.Value = false;
            }
        }
    }
}

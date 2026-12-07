using Beutl.Editor.VersionControl;
using Beutl.Services;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;

namespace Beutl.Editor.Components.VersionControlTab.ViewModels;

internal partial class VersionControlTabViewModel
{
    private void InitializeDeleteUnusedLfsFilesFromRemoteCommand(IObservable<bool> canMutate)
    {
        // Rewriting history only makes sense on a clean worktree, and the rewrite closes and reopens
        // the project, so the tab must not be in the middle of a conflict or a detached HEAD.
        DeleteUnusedLfsFilesFromRemoteCommand = new AsyncReactiveCommand(
                canMutate.CombineLatest(
                    IsLfsAvailable,
                    HasRemote,
                    HasWorkingChanges,
                    static (canRun, lfsAvailable, hasRemote, hasChanges) =>
                        canRun && lfsAvailable && hasRemote && !hasChanges))
            .WithSubscribe(PurgeUnusedLfsFilesFromRemoteAsync)
            .DisposeWith(_disposables);
    }

    public async Task PruneLfsFilesAsync()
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
        LfsMaintenanceMessage.Value = Strings.VersionControl_DeletingUnusedLfsFiles;
        try
        {
            LfsPruneResult? result = await coordinator.PruneLfsFilesAsync(
                progress,
                cancellationToken);
            if (!IsCurrentService(service, revision, cancellationToken) || result is null)
            {
                return;
            }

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

            _logger.LogError(ex, "Deleting unused LFS files failed.");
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

    public async Task PurgeUnusedLfsFilesFromRemoteAsync()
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
        LfsMaintenanceMessage.Value = Strings.VersionControl_PurgingLfsHistory;
        try
        {
            await coordinator.PurgeUnusedLfsFilesFromRemoteAsync(
                progress,
                cancellationToken);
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

            _logger.LogError(ex, "Deleting unused LFS files from the remote failed.");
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

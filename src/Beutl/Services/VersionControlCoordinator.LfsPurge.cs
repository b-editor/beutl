using Beutl.Editor.VersionControl;
using Beutl.Language;
using Beutl.Services;
using Microsoft.Extensions.Logging;

namespace Beutl.Services;

internal partial class VersionControlCoordinator
{
    private Task<bool> RunHistoryCompactionCycleAsync(
        IProgress<string>? progress,
        CancellationToken cancellationToken)
    {
        return RunProjectTransitionCycleAsync(
            transition =>
            {
                Project project = GetOpenProject();
                string projectFile = GetProjectFile(project);
                IProjectVersionControlBackend service = GetTrackedBackend();
                return CompactHistoryWithinTransitionAsync(
                    service,
                    project,
                    projectFile,
                    transition,
                    progress,
                    cancellationToken);
            },
            cancellationToken);
    }

    private async Task<bool> CompactHistoryWithinTransitionAsync(
        IProjectVersionControlBackend service,
        Project project,
        string projectFile,
        ProjectService.ProjectTransitionScope transition,
        IProgress<string>? progress,
        CancellationToken cancellationToken)
    {
        try
        {
            if (!EnsureNoOtherProjectInWorktree())
            {
                return false;
            }

            WorkspaceStatus status = await service.GetStatusAsync(cancellationToken);
            if (!EnsureRepositoryIsNotConflicted(status))
            {
                return false;
            }

            if (!status.IsClean)
            {
                PublishNotification(() =>
                    _notifications.ShowWarning(
                        Strings.VersionControl,
                        Strings.VersionControl_LfsPurgeNeedsCleanWorktree));
                return false;
            }

            progress?.Report(Strings.VersionControl_CheckingUnusedLfsFiles);
            PublishNotification(() =>
                _notifications.Show(
                    Strings.VersionControl,
                    Strings.VersionControl_CheckingUnusedLfsFiles));
            LfsPurgePreview preview = await service.PreviewUnusedLfsFilesAsync(
                progress,
                cancellationToken);
            if (preview.Paths.Count == 0)
            {
                PublishNotification(() =>
                    _notifications.Show(
                        Strings.VersionControl,
                        Strings.VersionControl_NoUnusedLfsFilesForRemote));
                return true;
            }

            if (!await ConfirmLfsPurgeAsync(preview, cancellationToken))
            {
                return false;
            }

            await Workspace.WaitForEditSessionsAsync();
            using IDisposable editorSuspension =
                SuspendEditorsBehindActivity(ProjectLifecycleActivity.PurgingLfsHistory);
            if (!await TrySaveOpenProjectAsync(project, CancellationToken.None))
            {
                PublishNotification(() =>
                    _notifications.ShowError(
                        Strings.VersionControl,
                        MessageStrings.OperationFailed));
                return false;
            }

            status = await service.GetStatusAsync(CancellationToken.None);
            if (!status.IsClean)
            {
                PublishNotification(() =>
                    _notifications.ShowWarning(
                        Strings.VersionControl,
                        Strings.VersionControl_LfsPurgeNeedsCleanWorktree));
                return false;
            }

            bool projectClosed = false;
            try
            {
                await CloseProjectForOperationAsync(transition, CancellationToken.None);
                projectClosed = true;
                LfsPurgeResult result = await service.PurgeUnusedLfsFilesAsync(
                    preview,
                    progress,
                    CancellationToken.None);
                await ReopenProjectAsync(transition, projectFile);
                projectClosed = false;
                PublishHistoryCompactionSuccess(result);
                return true;
            }
            catch (Exception ex)
            {
                Exception? recoveryFailure = null;
                if (projectClosed)
                {
                    try
                    {
                        await ReopenProjectAsync(transition, projectFile);
                    }
                    catch (Exception reopenFailure)
                    {
                        recoveryFailure = reopenFailure;
                    }
                }

                if (recoveryFailure is not null)
                {
                    _logger.LogError(
                        new AggregateException(
                            "The LFS history purge failed and the project could not be reopened.",
                            ex,
                            recoveryFailure),
                        "The LFS history purge failed and the project could not be reopened.");
                    PublishNotification(() =>
                        _notifications.ShowError(
                            Strings.VersionControl_ErrorTitle,
                            string.Format(
                                Strings.VersionControl_RecoveryFailed,
                                GetErrorText(ex),
                                GetErrorText(recoveryFailure))));
                }
                else
                {
                    _logger.LogError(ex, "The LFS history purge failed.");
                    PublishNotification(() =>
                        _notifications.ShowError(
                            Strings.VersionControl_ErrorTitle,
                            GetErrorText(ex)));
                }

                return false;
            }
        }
        finally
        {
            FinishInternalTransition();
        }
    }

    private void PublishHistoryCompactionSuccess(LfsPurgeResult result)
    {
        string message = result switch
        {
            { LocalCleanupFailed: true } => string.Format(
                CultureInfo.CurrentCulture,
                Strings.VersionControl_LfsPurgeSucceededLocalCleanupFailedFormat,
                result.RemovedPathCount,
                result.PushedRefCount),
            { PrunedObjectCount: int pruned } => string.Format(
                CultureInfo.CurrentCulture,
                Strings.VersionControl_LfsPurgeSucceededFormat,
                result.RemovedPathCount,
                result.PushedRefCount,
                pruned),
            _ => string.Format(
                CultureInfo.CurrentCulture,
                Strings.VersionControl_LfsPurgeSucceededUnknownFormat,
                result.RemovedPathCount,
                result.PushedRefCount),
        };
        message += $"\n\n{Strings.VersionControl_LfsPurgeHostRetentionNotice}";
        PublishNotification(() =>
            _notifications.Show(
                Strings.VersionControl,
                message,
                NotificationType.Success));
    }
}

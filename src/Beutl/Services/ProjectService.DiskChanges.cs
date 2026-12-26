using Avalonia.Threading;
using Beutl.Language;
using Beutl.Serialization;
using Beutl.ViewModels;
using Microsoft.Extensions.Logging;

namespace Beutl.Services;

public sealed partial class ProjectService
{
    // Project saves also run on worker threads. Only the UI thread owns sessions and notifications.
    private void ReportProjectChange(ProjectSession session, string? fingerprint)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => ReportProjectChange(session, fingerprint));
            return;
        }

        if (
            Sessions.ActiveSession.Value != session
            || session.FileChangeNotice is not null
            || session.FilePath is not { } path
            || _editorService is null
        )
            return;

        var notice = new CancellationTokenSource();
        session.FileChangeNotice = notice;
        List<NotificationAction> actions = [];
        if (fingerprint is not null)
            actions.Add(new(Strings.ReadAgainFromDisk, () => _ = RespondAsync(reload: true)));
        actions.Add(new(Strings.OverwriteOnDisk, () => _ = RespondAsync(reload: false)));
        _notifications.Show(
            new Notification(
                Strings.ChangedOnDisk,
                string.Format(Strings.SceneChangedOnDiskFormat, Path.GetFileName(path)),
                NotificationType.Warning,
                Expiration: Timeout.InfiniteTimeSpan,
                OnClose: Clear,
                Actions: actions,
                OnShowFailed: Clear
            )
            {
                CancellationToken = notice.Token,
            }
        );

        void Clear()
        {
            if (session.FileChangeNotice == notice)
                session.FileChangeNotice = null;
        }

        async Task RespondAsync(bool reload)
        {
            Clear();
            if (Sessions.ActiveSession.Value != session)
                return;

            try
            {
                EditorWorkspace workspace = _editorService.WorkspaceFor(session);
                if (reload)
                {
                    await ReloadChangedProjectAsync(session, workspace, path);
                    return;
                }

                using var write = await workspace.BeginProjectFileWriteAsync(CancellationToken.None);
                if (
                    session.FilePath == path
                    && Sessions.ActiveSession.Value == session
                    && session.Project.FileGuard?.Overwrite(session.Project, fingerprint) == true
                )
                {
                    foreach (
                        EditViewModel editor in workspace
                            .TabItems.Select(item => item.Context.Value)
                            .OfType<EditViewModel>()
                    )
                        editor.CheckFilesOnDisk();
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not resolve an external change to {ProjectFile}.", path);
                _notifications.ShowError(Strings.ChangedOnDisk, MessageStrings.OperationFailed);
            }
        }
    }

    private async Task ReloadChangedProjectAsync(ProjectSession session, EditorWorkspace workspace, string path)
    {
        await using var transition = await BeginCloseTransitionAsync(
            [session],
            this,
            CancellationToken.None,
            cancelPendingOpens: false,
            scopedProject: session.Project
        );
        if (Sessions.ActiveSession.Value != session || session.FilePath != path)
            return;

        using var suspension = workspace.SuspendEditors();
        if (workspace.HasUnsavedChanges || workspace.HasActiveOutputOperations)
        {
            _notifications.ShowWarning(Strings.ChangedOnDisk, Strings.SaveBeforeProjectReload);
            return;
        }

        // Read the replacement before closing so a broken, truncated, or deleted file leaves the
        // current tabs intact, and reuse that graph instead of reading disk a second time.
        Uri uri = session.Project.Uri!;
        string? fingerprint = ProjectFileGuard.Fingerprint(uri.LocalPath);
        DateTime readSince = DateTime.UtcNow;
        Project reloaded;
        using (OpenSharedMediaFoldersScope())
            reloaded = CoreSerializer.RestoreFromUri<Project>(uri);
        await transition.CloseSessionAsync(session, ProjectCloseIntent.DiscardChanges);
        ProjectSession target = LoadSession(reloaded, readSince, fingerprint);
        transition.Context.TargetSession = target;
        await ActivateSessionCoreAsync(target, freshlyLoaded: true);
    }
}

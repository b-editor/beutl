using System.Diagnostics.CodeAnalysis;
using Beutl.Configuration;
using Beutl.Editor;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.VersionControl;
using Beutl.JsonConverters;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;

namespace Beutl.ViewModels;

public partial class MenuBarViewModel
{
    [MemberNotNull(
        nameof(CloseFile),
        nameof(CloseProject),
        nameof(RenameProject),
        nameof(Save),
        nameof(SaveAll),
        nameof(EnableVersionControl),
        nameof(CommitVersion),
        nameof(OrganizeProjectAssets),
        nameof(ExportProject),
        nameof(SaveAsProjectTemplate)
    )]
    private void InitializeFilesCommands()
    {
        CloseFile = new ReactiveCommandSlim(Follow(_shownTab.Select(i => i != null))).WithSubscribe(() =>
            OnCloseFileCore(null)
        );

        CloseFileCore = new ReactiveCommandSlim<EditorTabItem>().WithSubscribe(OnCloseFileCore);

        CloseProject = new AsyncReactiveCommand(IsProjectOpened).WithSubscribe(CloseProjectCore);

        RenameProject = new AsyncReactiveCommand(IsProjectOpened);

        Save = new AsyncReactiveCommand(IsProjectOpened).WithSubscribe(OnSave);

        SaveAll = new AsyncReactiveCommand(IsProjectOpened).WithSubscribe(OnSaveAll);

        IObservable<bool> canEnableVersionControl = Follow(
            IsProjectOpened.CombineLatest(
                _versionControlSession.IsGitAvailable,
                _versionControlSession.IsTracked,
                static (isOpened, isGitAvailable, isTracked) => isOpened && isGitAvailable && !isTracked
            )
        );
        EnableVersionControl = new AsyncReactiveCommand(canEnableVersionControl);
        IObservable<bool> canCommitVersion = Follow(
            IsProjectOpened.CombineLatest(
                _versionControlSession.IsGitAvailable,
                _versionControlSession.IsTracked,
                static (isOpened, isGitAvailable, isTracked) => isOpened && isGitAvailable && isTracked
            )
        );
        CommitVersion = new AsyncReactiveCommand(canCommitVersion);

        ExportProject = new AsyncReactiveCommand(IsProjectOpened);
        SaveAsProjectTemplate = new AsyncReactiveCommand(IsProjectOpened);
        OrganizeProjectAssets = new ReactiveCommandSlim(IsProjectOpened).WithSubscribe(() =>
            _editorService.ProjectAssets?.OpenInFileTab(_shownTab.Value?.Context.Value as EditViewModel, _show)
        );

        ViewConfig viewConfig = _editorService.AppServices.GetRequiredService<GlobalConfiguration>().ViewConfig;
        // In the order of the settings, newest first.
        _subscriptions.Add(
            viewConfig.RecentFiles.ForEachItem(
                (index, item) => RecentFileItems.Insert(index, item),
                (index, _) => RecentFileItems.RemoveAt(index),
                RecentFileItems.Clear
            )
        );

        _subscriptions.Add(
            viewConfig.RecentProjects.ForEachItem(
                (index, item) => RecentProjectItems.Insert(index, item),
                (index, _) => RecentProjectItems.RemoveAt(index),
                RecentProjectItems.Clear
            )
        );

        OpenRecentFile.Subscribe(async file =>
        {
            try
            {
                await OpenRecentFileCoreAsync(file);
            }
            catch (Exception ex)
            {
                await ex.Handle(Notifications);
            }
        });

        OpenRecentProject.Subscribe(async file =>
        {
            await _projectService.OpenProject(file);
        });
    }

    public ReactiveCommandSlim<EditorTabItem> CloseFileCore { get; set; }

    public AsyncReactiveCommand CreateNewProject { get; } = new();

    public AsyncReactiveCommand OpenProject { get; } = new();

    public AsyncReactiveCommand OpenFile { get; } = new();

    public AsyncReactiveCommand CloneRepository { get; } = new();

    public ReactiveCommandSlim CloseFile { get; private set; }

    public AsyncReactiveCommand CloseProject { get; private set; }

    public AsyncReactiveCommand RenameProject { get; private set; }

    public AsyncReactiveCommand Save { get; private set; }

    public AsyncReactiveCommand SaveAll { get; private set; }

    public AsyncReactiveCommand EnableVersionControl { get; private set; }

    public AsyncReactiveCommand CommitVersion { get; private set; }

    public ReactiveCommandSlim<string> OpenRecentFile { get; } = new();

    public AsyncReactiveCommand<string> OpenRecentProject { get; } = new();

    public CoreList<string> RecentFileItems { get; } = [];

    public CoreList<string> RecentProjectItems { get; } = [];

    public ReactiveCommandSlim NewWindow { get; } = new();

    public ReactiveCommandSlim CloseWindow { get; } = new();

    public ReactiveCommandSlim Exit { get; } = new();

    public AsyncReactiveCommand ExportProject { get; private set; } = null!;

    // Exports the project into the project templates, for the new project dialog to list.
    public AsyncReactiveCommand SaveAsProjectTemplate { get; private set; } = null!;

    public ReactiveCommandSlim OrganizeProjectAssets { get; private set; } = null!;

    public AsyncReactiveCommand ImportProject { get; } = new();

    private async Task CloseProjectCore()
    {
        try
        {
            await _projectService.CloseProjectAsync();
        }
        catch (ProjectCloseAbortedException) { }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to close the project.");
            Notifications.ShowError(string.Empty, MessageStrings.OperationFailed);
        }
    }

    private async Task OnSaveAll()
    {
        using Activity? activity = Telemetry.StartActivity("SaveAll");
        int itemsCount = 0;
        bool allRequestedSavesSucceeded = true;
        var savedSceneEditors = new List<EditViewModel>();

        try
        {
            using IProjectFileWriteLease fileWrite = await _beginProjectFileWrite(CancellationToken.None);
            // Waiting for the lease can span a whole version-control transition, which closes the
            // project and reopens a new instance, so nothing may be captured before the wait. From here on the
            // save stays with the project whose files the lease reserves, even if another one becomes active.
            EditorWorkspace workspace = EditorWorkspace.OwnerOf(fileWrite) ?? _editorService.ActiveWorkspace.Value;
            Project? project = workspace.Project.Value;
            // Taken before the first await: a switch while the scenes are written must not hand this save, which
            // holds only this project's lease, the tabs of the project that became active.
            EditorTabItem[] tabs = workspace.TabItems;
            if (project != null)
            {
                if (project.FileGuard?.Check() == false)
                    return;

                // Every scene of the project is written, so that leaves the UI thread, as a lifecycle save does. The
                // list of them does not: it changes on this thread, and the project file must end up holding the last.
                ProjectItem[] items = [.. project.Items];
                using (workspace.SuspendEditors())
                {
                    await Task.Run(() =>
                    {
                        foreach (ProjectItem item in items)
                        {
                            // A scene whose files another writer changed keeps them. Only an editor holds edits to write
                            // over them, and its own save below asks first.
                            if (item is Scene scene && SceneDiskChanges.HasChanged(scene))
                                continue;

                            CoreSerializer.StoreToUri(item, item.Uri!);
                        }

                        DuplicateIds.Report(project, "save");
                    });
                }

                CoreSerializer.StoreToUri(project, project.Uri!, CoreSerializationMode.Write);
            }

            itemsCount++;

            // Each SaveAsync can yield to the dispatcher, so the tabs are the ones captured with the lease. A tab that
            // closes meanwhile has no context left, and a scene editor of another project is not saved through this
            // project's reservation.
            foreach (EditorTabItem item in tabs)
            {
                if (
                    item.Context.Value is EditViewModel { Workspace: var editorWorkspace }
                    && !ReferenceEquals(editorWorkspace, workspace)
                )
                {
                    continue;
                }

                if (item.Context.Value is ISavableEditorContext editor)
                {
                    if (await EditorService.SaveEditorInReservedWorkspaceAsync(editor))
                    {
                        itemsCount++;
                        if (editor is EditViewModel sceneEditor)
                            savedSceneEditors.Add(sceneEditor);
                    }
                    else
                    {
                        allRequestedSavesSucceeded = false;
                        LogFailedSave(item);
                        Notifications.ShowError(MessageStrings.UnableToSaveFile, item.FileName.Value);
                    }
                }
            }

            Notifications.ShowSuccess(string.Empty, string.Format(MessageStrings.ItemsSaved, itemsCount.ToString()));

            if (tabs.All(v => v.Context.Value is ISupportAutoSaveEditorContext))
            {
                Notifications.ShowInformation(string.Empty, MessageStrings.FilesAutoSaved);
            }

            if (allRequestedSavesSucceeded)
            {
                await _versionControlSession.NotifySavedAsync(fileWrite);
                foreach (EditViewModel editor in savedSceneEditors)
                    editor.ScheduleMediaFingerprints(finishSaveSnapshot: true);
            }
        }
        catch (Exception ex)
        {
            activity?.SetStatus(ActivityStatusCode.Error);
            _logger.LogError(ex, "Failed to save files");
            Notifications.ShowError(string.Empty, MessageStrings.OperationFailed);
        }
        finally
        {
            activity?.SetTag("itemsCount", itemsCount);
        }
    }

    private async Task OnSave()
    {
        using Activity? activity = Telemetry.StartActivity("Save");
        if (_shownTab.Value == null)
        {
            return;
        }

        EditorTabItem? item = null;
        try
        {
            using IProjectFileWriteLease fileWrite = await _beginProjectFileWrite(CancellationToken.None);
            // The tab captured before the wait may have been disposed by a version-control
            // transition, so the save targets whichever tab the window shows once the lease is held.
            item = _shownTab.Value;
            EditorWorkspace? workspace = EditorWorkspace.OwnerOf(fileWrite);
            if (item == null || workspace is not null && !workspace.TabItems.Contains(item))
            {
                return;
            }

            EditViewModel? savedSceneEditor = item.Context.Value as EditViewModel;
            bool result =
                item.Context.Value is ISavableEditorContext editor
                && await EditorService.SaveEditorInReservedWorkspaceAsync(editor);
            if (result)
            {
                Notifications.ShowSuccess(string.Empty, string.Format(MessageStrings.ItemSaved, item.FileName.Value));

                if (item.Context.Value is ISupportAutoSaveEditorContext)
                {
                    Notifications.ShowInformation(string.Empty, MessageStrings.FilesAutoSaved);
                }

                await _versionControlSession.NotifySavedAsync(fileWrite);
                savedSceneEditor?.ScheduleMediaFingerprints(finishSaveSnapshot: true);
            }
            else
            {
                LogFailedSave(item);
                Notifications.ShowInformation(string.Empty, MessageStrings.OperationFailed);
            }
        }
        catch (Exception ex)
        {
            activity?.SetStatus(ActivityStatusCode.Error);
            _logger.LogError(ex, "Failed to save file: {FileName}", item?.FileName.Value);
            Notifications.ShowError(string.Empty, MessageStrings.OperationFailed);
        }
    }

    private void LogFailedSave(EditorTabItem item)
    {
        // Extension is typed non-nullable but is a projection of Context, which tab teardown nulls.
        Type? type = item.Extension.Value?.GetType();
        _logger.LogError(
            "{Extension} failed to save file: {FileName}",
            type?.FullName ?? type?.Name ?? "(unknown)",
            item.FileName.Value
        );
    }

    // The recent files hold the projects that were opened too, as ProjectService adds a project to both lists. A project
    // is not a ProjectItem, so reading it as one fails; it opens as it does from the recent projects.
    internal async Task OpenRecentFileCoreAsync(string file)
    {
        // Not through OpenRecentProject: as an async command it skips a call while an earlier open is running.
        if (IsProjectFile(file))
            await _projectService.OpenProject(file);
        else
            OpenFileCore(file);
    }

    private static bool IsProjectFile(string file) =>
        string.Equals(
            Path.GetExtension(file),
            $".{EditorConstants.ProjectFileExtension}",
            StringComparison.OrdinalIgnoreCase
        );

    internal void OpenFileCore(string file)
    {
        // A worktree mutation, such as a branch switch or a project being deleted from disk, may be
        // replacing or removing this file. Reading it then could catch it half-gone, and a tab opened
        // on it, or the open project it would join, would keep a file that is about to disappear, so
        // mutations are held off until the file is open.
        using IDisposable? open = _editorService.TryBeginEditorFileOpen();
        if (open is null)
        {
            Notifications.ShowWarning(Strings.File, MessageStrings.ProjectFilesBeingChanged);
            return;
        }

        try
        {
            Project? project = _projectService.CurrentProject.Value;

            var uri = UriHelper.CreateFromPath(file);
            ProjectItem? projItem = null;
            if (project != null)
                projItem = project.Items.FirstOrDefault(i =>
                    i.Uri is { IsFile: true } current
                    && FilePathComparison.AreSameCanonicalPath(current.LocalPath, uri.LocalPath)
                );

            if (projItem == null)
            {
                if (FindInBackgroundProject(uri.LocalPath) is { } aside)
                {
                    _ = ShowInItsProjectAsync(aside);
                    return;
                }

                // One that another window has is shown there. Here it would be a second model of the file.
                LoadedProjects ledger = _projectService.Sessions.Ledger;
                if (ledger.TryRequestItemElsewhere(uri.LocalPath, _projectService.Sessions))
                    return;

                if (ledger.IsReplacedByOthers(uri.LocalPath, _projectService.Sessions))
                {
                    Notifications.ShowWarning(Strings.File, MessageStrings.ProjectFilesBeingChanged);
                    return;
                }

                projItem = CoreSerializer.RestoreFromUri<ProjectItem>(uri);
            }

            if (project != null)
            {
                ProjectPersistence.AddItemAndPersist(project, projItem);
            }

            _show(projItem);
        }
        catch (Exception ex)
        {
            _ = ex.Handle(Notifications);
        }
    }

    private ProjectItem? FindInBackgroundProject(string path)
    {
        ProjectSession? active = _projectService.Sessions.ActiveSession.Value;
        return _projectService
            .Sessions.Sessions.Where(session => !ReferenceEquals(session, active))
            .SelectMany(session => session.Project.Items)
            .FirstOrDefault(item =>
                item.Uri is { IsFile: true } uri && FilePathComparison.AreSameCanonicalPath(uri.LocalPath, path)
            );
    }

    // Shown in its own project: added to the active one, it would be a second model of the file.
    private async Task ShowInItsProjectAsync(ProjectItem item)
    {
        try
        {
            if (await _editorService.ShowTabItemAsync(item))
                _show(item);
        }
        catch (Exception ex)
        {
            await ex.Handle(Notifications);
        }
    }

    private async void OnCloseFileCore(EditorTabItem? item)
    {
        try
        {
            if (IsProjectOpened.Value)
            {
                RemoveFromProject.Execute(item);
            }
            else
            {
                EditorTabItem? tabItem = item ?? _shownTab.Value;
                if (tabItem != null)
                {
                    await _editorService.CloseTabItem(tabItem);
                }
            }
        }
        catch (Exception ex)
        {
            await ex.Handle(Notifications);
        }
    }
}

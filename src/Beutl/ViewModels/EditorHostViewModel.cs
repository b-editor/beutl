using System.Collections.Specialized;
using System.Runtime.CompilerServices;
using Avalonia.Threading;
using Beutl.Logging;
using Beutl.Services;
using Beutl.Views;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;

namespace Beutl.ViewModels;

public class EditorHostViewModel
{
    private readonly ILogger _logger = Log.CreateLogger<EditorHostViewModel>();
    private readonly ProjectService _projectService;
    private readonly EditorService _editorService;
    private readonly object _operationGate = new();
    private readonly ConditionalWeakTable<Project, ClosedProjectSelection> _closedSelections = new();
    private Task _operationTail = Task.CompletedTask;
    private Project? _subscribedProject;
    private long _subscriptionGeneration;

    public EditorHostViewModel(ProjectService projectService, EditorService editorService)
    {
        _projectService = projectService;
        _editorService = editorService;
        _projectService.Closing += OnProjectClosingAsync;
        _projectService.Opened += OnProjectOpenedAsync;
        LifecycleProgress = _editorService
            .LifecycleActivity.Select(CreateLifecycleProgress)
            .ToReadOnlyReactivePropertySlim();
        ConfirmCloseWithoutSavingAsync = (project, cancellationToken) =>
            new VersionControlConfirmationPresenter(
                Dispatcher.UIThread,
                _editorService.AppServices.GetRequiredService<INotificationService>(),
                _editorService
            ).ShowConfirmationAsync(
                MessageStrings.CloseWithoutSaving_Title,
                $"{MessageStrings.CloseWithoutSaving_Content}\n\n{project}",
                cancellationToken
            );
    }

    // Asks, naming the project, whether a close goes on without the changes that could not be saved.
    internal Func<string, CancellationToken, Task<bool>> ConfirmCloseWithoutSavingAsync { get; set; }

    /// <summary>
    /// The progress shown in place of the editor area while slow project work runs, or
    /// <see langword="null"/> while the editor area is available.
    /// </summary>
    internal IReadOnlyReactiveProperty<ProjectLifecycleProgress?> LifecycleProgress { get; }

    private static ProjectLifecycleProgress? CreateLifecycleProgress(ProjectLifecycleActivity activity)
    {
        return activity switch
        {
            ProjectLifecycleActivity.CreatingProject => new ProjectLifecycleProgress(
                MessageStrings.CreatingProject,
                MessageStrings.CreatingProjectWithVersionControlMessage
            ),
            ProjectLifecycleActivity.OpeningProject => new ProjectLifecycleProgress(
                MessageStrings.OpeningProject,
                MessageStrings.PleaseWaitAMoment
            ),
            ProjectLifecycleActivity.ClosingProject => new ProjectLifecycleProgress(
                MessageStrings.ClosingProject,
                MessageStrings.ClosingProjectWithVersionControlMessage
            ),
            ProjectLifecycleActivity.EnablingVersionControl => new ProjectLifecycleProgress(
                MessageStrings.EnablingVersionControl,
                MessageStrings.EnablingVersionControlMessage
            ),
            ProjectLifecycleActivity.CommittingVersion => new ProjectLifecycleProgress(
                Strings.VersionControl,
                Strings.VersionControl_Committing
            ),
            ProjectLifecycleActivity.RestoringVersion => new ProjectLifecycleProgress(
                Strings.VersionControl,
                Strings.VersionControl_Restoring
            ),
            ProjectLifecycleActivity.SwitchingBranch => new ProjectLifecycleProgress(
                Strings.VersionControl,
                Strings.VersionControl_SwitchingBranch
            ),
            ProjectLifecycleActivity.ApplyingPull => new ProjectLifecycleProgress(
                Strings.VersionControl,
                Strings.VersionControl_ApplyingPull
            ),
            ProjectLifecycleActivity.CombiningHistory => new ProjectLifecycleProgress(
                Strings.VersionControl,
                Strings.VersionControl_CombiningHistory
            ),
            ProjectLifecycleActivity.RenamingProject => new ProjectLifecycleProgress(
                MessageStrings.RenamingProject,
                MessageStrings.PleaseWaitAMoment
            ),
            ProjectLifecycleActivity.RenamingScene => new ProjectLifecycleProgress(
                MessageStrings.RenamingScene,
                MessageStrings.PleaseWaitAMoment
            ),
            _ => null,
        };
    }

    private Task OnProjectClosingAsync(
        ProjectService.ProjectCloseContext closeContext,
        CancellationToken cancellationToken
    )
    {
        return QueueOperationAsync(async () =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            Project project = closeContext.Session.Project;
            bool saveChanges =
                closeContext.CloseIntent == ProjectService.ProjectCloseIntent.SaveChanges
                && !ReferenceEquals(closeContext.PreparedEditorService, _editorService);
            if (!ReferenceEquals(_projectService.CurrentProject.Value, project))
            {
                // A session the editor does not show keeps its tabs aside, and only closing it releases them.
                if (closeContext.Kind == ProjectService.ProjectCloseKind.Close)
                    await DispatchAsync(() => CloseInactiveTabsAsync(closeContext, saveChanges, cancellationToken));
                return;
            }

            CoreObject? selectedObject = _editorService.SelectedTabItem.Value?.Context.Value?.Object;
            // A scene removed from the project can still have its tab open, and the project cannot open on it.
            if (selectedObject is ProjectItem selectedItem && project.Items.Contains(selectedItem))
                ProjectViewState.SaveSelectedScene(project, selectedItem);

            // While they are still on the screen with it. A project that the editor does not show keeps what it saved when it
            // was put aside, as nobody can move or close its windows meanwhile.
            await SaveSceneWindowsAsync(project);

            if (closeContext.Kind == ProjectService.ProjectCloseKind.Deactivate)
            {
                // The tabs, with their edits and history, wait for the session to become active again. Nothing is
                // saved: the session is still loaded.
                await DispatchAsync(async () =>
                {
                    await _editorService.PutTabsAsideAsync(project);
                    UnsubscribeFromProject(project);
                });
                closeContext.RegisterCompletion(deactivated =>
                    RestoreAfterAbortedDeactivationAsync(project, deactivated)
                );
                return;
            }

            // Failed activation may close the target too. Keep each model's selection
            // separately without retaining projects after a successful switch.
            _closedSelections.Remove(project);
            _closedSelections.Add(project, new ClosedProjectSelection(selectedObject));
            closeContext.RegisterCompletion(projectClosed =>
                RestoreAfterAbortedCloseAsync(project, selectedObject, projectClosed)
            );

            await DispatchAsync(() => OnProjectChangedAsync(null, project, saveChanges, closeContext));
        });
    }

    private Task OnProjectOpenedAsync(Project project)
    {
        return QueueOperationAsync(async () =>
        {
            // A session that was active before shows the tabs it had, as it had them.
            if (
                _editorService.TryGetInactiveTabs(project, out EditorService.InactiveTabSet? shownTabs)
                && shownTabs.WasShown
                && _editorService.TryTakeInactiveTabs(project, out EditorService.InactiveTabSet? inactiveTabs)
            )
            {
                await DispatchAsync(() => RestoreInactiveTabsAsync(project, inactiveTabs));
                return;
            }

            // A project loaded in the background opens as one read from its file, keeping the editors opened for it
            // meanwhile, such as an agent's, with their edits and history.
            await DispatchAsync(() => OnProjectChangedAsync(project, null, saveChanges: true, adoptTabsAside: true));
            if (_closedSelections.TryGetValue(project, out ClosedProjectSelection? selection))
                _closedSelections.Remove(project);

            await DispatchAsync(() =>
            {
                // A model that opens again after a failed close or switch shows what it showed. A project read
                // from its file opens on the scene it showed when it last closed.
                CoreObject? selectedObject = selection is not null
                    ? selection.SelectedObject
                    : ProjectViewState.FindSelectedScene(project);
                ProjectItem? selected =
                    selectedObject is ProjectItem item && project.Items.Contains(item) ? item : null;
                if (selected is not null)
                    _editorService.ActivateTabItem(selected);

                // The scenes that had windows of their own when it closed get them again.
                if (_editorService.HasSceneWindows && project.Uri is { IsFile: true } projectUri)
                    _editorService.RestoreSceneWindows(
                        project,
                        selected,
                        ProjectViewState.FindSceneWindows(projectUri.LocalPath)
                    );

                CheckFilesOnDisk();
                return Task.CompletedTask;
            });
        });
    }

    // The editors of a project shown again, or loaded in the background before, kept the copies they had read, and other
    // writers may have saved the files since.
    private void CheckFilesOnDisk()
    {
        if (_projectService.CurrentProject.Value?.FileGuard?.Check() == false)
            return;

        foreach (
            EditViewModel editor in _editorService.TabItems.Select(item => item.Context.Value).OfType<EditViewModel>()
        )
            editor.CheckFilesOnDisk();
    }

    // Saves which scenes of project have windows of their own, and where, for the next time it opens. The windows are read on
    // the UI thread. A window that opens no scene windows, such as one that has closed, leaves what the project has saved.
    private async Task SaveSceneWindowsAsync(Project project)
    {
        if (project.Uri is not { IsFile: true } projectUri)
            return;

        string projectFile = projectUri.LocalPath;
        SavedSceneWindow[]? windows = null;
        await DispatchAsync(() =>
        {
            if (_editorService.HasSceneWindows)
            {
                windows =
                [
                    .. _editorService
                        .DetachedScenesOf(projectFile)
                        .Select(static scene => new SavedSceneWindow(
                            scene.SceneFile,
                            scene.Window is { } window ? WindowPlacement.Read(window) : null
                        )),
                ];
            }

            return Task.CompletedTask;
        });
        if (windows is not null)
            ProjectViewState.SaveSceneWindows(projectFile, windows);
    }

    // Puts the tabs of a session back into the tab list. A tab whose scene left the project meanwhile is closed.
    private async Task RestoreInactiveTabsAsync(Project project, EditorService.InactiveTabSet tabs)
    {
        try
        {
            var stale = new List<EditorTabItem>();
            foreach (EditorTabItem item in tabs.Items)
            {
                // A tab disposed while it was aside cannot come back.
                if (item.Context.Value is null)
                    continue;

                if (item.Context.Value?.Object is ProjectItem projectItem && !project.Items.Contains(projectItem))
                    stale.Add(item);
                else
                    _editorService.TabItems.Add(item);
            }

            SubscribeToProject(project);
            if (
                tabs.Selected is { } selected
                && _editorService.TabItems.Contains(selected)
                && selected.Context.Value?.Object is { } selectedObject
            )
            {
                _editorService.ActivateTabItem(selectedObject);
            }
            else if (ProjectViewState.FindSelectedScene(project) is ProjectItem item && project.Items.Contains(item))
            {
                _editorService.ActivateTabItem(item);
            }
            else if (
                _editorService.TabItems.FirstOrDefault(tab => !_editorService.IsDetached(tab))?.Context.Value?.Object is
                { } firstObject
            )
            {
                // The selected scene left the project while it was inactive; show a tab that is still there, and not one that
                // a window of its own shows.
                _editorService.ActivateTabItem(firstObject);
            }

            CheckFilesOnDisk();
            await DisposeTabsAsync(stale);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to restore the tabs of {Project}.", SafeLocalPath(project.Uri));
            _editorService
                .AppServices.GetRequiredService<INotificationService>()
                .ShowError(Strings.Project, MessageStrings.OperationFailed);
        }
    }

    // A deactivation that was vetoed or failed leaves the session active, so its tabs come back.
    private Task RestoreAfterAbortedDeactivationAsync(Project project, bool deactivated)
    {
        if (
            deactivated
            || !ReferenceEquals(_projectService.CurrentProject.Value, project)
            || ReferenceEquals(_subscribedProject, project)
        )
        {
            return Task.CompletedTask;
        }

        return QueueOperationAsync(async () =>
        {
            if (_editorService.TryTakeInactiveTabs(project, out EditorService.InactiveTabSet? tabs))
                await DispatchAsync(() => RestoreInactiveTabsAsync(project, tabs));
        });
    }

    // Closing a session the editor does not show saves its tabs, unless the close discards them, and disposes them
    // once the close commits. A failed save vetoes the close unless the user chooses to close without saving (#4920);
    // a close aborted later, by a cancellation or another handler, keeps the tabs aside with their history.
    private async Task CloseInactiveTabsAsync(
        ProjectService.ProjectCloseContext closeContext,
        bool saveChanges,
        CancellationToken cancellationToken
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        Project project = closeContext.Session.Project;
        if (!_editorService.TryGetInactiveTabs(project, out EditorService.InactiveTabSet? toSave))
            return;

        if (
            saveChanges
            && !await _editorService.WorkspaceFor(project).SaveSceneEditorsBeforeCloseAsync(toSave.Items)
            && !await MayCloseWithoutSavingAsync(closeContext)
        )
        {
            throw new ProjectCloseAbortedException(MessageStrings.FileSaveException);
        }

        cancellationToken.ThrowIfCancellationRequested();

        closeContext.RegisterCompletion(closed =>
            closed
                ? QueueOperationAsync(() =>
                    DispatchAsync(async () =>
                    {
                        if (!_editorService.TryTakeInactiveTabs(project, out EditorService.InactiveTabSet? tabs))
                            return;

                        _closedSelections.Remove(project);
                        await DisposeTabsAsync(tabs.Items);
                    })
                )
                : Task.CompletedTask
        );
    }

    // A close that no user asked for, such as an idle unload, never asks and keeps what could not be saved (#4920).
    private async Task<bool> MayCloseWithoutSavingAsync(ProjectService.ProjectCloseContext? closeContext) =>
        closeContext is { IsAutomatic: false }
        && (closeContext.Session.MayCloseWithoutSaving || await AskToCloseWithoutSavingAsync(closeContext.Session));

    private Task<bool> AskToCloseWithoutSavingAsync(ProjectSession session) =>
        ConfirmCloseWithoutSavingAsync(session.FilePath ?? session.Project.Name.Value, CancellationToken.None);

    // An exit of several windows saves every project before it closes one. This saves what the close of session saves, and
    // asks what it asks when that fails. False when the user keeps the project open.
    internal async Task<bool> TrySaveForExitAsync(ProjectSession session)
    {
        EditorWorkspace workspace = _editorService.WorkspaceFor(session);
        var versionControl = workspace.VersionControl as VersionControlCoordinator;
        bool hasSnapshot = versionControl?.SnapshotsOnClose == true;
        if (
            hasSnapshot
                ? await versionControl!.TrySaveProjectAsync()
                : await workspace.SaveSceneEditorsBeforeCloseAsync(workspace.TabItems)
        )
        {
            return true;
        }

        if (_editorService.Window is { } window)
            MainWindows.BringToFront(window);

        session.MayCloseWithoutSaving = hasSnapshot
            ? await versionControl!.AskToCloseWithoutSnapshotAsync(session)
            : await AskToCloseWithoutSavingAsync(session);
        return session.MayCloseWithoutSaving;
    }

    private async Task DisposeTabsAsync(IEnumerable<EditorTabItem> items)
    {
        foreach (EditorTabItem item in items)
        {
            // Capture FilePath before DisposeAsync nulls out the underlying context.
            string? filePath = item.FilePath.Value;
            try
            {
                await item.DisposeAsync();
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to dispose editor tab item. FilePath={FilePath}", filePath);
            }
        }
    }

    private sealed record ClosedProjectSelection(CoreObject? SelectedObject);

    internal sealed record ProjectLifecycleProgress(string Title, string Message);

    private Task RestoreAfterAbortedCloseAsync(Project project, CoreObject? selectedObject, bool projectClosed)
    {
        if (
            projectClosed
            || !ReferenceEquals(_projectService.CurrentProject.Value, project)
            || ReferenceEquals(_subscribedProject, project)
        )
        {
            return Task.CompletedTask;
        }

        return QueueOperationAsync(async () =>
        {
            // A save veto leaves the original tabs published. Only rebuild tabs that were torn down.
            await DispatchAsync(() => OnProjectChangedAsync(project, null, saveChanges: false));
            if (selectedObject is ProjectItem selectedItem && project.Items.Contains(selectedItem))
            {
                await DispatchAsync(() =>
                {
                    _editorService.ActivateTabItem(selectedItem);
                    return Task.CompletedTask;
                });
            }
        });
    }

    private static async Task DispatchAsync(Func<Task> action)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            await action();
        }
        else
        {
            await Dispatcher.UIThread.InvokeAsync(action);
        }
    }

    public IReactiveProperty<EditorTabItem?> SelectedTabItem => _editorService.SelectedTabItem;

    // adoptTabsAside takes the editors of @new opened while it was loaded in the background, which join its tabs.
    private async Task OnProjectChangedAsync(
        Project? @new,
        Project? old,
        bool saveChanges,
        ProjectService.ProjectCloseContext? closeContext = null,
        bool adoptTabsAside = false
    )
    {
        var oldItems = _editorService.TabItems.ToArray();
        if (
            saveChanges
            && !await _editorService.SaveSceneEditorsBeforeCloseAsync(oldItems)
            && !await MayCloseWithoutSavingAsync(closeContext)
        )
        {
            throw new ProjectCloseAbortedException(MessageStrings.FileSaveException);
        }

        // Taken only now, so a switch that the save above stops leaves them aside for the next time.
        EditorTabItem[] adopted =
            adoptTabsAside
            && @new is not null
            && _editorService.TryTakeInactiveTabs(@new, out EditorService.InactiveTabSet? aside)
                ? aside.Items
                : [];
        var stale = new List<EditorTabItem>();
        try
        {
            try
            {
                _editorService.SelectedTabItem.Value = null;
                _editorService.TabItems.Clear();

                if (old != null)
                {
                    UnsubscribeFromProject(old);
                }

                if (@new != null)
                {
                    SubscribeToProject(@new);
                    // First, so the tabs of the project's items reuse them. One whose item left the project goes.
                    foreach (EditorTabItem item in adopted)
                    {
                        if (item.Context.Value is null)
                            continue;

                        if (item.Context.Value.Object is ProjectItem projectItem && !@new.Items.Contains(projectItem))
                            stale.Add(item);
                        else
                            _editorService.TabItems.Add(item);
                    }

                    foreach (ProjectItem item in @new.Items)
                    {
                        _editorService.ActivateTabItem(item);
                    }
                }
            }
            finally
            {
                await DisposeTabsAsync([.. oldItems, .. stale]);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "Unhandled exception in {Method}. OldProject={OldProject} NewProject={NewProject}",
                nameof(OnProjectChangedAsync),
                SafeLocalPath(old?.Uri),
                SafeLocalPath(@new?.Uri)
            );
            _editorService
                .AppServices.GetRequiredService<INotificationService>()
                .ShowError(Strings.Project, MessageStrings.OperationFailed);
        }
    }

    private void Project_Items_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        long generation;
        lock (_operationGate)
        {
            generation = _subscriptionGeneration;
        }

        // Capture the mutation's navigation policy before queueing: a background edit scope may
        // have ended by the time this collection notification reaches the editor host.
        bool activateAddedItems = _editorService.ActivateAddedProjectItems;
        _ = QueueOperationAsync(() => HandleProjectItemsChangedAsync(sender, e, generation, activateAddedItems));
    }

    private async Task HandleProjectItemsChangedAsync(
        object? sender,
        NotifyCollectionChangedEventArgs e,
        long generation,
        bool activateAddedItems
    )
    {
        Project project;
        lock (_operationGate)
        {
            // The property hands out the events of the list in it.
            if (
                generation != _subscriptionGeneration
                || _subscribedProject is null
                || !ReferenceEquals(sender, _subscribedProject.Items.Value)
            )
            {
                return;
            }

            project = _subscribedProject;
        }

        try
        {
            if (e.Action == NotifyCollectionChangedAction.Add && e.NewItems != null)
            {
                if (!activateAddedItems)
                    return;

                foreach (ProjectItem item in e.NewItems.OfType<ProjectItem>())
                {
                    _editorService.ActivateTabItem(item);
                }
            }
            else if (e.Action == NotifyCollectionChangedAction.Remove && e.OldItems != null)
            {
                // Whoever removed the item still has to write the project, and puts it back when that fails.
                await Task.Yield();
                foreach (ProjectItem item in e.OldItems.OfType<ProjectItem>())
                {
                    if (project.Items.Contains(item))
                        continue;

                    try
                    {
                        // Nothing else selects another tab when the one on screen closes. One that a window of its own shows
                        // stays there.
                        if (
                            ReferenceEquals(_editorService.SelectedTabItem.Value?.Context.Value?.Object, item)
                            && project.Items.FirstOrDefault(other =>
                                !ReferenceEquals(other, item) && !IsDetached(other)
                            )
                                is { } next
                        )
                        {
                            _editorService.ActivateTabItem(next);
                        }

                        await _editorService.CloseTabItem(item);
                    }
                    catch (OperationCanceledException) { }
                    catch (Exception ex)
                    {
                        _logger.LogError(
                            ex,
                            "Failed to close tab for removed project item. FilePath={FilePath}",
                            SafeLocalPath(item.Uri)
                        );
                    }
                }
            }
            else
            {
                _logger.LogWarning(
                    "Unhandled project items collection change. Action={Action} NewCount={NewCount} OldCount={OldCount}",
                    e.Action,
                    e.NewItems?.Count,
                    e.OldItems?.Count
                );
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "Unhandled exception in {Method}. Action={Action}",
                nameof(HandleProjectItemsChangedAsync),
                e.Action
            );
            _editorService
                .AppServices.GetRequiredService<INotificationService>()
                .ShowError(Strings.Project, MessageStrings.OperationFailed);
        }
    }

    private bool IsDetached(ProjectItem item) =>
        _editorService.TryGetTabItem(item, out EditorTabItem? tab) && _editorService.IsDetached(tab);

    private Task QueueOperationAsync(Func<Task> operation)
    {
        ArgumentNullException.ThrowIfNull(operation);
        Task previous;
        TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_operationGate)
        {
            previous = _operationTail;
            _operationTail = completion.Task;
        }

        _ = CompleteOperationAsync(previous, operation, completion);
        return completion.Task;
    }

    private async Task CompleteOperationAsync(Task previous, Func<Task> operation, TaskCompletionSource completion)
    {
        try
        {
            try
            {
                await previous;
            }
            catch (Exception ex) when (!ShouldLogPreviousOperationFailure(ex)) { }
            catch (Exception ex)
            {
                _logger.LogError(ex, "A previous editor-host operation failed before the next operation ran.");
            }

            await operation();
            completion.TrySetResult();
        }
        catch (OperationCanceledException ex)
        {
            completion.TrySetCanceled(ex.CancellationToken);
        }
        catch (Exception ex)
        {
            completion.TrySetException(ex);
        }
    }

    internal static bool ShouldLogPreviousOperationFailure(Exception ex) =>
        ex is not (OperationCanceledException or ProjectCloseAbortedException);

    private void SubscribeToProject(Project project)
    {
        lock (_operationGate)
        {
            if (ReferenceEquals(_subscribedProject, project))
            {
                return;
            }

            if (_subscribedProject is { } previous)
            {
                previous.Items.CollectionChanged -= Project_Items_CollectionChanged;
            }

            project.Items.CollectionChanged += Project_Items_CollectionChanged;
            _subscribedProject = project;
            _subscriptionGeneration++;
        }
    }

    private void UnsubscribeFromProject(Project project)
    {
        lock (_operationGate)
        {
            if (ReferenceEquals(_subscribedProject, project))
            {
                project.Items.CollectionChanged -= Project_Items_CollectionChanged;
                _subscribedProject = null;
                _subscriptionGeneration++;
            }
        }
    }

    // Uri.LocalPath throws InvalidOperationException for relative URIs; protect log
    // formatting inside catch blocks from masking the original exception.
    private static string? SafeLocalPath(Uri? uri)
    {
        if (uri is null)
            return null;
        return uri.IsAbsoluteUri ? uri.LocalPath : uri.OriginalString;
    }
}

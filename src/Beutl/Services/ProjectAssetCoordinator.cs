using Avalonia.Threading;
using Beutl.Editor;
using Beutl.Editor.Components.FileBrowserTab;
using Beutl.Editor.Components.FileBrowserTab.ViewModels;
using Beutl.Editor.VersionControl;
using Beutl.Logging;
using Beutl.Media.Decoding;
using Beutl.ProjectSystem;
using Beutl.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;

namespace Beutl.Services;

// The assets of one project, the one of workspace: each loaded project has its own, so the file browser of an editor
// keeps showing and changing its own project's assets while another project is active.
internal sealed class ProjectAssetCoordinator(
    ProjectService projects,
    EditorWorkspace workspace,
    DecoderRegistry decoders
) : IProjectAssetHost
{
    private readonly ILogger _logger = Log.CreateLogger<ProjectAssetCoordinator>();
    private readonly ProjectAssetService _assets = new(decoders);
    private readonly EditorService editors = workspace.Owner;

    // The loaded model of the workspace's project.
    public IReadOnlyReactiveProperty<Project?> CurrentProject => workspace.Project;
    public event Action? AssetsChanged;

    // Opens the assets in a file browser of editor, the scene of the window that asks for them; the project must be the active
    // one. Without a scene in that window, they open in the project's first one, which show brings on screen.
    internal void OpenInFileTab(EditViewModel? editor, Action<CoreObject> show)
    {
        Dispatcher.UIThread.VerifyAccess();
        if (
            CurrentProject.Value is not { Uri.IsFile: true } project
            || !ReferenceEquals(projects.CurrentProject.Value, project)
        )
            return;
        using IDisposable? open = workspace.TryBeginEditorFileOpen();
        if (open == null)
            return;
        if (editor is null)
        {
            Scene? scene = project.Items.OfType<Scene>().FirstOrDefault(item => item.Uri is { IsFile: true });
            if (scene is not null)
                show(scene);
            if (
                scene is null
                || !editors.TryGetTabItem(scene, out EditorTabItem? tab)
                || tab.Context.Value is not EditViewModel opened
            )
            {
                editors
                    .AppServices.GetRequiredService<INotificationService>()
                    .ShowWarning(ProjectAssetsStrings.Title, ProjectAssetsStrings.OpenScene);
                return;
            }
            editor = opened;
        }

        FileBrowserTabViewModel? existing = editor.FindToolTab<FileBrowserTabViewModel>(tab =>
            tab.IsProjectAssetsView.Value
        ) ?? editor.FindToolTab<FileBrowserTabViewModel>();
        FileBrowserTabViewModel browser = existing ?? new FileBrowserTabViewModel(editor);
        if (editor.OpenToolTab(browser))
            browser.OpenProjectAssets();
        else if (existing == null)
            browser.Dispose();
    }

    public Task<ProjectAssetPreview> PreviewAsync(Project project, CancellationToken token) =>
        ScanAsync(
            project,
            (paths, references) => _assets.Analyze(paths, references, Guid.NewGuid(), token).Preview,
            token
        );

    internal Task<ProjectAssetService.Inspection> InspectAsync(Project project, CancellationToken token) =>
        ScanAsync(
            project,
            (paths, references) => _assets.Inspect(paths, references, token),
            token,
            includeElementIds: true
        );

    private async Task<T> ScanAsync<T>(
        Project project,
        Func<ProjectAssetPaths, ProjectAssetReferences, T> scan,
        CancellationToken token,
        bool includeElementIds = false
    )
    {
        VerifyCurrentProject(project);
        var paths = new ProjectAssetPaths(project);
        ProjectAssetReferences references = Capture(project, token, includeElementIds);
        T result = await Task.Run(() => scan(paths, references), token);
        VerifyCurrentProject(project);
        return result;
    }

    public async Task ApplyAsync(
        Project project,
        ProjectAssetPreview preview,
        ProjectAssetAction action,
        IReadOnlyList<ProjectAssetItem> selected,
        CancellationToken token
    )
    {
        VerifyCurrentProject(project);
        await workspace.WaitForEditSessionsAsync().WaitAsync(token);

        var guards = new Stack<IDisposable>();
        EditViewModel[] openEditors = [];
        ProjectAssetPaths? paths = null;
        ProjectAssetReferences? references = null;
        bool runOutsideGate = action == ProjectAssetAction.Collect;
        try
        {
            // For Collect, hold the transition gate only during setup so other projects can be switched to or edited
            // while large files are copied. Cleanup actions (Quarantine/Restore/Delete) stay inside the gate and also
            // suspend other loaded workspaces, those of the other windows too, so no newly opened project or live
            // session can add a reference after Capture checks loaded-project references.
            await projects.RunExclusiveOfTransitionsAsync(
                async () =>
                {
                    VerifyCurrentProject(project);
                    guards.Push(workspace.BeginCloseBarrier(SessionActivityKind.ProjectFileWrite));
                    guards.Push(workspace.SuspendEditors());
                    guards.Push(workspace.TryHoldEditorFileOpens() ?? throw new ProjectAssetPlanChangedException());
                    guards.Push(await workspace.BeginProjectFileWriteAsync(token));
                    // The gate keeps this window's projects as they are, and the hold those of the other windows. The
                    // project-file write comes first: it can wait for a worktree mutation of another window, and that
                    // window waits for the hold before it closes its project.
                    if (!runOutsideGate)
                        guards.Push(await projects.Sessions.Ledger.HoldOpeningsAsync(projects.Sessions, token));
                    VerifyCurrentProject(project);
                    await workspace.WaitForEditSessionsAsync().WaitAsync(token);

                    EditorWorkspace[] otherWorkspaces = !runOutsideGate
                        ?
                        [
                            .. editors
                                .EditorsOfEveryWindow.SelectMany(GetWorkspacesInUse)
                                .Where(other => !ReferenceEquals(other, workspace)),
                        ]
                        : [];
                    foreach (EditorWorkspace otherWorkspace in otherWorkspaces)
                    {
                        guards.Push(otherWorkspace.SuspendEditors());
                        guards.Push(
                            otherWorkspace.TryHoldEditorFileOpens() ?? throw new ProjectAssetPlanChangedException()
                        );
                    }

                    foreach (EditorWorkspace otherWorkspace in otherWorkspaces)
                        await otherWorkspace.WaitForEditSessionsAsync().WaitAsync(token);

                    openEditors = [.. workspace.TabItems.Select(item => item.Context.Value).OfType<EditViewModel>()];
                    foreach (EditViewModel editor in openEditors)
                        editor.HistoryManager.FlushPendingMutations();
                    foreach (
                        EditViewModel otherEditor in otherWorkspaces
                            .SelectMany(otherWorkspace => otherWorkspace.TabItems)
                            .Select(item => item.Context.Value)
                            .OfType<EditViewModel>()
                    )
                    {
                        otherEditor.HistoryManager.FlushPendingMutations();
                    }

                    if (action == ProjectAssetAction.Collect)
                        await Task.WhenAll(openEditors.Select(editor => editor.Player.Pause()));

                    paths = new ProjectAssetPaths(project);
                    references = Capture(project, token);
                    if (!runOutsideGate)
                        await ExecuteApplyAsync();
                },
                token
            );

            if (runOutsideGate)
                await ExecuteApplyAsync();
        }
        catch (Exception failure)
        {
            MainViewModel.ReleaseExportGuards(guards, failure, _logger);
            throw;
        }

        MainViewModel.ReleaseExportGuards(guards, null, _logger);

        async Task ExecuteApplyAsync()
        {
            var current = await Task.Run(() => _assets.Analyze(paths!, references!, preview.Batch, token), token);
            using var suppressRecording = new CompositeDisposable(
                openEditors.Where(IsTabOpen).Select(editor => editor.HistoryManager.SuppressRecording())
            );
            var savedDocuments = await _assets.ApplyAsync(project, paths!, current, action, selected, token);
            if (action == ProjectAssetAction.Collect)
            {
                var savedByScene = savedDocuments.ToLookup(
                    document => document as Scene ?? (document as IHierarchical)?.FindHierarchicalParent<Scene>(),
                    ReferenceEqualityComparer.Instance
                );
                foreach (EditViewModel editor in openEditors.Where(IsTabOpen))
                    editor.OnProjectAssetsRelinked(savedByScene[editor.Scene]);
            }
            AssetsChanged?.Invoke();
        }
    }

    // The workspaces of a window whose editors can take up another file: those of its loaded projects, and the active one,
    // which belongs to no project while the window shows none.
    private static IEnumerable<EditorWorkspace> GetWorkspacesInUse(EditorService service) =>
        service.Sessions.Sessions.Select(service.WorkspaceFor).Append(service.ActiveWorkspace.Value).Distinct();

    // The editor still has its tab, open or put aside with its project.
    private bool IsTabOpen(EditViewModel editor) =>
        workspace.TabItems.Any(item => ReferenceEquals(item.Context.Value, editor));

    private ProjectAssetReferences Capture(Project project, CancellationToken token, bool includeElementIds = false)
    {
        Dispatcher.UIThread.VerifyAccess();
        // Other loaded projects can use this project's files too, such as a pasted clip, in whichever window they are;
        // the file browser counts them.
        Project[] otherProjects =
        [
            .. projects
                .Sessions.Sessions.Select(session => session.Project)
                .Concat(projects.Sessions.Ledger.GetProjectsOfOthers(projects.Sessions))
                .Where(other => !ReferenceEquals(other, project)),
        ];
        var contexts = editors
            .EditorsOfEveryWindow.SelectMany(service => service.AllTabItems)
            .Select(item => item.Context.Value)
            .OfType<IEditorContext>()
            .ToArray();
        var otherObjects = contexts
            .Select(context => context.Object)
            .OfType<CoreObject>()
            .Concat(otherProjects)
            .Where(obj =>
                !ReferenceEquals(obj, project)
                && !project.Items.Any(item => ReferenceEquals(item, obj))
                && (
                    obj is not IHierarchical hierarchical
                    || !ReferenceEquals(hierarchical.FindHierarchicalParent<Project>(), project)
                )
            );
        var history = contexts
            .Select(context => context.GetService(typeof(HistoryManager)))
            .OfType<HistoryManager>()
            .SelectMany(history => history.GetRetainedOperations());
        return ProjectAssetReferences.Capture(project, otherObjects, history, token, includeElementIds);
    }

    // The plan concerns the loaded model of this workspace's project, active or in the background.
    private void VerifyCurrentProject(Project project)
    {
        if (
            !ReferenceEquals(CurrentProject.Value, project)
            || project.Uri is not { IsFile: true } uri
            || !File.Exists(uri.LocalPath)
        )
            throw new ProjectAssetPlanChangedException();
    }
}

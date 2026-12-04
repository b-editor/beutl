using Avalonia.Threading;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Reconciliation;
using Beutl.AgentToolkit.Sessions;
using Beutl.Editor;
using Beutl.Editor.VersionControl;
using Beutl.ProjectSystem;
using Beutl.Services;
using Beutl.ViewModels;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.AgentHost;

public sealed class EditorProjectSessionGateway(
    ProjectService projectService,
    EditorService editorService,
    AgentEditFollower? follower = null)
    : IProjectSessionGateway, IProjectSceneRemovalGateway, ILiveProjectVersionControlGateway, ILiveProjectAssetGateway
{
    // The toolkit edits the project the editor shows. Opening another project makes it the active one, as selecting it
    // in the project list does; the project that was active stays loaded in the background with its edits.
    public async ValueTask<ProjectSessionResult> OpenProjectAsync(string fullPath, CancellationToken cancellationToken = default)
    {
        return await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            if (projectService.CurrentProject.Value is { } current && IsAt(current, fullPath))
                return AttachToOpenProject(current);

            // The client works with this window. One that has the project is not brought to the front for it, as the
            // user did not ask for that.
            if (projectService.Sessions.FindElsewhere(fullPath) is { } window)
            {
                string? instance = FindInstance(window);
                throw new ReconcileException(new ToolError(
                    ErrorCode.ValidationRejected,
                    $"'{fullPath}' is open in {DescribeOtherWindow(instance)}.",
                    fullPath,
                    instance is null
                        ? "Work on the project in the window that has it, or close it there first."
                        : $"Pass instanceId '{instance}' on every call to work on the project in the window that has it, or close it there first."));
            }

            ProjectSession? session = await projectService.EnsureSessionAsync(fullPath);
            if (session is null)
            {
                throw new ReconcileException(new ToolError(
                    ErrorCode.ValidationRejected,
                    $"The Beutl editor could not open '{fullPath}'.",
                    fullPath,
                    "Check the editor notification for the failure reason (unreadable file, version mismatch, ...)."));
            }

            // A newer request, from the user or another client, can take the activation while the file is read. The
            // session is only attached while it is the one the editor shows, checked with no await before binding.
            if (!ReferenceEquals(projectService.CurrentProject.Value, session.Project))
            {
                throw new ReconcileException(new ToolError(
                    ErrorCode.ValidationRejected,
                    $"Another project became active in the Beutl editor while '{fullPath}' was opening.",
                    fullPath,
                    "Call open_project again to make the project active."));
            }

            return AttachToOpenProject(session.Project);
        });
    }

    public async ValueTask<ProjectSessionResult> CreateProjectAsync(ProjectCreateOptions options, CancellationToken cancellationToken = default)
    {
        string fullPath = Path.GetFullPath(options.ProjectPath);
        // The file belongs to this window from before it is written until its project is open.
        using ProjectFileReservation reservation = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            RequireNotLoaded(fullPath);
            return projectService.Sessions.TryReserve(fullPath) ?? throw new SessionUnavailableException();
        });

        using (await BeginNewProjectFileWriteAsync(fullPath, cancellationToken))
        {
            Project project = ProjectOperations.CreateProject(options);
            ProjectOperations.Save(project);
        }
        return await OpenProjectAsync(fullPath, cancellationToken).ConfigureAwait(false);
    }

    // Reserves the write of a new project in the workspace of its file, not the active project's: a loaded project
    // whose files overlap it holds the write back, and an unrelated one does not. Nothing holds that workspace while
    // the write waits, so it can be let go meanwhile; the lease is then taken again on the one the file has now. The
    // file is checked once more with the lease held, as a project can be opened at the path while the write waits.
    private async Task<IProjectFileWriteLease> BeginNewProjectFileWriteAsync(string fullPath, CancellationToken cancellationToken)
    {
        while (true)
        {
            EditorWorkspace workspace = await Dispatcher.UIThread.InvokeAsync(() => editorService.WorkspaceForFile(fullPath));
            IProjectFileWriteLease lease = await workspace.BeginProjectFileWriteAsync(cancellationToken);
            try
            {
                bool held = await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    RequireNotLoaded(fullPath);
                    return ReferenceEquals(editorService.WorkspaceForFile(fullPath), workspace);
                });
                if (held)
                    return lease;
            }
            catch
            {
                lease.Dispose();
                throw;
            }

            lease.Dispose();
        }
    }

    public async ValueTask<ProjectSceneResult> AddSceneAsync(IEditingSession activeSession, SceneCreateOptions options, CancellationToken cancellationToken = default)
    {
        return await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            using var fileWrite = await editorService.BeginProjectFileWriteAsync(cancellationToken);
            if (activeSession is LiveEditingSession liveSession && !liveSession.ProbeIsAlive())
            {
                throw new SessionUnavailableException();
            }

            // The caller's session must still be the one bound to the open editor project. If the user
            // switched projects (or closed and reopened one) after the session was captured, its Root
            // scene is no longer in the live project, so adding a scene to `project` would mutate a
            // different document than the client is editing.
            Project project = RequireOpenProject(activeSession);

            ProjectUriState uriState = ProjectOperations.CaptureUriState(project);
            Scene scene;
            using (editorService.SuppressProjectItemActivation())
            {
                scene = ProjectOperations.AddScene(project, options);
            }
            try
            {
                ProjectOperations.Save(project);
            }
            catch
            {
                // A failed save (permissions, disk, serialization) must not leave the unsaved scene
                // behind in the live editor, nor the sidecar URIs Save rewrote before the fallible
                // project write.
                project.Items.Remove(scene);
                ProjectOperations.RestoreUriState(project, uriState);
                throw;
            }
            // Bind the new scene without selecting it. Subsequent calls still name their own
            // sceneId rather than inheriting this operation's target or the visible editor.
            LiveEditingSession session = BindScene(scene, inheritDockLayout: true);
            return new ProjectSceneResult(scene, project, session);
        });
    }

    async ValueTask<SceneRemovalResult> IProjectSceneRemovalGateway.RemoveSceneAsync(
        Guid sceneId, CancellationToken cancellationToken)
    {
        return await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            Project project = projectService.CurrentProject.Value ?? throw new SessionUnavailableException();
            Scene scene = ProjectOperations.FindScene(project, sceneId);
            return await editorService.RemoveSceneFromProjectAsync(projectService, project, scene, cancellationToken);
        });
    }

    async ValueTask<ProjectAssetService.Inspection> ILiveProjectAssetGateway.InspectProjectAssetsAsync(
        Guid? sceneId, CancellationToken cancellationToken)
    {
        return await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var (project, assets) = ResolveProjectAssets(sceneId);
            return assets.InspectAsync(project, cancellationToken);
        });
    }

    async ValueTask<ProjectAssetItem[]> ILiveProjectAssetGateway.OrganizeProjectAssetsAsync(
        Guid? sceneId, ProjectAssetAction action, Func<ProjectAssetPreview, ProjectAssetItem[]> select,
        CancellationToken cancellationToken)
    {
        return await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            var (project, assets) = ResolveProjectAssets(sceneId);
            ProjectAssetPreview preview = await assets.PreviewAsync(project, cancellationToken);
            ProjectAssetItem[] selected = select(preview);
            await assets.ApplyAsync(project, preview, action, selected, cancellationToken);
            return selected;
        });
    }

    private (Project Project, ProjectAssetCoordinator Assets) ResolveProjectAssets(Guid? sceneId)
    {
        if (projectService.CurrentProject.Value is not { } project
            || projectService.IsTransitionAffecting(project)
            || editorService.ProjectAssets is not { } assets)
        {
            throw new SessionUnavailableException();
        }

        // A scene ID identifies the open project without creating or selecting an editor tab.
        if (sceneId is { } id)
            ProjectOperations.FindScene(project, id);

        return (project, assets);
    }

    IProjectVersionControlService? ILiveProjectVersionControlGateway.GetVersionControl(IEditingSession activeSession)
        => activeSession.ReadOnSession(() =>
        {
            RequireOpenProject(activeSession);
            return editorService.ProjectVersionControlService.Value;
        });

    async ValueTask<CommitResult> ILiveProjectVersionControlGateway.CommitAsync(
        IEditingSession activeSession, string message, CancellationToken cancellationToken)
    {
        return await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            if (activeSession is not LiveEditingSession live || !live.IsAlive)
                throw new SessionUnavailableException();

            Project project = RequireOpenProject(activeSession);
            if (editorService.ProjectVersionControlCoordinator is not VersionControlCoordinator coordinator)
                throw new VersionControlLifecycleUnavailableException("Version control is not available.");

            try
            {
                return await coordinator.CommitForAgentAsync(project, message, cancellationToken);
            }
            catch (VersionControlLifecycleUnavailableException ex)
            {
                throw new ReconcileException(new ToolError(ErrorCode.ValidationRejected, ex.Message, "project"));
            }
        });
    }

    private Project RequireOpenProject(IEditingSession activeSession)
    {
        if (projectService.CurrentProject.Value is not { } project
            || projectService.IsTransitionAffecting(project)
            || activeSession.Root is not Scene scene
            || !project.Items.Contains(scene))
        {
            throw new SessionUnavailableException();
        }

        return project;
    }

    private static bool IsAt(Project project, string fullPath)
        => project.Uri is { IsFile: true } uri && FilePathComparison.AreSameCanonicalPath(uri.LocalPath, fullPath);

    // What an agent passes as instanceId to work in window. Null while that one has no live MCP endpoint.
    private static string? FindInstance(ProjectSessionRegistry window)
        => window.Services.Select(static services => services.Editors.AgentHost)
            .FirstOrDefault(static host => host is { IsRunning: true })?.InstanceId;

    private static string DescribeOtherWindow(string? instance)
        => instance is null
            ? "another window of the Beutl editor"
            : $"another window of the Beutl editor, instance '{instance}'";

    // create_project cannot overwrite a project loaded in the editor, active or not: saving over it would leave the
    // loaded session on the stale in-memory scenes while a new file sits on disk.
    private void RequireNotLoaded(string fullPath)
    {
        if (projectService.Sessions.FindElsewhere(fullPath) is { } window)
        {
            string? instance = FindInstance(window);
            throw new ReconcileException(new ToolError(
                ErrorCode.ValidationRejected,
                $"'{fullPath}' is already open in {DescribeOtherWindow(instance)}; close it there before recreating that project.",
                fullPath,
                "Close the project in the window that has it first, or create the new project at a different path."
                + (instance is null ? "" : $" To work on the project as it is, pass instanceId '{instance}' on every call.")));
        }

        if (projectService.Sessions.Find(fullPath) is { FilePath: { } loadedPath })
        {
            throw new ReconcileException(new ToolError(
                ErrorCode.ValidationRejected,
                $"'{loadedPath}' is already open in the Beutl editor; close it before recreating that project.",
                fullPath,
                "Close the project in the Beutl editor first, or create the new project at a different path."));
        }
    }

    private ProjectSessionResult AttachToOpenProject(Project project)
    {
        Scene scene = project.Items.OfType<Scene>().FirstOrDefault()
                      ?? throw new ReconcileException(new ToolError(
                          ErrorCode.ValidationRejected,
                          "The project does not contain a scene.",
                          project.Uri?.LocalPath));

        return new ProjectSessionResult(BindScene(scene), project);
    }

    private LiveEditingSession BindScene(Scene scene, bool inheritDockLayout = false)
    {
        // Closing keeps the project published while its captured tabs are being disposed.
        // Do not bind a new context that would escape that transition's close snapshot.
        Project? project = scene.FindHierarchicalParent<Project>() ?? projectService.CurrentProject.Value;
        if (projectService.IsTransitionAffecting(project))
            throw new SessionUnavailableException();

        EditorTabItem? tab = editorService.GetOrCreateBackgroundTabItem(scene, inheritDockLayout);
        if (tab?.Context.Value is not EditViewModel editViewModel
            || !ReferenceEquals(editViewModel.Scene, scene))
        {
            throw new ReconcileException(new ToolError(
                ErrorCode.NoActiveEditorSession,
                "The Beutl editor could not obtain an editor context for the project's scene.",
                scene.Id.Value.ToString()));
        }

        return LiveEditingSession.Create(new EditViewModelLiveBinding(editViewModel, follower), editViewModel.GetRequiredService<Beutl.Media.FontManager>());
    }

    // Call only on the UI thread. An open project also exposes scenes whose tabs are closed;
    // without a project, standalone open scene tabs remain addressable.
    internal IReadOnlyList<Scene> GetScenes()
    {
        Scene[] scenes = projectService.CurrentProject.Value is { } project
            ? project.Items.OfType<Scene>().ToArray()
            : editorService.TabItems.Select(tab => tab.Context.Value).OfType<EditViewModel>()
                .Where(editor => !editor.IsDisposingOrDisposed && editor.Scene is not null)
                .Select(editor => editor.Scene).Distinct().ToArray();

        // Copied scene files keep their persisted IDs. Do not publish ambiguous targets or
        // let a request for one of them silently bind the first matching document.
        var sceneIds = new HashSet<Guid>();
        foreach (Scene scene in scenes)
        {
            if (!sceneIds.Add(scene.Id.Value))
            {
                throw new ReconcileException(new ToolError(
                    ErrorCode.ValidationRejected,
                    $"Multiple available scenes share sceneId '{scene.Id.Value}'; live MCP cannot select a unique target.",
                    "sceneId",
                    "Ensure all available scenes have unique persisted IDs, then call list_scenes again."));
            }
        }

        return scenes;
    }

    public LiveEditingSession ResolveScene(Guid sceneId)
        => Dispatcher.UIThread.Invoke(() =>
        {
            Scene scene = GetScenes().FirstOrDefault(scene => scene.Id.Value == sceneId)
                ?? throw SceneUnavailable(sceneId);
            return BindScene(scene);
        });

    // Only the active project's scenes are addressable. A scene of a project loaded in the background names that
    // project, so the client can make it active instead of looking for the scene elsewhere.
    private ReconcileException SceneUnavailable(Guid sceneId)
    {
        string? inactiveProject = projectService.Sessions.Sessions
            .Where(session => !ReferenceEquals(session.Project, projectService.CurrentProject.Value))
            .FirstOrDefault(session => session.Project.Items.OfType<Scene>().Any(scene => scene.Id.Value == sceneId))
            ?.FilePath;
        return inactiveProject is not null
            ? new ReconcileException(new ToolError(
                ErrorCode.StaleHandle,
                $"Scene '{sceneId}' belongs to '{inactiveProject}', which is loaded in the Beutl editor but is not the active project.",
                sceneId.ToString(),
                "Call open_project with that path to make the project active, then call the tool again."))
            : new ReconcileException(new ToolError(
                ErrorCode.StaleHandle,
                $"Scene '{sceneId}' is not available in this Beutl instance.",
                sceneId.ToString(),
                "Call list_scenes on the target instance and pass one of its sceneIds."));
    }
}

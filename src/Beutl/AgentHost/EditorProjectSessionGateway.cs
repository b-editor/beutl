using Avalonia.Threading;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Reconciliation;
using Beutl.AgentToolkit.Sessions;
using Beutl.Editor;
using Beutl.Editor.Components.AgentTab;
using Beutl.Editor.VersionControl;
using Beutl.Media.Decoding;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.Services;
using Beutl.ViewModels;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.AgentHost;

// A scene that live tools reach. Session is the loaded project it belongs to, or null for the scene of an open tab outside
// any project; IsShown says whether it belongs to what the editor shows.
internal readonly record struct LiveScene(Scene Scene, ProjectSession? Session, bool IsShown);

public sealed class EditorProjectSessionGateway(
    ProjectService projectService,
    EditorService editorService,
    AgentEditFollower? follower = null)
    : IProjectSessionGateway, IProjectSceneRemovalGateway, IProjectPackageGateway, ILiveProjectVersionControlGateway, ILiveProjectAssetGateway
{
    // The toolkit edits every project loaded in this window: the one the editor shows and those it keeps in the
    // background. Opening a project shows it only while the editor shows no project, as a project the user is in is never
    // replaced on the screen; otherwise it is loaded in the background, or attached as it is, with its edits, when it is
    // loaded already.
    public async ValueTask<ProjectSessionResult> OpenProjectAsync(string fullPath, CancellationToken cancellationToken = default)
    {
        return await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            bool showsNothing = projectService.Sessions.ActiveSession.Value is null;
            if (projectService.Sessions.Find(fullPath) is { } loaded && !showsNothing)
                return AttachToOpenProject(loaded.Project);

            // The client works with this window. One that has the project is not brought to the front for it, as the
            // user did not ask for that.
            if (projectService.Sessions.FindElsewhere(fullPath) is { } window)
                throw OpenElsewhere(fullPath, window);

            UnsupportedFileVersionException? unsupported = null;
            ProjectSession? session = showsNothing
                ? await projectService.EnsureSessionAsync(fullPath, ex => unsupported = ex)
                : await projectService.LoadSessionInBackgroundAsync(fullPath, ex => unsupported = ex, cancellationToken);
            if (session is null)
            {
                // Another window can have taken the project while this one waited for its turn.
                if (projectService.Sessions.FindElsewhere(fullPath) is { } other)
                    throw OpenElsewhere(fullPath, other);

                if (unsupported is not null)
                {
                    // The reason as the headless tools word it, under the code and path of any other project that does not
                    // open here.
                    throw new ReconcileException(ToolErrorMapper.Map(unsupported) with
                    {
                        Code = ErrorCode.ValidationRejected,
                        Target = fullPath,
                    });
                }

                throw new ReconcileException(new ToolError(
                    ErrorCode.ValidationRejected,
                    $"The Beutl editor could not open '{fullPath}'.",
                    fullPath,
                    "Check the editor notification for the failure reason (unreadable file, version mismatch, ...)."));
            }

            return AttachToOpenProject(session.Project);
        });
    }

    private static ReconcileException OpenElsewhere(string fullPath, ProjectSessionRegistry window)
    {
        string? instance = FindInstance(window);
        return new ReconcileException(new ToolError(
            ErrorCode.ValidationRejected,
            $"'{fullPath}' is open in {DescribeOtherWindow(instance)}.",
            fullPath,
            instance is null
                ? "Work on the project in the window that has it, or close it there first."
                : $"Pass instanceId '{instance}' on every call to work on the project in the window that has it, or close it there first."));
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
            // The project of the caller's session, shown or not. Adding a scene saves it, so its own files are reserved.
            Project project = RequireLoadedProject(activeSession);
            using var fileWrite = await editorService.WorkspaceFor(project).BeginProjectFileWriteAsync(cancellationToken);
            if (activeSession is LiveEditingSession liveSession && !liveSession.ProbeIsAlive())
            {
                throw new SessionUnavailableException();
            }

            // The caller's session must still edit a scene of that project. If the project was closed, or closed and
            // opened again, while the write waited, its Root scene is no longer in the loaded project, so adding a scene
            // to `project` would mutate a different document than the client is editing.
            if (!ReferenceEquals(RequireLoadedProject(activeSession), project))
            {
                throw new SessionUnavailableException();
            }

            if (project.FileGuard?.Check() == false)
                throw new ReconcileException(new ToolError(ErrorCode.ProjectConflict, "The project file changed on disk.", "project"));

            Scene scene;
            using (editorService.SuppressProjectItemActivation())
            {
                scene = ProjectOperations.AddScene(project, options);
            }
            try
            {
                StoreAddedScene(project, scene);
            }
            catch (ProjectFileConflictException)
            {
                project.Items.Remove(scene);
                throw new ReconcileException(new ToolError(ErrorCode.ProjectConflict, "The project file changed on disk.", "project"));
            }
            catch
            {
                // A failed write (permissions, disk, serialization) must not leave the unsaved scene
                // behind in the live editor.
                project.Items.Remove(scene);
                throw;
            }
            // Bind the new scene without selecting it. Subsequent calls still name their own
            // sceneId rather than inheriting this operation's target or the visible editor.
            LiveEditingSession session = BindScene(scene, inheritDockLayout: true);
            return new ProjectSceneResult(scene, project, session);
        });
    }

    // The new scene, then the project file alone, as the editor's New Scene writes them. The project's other scenes stay
    // as they are on disk: their editors may hold unsaved edits, and a scene that another loaded project shares may have
    // been saved there since this project read it.
    private static void StoreAddedScene(Project project, Scene scene)
    {
        CoreSerializer.StoreToUri(scene, scene.Uri!);
        CoreSerializer.StoreToUri(project, project.Uri!, CoreSerializationMode.Write);
    }

    async ValueTask<SceneRemoval> IProjectSceneRemovalGateway.RemoveSceneAsync(
        Guid sceneId, CancellationToken cancellationToken)
    {
        string? requestProject = RequestProjectFile;
        return await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            Scene scene = FindScene(sceneId, requestProject);
            Project project = scene.FindHierarchicalParent<Project>() ?? throw new SessionUnavailableException();
            Uri? uri = scene.Uri;
            var result = await editorService.RemoveSceneFromProjectAsync(projectService, project, scene, cancellationToken);
            return SceneRemoval.FromResult(result, uri);
        });
    }

    async ValueTask<ExportResult> IProjectPackageGateway.ExportPackageAsync(
        IEditingSession session, DecoderRegistry decoders, string outputPath, CancellationToken cancellationToken)
    {
        return await Dispatcher.UIThread.InvokeAsync(() =>
        {
            Project project = RequireLoadedProject(session);
            RequireNoGesture(project);
            return new ProjectPackageExporter(projectService, editorService).ExportAsync(
                project, outputPath, () => projectService.Sessions.Find(project) is not null, cancellationToken: cancellationToken);
        });
    }

    // Both close the project with its edits saved, change its files, and open it again as it was: shown, or in the background.
    // The scenes keep their IDs, and the undo history ends. The name is that of the file, without its extension.
    internal async Task<ProjectSessionResult> RenameProjectAsync(IEditingSession session, string name)
    {
        string? requestProject = RequestProjectFile;
        return await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            Project project = RequireRenamable(session);
            string file = project.Uri!.LocalPath;
            if (Path.GetFileNameWithoutExtension(file) == name) return AttachToOpenProject(project);

            var refusal = new RenameRefusal();
            using var turns = new TurnsKeptThroughRename(projectService, editorService, file, requestProject);
            string? renamed = await new ProjectDiskRename(projectService, editorService, refusal)
            {
                PromptNewNameAsync = _ => Task.FromResult<string?>(name),
                Renamed = turns.Follow,
                FilesMoved = turns.MoveScenes,
            }.RenameAsync(file);
            return await OpenProjectAsync(renamed ?? throw await RefuseRenameAsync(refusal, file, file));
        });
    }

    internal async Task<(Scene Scene, ProjectSessionResult Opened)> RenameSceneAsync(IEditingSession session, string name)
    {
        string? requestProject = RequestProjectFile;
        return await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            Project project = RequireRenamable(session);
            var scene = (Scene)session.Root;
            Guid id = scene.Id.Value;
            string file = project.Uri!.LocalPath, sceneFile = scene.Uri!.LocalPath;
            if (Path.GetFileNameWithoutExtension(sceneFile) == name) return (scene, AttachToOpenProject(project));

            var refusal = new RenameRefusal();
            using var turns = new TurnsKeptThroughRename(projectService, editorService, file, requestProject);
            string? renamed = await new SceneDiskRename(projectService, editorService, refusal)
            {
                PromptNewNameAsync = _ => Task.FromResult<string?>(name),
                FilesMoved = turns.MoveScenes,
            }.RenameAsync(project, scene);
            if (renamed is null) throw await RefuseRenameAsync(refusal, file, sceneFile);

            ProjectSessionResult opened = await OpenProjectAsync(file);
            return (opened.Project.Items.OfType<Scene>().First(item => item.Id.Value == id), opened);
        });
    }

    // The turns of a project's agents go on when one of them renames it or one of its scenes. A project in the background is closed
    // from the end of the rename until it is loaded again, and would otherwise count as left.
    private sealed class TurnsKeptThroughRename : IDisposable
    {
        private readonly EditorService _editors;
        private readonly AgentThreadSessionHub? _turns;
        private string _file;

        public TurnsKeptThroughRename(ProjectService projects, EditorService editors, string file, string? requestProject)
        {
            (_editors, _file) = (editors, file);
            if (requestProject is not null && FilePathComparison.AreSameCanonicalPath(requestProject, file))
                _turns = editors.AgentWorkspaceHost?.ThreadSessions;
            _turns?.SetReopening(_file, true, scene => FindSceneEditor(projects, editors, _file, scene));
        }

        // A scene's Agent tab can come back later than the project, or not at all.
        private static (bool Exists, IEditorContext? Editor) FindSceneEditor(
            ProjectService projects, EditorService editors, string file, Uri sceneFile)
        {
            if (projects.Sessions.Find(file)?.Project is not { } project)
                return (true, null);
            Scene? scene = project.Items.OfType<Scene>().FirstOrDefault(item => Equals(item.Uri, sceneFile))
                ?? project.Items.OfType<Scene>().FirstOrDefault(item => item.Uri is { IsAbsoluteUri: true, IsFile: true }
                    && sceneFile is { IsAbsoluteUri: true, IsFile: true }
                    && FilePathComparison.AreSameCanonicalPath(item.Uri.LocalPath, sceneFile.LocalPath));
            if (scene is null)
                return (false, null);
            if (projects.IsTransitionAffecting(project))
                return (true, null);

            return editors.GetOrCreateBackgroundTabItem(scene)?.Context.Value is EditViewModel { IsDisposingOrDisposed: false } editor
                && ReferenceEquals(editor.Scene, scene)
                ? (true, editor) : (true, null);
        }

        public void Follow(string file, string renamed)
        {
            if (_turns is null) return;
            _turns.FollowRename(file, renamed);
            _file = renamed;
            _turns.SetReopening(_file, true);
        }

        public void MoveScenes(Func<string, string?> map) => _turns?.MoveScenes(_file, map);

        public void Dispose()
        {
            if (_turns is null) return;
            _turns.SetReopening(_file, false);
            // What could not be opened again is left after all, before a message that waited for it is sent.
            _editors.StopTurnsOfProjectsNotLoaded?.Invoke();
        }
    }

    // A refused rename can have closed the project already, and opens only the shown one again.
    private async Task<ReconcileException> RefuseRenameAsync(RenameRefusal refusal, string projectFile, string target)
    {
        if (projectService.Sessions.Find(projectFile) is null) await projectService.LoadSessionInBackgroundAsync(projectFile);
        return refusal.ToException(target);
    }

    private Project RequireRenamable(IEditingSession session)
    {
        Project project = RequireLoadedProject(session);
        RequireNoGesture(project);
        EditorWorkspace workspace = editorService.WorkspaceFor(project);
        if (workspace.HasActiveOutputOperations || workspace.IsWorktreeMutationActive)
        {
            throw new ReconcileException(new ToolError(
                ErrorCode.WorkspaceBusy, "An export or a change of the project's files is running.", project.Uri?.LocalPath, "Try again when it has ended."));
        }

        return project;
    }

    private void RequireNoGesture(Project project)
    {
        if (AgentRequestEditor.EditorsOf(editorService, project).Any(editor => editor.HistoryManager.IsEditing)) throw new UserEditingException();
    }

    // What the rename tells its user, which is the agent here.
    private sealed class RenameRefusal : INotificationService
    {
        private string? _message;

        public void Show(Beutl.Services.Notification notification) => _message = notification.Message;

        public ReconcileException ToException(string file) => new(new ToolError(
            ErrorCode.ValidationRejected, _message ?? "The project could not be closed for the rename.", file,
            "Nothing was renamed. Another name, or a program that has the files open, can be the reason."));
    }

    async ValueTask<ProjectAssetService.Inspection> ILiveProjectAssetGateway.InspectProjectAssetsAsync(
        Guid? sceneId, CancellationToken cancellationToken)
    {
        string? requestProject = RequestProjectFile;
        return await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var (project, assets) = ResolveProjectAssets(sceneId, requestProject);
            return assets.InspectAsync(project, cancellationToken);
        });
    }

    async ValueTask<ProjectAssetItem[]> ILiveProjectAssetGateway.OrganizeProjectAssetsAsync(
        Guid? sceneId, ProjectAssetAction action, Func<ProjectAssetPreview, ProjectAssetItem[]> select,
        CancellationToken cancellationToken)
    {
        string? requestProject = RequestProjectFile;
        return await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            var (project, assets) = ResolveProjectAssets(sceneId, requestProject);
            ProjectAssetPreview preview = await assets.PreviewAsync(project, cancellationToken);
            ProjectAssetItem[] selected = select(preview);
            await assets.ApplyAsync(project, preview, action, selected, cancellationToken);
            return selected;
        });
    }

    // A scene ID names its project, shown or not, without creating or selecting an editor tab. Without one, the project of
    // the Agent tab thread that makes the request, which the user may have left for another one meanwhile, and otherwise
    // the project the editor shows.
    private (Project Project, ProjectAssetCoordinator Assets) ResolveProjectAssets(Guid? sceneId, string? requestProject)
    {
        Project? project = sceneId is { } id
            ? FindScene(id, requestProject).FindHierarchicalParent<Project>()
            : (requestProject is null ? null : projectService.Sessions.Find(requestProject)?.Project)
              ?? projectService.CurrentProject.Value;
        if (project is null
            || projectService.Sessions.Find(project) is null
            || projectService.IsTransitionAffecting(project)
            || editorService.WorkspaceFor(project).ProjectAssets is not { } assets)
        {
            throw new SessionUnavailableException();
        }

        return (project, assets);
    }

    IProjectVersionControlService? ILiveProjectVersionControlGateway.GetVersionControl(IEditingSession activeSession)
        => activeSession.ReadOnSession(() =>
            editorService.WorkspaceFor(RequireLoadedProject(activeSession)).ProjectVersionControlService.Value);

    async ValueTask<CommitResult> ILiveProjectVersionControlGateway.CommitAsync(
        IEditingSession activeSession, string message, CancellationToken cancellationToken)
    {
        return await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            if (activeSession is not LiveEditingSession live || !live.IsAlive)
                throw new SessionUnavailableException();

            Project project = RequireLoadedProject(activeSession);
            if (editorService.WorkspaceFor(project).VersionControl is not VersionControlCoordinator coordinator)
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

    // The loaded project, shown or not, whose scene the session edits. A session whose scene left the project, or whose
    // project was closed or is in a transition, is unavailable.
    private Project RequireLoadedProject(IEditingSession activeSession)
    {
        if (activeSession.Root is not Scene scene
            || scene.FindHierarchicalParent<Project>() is not { } project
            || projectService.Sessions.Find(project) is null
            || projectService.IsTransitionAffecting(project)
            || !project.Items.Contains(scene))
        {
            throw new SessionUnavailableException();
        }

        return project;
    }

    // The project of the Agent tab thread that makes the request, if any. Read on the request's own flow, before a call
    // moves to the UI thread.
    private static string? RequestProjectFile => AgentTurnHistoryTracker.RequestTurn?.ProjectFile;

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

    // Call only on the UI thread. The scenes of every project loaded in this window, including those whose tabs are
    // closed, the project the editor shows first. While it shows no project, the scenes of its open tabs follow.
    internal IReadOnlyList<LiveScene> GetScenes()
    {
        ProjectSession? shown = projectService.Sessions.ActiveSession.Value;
        var scenes = new List<LiveScene>();
        foreach (ProjectSession session in projectService.Sessions.Sessions.OrderBy(session => !ReferenceEquals(session, shown)))
        {
            bool isShown = ReferenceEquals(session, shown);
            scenes.AddRange(session.Project.Items.OfType<Scene>().Select(scene => new LiveScene(scene, session, isShown)));
        }

        if (shown is null)
        {
            scenes.AddRange(editorService.TabItems.Select(tab => tab.Context.Value).OfType<EditViewModel>()
                .Where(editor => !editor.IsDisposingOrDisposed && editor.Scene is not null)
                .Select(editor => editor.Scene).Distinct()
                .Where(scene => !scenes.Any(listed => ReferenceEquals(listed.Scene, scene)))
                .Select(scene => new LiveScene(scene, null, IsShown: true)));
        }

        return scenes;
    }

    // The scene IDs that name more than one scene listed by GetScenes.
    internal static HashSet<Guid> FindSharedSceneIds(IReadOnlyList<LiveScene> scenes)
        => [.. scenes.GroupBy(entry => entry.Scene.Id.Value).Where(group => group.Count() > 1).Select(group => group.Key)];

    public LiveEditingSession ResolveScene(Guid sceneId)
    {
        string? requestProject = RequestProjectFile;
        return Dispatcher.UIThread.Invoke(() => BindScene(FindScene(sceneId, requestProject)));
    }

    // Call only on the UI thread. The scene sceneId names. Copies of a project, and projects made from one template, keep
    // their scenes' IDs, so one ID can name scenes of several loaded projects. The project of the Agent tab thread that
    // makes the request then decides, and next the project the editor shows, the only one live tools reached before they
    // reached every loaded project. Anything else is refused rather than editing a scene the client did not mean.
    private Scene FindScene(Guid sceneId, string? requestProject)
    {
        LiveScene[] matches = [.. GetScenes().Where(entry => entry.Scene.Id.Value == sceneId)];
        if (matches is [var only])
            return only.Scene;
        if (matches.Length == 0)
            throw SceneUnavailable(sceneId);
        if (requestProject is not null
            && matches.Where(entry => entry.Session?.IsAt(requestProject) == true).ToArray() is [var own])
            return own.Scene;
        if (matches.Where(entry => entry.IsShown).ToArray() is [var shown])
            return shown.Scene;

        string[] projects = [.. matches.Select(entry => entry.Session?.FilePath ?? "a tab outside any project").Distinct()];
        throw new ReconcileException(new ToolError(
            ErrorCode.ValidationRejected,
            projects.Length == 1
                ? $"More than one scene of '{projects[0]}' has the sceneId '{sceneId}'; live MCP cannot select a unique target."
                : $"Scenes of several projects loaded in this Beutl window have the sceneId '{sceneId}' ({string.Join(", ", projects)}): "
                  + "copies of a project, and projects made from one template, keep their scenes' IDs.",
            sceneId.ToString(),
            projects.Length == 1
                ? "Ensure the scenes of the project have unique persisted IDs, then call list_scenes again."
                : "Ask the user to show the project to work on in the editor, or to open the other one in a window of its own "
                  + "(Open in New Window in the project list), then call the tool again."));
    }

    // Only the scenes of this window's projects are addressable. A scene of a project that another window has names that
    // window's instance, so the client can go on there.
    private ReconcileException SceneUnavailable(Guid sceneId)
    {
        foreach ((ProjectService projects, EditorService editors) in projectService.Sessions.Ledger.GetServicesOfOthers(projectService.Sessions))
        {
            if (projects.Sessions.Sessions.FirstOrDefault(session => session.Project.Items.OfType<Scene>().Any(scene => scene.Id.Value == sceneId))
                    is { FilePath: { } projectFile }
                && editors.AgentHost is { IsRunning: true } host)
            {
                return new ReconcileException(new ToolError(
                    ErrorCode.StaleHandle,
                    $"Scene '{sceneId}' belongs to '{projectFile}', which is loaded in {DescribeOtherWindow(host.InstanceId)}.",
                    sceneId.ToString(),
                    $"Pass instanceId '{host.InstanceId}' to work on the scene in the window that has it."));
            }
        }

        return new ReconcileException(new ToolError(
            ErrorCode.StaleHandle,
            $"Scene '{sceneId}' is not available in this Beutl instance.",
            sceneId.ToString(),
            "Call list_scenes on the target instance and pass one of its sceneIds."));
    }
}

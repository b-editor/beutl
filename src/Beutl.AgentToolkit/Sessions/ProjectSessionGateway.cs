using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Reconciliation;
using Beutl.Editor;
using Beutl.Editor.VersionControl;
using Beutl.ProjectSystem;
using Beutl.Services;

namespace Beutl.AgentToolkit.Sessions;

public sealed record ProjectSessionResult(IEditingSession Session, Project Project);

public sealed record ProjectSceneResult(Scene Scene, Project Project, IEditingSession Session);

/// <summary>
/// Host seam for open_project/create_project/add_scene: stdio serves file-backed
/// sessions; the in-app host makes the project the editor's active one and serves it as a live
/// session, leaving the other projects the editor has loaded in the background.
/// </summary>
public interface IProjectSessionGateway
{
    ValueTask<ProjectSessionResult> OpenProjectAsync(string fullPath, CancellationToken cancellationToken = default);

    ValueTask<ProjectSessionResult> CreateProjectAsync(ProjectCreateOptions options, CancellationToken cancellationToken = default);

    // activeSession is the session SessionTools already validated for this request; the gateway must
    // operate on it rather than re-reading the current session, so a concurrent open/create swap
    // cannot retarget add_scene to a different project.
    ValueTask<ProjectSceneResult> AddSceneAsync(IEditingSession activeSession, SceneCreateOptions options, CancellationToken cancellationToken = default);
}

internal interface IProjectSceneRemovalGateway
{
    ValueTask<SceneRemovalResult> RemoveSceneAsync(Guid sceneId, CancellationToken cancellationToken);
}

internal interface ILiveProjectVersionControlGateway
{
    IProjectVersionControlService? GetVersionControl(IEditingSession activeSession);

    ValueTask<CommitResult> CommitAsync(IEditingSession activeSession, string message, CancellationToken cancellationToken);
}

internal interface ILiveProjectAssetGateway
{
    ValueTask<ProjectAssetService.Inspection> InspectProjectAssetsAsync(Guid? sceneId, CancellationToken cancellationToken);

    ValueTask<ProjectAssetItem[]> OrganizeProjectAssetsAsync(Guid? sceneId, ProjectAssetAction action,
        Func<ProjectAssetPreview, ProjectAssetItem[]> select, CancellationToken cancellationToken);
}

// Finds the running Beutl window that has a project loaded, shown or kept in the background.
public interface ILoadedProjectLocator
{
    // The instanceId of a running Beutl window that has the project at fullPath loaded, or null when none has.
    ValueTask<string?> FindInstanceAsync(string fullPath, CancellationToken cancellationToken);
}

public sealed class FileProjectSessionGateway(
    FileSessionSource fileSessions,
    AgentSessionManager sessions,
    ILoadedProjectLocator? liveProjects = null) : IProjectSessionGateway, IProjectSceneRemovalGateway
{
    public async ValueTask<ProjectSessionResult> OpenProjectAsync(string fullPath, CancellationToken cancellationToken = default)
    {
        // The session saves back to this path, so bind it to the file a symlink names.
        string resolved = FilePathComparison.ResolveCanonicalPath(fullPath);
        await RequireNotLoadedLiveAsync(resolved, cancellationToken).ConfigureAwait(false);
        FileEditingSession session = fileSessions.OpenProject(resolved);
        sessions.UseSource(fileSessions);
        return new ProjectSessionResult(session, session.Project);
    }

    // A running Beutl that has the project loaded keeps it in memory, and its next save, or the save when the project is
    // closed or unloaded, writes that copy back over what a file session saved. Such a project is edited live there.
    private async ValueTask RequireNotLoadedLiveAsync(string fullPath, CancellationToken cancellationToken)
    {
        if (liveProjects is null
            || await liveProjects.FindInstanceAsync(fullPath, cancellationToken).ConfigureAwait(false) is not { } instance)
        {
            return;
        }

        throw new ReconcileException(new ToolError(
            ErrorCode.ValidationRejected,
            $"'{fullPath}' is loaded in the running Beutl instance '{instance}'. A file session would save behind that editor, "
            + "whose copy of the project would later be saved over these edits.",
            fullPath,
            $"Pass instanceId '{instance}' to edit the project live there, whether or not its window shows it: "
            + "list_scenes with that instanceId lists its scenes."));
    }

    public async ValueTask<ProjectSessionResult> CreateProjectAsync(ProjectCreateOptions options, CancellationToken cancellationToken = default)
    {
        await RequireNotLoadedLiveAsync(Path.GetFullPath(options.ProjectPath), cancellationToken).ConfigureAwait(false);
        FileEditingSession session = fileSessions.CreateProjectSession(options);
        try
        {
            session.Save(skipConflictCheck: true);
        }
        catch
        {
            // The target could not be written; the previous session must stay current instead of
            // having been swapped out and disposed for a project that never reached disk.
            session.Dispose();
            throw;
        }

        fileSessions.MakeCurrent(session);
        sessions.UseSource(fileSessions);
        return new ProjectSessionResult(session, session.Project);
    }

    public ValueTask<ProjectSceneResult> AddSceneAsync(IEditingSession activeSession, SceneCreateOptions options, CancellationToken cancellationToken = default)
    {
        if (activeSession is not FileEditingSession session)
        {
            throw new InvalidOperationException("add_scene requires a file editing session.");
        }

        Scene scene = null!;
        // Route the add and active-scene switch through the session dispatcher so a concurrent apply_edit
        // cannot observe Project.Items mid-mutation or race SetActiveScene's recording-pipeline swap.
        session.Invoke(() =>
        {
            // Add to the caller's session instead of re-reading the current one: a concurrent
            // open_project/create_project swap between the caller's session lookup and this call must
            // not add the scene to the newly opened project.
            scene = ProjectOperations.AddScene(session.Project, options);
            session.MarkProjectDirty();
            session.SetActiveScene(scene);
        });
        return ValueTask.FromResult(new ProjectSceneResult(scene, session.Project, session));
    }

    ValueTask<SceneRemovalResult> IProjectSceneRemovalGateway.RemoveSceneAsync(Guid sceneId, CancellationToken cancellationToken)
    {
        if (sessions.CurrentSession is not FileEditingSession session)
            throw new SessionUnavailableException();

        return ValueTask.FromResult(session.EditOnSession(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            Scene scene = ProjectOperations.FindScene(session.Project, sceneId);
            SceneRemovalResult result = ProjectPersistence.RemoveScene(
                session.Project, scene, session.HasUnsavedChanges(scene), persist: false);
            if (result == SceneRemovalResult.Removed)
            {
                session.MarkProjectDirty();
                if (ReferenceEquals(session.Scene, scene))
                    session.SetActiveScene(session.Project.Items.OfType<Scene>().First());
            }
            return result;
        }, cancellationToken));
    }
}

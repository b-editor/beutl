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

public sealed class FileProjectSessionGateway(
    FileSessionSource fileSessions,
    AgentSessionManager sessions) : IProjectSessionGateway, IProjectSceneRemovalGateway
{
    public ValueTask<ProjectSessionResult> OpenProjectAsync(string fullPath, CancellationToken cancellationToken = default)
    {
        // The session saves back to this path, so bind it to the file a symlink names.
        string resolved = FilePathComparison.ResolveCanonicalPath(fullPath);
        FileEditingSession session = fileSessions.OpenProject(resolved);
        sessions.UseSource(fileSessions);
        return ValueTask.FromResult(new ProjectSessionResult(session, session.Project));
    }

    public ValueTask<ProjectSessionResult> CreateProjectAsync(ProjectCreateOptions options, CancellationToken cancellationToken = default)
    {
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
        return ValueTask.FromResult(new ProjectSessionResult(session, session.Project));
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

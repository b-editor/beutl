using Beutl.Editor;
using Beutl.Editor.VersionControl;
using Beutl.Media.Decoding;
using Beutl.ProjectSystem;
using Beutl.Services;

namespace Beutl.AgentToolkit.Sessions;

// Warnings are notes for the agent about the opened project, such as a running Beutl that has it loaded too.
public sealed record ProjectSessionResult(IEditingSession Session, Project Project)
{
    public IReadOnlyList<string> Warnings { get; init; } = [];
}

public sealed record ProjectSceneResult(Scene Scene, Project Project, IEditingSession Session);

/// <summary>
/// Host seam for open_project/create_project/add_scene: stdio serves file-backed sessions; the in-app host
/// serves live sessions of the projects the editor has loaded, shown or kept in the background.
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

internal readonly record struct SceneRemoval(SceneRemovalResult Result, string? RetainedSceneFile)
{
    // add_scene reserves a URI before the first save creates a file.
    public static SceneRemoval FromResult(SceneRemovalResult result, Uri? uri)
        => new(result, result == SceneRemovalResult.Removed && uri is { IsFile: true } && File.Exists(uri.LocalPath)
            ? uri.LocalPath
            : null);
}

internal interface IProjectSceneRemovalGateway
{
    ValueTask<SceneRemoval> RemoveSceneAsync(Guid sceneId, CancellationToken cancellationToken);
}

// Writes the project of a session into a package, with the edits that are not saved yet, which it saves.
internal interface IProjectPackageGateway
{
    ValueTask<ExportResult> ExportPackageAsync(
        IEditingSession session, DecoderRegistry decoders, string outputPath, CancellationToken cancellationToken);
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
    ILoadedProjectLocator? liveProjects = null) : IProjectSessionGateway, IProjectSceneRemovalGateway, IProjectPackageGateway
{
    public ValueTask<ProjectSessionResult> OpenProjectAsync(string fullPath, CancellationToken cancellationToken = default)
        => OpenProjectAsync(fullPath, null, cancellationToken);

    // The session edits the scene with sceneId, or the project's first.
    internal async ValueTask<ProjectSessionResult> OpenProjectAsync(string fullPath, Guid? sceneId, CancellationToken cancellationToken)
    {
        // The session saves back to this path, so bind it to the file a symlink names.
        string resolved = FilePathComparison.ResolveCanonicalPath(fullPath);
        IReadOnlyList<string> warnings = await WarnIfLoadedLiveAsync(resolved, cancellationToken).ConfigureAwait(false);
        FileEditingSession session = fileSessions.OpenProject(resolved, sceneId);
        sessions.UseSource(fileSessions);
        return new ProjectSessionResult(session, session.Project) { Warnings = warnings };
    }

    // A running Beutl that has the project loaded keeps its own copy in memory, and saves that copy later. The agent may
    // still work on the files; this tells it how to have that editor read them again.
    private async ValueTask<IReadOnlyList<string>> WarnIfLoadedLiveAsync(string fullPath, CancellationToken cancellationToken)
    {
        if (liveProjects is null
            || await liveProjects.FindInstanceAsync(fullPath, cancellationToken).ConfigureAwait(false) is not { } instance)
        {
            return [];
        }

        return
        [
            $"The running Beutl instance '{instance}' has this project loaded and keeps its own copy in memory, which it saves later. "
            + $"After saving here, call reload_from_disk with instanceId '{instance}' and each changed scene's sceneId so that "
            + $"editor reads the files again; or pass instanceId '{instance}' to edit the project live there."
        ];
    }

    public async ValueTask<ProjectSessionResult> CreateProjectAsync(ProjectCreateOptions options, CancellationToken cancellationToken = default)
    {
        IReadOnlyList<string> warnings =
            await WarnIfLoadedLiveAsync(Path.GetFullPath(options.ProjectPath), cancellationToken).ConfigureAwait(false);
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
        return new ProjectSessionResult(session, session.Project) { Warnings = warnings };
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

    async ValueTask<ExportResult> IProjectPackageGateway.ExportPackageAsync(
        IEditingSession session, DecoderRegistry decoders, string outputPath, CancellationToken cancellationToken)
    {
        if (session is not FileEditingSession file) throw new SessionUnavailableException();

        // The package is made of the files, so no other call edits, saves or moves the project until it is there.
        return await Task.Run(() => file.EditOnSession(() =>
        {
            if (file.IsDirty) file.Save(skipConflictCheck: false);
            return ProjectPackageService.Current.ExportAsync(
                file.Project, file.Fonts, decoders, outputPath, cancellationToken: cancellationToken).GetAwaiter().GetResult();
        }, cancellationToken), cancellationToken).ConfigureAwait(false);
    }

    ValueTask<SceneRemoval> IProjectSceneRemovalGateway.RemoveSceneAsync(Guid sceneId, CancellationToken cancellationToken)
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
            return SceneRemoval.FromResult(result, scene.Uri);
        }, cancellationToken));
    }
}

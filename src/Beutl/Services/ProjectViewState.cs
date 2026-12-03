using System.Text.Json.Nodes;
using Beutl.Editor;
using Beutl.Logging;
using Microsoft.Extensions.Logging;

namespace Beutl.Services;

// The project's counterpart of a scene's view state: the scene on screen when the project closed, so that the project
// opens on that scene again, and whether the sidebar was open with it. It is kept in the view-state folder of the
// project's .beutl folder, which version control and exported packages leave out, so writing it needs no project-file
// lease, even while a worktree mutation runs, and the project file's format does not change.
internal static class ProjectViewState
{
    private const string SelectedSceneKey = "selected-scene";
    private const string ProjectListExpandedKey = "project-list-expanded";
    private static readonly ILogger s_logger = Log.CreateLogger(typeof(ProjectViewState));
    // Each save reads the state and writes it back with one value changed; closing handlers save from several threads.
    private static readonly Lock s_writeLock = new();

    internal static string GetPath(string projectFile)
        => EditorConstants.GetProjectSidecarPath(projectFile, EditorConstants.ViewStateFolder, ".config");

    internal static void SaveSelectedScene(Project project, ProjectItem scene)
    {
        if (project.Uri is not { IsFile: true } projectUri || scene.Uri is not { IsFile: true } sceneUri)
            return;

        string projectFile = projectUri.LocalPath;
        try
        {
            // Relative to the project, so the project still finds the scene after its folder moves.
            string relativePath = Path.GetRelativePath(Path.GetDirectoryName(projectFile)!, sceneUri.LocalPath)
                .Replace(Path.DirectorySeparatorChar, '/');
            Save(projectFile, SelectedSceneKey, relativePath);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // The project closes either way, and opens on its last scene next time.
            s_logger.LogWarning(ex, "Failed to save the selected scene of {Project}.", projectFile);
        }
    }

    // Records whether the sidebar is open with the project, for the next time the project becomes active.
    internal static void SaveProjectListExpanded(string projectFile, bool expanded)
    {
        try
        {
            Save(projectFile, ProjectListExpandedKey, expanded);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // The sidebar then opens with the project as it was last used.
            s_logger.LogWarning(ex, "Failed to save the sidebar state of {Project}.", projectFile);
        }
    }

    // Whether the sidebar was open with the project, or null when that was never recorded.
    internal static bool? FindProjectListExpanded(string projectFile)
    {
        try
        {
            return Read(projectFile) is { } state
                   && state.TryGetPropertyValueAsJsonValue(ProjectListExpandedKey, out bool expanded)
                ? expanded
                : null;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            s_logger.LogWarning(ex, "Failed to read the sidebar state of {Project}.", projectFile);
            return null;
        }
    }

    // Keeps whatever else the state holds, so the scene and the sidebar do not overwrite each other. A state that
    // cannot be read is started over.
    private static void Save(string projectFile, string key, JsonNode? value)
    {
        string file = GetPath(projectFile);
        lock (s_writeLock)
        {
            JsonObject state;
            try
            {
                state = Read(projectFile) ?? [];
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                s_logger.LogDebug(ex, "Starting the view state of {Project} over.", projectFile);
                state = [];
            }

            state[key] = value;
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            state.JsonSave(file);
        }
    }

    // The state as an object, or null when there is none or it is not an object.
    private static JsonObject? Read(string projectFile)
    {
        string file = GetPath(projectFile);
        if (!File.Exists(file))
            return null;

        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
        return JsonNode.Parse(stream) as JsonObject;
    }

    // The scene to open the project on, or null when none was saved or the project no longer holds it.
    internal static ProjectItem? FindSelectedScene(Project project)
    {
        if (project.Uri is not { IsFile: true } projectUri)
            return null;

        string projectFile = projectUri.LocalPath;
        try
        {
            if (Read(projectFile) is not { } state
                || !state.TryGetPropertyValueAsJsonValue(SelectedSceneKey, out string? relativePath)
                || string.IsNullOrWhiteSpace(relativePath))
            {
                return null;
            }

            FilePathComparison.ResolutionContext paths = FilePathComparison.CreateResolutionContext();
            string selected = paths.ResolveCanonicalPath(
                Path.GetFullPath(relativePath, Path.GetDirectoryName(projectFile)!));
            return project.Items.FirstOrDefault(item => item.Uri is { IsFile: true } uri
                && string.Equals(paths.ResolveCanonicalPath(uri.LocalPath), selected, StringComparison.Ordinal));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // A state that cannot be read must not keep the project from opening; it opens on its last scene.
            s_logger.LogWarning(ex, "Failed to read the selected scene of {Project}.", projectFile);
            return null;
        }
    }

    // Updates the stored selected-scene path when that scene is renamed, so reopening the project still opens on it.
    internal static void UpdateSelectedScenePath(string projectFile, string oldSceneFile, string newSceneFile)
    {
        try
        {
            string projectDir = Path.GetDirectoryName(projectFile) ?? string.Empty;
            string oldFull = Path.GetFullPath(oldSceneFile);
            string file = GetPath(projectFile);
            lock (s_writeLock)
            {
                JsonObject? state = Read(projectFile);
                if (state is null
                    || !state.TryGetPropertyValueAsJsonValue(SelectedSceneKey, out string? storedRelative)
                    || string.IsNullOrWhiteSpace(storedRelative))
                {
                    return;
                }

                string storedFull = Path.GetFullPath(storedRelative, projectDir);
                if (!string.Equals(storedFull, oldFull, PathBoundary.Comparison))
                    return;

                string newRelative = Path.GetRelativePath(projectDir, Path.GetFullPath(newSceneFile))
                    .Replace(Path.DirectorySeparatorChar, '/');
                state[SelectedSceneKey] = newRelative;
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                state.JsonSave(file);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            s_logger.LogWarning(ex, "Failed to update the selected scene path of {Project}.", projectFile);
        }
    }
}

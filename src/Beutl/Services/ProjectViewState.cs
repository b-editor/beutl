using System.Text.Json.Nodes;
using Avalonia.Controls;
using Beutl.Editor;
using Beutl.Logging;
using Microsoft.Extensions.Logging;

namespace Beutl.Services;

// Where a window was, in the units of the main window's saved bounds: the position in screen pixels and the size in
// device-independent units. For a maximized or full-screen window they are those of that state, and only tell the screen.
internal readonly record struct SavedWindowBounds(int X, int Y, int Width, int Height, WindowState State);

// A scene that had a window of its own when its project closed (#5306). The scene's file is a full path. Bounds is null for a
// window that was minimized, which has none to go by.
internal sealed record SavedSceneWindow(string SceneFile, SavedWindowBounds? Bounds);

// The project's counterpart of a scene's view state: the scene on screen when the project closed, so that the project
// opens on that scene again, the scenes that had windows of their own then, with their places, and whether the sidebar was
// open with it. It is kept in the view-state folder of the project's .beutl folder, which version control and exported
// packages leave out, so writing it needs no project-file lease, even while a worktree mutation runs, and the project file's
// format does not change.
internal static class ProjectViewState
{
    private const string SelectedSceneKey = "selected-scene";
    private const string SceneWindowsKey = "scene-windows";
    private const string ProjectListExpandedKey = "project-list-expanded";
    private static readonly ILogger s_logger = Log.CreateLogger(typeof(ProjectViewState));

    // Each save reads the state and writes it back with one value changed; closing handlers save from several threads.
    private static readonly Lock s_writeLock = new();

    internal static string GetPath(string projectFile) =>
        EditorConstants.GetProjectSidecarPath(projectFile, EditorConstants.ViewStateFolder, ".config");

    internal static void SaveSelectedScene(Project project, ProjectItem scene)
    {
        if (project.Uri is not { IsFile: true } projectUri || scene.Uri is not { IsFile: true } sceneUri)
            return;

        string projectFile = projectUri.LocalPath;
        try
        {
            Save(projectFile, SelectedSceneKey, ToRelativePath(projectFile, sceneUri.LocalPath));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // The project closes either way, and opens on its last scene next time.
            s_logger.LogWarning(ex, "Failed to save the selected scene of {Project}.", projectFile);
        }
    }

    // Records the scenes of the project that have windows of their own, for the next time the project opens. With none, the
    // state is left as a project without them has it, without the key.
    internal static void SaveSceneWindows(string projectFile, IReadOnlyList<SavedSceneWindow> windows)
    {
        try
        {
            JsonArray? entries = null;
            if (windows.Count > 0)
                entries = [.. windows.Select(window => ToJson(projectFile, window))];

            Save(projectFile, SceneWindowsKey, entries);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // The project closes either way, and shows every scene in its main window next time.
            s_logger.LogWarning(ex, "Failed to save the scene windows of {Project}.", projectFile);
        }
    }

    private static JsonObject ToJson(string projectFile, SavedSceneWindow window)
    {
        var entry = new JsonObject { ["scene"] = ToRelativePath(projectFile, window.SceneFile) };
        if (window.Bounds is { } bounds)
        {
            entry["x"] = bounds.X;
            entry["y"] = bounds.Y;
            entry["width"] = bounds.Width;
            entry["height"] = bounds.Height;
            entry["state"] = bounds.State switch
            {
                WindowState.Maximized => "maximized",
                WindowState.FullScreen => "full-screen",
                _ => "normal",
            };
        }

        return entry;
    }

    // The scenes that had windows of their own when the project last closed, in the order they were saved. An entry that
    // cannot be read is left out, and a state without the key, as an older Beutl writes it, has none.
    internal static IReadOnlyList<SavedSceneWindow> FindSceneWindows(string projectFile)
    {
        try
        {
            if (Read(projectFile) is not { } state || state[SceneWindowsKey] is not JsonArray entries)
                return [];

            var windows = new List<SavedSceneWindow>(entries.Count);
            foreach (JsonNode? node in entries)
            {
                if (node is JsonObject entry && FromJson(projectFile, entry) is { } window)
                    windows.Add(window);
            }

            return windows;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // A state that cannot be read must not keep the project from opening; it shows every scene in its main window.
            s_logger.LogWarning(ex, "Failed to read the scene windows of {Project}.", projectFile);
            return [];
        }
    }

    private static SavedSceneWindow? FromJson(string projectFile, JsonObject entry)
    {
        if (
            !entry.TryGetPropertyValueAsJsonValue("scene", out string? relativePath)
            || string.IsNullOrWhiteSpace(relativePath)
        )
            return null;

        string sceneFile = ToFullPath(projectFile, relativePath);
        // Without the whole of its bounds the window opens beside the main window, as one opened by the user does.
        if (
            !entry.TryGetPropertyValueAsJsonValue("x", out int x)
            || !entry.TryGetPropertyValueAsJsonValue("y", out int y)
            || !entry.TryGetPropertyValueAsJsonValue("width", out int width)
            || !entry.TryGetPropertyValueAsJsonValue("height", out int height)
        )
        {
            return new SavedSceneWindow(sceneFile, null);
        }

        entry.TryGetPropertyValueAsJsonValue("state", out string? state);
        WindowState windowState = state switch
        {
            "maximized" => WindowState.Maximized,
            "full-screen" => WindowState.FullScreen,
            _ => WindowState.Normal,
        };
        return new SavedSceneWindow(sceneFile, new SavedWindowBounds(x, y, width, height, windowState));
    }

    // Relative to the project, so the project still finds the scene after its folder moves.
    private static string ToRelativePath(string projectFile, string sceneFile) =>
        Path.GetRelativePath(Path.GetDirectoryName(projectFile)!, sceneFile).Replace(Path.DirectorySeparatorChar, '/');

    private static string ToFullPath(string projectFile, string relativePath) =>
        Path.GetFullPath(relativePath, Path.GetDirectoryName(projectFile)!);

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
            return
                Read(projectFile) is { } state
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
    // cannot be read is started over. A null value removes the key, and writes nothing when the key is not there.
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

            if (value is null)
            {
                if (!state.Remove(key))
                    return;
            }
            else
            {
                state[key] = value;
            }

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

    // The full path of the scene the project opens on, as saved, without loading the project; null when none was saved.
    // Throws when the state cannot be read.
    internal static string? ReadSelectedSceneFile(string projectFile)
    {
        if (
            Read(projectFile) is not { } state
            || !state.TryGetPropertyValueAsJsonValue(SelectedSceneKey, out string? relativePath)
            || string.IsNullOrWhiteSpace(relativePath)
        )
        {
            return null;
        }

        return ToFullPath(projectFile, relativePath);
    }

    // The scene to open the project on, or null when none was saved or the project no longer holds it.
    internal static ProjectItem? FindSelectedScene(Project project)
    {
        if (project.Uri is not { IsFile: true } projectUri)
            return null;

        string projectFile = projectUri.LocalPath;
        try
        {
            if (ReadSelectedSceneFile(projectFile) is not { } sceneFile)
                return null;

            FilePathComparison.ResolutionContext paths = FilePathComparison.CreateResolutionContext();
            string selected = paths.ResolveCanonicalPath(sceneFile);
            return project.Items.FirstOrDefault(item =>
                item.Uri is { IsFile: true } uri
                && string.Equals(paths.ResolveCanonicalPath(uri.LocalPath), selected, StringComparison.Ordinal)
            );
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // A state that cannot be read must not keep the project from opening; it opens on its last scene.
            s_logger.LogWarning(ex, "Failed to read the selected scene of {Project}.", projectFile);
            return null;
        }
    }

    // Updates the stored paths of a scene that is renamed, as the selected scene and as one with a window of its own, so that
    // reopening the project still finds it.
    internal static void UpdateRenamedScenePath(string projectFile, string oldSceneFile, string newSceneFile)
    {
        try
        {
            string projectDir = Path.GetDirectoryName(projectFile) ?? string.Empty;
            string oldFull = Path.GetFullPath(oldSceneFile);
            string newRelative = ToRelativePath(projectFile, Path.GetFullPath(newSceneFile));
            string file = GetPath(projectFile);
            lock (s_writeLock)
            {
                if (Read(projectFile) is not { } state)
                    return;

                bool IsRenamed(string? storedRelative) =>
                    !string.IsNullOrWhiteSpace(storedRelative)
                    && string.Equals(Path.GetFullPath(storedRelative, projectDir), oldFull, PathBoundary.Comparison);

                bool changed = false;
                if (state.TryGetPropertyValueAsJsonValue(SelectedSceneKey, out string? selected) && IsRenamed(selected))
                {
                    state[SelectedSceneKey] = newRelative;
                    changed = true;
                }

                if (state[SceneWindowsKey] is JsonArray entries)
                {
                    foreach (JsonObject entry in entries.OfType<JsonObject>())
                    {
                        if (entry.TryGetPropertyValueAsJsonValue("scene", out string? scene) && IsRenamed(scene))
                        {
                            entry["scene"] = newRelative;
                            changed = true;
                        }
                    }
                }

                if (!changed)
                    return;

                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                state.JsonSave(file);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            s_logger.LogWarning(
                ex,
                "Failed to update the path of a renamed scene in the view state of {Project}.",
                projectFile
            );
        }
    }
}

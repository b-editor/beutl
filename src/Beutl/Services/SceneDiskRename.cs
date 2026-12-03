using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Beutl.Configuration;
using Beutl.Editor;
using Beutl.Logging;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Beutl.Services;

// What renaming a scene on disk moves: Path is the scene's own folder when IsFolder is set,
// otherwise the scene file alone.
internal sealed record SceneDiskRenameTarget(string SceneFile, string Path, bool IsFolder);

internal enum SceneDiskRenameOutcome
{
    Renamed,
    Missing,
    Changed,
    Conflict,
}

// Renames a scene on disk (its own folder and .scene file when laid out as <name>/<name>.scene, otherwise
// the .scene file alone), updates the scene's Name property, the parent project's items reference, the
// scene's view-state file, ProjectViewState's selected-scene path, and RecentFiles.
internal sealed class SceneDiskRename(ProjectService projectService, EditorService editorService)
{
    private static readonly ILogger s_logger = Log.CreateLogger<SceneDiskRename>();

    private static readonly EnumerationOptions s_folderScan = new()
    {
        RecurseSubdirectories = true,
        AttributesToSkip = FileAttributes.ReparsePoint,
        MatchCasing = MatchCasing.CaseInsensitive,
        IgnoreInaccessible = false,
    };

    private INotificationService Notifications => editorService.AppServices.GetRequiredService<INotificationService>();

    private ViewConfig ViewConfig => editorService.AppServices.GetRequiredService<GlobalConfiguration>().ViewConfig;

    // Test seam: shows the rename dialog and returns its result.
    internal Func<FAContentDialog, Task<FAContentDialogResult>> ConfirmAsync { get; set; } =
        static dialog => dialog.ShowAsync();

    // Test seam: replaces the dialog prompt directly when set.
    internal Func<SceneDiskRenameTarget, Task<string?>>? PromptNewNameAsync { get; set; }

    public async Task<string?> RenameAsync(Project? project, Scene scene)
    {
        ArgumentNullException.ThrowIfNull(scene);
        if (scene.Uri is not { IsFile: true } sceneUri)
        {
            Notifications.ShowInformation(Strings.RenameScene, MessageStrings.FileDoesNotExist);
            return null;
        }

        string sceneFile = Path.GetFullPath(sceneUri.LocalPath);
        bool ownedByProject = project is { Uri.IsFile: true } && project.Items.Contains(scene);
        string? projectFile = ownedByProject ? Path.GetFullPath(project!.Uri!.LocalPath) : null;

        IReadOnlyList<string> protectedFolders = ProjectDiskDeletion.GetProtectedFolders();
        SceneDiskRenameTarget? target = await Task.Run(() => Resolve(sceneFile, projectFile, protectedFolders));
        if (target is null)
        {
            Notifications.ShowInformation(Strings.RenameScene, MessageStrings.FileDoesNotExist);
            return null;
        }

        string? newName = await AskNewNameAsync(target);
        if (string.IsNullOrWhiteSpace(newName))
            return null;

        string currentName = Path.GetFileNameWithoutExtension(target.SceneFile);
        if (string.Equals(newName, currentName, StringComparison.Ordinal))
            return null;

        if (!DocumentRenameHelpers.IsValidFileSystemName(newName))
        {
            Notifications.ShowError(Strings.RenameScene, MessageStrings.InvalidString);
            return null;
        }

        return ownedByProject
            ? await RenameProjectSceneAsync(projectFile!, target, newName, protectedFolders)
            : await RenameStandaloneSceneAsync(scene, target, newName, protectedFolders);
    }

    private async Task<string?> RenameProjectSceneAsync(
        string projectFile,
        SceneDiskRenameTarget target,
        string newName,
        IReadOnlyList<string> protectedFolders)
    {
        EditorWorkspace ownWorkspace = editorService.WorkspaceForFile(projectFile);
        if (ownWorkspace.HasActiveOutputOperations || ownWorkspace.IsWorktreeMutationActive)
        {
            Notifications.ShowError(Strings.RenameScene, MessageStrings.ProjectBusyCannotRename);
            return null;
        }

        await using ProjectService.ProjectTransitionScope transition =
            await projectService.BeginRenameTransitionAsync(this);

        ProjectSession? session = projectService.Sessions.Find(projectFile);
        if (session is null)
        {
            Notifications.ShowError(Strings.RenameScene, MessageStrings.OperationFailed);
            return null;
        }

        bool wasActive = ReferenceEquals(projectService.Sessions.ActiveSession.Value, session);
        IDisposable? lifecycleActivity = wasActive
            ? ownWorkspace.BeginLifecycleActivity(ProjectLifecycleActivity.RenamingScene)
            : null;
        try
        {
            try
            {
                await transition.CloseSessionAsync(session, ProjectService.ProjectCloseIntent.SaveChanges);
            }
            catch (ProjectCloseAbortedException)
            {
                return null;
            }

            if (projectService.Sessions.Find(projectFile) is not null)
                return null;

            if (IsInUse(target))
            {
                if (wasActive)
                    await TryReopenProjectAsync(transition, projectFile);
                return null;
            }

            EditorWorkspace activeWorkspace = editorService.ActiveWorkspace.Value;
            using IDisposable? projectWorkspace = ownWorkspace.TryBeginWorktreeMutation();
            using IDisposable? workspace = projectWorkspace is null
                ? null
                : ownWorkspace.SharesReservationsWith(activeWorkspace)
                    ? projectWorkspace
                    : ReferenceEquals(activeWorkspace, editorService.ShellWorkspace)
                        ? activeWorkspace.TryBeginWorktreeMutation()
                        : activeWorkspace.TryHoldEditorFileOpens();
            if (workspace is null || projectWorkspace is null)
            {
                Notifications.ShowError(Strings.RenameScene, MessageStrings.ProjectBusyCannotRename);
                if (wasActive)
                {
                    if (!ReferenceEquals(workspace, projectWorkspace))
                        workspace?.Dispose();
                    projectWorkspace?.Dispose();
                    await TryReopenProjectAsync(transition, projectFile);
                }

                return null;
            }

            (string newSceneFile, _) = ComputeDestination(target, newName);
            SceneDiskRenameOutcome outcome;
            try
            {
                outcome = await Task.Run(() =>
                    RenameIfUnchanged(target.SceneFile, projectFile, target, newName, protectedFolders));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
            {
                s_logger.LogError(ex, "Failed to rename scene {Path} to {NewName}.", target.Path, newName);
                Notifications.ShowError(Strings.RenameScene, ex.Message);
                if (wasActive)
                {
                    if (!ReferenceEquals(workspace, projectWorkspace))
                        workspace.Dispose();
                    projectWorkspace.Dispose();
                    await TryReopenProjectAsync(transition, projectFile);
                }

                return null;
            }

            if (outcome != SceneDiskRenameOutcome.Renamed)
            {
                ReportNonSuccessOutcome(outcome);
                if (wasActive)
                {
                    if (!ReferenceEquals(workspace, projectWorkspace))
                        workspace.Dispose();
                    projectWorkspace.Dispose();
                    await TryReopenProjectAsync(transition, projectFile);
                }

                return null;
            }

            DocumentRenameHelpers.UpdateRecentPathsForSceneRename(ViewConfig, target.SceneFile, newSceneFile);

            if (!ReferenceEquals(workspace, projectWorkspace))
                workspace.Dispose();
            projectWorkspace.Dispose();

            if (wasActive)
                await TryReopenProjectAsync(transition, projectFile);

            return newSceneFile;
        }
        finally
        {
            lifecycleActivity?.Dispose();
        }
    }

    private async Task<string?> RenameStandaloneSceneAsync(
        Scene scene,
        SceneDiskRenameTarget target,
        string newName,
        IReadOnlyList<string> protectedFolders)
    {
        EditorWorkspace shell = editorService.ShellWorkspace;
        if (shell.HasActiveOutputOperations || shell.IsWorktreeMutationActive)
        {
            Notifications.ShowError(Strings.RenameScene, MessageStrings.ProjectBusyCannotRename);
            return null;
        }

        if (!editorService.TryGetTabItem(scene, out EditorTabItem? tabItem))
            return null;

        bool wasSelected = ReferenceEquals(editorService.SelectedTabItem.Value, tabItem);
        await editorService.CloseTabItem(tabItem);
        if (editorService.TabItems.Contains(tabItem))
            return null;

        string? renamedFile = null;
        await projectService.RunExclusiveOfTransitionsAsync(async () =>
        {
            if (IsInUse(target))
            {
                ReopenStandaloneScene(target.SceneFile, wasSelected);
                return;
            }

            EditorWorkspace activeWorkspace = editorService.ActiveWorkspace.Value;
            using IDisposable? mutation = shell.TryBeginWorktreeMutation();
            using IDisposable? activeHold = mutation is null
                ? null
                : ReferenceEquals(activeWorkspace, shell)
                    ? mutation
                    : activeWorkspace.TryHoldEditorFileOpens();
            if (mutation is null || activeHold is null)
            {
                Notifications.ShowError(Strings.RenameScene, MessageStrings.ProjectBusyCannotRename);
                if (!ReferenceEquals(activeHold, mutation))
                    activeHold?.Dispose();
                mutation?.Dispose();
                ReopenStandaloneScene(target.SceneFile, wasSelected);
                return;
            }

            (string newSceneFile, _) = ComputeDestination(target, newName);
            SceneDiskRenameOutcome outcome;
            try
            {
                outcome = await Task.Run(() =>
                    RenameIfUnchanged(target.SceneFile, projectFile: null, target, newName, protectedFolders));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
            {
                s_logger.LogError(ex, "Failed to rename standalone scene {Path} to {NewName}.", target.Path, newName);
                Notifications.ShowError(Strings.RenameScene, ex.Message);
                if (!ReferenceEquals(activeHold, mutation))
                    activeHold.Dispose();
                mutation.Dispose();
                ReopenStandaloneScene(target.SceneFile, wasSelected);
                return;
            }

            if (outcome != SceneDiskRenameOutcome.Renamed)
            {
                ReportNonSuccessOutcome(outcome);
                if (!ReferenceEquals(activeHold, mutation))
                    activeHold.Dispose();
                mutation.Dispose();
                if (outcome != SceneDiskRenameOutcome.Missing)
                    ReopenStandaloneScene(target.SceneFile, wasSelected);
                return;
            }

            DocumentRenameHelpers.UpdateRecentPathsForSceneRename(ViewConfig, target.SceneFile, newSceneFile);
            if (!ReferenceEquals(activeHold, mutation))
                activeHold.Dispose();
            mutation.Dispose();

            ReopenStandaloneScene(newSceneFile, wasSelected);
            renamedFile = newSceneFile;
        });

        return renamedFile;
    }

    private void ReopenStandaloneScene(string sceneFile, bool activate)
    {
        try
        {
            if (!File.Exists(sceneFile))
                return;

            ProjectItem item = CoreSerializer.RestoreFromUri<ProjectItem>(UriHelper.CreateFromPath(sceneFile));
            if (activate)
                editorService.ActivateTabItem(item);
            else
                editorService.GetOrCreateBackgroundTabItem(item);
        }
        catch (Exception ex)
        {
            s_logger.LogError(ex, "Failed to reopen standalone scene after rename. File: {File}", sceneFile);
        }
    }

    internal static SceneDiskRenameTarget? Resolve(
        string sceneFile,
        string? projectFile,
        IReadOnlyCollection<string> protectedFolders)
    {
        if (!File.Exists(sceneFile))
            return null;

        string? folder = Path.GetDirectoryName(sceneFile);
        return folder is not null && IsScenesOwnFolder(sceneFile, folder, projectFile, protectedFolders)
            ? new SceneDiskRenameTarget(sceneFile, folder, IsFolder: true)
            : new SceneDiskRenameTarget(sceneFile, sceneFile, IsFolder: false);
    }

    internal static (string NewSceneFile, string NewPath) ComputeDestination(
        SceneDiskRenameTarget target,
        string newName)
    {
        string newFileName = $"{newName}.{EditorConstants.SceneFileExtension}";
        if (target.IsFolder)
        {
            string parent = Path.GetDirectoryName(target.Path)
                ?? throw new IOException($"Cannot determine parent directory of '{target.Path}'.");
            string newFolder = Path.Combine(parent, newName);
            return (Path.Combine(newFolder, newFileName), newFolder);
        }
        else
        {
            string dir = Path.GetDirectoryName(target.SceneFile)
                ?? throw new IOException($"Cannot determine directory of '{target.SceneFile}'.");
            string newFile = Path.Combine(dir, newFileName);
            return (newFile, newFile);
        }
    }

    internal static SceneDiskRenameOutcome RenameIfUnchanged(
        string sceneFile,
        string? projectFile,
        SceneDiskRenameTarget confirmed,
        string newName,
        IReadOnlyCollection<string> protectedFolders)
    {
        if (!DocumentRenameHelpers.IsValidFileSystemName(newName))
            throw new ArgumentException(MessageStrings.InvalidString, nameof(newName));

        SceneDiskRenameTarget? current = Resolve(sceneFile, projectFile, protectedFolders);
        if (current is null)
            return SceneDiskRenameOutcome.Missing;

        if (current != confirmed)
            return SceneDiskRenameOutcome.Changed;

        (string newSceneFile, string newPath) = ComputeDestination(current, newName);
        if (DocumentRenameHelpers.HasPathConflict(current.Path, newPath))
            return SceneDiskRenameOutcome.Conflict;

        if (current.IsFolder)
        {
            string innerSource = Path.Combine(current.Path, Path.GetFileName(current.SceneFile));
            string innerTarget = Path.Combine(current.Path, Path.GetFileName(newSceneFile));
            if (DocumentRenameHelpers.HasPathConflict(innerSource, innerTarget))
                return SceneDiskRenameOutcome.Conflict;
        }

        // Read and prepare JSON updates before mutating disk so corrupt files fail cleanly without touching disk.
        byte[] originalSceneBytes = File.ReadAllBytes(current.SceneFile);
        JsonObject sceneJson = ParseJsonObject(originalSceneBytes, current.SceneFile);
        sceneJson[nameof(CoreObject.Name)] = newName;

        JsonObject? updatedProjectJson = null;
        if (projectFile is not null)
        {
            byte[] originalProjectBytes = File.ReadAllBytes(projectFile);
            JsonObject projectJson = ParseJsonObject(originalProjectBytes, projectFile);
            if (TryRewriteProjectItemReference(projectJson, projectFile, current.SceneFile, newSceneFile))
                updatedProjectJson = projectJson;
        }

        string oldStem = Path.GetFileNameWithoutExtension(current.SceneFile);
        string movedSceneSource = current.IsFolder
            ? Path.Combine(newPath, Path.GetFileName(current.SceneFile))
            : current.SceneFile;
        bool folderMoved = false;
        bool sceneFileMoved = false;
        bool sceneJsonWritten = false;
        try
        {
            if (current.IsFolder)
            {
                DocumentRenameHelpers.MoveEntry(current.Path, newPath, isDirectory: true);
                folderMoved = true;
            }

            DocumentRenameHelpers.MoveEntry(movedSceneSource, newSceneFile, isDirectory: false);
            sceneFileMoved = true;

            sceneJson.JsonSave(newSceneFile);
            sceneJsonWritten = true;

            if (projectFile is not null && updatedProjectJson is not null)
                updatedProjectJson.JsonSave(projectFile);
        }
        catch
        {
            if (sceneJsonWritten)
            {
                try { File.WriteAllBytes(newSceneFile, originalSceneBytes); }
                catch (Exception rollbackEx) { s_logger.LogError(rollbackEx, "Failed to restore scene JSON during rollback."); }
            }

            if (sceneFileMoved)
            {
                try { DocumentRenameHelpers.MoveEntry(newSceneFile, movedSceneSource, isDirectory: false); }
                catch (Exception rollbackEx) { s_logger.LogError(rollbackEx, "Failed to roll back scene file move."); }
            }

            if (folderMoved)
            {
                try { DocumentRenameHelpers.MoveEntry(newPath, current.Path, isDirectory: true); }
                catch (Exception rollbackEx) { s_logger.LogError(rollbackEx, "Failed to roll back scene folder move."); }
            }

            throw;
        }

        // Best-effort sidecar updates after the core rename succeeded.
        MoveSceneViewState(newSceneFile, oldStem, newName);
        if (projectFile is not null)
            ProjectViewState.UpdateSelectedScenePath(projectFile, current.SceneFile, newSceneFile);

        return SceneDiskRenameOutcome.Renamed;
    }

    private static JsonObject ParseJsonObject(byte[] bytes, string path)
    {
        using var stream = new MemoryStream(bytes, writable: false);
        return JsonNode.Parse(stream) as JsonObject
               ?? throw new JsonException($"'{path}' is not a JSON object.");
    }

    private static bool TryRewriteProjectItemReference(
        JsonObject projectJson,
        string projectFile,
        string oldSceneFile,
        string newSceneFile)
    {
        if (projectJson["items"] is not JsonArray items)
            return false;

        Uri projectUri = UriHelper.CreateFromPath(projectFile);
        Uri newSceneUri = UriHelper.CreateFromPath(newSceneFile);
        string oldFull = Path.GetFullPath(oldSceneFile);
        string canonicalOld = FilePathComparison.ResolveCanonicalPath(oldFull);
        string replacement = UriHelper.ToPersistedReference(UriHelper.ToSerializedUri(newSceneUri, projectUri));

        bool changed = false;
        for (int i = 0; i < items.Count; i++)
        {
            if (items[i] is not JsonValue value || !value.TryGetValue(out string? raw) || string.IsNullOrWhiteSpace(raw))
                continue;

            Uri resolved;
            try
            {
                resolved = UriHelper.ResolvePersistedReference(raw, projectUri);
            }
            catch (JsonException)
            {
                continue;
            }

            if (!resolved.IsFile)
                continue;

            string resolvedFull = Path.GetFullPath(resolved.LocalPath);
            bool matches = string.Equals(resolvedFull, oldFull, PathBoundary.Comparison);
            if (!matches)
            {
                try
                {
                    matches = string.Equals(
                        FilePathComparison.ResolveCanonicalPath(resolvedFull),
                        canonicalOld,
                        StringComparison.Ordinal);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
                {
                }
            }

            if (matches)
            {
                items[i] = replacement;
                changed = true;
            }
        }

        return changed;
    }

    private static void MoveSceneViewState(string newSceneFile, string oldStem, string newStem)
    {
        try
        {
            string sceneDir = Path.GetDirectoryName(newSceneFile) ?? string.Empty;
            string viewStateDir = Path.Combine(sceneDir, EditorConstants.BeutlFolder, EditorConstants.ViewStateFolder);
            string oldConfig = Path.Combine(viewStateDir, $"{oldStem}.config");
            string newConfig = Path.Combine(viewStateDir, $"{newStem}.config");
            DocumentRenameHelpers.TryMoveSidecarFile(oldConfig, newConfig);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            s_logger.LogWarning(ex, "Failed to move scene view state for {Scene}.", newSceneFile);
        }
    }

    private static bool IsScenesOwnFolder(
        string sceneFile,
        string folder,
        string? projectFile,
        IReadOnlyCollection<string> protectedFolders)
    {
        if (Path.GetDirectoryName(folder) is null
            || !string.Equals(
                Path.GetFileName(folder),
                Path.GetFileNameWithoutExtension(sceneFile),
                StringComparison.Ordinal))
        {
            return false;
        }

        try
        {
            if (DocumentRenameHelpers.IsLink(folder)
                || DocumentRenameHelpers.IsLink(sceneFile)
                || protectedFolders.Any(path => FilePathComparison.IsSameOrDescendant(folder, path)))
            {
                return false;
            }

            if (projectFile is not null && FilePathComparison.IsSameOrDescendant(folder, projectFile))
                return false;

            // A folder holding any project file or another scene file is shared.
            if (Directory.EnumerateFiles(folder, $"*.{EditorConstants.ProjectFileExtension}", s_folderScan).Any())
                return false;

            return Directory
                .EnumerateFiles(folder, $"*.{EditorConstants.SceneFileExtension}", s_folderScan)
                .All(file => FilePathComparison.AreSameCanonicalPath(file, sceneFile));
        }
        catch (Exception ex) when (ex is IOException
                                   or UnauthorizedAccessException
                                   or ArgumentException
                                   or NotSupportedException)
        {
            s_logger.LogWarning(ex, "Could not inspect the scene folder {Folder}.", folder);
            return false;
        }
    }

    private async Task<string?> AskNewNameAsync(SceneDiskRenameTarget target)
    {
        if (PromptNewNameAsync is { } prompt)
            return await prompt(target);

        string currentName = Path.GetFileNameWithoutExtension(target.SceneFile);
        FAContentDialog dialog = DocumentRenameHelpers.CreateRenameDialog(
            title: Strings.RenameScene,
            description: target.IsFolder
                ? MessageStrings.RenameSceneFolderDescription
                : MessageStrings.RenameSceneFileDescription,
            currentName: currentName,
            sourcePath: target.Path,
            destinationFor: name => ComputeDestination(target, name).NewPath,
            previewPathFor: name => ComputeDestination(target, name).NewSceneFile,
            out TextBox nameBox);

        FAContentDialogResult result = await ConfirmAsync(dialog);
        return result == FAContentDialogResult.Primary ? nameBox.Text : null;
    }

    private async Task TryReopenProjectAsync(ProjectService.ProjectTransitionScope transition, string projectFile)
    {
        try
        {
            await transition.OpenProjectAsync(projectFile);
        }
        catch (Exception ex)
        {
            s_logger.LogError(ex, "Failed to reopen project after scene rename. File: {File}", projectFile);
        }
    }

    private void ReportNonSuccessOutcome(SceneDiskRenameOutcome outcome)
    {
        switch (outcome)
        {
            case SceneDiskRenameOutcome.Missing:
                Notifications.ShowInformation(Strings.RenameScene, MessageStrings.FileDoesNotExist);
                break;
            case SceneDiskRenameOutcome.Conflict:
                Notifications.ShowError(Strings.RenameScene, MessageStrings.AlreadyExists);
                break;
            case SceneDiskRenameOutcome.Changed:
                Notifications.ShowError(Strings.RenameScene, MessageStrings.OperationFailed);
                break;
        }
    }

    private bool IsInUse(SceneDiskRenameTarget target)
    {
        try
        {
            if (!editorService.IsFileInUse(target.Path, target.IsFolder))
                return false;

            Notifications.ShowError(Strings.RenameScene, MessageStrings.SceneInUseCannotRename);
        }
        catch (Exception ex)
        {
            s_logger.LogWarning(ex, "Could not verify whether {Path} is in use.", target.Path);
            Notifications.ShowError(Strings.RenameScene, MessageStrings.OperationFailed);
        }

        return true;
    }
}

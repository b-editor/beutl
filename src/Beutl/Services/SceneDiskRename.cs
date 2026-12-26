using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Beutl.Configuration;
using Beutl.Editor;
using Beutl.Editor.Components.Helpers;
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

// Renames a scene on disk (its own folder and .scene file when laid out as <name>/<name>.scene, otherwise
// the .scene file alone), updates the scene's Name property, the parent project's items reference, the
// scene's view-state file, ProjectViewState's selected-scene path, and RecentFiles.
internal sealed class SceneDiskRename(ProjectService projectService, EditorService editorService)
{
    private static readonly ILogger s_logger = Log.CreateLogger<SceneDiskRename>();

    private INotificationService Notifications => editorService.AppServices.GetRequiredService<INotificationService>();

    private ViewConfig ViewConfig => editorService.AppServices.GetRequiredService<GlobalConfiguration>().ViewConfig;

    // Test seam: shows the rename dialog and returns its result. Without it the dialog shows in the window of the scene.
    internal Func<FAContentDialog, Task<FAContentDialogResult>>? ConfirmAsync { get; set; }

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

        // In the window that shows the scene, which can be one of its own.
        IEditorWindowHost dialogHost =
            editorService.TryGetTabItem(scene, out EditorTabItem? tab) && tab.Context.Value is IEditorWindowHost editor
                ? editor
                : editorService;
        string? newName = await AskNewNameAsync(target, dialogHost);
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
        IReadOnlyList<string> protectedFolders
    )
    {
        EditorWorkspace ownWorkspace = editorService.WorkspaceForFile(projectFile);
        if (ownWorkspace.HasActiveOutputOperations || ownWorkspace.IsWorktreeMutationActive)
        {
            Notifications.ShowError(Strings.RenameScene, MessageStrings.ProjectBusyCannotRename);
            return null;
        }

        await using ProjectService.ProjectTransitionScope transition = await projectService.BeginRenameTransitionAsync(
            this
        );

        // Until the project is open again, no other window opens a project that uses the scene, or replaces files
        // around it.
        await transition.HoldOpeningsAsync();
        if (!transition.TryKeepFile(projectFile))
        {
            Notifications.ShowError(Strings.RenameScene, MessageStrings.ProjectBusyCannotRename);
            return null;
        }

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

            using IDisposable? reservation = editorService.TryReserveForFileChange(ownWorkspace);
            if (reservation is null)
            {
                Notifications.ShowError(Strings.RenameScene, MessageStrings.ProjectBusyCannotRename);
                if (wasActive)
                    await TryReopenProjectAsync(transition, projectFile);

                return null;
            }

            (string newSceneFile, _) = ComputeDestination(target, newName);
            DocumentRenameOutcome outcome;
            try
            {
                outcome = await Task.Run(() =>
                    RenameIfUnchanged(target.SceneFile, projectFile, target, newName, protectedFolders)
                );
            }
            catch (Exception ex)
                when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
            {
                s_logger.LogError(ex, "Failed to rename scene {Path} to {NewName}.", target.Path, newName);
                Notifications.ShowError(Strings.RenameScene, ex.Message);
                if (wasActive)
                {
                    reservation.Dispose();
                    await TryReopenProjectAsync(transition, projectFile);
                }

                return null;
            }

            if (outcome != DocumentRenameOutcome.Renamed)
            {
                DocumentRenameHelpers.ReportFailure(Notifications, Strings.RenameScene, outcome);
                if (wasActive)
                {
                    reservation.Dispose();
                    await TryReopenProjectAsync(transition, projectFile);
                }

                return null;
            }

            DocumentRenameHelpers.UpdateRecentPathsForSceneRename(ViewConfig, target.SceneFile, newSceneFile);
            // A window of the scene's own waits for it under its new name.
            editorService.MoveDetachedScenes(
                DocumentRenameHelpers.CreatePathMap(target.SceneFile, newSceneFile, isFolder: false)
            );

            reservation.Dispose();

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
        IReadOnlyList<string> protectedFolders
    )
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
        await projectService.RunExclusiveOfOpeningsAsync(async () =>
        {
            if (IsInUse(target))
            {
                ReopenStandaloneScene(target.SceneFile, wasSelected);
                return;
            }

            using IDisposable? reservation = editorService.TryReserveForFileChange(shell);
            if (reservation is null)
            {
                Notifications.ShowError(Strings.RenameScene, MessageStrings.ProjectBusyCannotRename);
                ReopenStandaloneScene(target.SceneFile, wasSelected);
                return;
            }

            (string newSceneFile, _) = ComputeDestination(target, newName);
            DocumentRenameOutcome outcome;
            try
            {
                outcome = await Task.Run(() =>
                    RenameIfUnchanged(target.SceneFile, projectFile: null, target, newName, protectedFolders)
                );
            }
            catch (Exception ex)
                when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
            {
                s_logger.LogError(ex, "Failed to rename standalone scene {Path} to {NewName}.", target.Path, newName);
                Notifications.ShowError(Strings.RenameScene, ex.Message);
                reservation.Dispose();
                ReopenStandaloneScene(target.SceneFile, wasSelected);
                return;
            }

            if (outcome != DocumentRenameOutcome.Renamed)
            {
                DocumentRenameHelpers.ReportFailure(Notifications, Strings.RenameScene, outcome);
                reservation.Dispose();
                if (outcome != DocumentRenameOutcome.Missing)
                    ReopenStandaloneScene(target.SceneFile, wasSelected);
                return;
            }

            DocumentRenameHelpers.UpdateRecentPathsForSceneRename(ViewConfig, target.SceneFile, newSceneFile);
            reservation.Dispose();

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
        IReadOnlyCollection<string> protectedFolders
    )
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
        string newName
    ) =>
        DocumentRenameHelpers.ComputeDestination(
            target.SceneFile,
            target.Path,
            target.IsFolder,
            newName,
            EditorConstants.SceneFileExtension
        );

    internal static DocumentRenameOutcome RenameIfUnchanged(
        string sceneFile,
        string? projectFile,
        SceneDiskRenameTarget confirmed,
        string newName,
        IReadOnlyCollection<string> protectedFolders
    )
    {
        if (!DocumentRenameHelpers.IsValidFileSystemName(newName))
            throw new ArgumentException(MessageStrings.InvalidString, nameof(newName));

        SceneDiskRenameTarget? current = Resolve(sceneFile, projectFile, protectedFolders);
        if (current is null)
            return DocumentRenameOutcome.Missing;

        if (current != confirmed)
            return DocumentRenameOutcome.Changed;

        (string newSceneFile, string newPath) = ComputeDestination(current, newName);
        if (
            DocumentRenameHelpers.HasRenameConflict(
                current.SceneFile,
                current.Path,
                current.IsFolder,
                newSceneFile,
                newPath
            )
        )
        {
            return DocumentRenameOutcome.Conflict;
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
                try
                {
                    DocumentRenameHelpers.WriteBytesAtomically(newSceneFile, originalSceneBytes);
                }
                catch (Exception rollbackEx)
                {
                    s_logger.LogError(rollbackEx, "Failed to restore scene JSON during rollback.");
                }
            }

            if (sceneFileMoved)
            {
                try
                {
                    DocumentRenameHelpers.MoveEntry(newSceneFile, movedSceneSource, isDirectory: false);
                }
                catch (Exception rollbackEx)
                {
                    s_logger.LogError(rollbackEx, "Failed to roll back scene file move.");
                }
            }

            if (folderMoved)
            {
                try
                {
                    DocumentRenameHelpers.MoveEntry(newPath, current.Path, isDirectory: true);
                }
                catch (Exception rollbackEx)
                {
                    s_logger.LogError(rollbackEx, "Failed to roll back scene folder move.");
                }
            }

            throw;
        }

        // Best-effort sidecar updates after the core rename succeeded.
        MoveSceneViewState(newSceneFile, oldStem, newName);
        if (projectFile is not null)
            ProjectViewState.UpdateRenamedScenePath(projectFile, current.SceneFile, newSceneFile);

        return DocumentRenameOutcome.Renamed;
    }

    private static JsonObject ParseJsonObject(byte[] bytes, string path)
    {
        using var stream = new MemoryStream(bytes, writable: false);
        return JsonNode.Parse(stream) as JsonObject ?? throw new JsonException($"'{path}' is not a JSON object.");
    }

    private static bool TryRewriteProjectItemReference(
        JsonObject projectJson,
        string projectFile,
        string oldSceneFile,
        string newSceneFile
    )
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
            if (
                items[i] is not JsonValue value
                || !value.TryGetValue(out string? raw)
                || string.IsNullOrWhiteSpace(raw)
            )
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
                        StringComparison.Ordinal
                    );
                }
                catch (Exception ex)
                    when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException
                    ) { }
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
        IReadOnlyCollection<string> protectedFolders
    )
    {
        if (
            Path.GetDirectoryName(folder) is null
            || !string.Equals(
                Path.GetFileName(folder),
                Path.GetFileNameWithoutExtension(sceneFile),
                StringComparison.Ordinal
            )
        )
        {
            return false;
        }

        try
        {
            if (
                DocumentRenameHelpers.IsLink(folder)
                || DocumentRenameHelpers.IsLink(sceneFile)
                || protectedFolders.Any(path => FilePathComparison.IsSameOrDescendant(folder, path))
            )
            {
                return false;
            }

            if (projectFile is not null && FilePathComparison.IsSameOrDescendant(folder, projectFile))
                return false;

            // A folder holding any project file or another scene file is shared.
            if (
                Directory
                    .EnumerateFiles(
                        folder,
                        $"*.{EditorConstants.ProjectFileExtension}",
                        DocumentRenameHelpers.s_folderScan
                    )
                    .Any()
            )
                return false;

            if (
                !Directory
                    .EnumerateFiles(
                        folder,
                        $"*.{EditorConstants.SceneFileExtension}",
                        DocumentRenameHelpers.s_folderScan
                    )
                    .All(file => FilePathComparison.AreSameCanonicalPath(file, sceneFile))
            )
            {
                return false;
            }

            // Keep the folder in place when another scene or element in the project references files inside it.
            if (projectFile is not null && HasExternalProjectReferences(folder, projectFile))
                return false;

            return true;
        }
        catch (Exception ex)
            when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            s_logger.LogWarning(ex, "Could not inspect the scene folder {Folder}.", folder);
            return false;
        }
    }

    private static bool HasExternalProjectReferences(string folder, string projectFile)
    {
        try
        {
            string canonicalFolder = FilePathComparison.ResolveCanonicalPath(folder);
            var pending = new Queue<string>();
            var visited = new HashSet<string>(StringComparer.Ordinal);

            string? projectDir = Path.GetDirectoryName(projectFile);
            if (!string.IsNullOrEmpty(projectDir) && Directory.Exists(projectDir))
            {
                foreach (
                    string doc in Directory.EnumerateFiles(
                        projectDir,
                        $"*.{EditorConstants.SceneFileExtension}",
                        DocumentRenameHelpers.s_folderScan
                    )
                )
                    pending.Enqueue(doc);

                foreach (
                    string doc in Directory.EnumerateFiles(
                        projectDir,
                        $"*.{EditorConstants.ElementFileExtension}",
                        DocumentRenameHelpers.s_folderScan
                    )
                )
                    pending.Enqueue(doc);
            }

            if (File.Exists(projectFile))
            {
                Uri projectUri = UriHelper.CreateFromPath(projectFile);
                using var stream = new FileStream(
                    projectFile,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete
                );
                using var projectDoc = JsonDocument.Parse(stream);
                if (
                    projectDoc.RootElement.ValueKind == JsonValueKind.Object
                    && projectDoc.RootElement.TryGetProperty("items", out JsonElement items)
                    && items.ValueKind == JsonValueKind.Array
                )
                {
                    foreach (JsonElement item in items.EnumerateArray())
                    {
                        if (item.ValueKind != JsonValueKind.String)
                            continue;

                        string? itemPath = TryResolveLocalPath(
                            item.GetString(),
                            projectUri,
                            requirePathIndicator: false
                        );
                        if (itemPath is null)
                            continue;

                        pending.Enqueue(itemPath);
                        if (
                            HasExtension(itemPath, EditorConstants.SceneFileExtension)
                            && Path.GetDirectoryName(itemPath) is { Length: > 0 } sceneDir
                            && Directory.Exists(sceneDir)
                            && !FilePathComparison.IsSameOrDescendantCanonicalPath(
                                canonicalFolder,
                                FilePathComparison.ResolveCanonicalPath(sceneDir)
                            )
                        )
                        {
                            foreach (
                                string elem in Directory.EnumerateFiles(
                                    sceneDir,
                                    $"*.{EditorConstants.ElementFileExtension}",
                                    DocumentRenameHelpers.s_folderScan
                                )
                            )
                                pending.Enqueue(elem);
                        }
                    }
                }
            }

            while (pending.TryDequeue(out string? docPath))
            {
                if (!File.Exists(docPath))
                    continue;

                string canonicalDoc = FilePathComparison.ResolveCanonicalPath(docPath);
                if (
                    FilePathComparison.IsSameOrDescendantCanonicalPath(canonicalFolder, canonicalDoc)
                    || !visited.Add(canonicalDoc)
                )
                    continue;

                using var stream = new FileStream(
                    docPath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete
                );
                using var json = JsonDocument.Parse(stream);
                Uri baseUri = UriHelper.CreateFromPath(docPath);
                bool isScene = HasExtension(docPath, EditorConstants.SceneFileExtension);

                if (
                    JsonReferencesFolder(
                        json.RootElement,
                        baseUri,
                        canonicalFolder,
                        pending,
                        isSceneRoot: isScene,
                        inFingerprintsObject: false
                    )
                )
                    return true;
            }

            return false;
        }
        catch (Exception ex)
            when (ex
                    is IOException
                        or UnauthorizedAccessException
                        or JsonException
                        or ArgumentException
                        or NotSupportedException
            )
        {
            s_logger.LogWarning(
                ex,
                "Could not verify external references to scene folder {Folder}; keeping folder in place.",
                folder
            );
            return true;
        }
    }

    private static bool JsonReferencesFolder(
        JsonElement node,
        Uri baseUri,
        string canonicalFolder,
        Queue<string> pending,
        bool isSceneRoot,
        bool inFingerprintsObject
    )
    {
        switch (node.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (JsonProperty member in node.EnumerateObject())
                {
                    // The scene's Elements include/exclude values are globs, not file paths.
                    if (isSceneRoot && member.NameEquals("Elements") && member.Value.ValueKind == JsonValueKind.Object)
                        continue;

                    if (
                        isSceneRoot
                        && member.NameEquals("MediaFingerprintFile")
                        && member.Value.ValueKind == JsonValueKind.String
                    )
                    {
                        string? fpPath = TryResolveLocalPath(
                            member.Value.GetString(),
                            baseUri,
                            requirePathIndicator: false
                        );
                        if (fpPath is not null)
                        {
                            if (
                                FilePathComparison.IsSameOrDescendantCanonicalPath(
                                    canonicalFolder,
                                    FilePathComparison.ResolveCanonicalPath(fpPath)
                                )
                            )
                                return true;

                            pending.Enqueue(fpPath);
                        }

                        continue;
                    }

                    if (inFingerprintsObject)
                    {
                        string? keyPath = TryResolveLocalPath(member.Name, baseUri, requirePathIndicator: true);
                        if (
                            keyPath is not null
                            && FilePathComparison.IsSameOrDescendantCanonicalPath(
                                canonicalFolder,
                                FilePathComparison.ResolveCanonicalPath(keyPath)
                            )
                        )
                        {
                            return true;
                        }
                    }

                    if (
                        JsonReferencesFolder(
                            member.Value,
                            baseUri,
                            canonicalFolder,
                            pending,
                            isSceneRoot: false,
                            inFingerprintsObject: member.NameEquals("Fingerprints")
                        )
                    )
                    {
                        return true;
                    }
                }

                return false;

            case JsonValueKind.Array:
                foreach (JsonElement child in node.EnumerateArray())
                {
                    if (
                        JsonReferencesFolder(
                            child,
                            baseUri,
                            canonicalFolder,
                            pending,
                            isSceneRoot: false,
                            inFingerprintsObject: false
                        )
                    )
                        return true;
                }

                return false;

            case JsonValueKind.String:
                string? targetPath = TryResolveLocalPath(node.GetString(), baseUri, requirePathIndicator: true);
                if (targetPath is null)
                    return false;

                string canonicalTarget = FilePathComparison.ResolveCanonicalPath(targetPath);
                if (FilePathComparison.IsSameOrDescendantCanonicalPath(canonicalFolder, canonicalTarget))
                    return true;

                if (IsProjectDocument(targetPath))
                    pending.Enqueue(targetPath);

                return false;

            default:
                return false;
        }
    }

    private static string? TryResolveLocalPath(string? value, Uri baseUri, bool requirePathIndicator)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        if (
            requirePathIndicator
            && !value.Contains('/')
            && !value.Contains('\\')
            && !value.StartsWith("file:", StringComparison.OrdinalIgnoreCase)
        )
        {
            return null;
        }

        Uri resolved;
        try
        {
            resolved = UriHelper.ResolvePersistedReference(value, baseUri);
        }
        catch (JsonException)
        {
            return null;
        }

        if (!resolved.IsFile)
            return null;

        try
        {
            return Path.GetFullPath(resolved.LocalPath);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    private static bool IsProjectDocument(string path) =>
        HasExtension(path, EditorConstants.SceneFileExtension)
        || HasExtension(path, EditorConstants.ElementFileExtension);

    private static bool HasExtension(string path, string extension) =>
        Path.GetExtension(path).Equals("." + extension, StringComparison.OrdinalIgnoreCase);

    private async Task<string?> AskNewNameAsync(SceneDiskRenameTarget target, IEditorWindowHost dialogHost)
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
            out TextBox nameBox
        );

        FAContentDialogResult result = ConfirmAsync is { } confirm
            ? await confirm(dialog)
            : await dialog.ShowForAsync(dialogHost);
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

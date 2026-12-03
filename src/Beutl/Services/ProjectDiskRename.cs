using Avalonia.Controls;
using Beutl.Configuration;
using Beutl.Editor;
using Beutl.Logging;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Beutl.Services;

// What renaming a project on disk moves: Path is the project's own folder when IsFolder is set,
// otherwise the project file alone.
internal sealed record ProjectDiskRenameTarget(string ProjectFile, string Path, bool IsFolder);

internal enum ProjectDiskRenameOutcome
{
    Renamed,
    Missing,
    Changed,
    Conflict,
}

// Renames a project on disk (its own folder and .bep file when laid out as <name>/<name>.bep, otherwise
// the .bep file alone) along with its sidecars (.palettes.json, thumbnail, view-state) and updates
// recent-project entries. Loaded projects are saved, closed, renamed, and reopened when they were active.
internal sealed class ProjectDiskRename(ProjectService projectService, EditorService editorService)
{
    private static readonly ILogger s_logger = Log.CreateLogger<ProjectDiskRename>();

    private static readonly EnumerationOptions s_projectScan = new()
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
    internal Func<ProjectDiskRenameTarget, Task<string?>>? PromptNewNameAsync { get; set; }

    public async Task<string?> RenameAsync(string projectFile)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectFile);
        projectFile = Path.GetFullPath(projectFile);
        IReadOnlyList<string> protectedFolders = ProjectDiskDeletion.GetProtectedFolders();
        ProjectDiskRenameTarget? target = await Task.Run(() => Resolve(projectFile, protectedFolders));
        if (target is null)
        {
            Notifications.ShowInformation(Strings.RenameProject, MessageStrings.FileDoesNotExist);
            return null;
        }

        string? newName = await AskNewNameAsync(target);
        if (string.IsNullOrWhiteSpace(newName))
            return null;

        string currentName = Path.GetFileNameWithoutExtension(target.ProjectFile);
        if (string.Equals(newName, currentName, StringComparison.Ordinal))
            return null;

        if (!DocumentRenameHelpers.IsValidFileSystemName(newName))
        {
            Notifications.ShowError(Strings.RenameProject, MessageStrings.InvalidString);
            return null;
        }

        // Check upfront whether the project is loaded so we can fail fast before closing if an export is active.
        EditorWorkspace ownWorkspace = editorService.WorkspaceForFile(projectFile);
        if (ownWorkspace.HasActiveOutputOperations || ownWorkspace.IsWorktreeMutationActive)
        {
            Notifications.ShowError(Strings.RenameProject, MessageStrings.ProjectBusyCannotRename);
            return null;
        }

        await using ProjectService.ProjectTransitionScope transition =
            await projectService.BeginRenameTransitionAsync(this);

        ProjectSession? session = projectService.Sessions.Find(projectFile);
        bool wasActive = session is not null
            && ReferenceEquals(projectService.Sessions.ActiveSession.Value, session);

        IDisposable? lifecycleActivity = wasActive
            ? ownWorkspace.BeginLifecycleActivity(ProjectLifecycleActivity.RenamingProject)
            : null;
        try
        {
            if (session is not null)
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
            }

            if (IsInUse(target))
            {
                if (wasActive)
                    await TryReopenAsync(transition, projectFile);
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
                Notifications.ShowError(Strings.RenameProject, MessageStrings.ProjectBusyCannotRename);
                if (wasActive)
                {
                    // Release reservations before reopening.
                    if (!ReferenceEquals(workspace, projectWorkspace))
                        workspace?.Dispose();
                    projectWorkspace?.Dispose();
                    await TryReopenAsync(transition, projectFile);
                }

                return null;
            }

            (string newProjectFile, _) = ComputeDestination(target, newName);
            ProjectDiskRenameOutcome outcome;
            try
            {
                outcome = await Task.Run(() => RenameIfUnchanged(projectFile, target, newName, protectedFolders));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                s_logger.LogError(ex, "Failed to rename project {Path} to {NewName}.", target.Path, newName);
                Notifications.ShowError(Strings.RenameProject, ex.Message);
                if (wasActive)
                {
                    if (!ReferenceEquals(workspace, projectWorkspace))
                        workspace.Dispose();
                    projectWorkspace.Dispose();
                    await TryReopenAsync(transition, projectFile);
                }

                return null;
            }

            if (outcome != ProjectDiskRenameOutcome.Renamed)
            {
                ReportNonSuccessOutcome(outcome);
                if (wasActive && outcome != ProjectDiskRenameOutcome.Missing)
                {
                    if (!ReferenceEquals(workspace, projectWorkspace))
                        workspace.Dispose();
                    projectWorkspace.Dispose();
                    await TryReopenAsync(transition, projectFile);
                }

                return null;
            }

            DocumentRenameHelpers.UpdateRecentPathsForProjectRename(
                ViewConfig, target.ProjectFile, newProjectFile, target.IsFolder);

            // Release workspace reservations before reopening the renamed project.
            if (!ReferenceEquals(workspace, projectWorkspace))
                workspace.Dispose();
            projectWorkspace.Dispose();

            if (wasActive)
                await TryReopenAsync(transition, newProjectFile);

            return newProjectFile;
        }
        finally
        {
            lifecycleActivity?.Dispose();
        }
    }

    internal static ProjectDiskRenameTarget? Resolve(
        string projectFile,
        IReadOnlyCollection<string> protectedFolders)
    {
        if (!File.Exists(projectFile))
            return null;

        string? folder = Path.GetDirectoryName(projectFile);
        return folder is not null && IsProjectsOwnFolder(projectFile, folder, protectedFolders)
            ? new ProjectDiskRenameTarget(projectFile, folder, IsFolder: true)
            : new ProjectDiskRenameTarget(projectFile, projectFile, IsFolder: false);
    }

    internal static (string NewProjectFile, string NewPath) ComputeDestination(
        ProjectDiskRenameTarget target,
        string newName)
    {
        string newFileName = $"{newName}.{EditorConstants.ProjectFileExtension}";
        if (target.IsFolder)
        {
            string parent = Path.GetDirectoryName(target.Path)
                ?? throw new IOException($"Cannot determine parent directory of '{target.Path}'.");
            string newFolder = Path.Combine(parent, newName);
            return (Path.Combine(newFolder, newFileName), newFolder);
        }
        else
        {
            string dir = Path.GetDirectoryName(target.ProjectFile)
                ?? throw new IOException($"Cannot determine directory of '{target.ProjectFile}'.");
            string newFile = Path.Combine(dir, newFileName);
            return (newFile, newFile);
        }
    }

    internal static ProjectDiskRenameOutcome RenameIfUnchanged(
        string projectFile,
        ProjectDiskRenameTarget confirmed,
        string newName,
        IReadOnlyCollection<string> protectedFolders)
    {
        if (!DocumentRenameHelpers.IsValidFileSystemName(newName))
            throw new ArgumentException(MessageStrings.InvalidString, nameof(newName));

        ProjectDiskRenameTarget? current = Resolve(projectFile, protectedFolders);
        if (current is null)
            return ProjectDiskRenameOutcome.Missing;

        if (current != confirmed)
            return ProjectDiskRenameOutcome.Changed;

        (string newProjectFile, string newPath) = ComputeDestination(current, newName);
        if (DocumentRenameHelpers.HasPathConflict(current.Path, newPath))
            return ProjectDiskRenameOutcome.Conflict;

        if (current.IsFolder)
        {
            string innerSource = Path.Combine(current.Path, Path.GetFileName(current.ProjectFile));
            string innerTarget = Path.Combine(current.Path, Path.GetFileName(newProjectFile));
            if (DocumentRenameHelpers.HasPathConflict(innerSource, innerTarget))
                return ProjectDiskRenameOutcome.Conflict;
        }

        RenameOnDisk(current, newProjectFile, newPath);
        return ProjectDiskRenameOutcome.Renamed;
    }

    private static void RenameOnDisk(ProjectDiskRenameTarget target, string newProjectFile, string newPath)
    {
        if (target.IsFolder)
        {
            // Move the folder first: if an external handle locks anything inside, nothing is partially renamed.
            DocumentRenameHelpers.MoveEntry(target.Path, newPath, isDirectory: true);
            string movedProjectFile = Path.Combine(newPath, Path.GetFileName(target.ProjectFile));
            try
            {
                DocumentRenameHelpers.MoveEntry(movedProjectFile, newProjectFile, isDirectory: false);
            }
            catch
            {
                try
                {
                    DocumentRenameHelpers.MoveEntry(newPath, target.Path, isDirectory: true);
                }
                catch (Exception rollbackEx)
                {
                    s_logger.LogError(rollbackEx, "Failed to roll back project folder rename from {NewPath} to {OldPath}.", newPath, target.Path);
                }

                throw;
            }

            MoveProjectSidecars(movedProjectFile, newProjectFile);
        }
        else
        {
            DocumentRenameHelpers.MoveEntry(target.ProjectFile, newProjectFile, isDirectory: false);
            MoveProjectSidecars(target.ProjectFile, newProjectFile);
        }
    }

    private static void MoveProjectSidecars(string oldProjectFile, string newProjectFile)
    {
        TryMoveSidecar(ProjectColorPaletteFile.GetPath(oldProjectFile), ProjectColorPaletteFile.GetPath(newProjectFile));
        TryMoveSidecar(ProjectThumbnailService.GetPath(oldProjectFile), ProjectThumbnailService.GetPath(newProjectFile));
        TryMoveSidecar(ProjectViewState.GetPath(oldProjectFile), ProjectViewState.GetPath(newProjectFile));
    }

    private static void TryMoveSidecar(string source, string destination)
    {
        try
        {
            DocumentRenameHelpers.TryMoveSidecarFile(source, destination);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            s_logger.LogWarning(ex, "Failed to move project sidecar from {Source} to {Destination}.", source, destination);
        }
    }

    private static bool IsProjectsOwnFolder(
        string projectFile,
        string folder,
        IReadOnlyCollection<string> protectedFolders)
    {
        if (Path.GetDirectoryName(folder) is null
            || !string.Equals(
                Path.GetFileName(folder),
                Path.GetFileNameWithoutExtension(projectFile),
                StringComparison.Ordinal))
        {
            return false;
        }

        try
        {
            if (DocumentRenameHelpers.IsLink(folder)
                || DocumentRenameHelpers.IsLink(projectFile)
                || protectedFolders.Any(path => FilePathComparison.IsSameOrDescendant(folder, path)))
            {
                return false;
            }

            return Directory
                .EnumerateFiles(folder, $"*.{EditorConstants.ProjectFileExtension}", s_projectScan)
                .All(file => FilePathComparison.AreSameCanonicalPath(file, projectFile));
        }
        catch (Exception ex) when (ex is IOException
                                   or UnauthorizedAccessException
                                   or ArgumentException
                                   or NotSupportedException)
        {
            s_logger.LogWarning(ex, "Could not inspect the project folder {Folder}.", folder);
            return false;
        }
    }

    private async Task<string?> AskNewNameAsync(ProjectDiskRenameTarget target)
    {
        if (PromptNewNameAsync is { } prompt)
            return await prompt(target);

        string currentName = Path.GetFileNameWithoutExtension(target.ProjectFile);
        FAContentDialog dialog = DocumentRenameHelpers.CreateRenameDialog(
            title: Strings.RenameProject,
            description: target.IsFolder
                ? MessageStrings.RenameProjectFolderDescription
                : MessageStrings.RenameProjectFileDescription,
            currentName: currentName,
            sourcePath: target.Path,
            destinationFor: name => ComputeDestination(target, name).NewPath,
            previewPathFor: name => ComputeDestination(target, name).NewProjectFile,
            out TextBox nameBox);

        FAContentDialogResult result = await ConfirmAsync(dialog);
        return result == FAContentDialogResult.Primary ? nameBox.Text : null;
    }

    private async Task TryReopenAsync(ProjectService.ProjectTransitionScope transition, string projectFile)
    {
        try
        {
            await transition.OpenProjectAsync(projectFile);
        }
        catch (Exception ex)
        {
            s_logger.LogError(ex, "Failed to reopen project after rename. File: {File}", projectFile);
        }
    }

    private void ReportNonSuccessOutcome(ProjectDiskRenameOutcome outcome)
    {
        switch (outcome)
        {
            case ProjectDiskRenameOutcome.Missing:
                Notifications.ShowInformation(Strings.RenameProject, MessageStrings.FileDoesNotExist);
                break;
            case ProjectDiskRenameOutcome.Conflict:
                Notifications.ShowError(Strings.RenameProject, MessageStrings.AlreadyExists);
                break;
            case ProjectDiskRenameOutcome.Changed:
                Notifications.ShowError(Strings.RenameProject, MessageStrings.OperationFailed);
                break;
        }
    }

    private bool IsInUse(ProjectDiskRenameTarget target)
    {
        try
        {
            if (!editorService.IsFileInUse(target.Path, target.IsFolder))
                return false;

            Notifications.ShowError(Strings.RenameProject, MessageStrings.ProjectInUseCannotRename);
        }
        catch (Exception ex)
        {
            s_logger.LogWarning(ex, "Could not verify whether {Path} is in use.", target.Path);
            Notifications.ShowError(Strings.RenameProject, MessageStrings.OperationFailed);
        }

        return true;
    }
}

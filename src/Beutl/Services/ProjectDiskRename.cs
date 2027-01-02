using Avalonia.Controls;
using Beutl.Configuration;
using Beutl.Editor;
using Beutl.Editor.Components.Helpers;
using Beutl.Logging;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Beutl.Services;

// What renaming a project on disk moves: Path is the project's own folder when IsFolder is set,
// otherwise the project file alone.
internal sealed record ProjectDiskRenameTarget(string ProjectFile, string Path, bool IsFolder);

// Renames a project on disk (its own folder and .bep file when laid out as <name>/<name>.bep, otherwise
// the .bep file alone) along with its sidecars (.palettes.json, thumbnail, view-state) and updates
// recent-project entries. Loaded projects are saved, closed, renamed, and reopened when they were active.
//
// reports is told why something keeps its name. It is the user unless another one is given, such as for an agent.
internal sealed class ProjectDiskRename(
    ProjectService projectService, EditorService editorService, INotificationService? reports = null)
{
    private static readonly ILogger s_logger = Log.CreateLogger<ProjectDiskRename>();

    private INotificationService Notifications => reports ?? editorService.AppServices.GetRequiredService<INotificationService>();

    private ViewConfig ViewConfig => editorService.AppServices.GetRequiredService<GlobalConfiguration>().ViewConfig;

    // Test seam: shows the rename dialog and returns its result. Without it the dialog shows in the window it was asked for in.
    internal Func<FAContentDialog, Task<FAContentDialogResult>>? ConfirmAsync { get; set; }

    // Gives the new name in place of the dialog when set, for an agent and for tests.
    internal Func<ProjectDiskRenameTarget, Task<string?>>? PromptNewNameAsync { get; set; }

    // Told the old and the new project file once they are renamed, before the project opens again.
    internal Action<string, string>? Renamed { get; init; }

    // Told where the files of the project have moved, before the project opens again.
    internal Action<Func<string, string?>>? FilesMoved { get; init; }

    public Task<string?> RenameAsync(string projectFile) => RenameAsync(projectFile, editorService);

    // dialogHost is the window the rename was asked for in, such as that of a scene of the project.
    internal async Task<string?> RenameAsync(string projectFile, IEditorWindowHost dialogHost)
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

        if (IsInAnotherWindow(projectFile))
            return null;

        string? newName = await AskNewNameAsync(target, dialogHost);
        if (string.IsNullOrWhiteSpace(newName))
            return null;

        string currentName = Path.GetFileNameWithoutExtension(target.ProjectFile);
        if (string.Equals(newName, currentName, StringComparison.Ordinal))
            return null;

        if (!DocumentRenameHelpers.IsValidFileSystemName(newName))
        {
            Notifications.ShowError(Strings.RenameProject, MessageStrings.UnusableName);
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

        // Until the project is open again under its new name, no other window opens it under either one, or any project
        // that uses its files, and none replaces files around it.
        await transition.HoldOpeningsAsync();
        // The question can stay open for a while, so another window may have opened the project since.
        if (IsInAnotherWindow(projectFile))
            return null;

        (string newProjectFile, _) = ComputeDestination(target, newName);
        if (!transition.TryKeepFile(projectFile) || !transition.TryKeepFile(newProjectFile))
        {
            Notifications.ShowError(Strings.RenameProject, MessageStrings.ProjectBusyCannotRename);
            return null;
        }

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

            using IDisposable? reservation = editorService.TryReserveForFileChange(ownWorkspace);
            if (reservation is null)
            {
                Notifications.ShowError(Strings.RenameProject, MessageStrings.ProjectBusyCannotRename);
                if (wasActive)
                    await TryReopenAsync(transition, projectFile);

                return null;
            }

            DocumentRenameOutcome outcome;
            try
            {
                if (editorService.AgentWorkspaceHost is { } agents)
                    await agents.Runtime.CloseSessionsAsync(projectFile);
                using IDisposable? files = await projectService.HoldSyncedFilesAsync(target.ProjectFile);
                outcome = await Task.Run(() => RenameIfUnchanged(projectFile, target, newName, protectedFolders));
                if (outcome == DocumentRenameOutcome.Renamed)
                {
                    projectService.Synchronizer?.OnMoved(target.ProjectFile, newProjectFile);
                    editorService.AgentHost?.TurnHistory.MoveProject(target.ProjectFile, newProjectFile);
                    Renamed?.Invoke(target.ProjectFile, newProjectFile);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                s_logger.LogError(ex, "Failed to rename project {Path} to {NewName}.", target.Path, newName);
                Notifications.ShowError(Strings.RenameProject, ex.Message);
                if (wasActive)
                {
                    reservation.Dispose();
                    await TryReopenAsync(transition, projectFile);
                }

                return null;
            }

            if (outcome != DocumentRenameOutcome.Renamed)
            {
                DocumentRenameHelpers.ReportFailure(Notifications, Strings.RenameProject, outcome);
                if (wasActive && outcome != DocumentRenameOutcome.Missing)
                {
                    reservation.Dispose();
                    await TryReopenAsync(transition, projectFile);
                }

                return null;
            }

            DocumentRenameHelpers.UpdateRecentPathsForProjectRename(
                ViewConfig, target.ProjectFile, newProjectFile, target.IsFolder);
            // The windows of its scenes wait for them under their new paths.
            Func<string, string?> map = DocumentRenameHelpers.CreatePathMap(target.ProjectFile, newProjectFile, target.IsFolder);
            editorService.MoveDetachedScenes(map);
            FilesMoved?.Invoke(map);

            // Release workspace reservations before reopening the renamed project.
            reservation.Dispose();

            if (wasActive)
                await TryReopenAsync(transition, newProjectFile);

            return newProjectFile;
        }
        finally
        {
            lifecycleActivity?.Dispose();
        }
    }

    // The project's own folder is found as a deletion finds it.
    internal static ProjectDiskRenameTarget? Resolve(
        string projectFile,
        IReadOnlyCollection<string> protectedFolders)
        => ProjectDiskDeletion.Resolve(projectFile, protectedFolders, s_logger) is { } found
            ? new ProjectDiskRenameTarget(found.ProjectFile, found.Path, found.IsFolder)
            : null;

    internal static (string NewProjectFile, string NewPath) ComputeDestination(
        ProjectDiskRenameTarget target,
        string newName)
        => DocumentRenameHelpers.ComputeDestination(
            target.ProjectFile, target.Path, target.IsFolder, newName, EditorConstants.ProjectFileExtension);

    internal static DocumentRenameOutcome RenameIfUnchanged(
        string projectFile,
        ProjectDiskRenameTarget confirmed,
        string newName,
        IReadOnlyCollection<string> protectedFolders)
    {
        if (!DocumentRenameHelpers.IsValidFileSystemName(newName))
            throw new ArgumentException(MessageStrings.UnusableName, nameof(newName));

        ProjectDiskRenameTarget? current = Resolve(projectFile, protectedFolders);
        if (current is null)
            return DocumentRenameOutcome.Missing;

        if (current != confirmed)
            return DocumentRenameOutcome.Changed;

        (string newProjectFile, string newPath) = ComputeDestination(current, newName);
        if (DocumentRenameHelpers.HasRenameConflict(
                current.ProjectFile, current.Path, current.IsFolder, newProjectFile, newPath))
        {
            return DocumentRenameOutcome.Conflict;
        }

        RenameOnDisk(current, newProjectFile, newPath);
        return DocumentRenameOutcome.Renamed;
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

    private async Task<string?> AskNewNameAsync(ProjectDiskRenameTarget target, IEditorWindowHost dialogHost)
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

        FAContentDialogResult result = ConfirmAsync is { } confirm
            ? await confirm(dialog)
            : await dialog.ShowForAsync(dialogHost);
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

    // The project of another window is not this one's to close.
    private bool IsInAnotherWindow(string projectFile)
    {
        if (projectService.Sessions.FindElsewhere(projectFile) is null)
            return false;

        Notifications.ShowError(Strings.RenameProject, MessageStrings.ProjectInUseCannotRename);
        return true;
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

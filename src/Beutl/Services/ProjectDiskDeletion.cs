using System.Collections.Specialized;
using Avalonia.Controls;
using Avalonia.Media;
using Beutl.AgentHost;
using Beutl.Configuration;
using Beutl.Editor;
using Beutl.Logging;
using Beutl.Services;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Beutl.Services;

// What deleting a project from disk removes: Path is the project's own folder when IsFolder is set,
// otherwise the project file alone.
internal sealed record ProjectDiskDeletionTarget(string ProjectFile, string Path, bool IsFolder);

internal enum ProjectDiskDeletionOutcome
{
    Deleted,
    // The project file is gone.
    Missing,
    // The project now resolves to something other than what was confirmed.
    Changed,
}

// "Delete from Disk" for a project in the start page's recent list. The deletion is permanent, like
// the file browser's. The folder goes with the project only when it is the project's own: the
// <name>/<name>.bep layout the new-project dialog creates, holding no other project and none of the
// folders the user or Beutl keeps. A .bep anywhere else, such as an agent's shared output folder,
// loses only the project file.
internal sealed class ProjectDiskDeletion(ProjectService projectService, EditorService editorService)
{
    private static readonly ILogger s_logger = Log.CreateLogger<ProjectDiskDeletion>();

    // The entries made writable before the folder is deleted. Links are skipped, so nothing outside
    // the folder is touched.
    private static readonly EnumerationOptions s_folderEntries = new()
    {
        RecurseSubdirectories = true,
        AttributesToSkip = FileAttributes.ReparsePoint,
    };

    // The scan for other projects skips links too, since the deletion removes them without following
    // them. A subfolder it cannot list could hold a project, though, so it throws there instead of
    // skipping, and the folder counts as shared.
    private static readonly EnumerationOptions s_projectScan = new()
    {
        RecurseSubdirectories = true,
        AttributesToSkip = FileAttributes.ReparsePoint,
        MatchCasing = MatchCasing.CaseInsensitive,
        IgnoreInaccessible = false,
    };

    private INotificationService Notifications => editorService.AppServices.GetRequiredService<INotificationService>();

    internal Func<FAContentDialog, Task<FAContentDialogResult>> ConfirmAsync { get; set; } =
        static dialog => dialog.ShowAsync();

    // How the recent files are checked for existence; a test holds it to stand in for a slow share.
    internal Func<string, bool> RecentFileExists { get; set; } = File.Exists;

    public Task DeleteAsync(string projectFile) => DeleteAsync(projectFile, closeProjectAsync: null);

    // closeProjectAsync is for a project that is loaded: it closes the project once the deletion is confirmed and
    // returns whether it is closed. Nothing is deleted when it is not. Whether the project is in use is then checked
    // only after the close, under the gate, since the project's own files count until then.
    internal async Task DeleteAsync(string projectFile, Func<Task<bool>>? closeProjectAsync)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectFile);
        projectFile = Path.GetFullPath(projectFile);
        IReadOnlyList<string> protectedFolders = GetProtectedFolders();
        ProjectDiskDeletionTarget? target = await Task.Run(() => Resolve(projectFile, protectedFolders));
        if (target is null)
        {
            Notifications.ShowInformation(Strings.DeleteFromDisk, MessageStrings.FileDoesNotExist);
            return;
        }

        if ((closeProjectAsync is null && IsInUse(target))
            || await ConfirmAsync(CreateConfirmation(target)) != FAContentDialogResult.Primary)
        {
            return;
        }

        // The close is a transition of its own, so it runs before the gate below is taken. The project may be opened
        // again before the gate is, which the check under the gate refuses.
        if (closeProjectAsync is not null && !await closeProjectAsync())
        {
            return;
        }

        ProjectDiskDeletionTarget? attempted = null;
        try
        {
            await projectService.RunExclusiveOfTransitionsAsync(async () =>
            {
                // The confirmation can stay open for a while, so the project may have been opened since, or opened
                // again after its close.
                if (IsInUse(target))
                {
                    return;
                }

                // An export outlives the close of its project and keeps its output lease, so files no
                // editor holds any more can still be read. Reserving the workspaces refuses while an
                // export, a save or a version-control operation runs, and holds new ones off meanwhile:
                // the workspace of the project's own file, which its export keeps even once another
                // project is active, and the editor's own one while no project is active. Another active
                // project's work goes on, and only the editor's file opens, which could open a file being
                // deleted, wait. A workspace that overlaps the project's own shares its reservations already.
                EditorWorkspace ownWorkspace = editorService.WorkspaceForFile(projectFile);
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
                    Notifications.ShowError(
                        Strings.DeleteFromDisk,
                        MessageStrings.ProjectBusyCannotDeleteFromDisk);
                    return;
                }

                attempted = target;
                ProjectDiskDeletionOutcome outcome;
                try
                {
                    outcome = await Task.Run(() => DeleteIfUnchanged(projectFile, target, protectedFolders));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    s_logger.LogError(ex, "Failed to delete a project from disk. Path: {Path}", target.Path);
                    // Part of the folder may be left behind; the exception names what could not go.
                    Notifications.ShowError(Strings.DeleteFromDisk, ex.Message);
                    return;
                }

                if (outcome == ProjectDiskDeletionOutcome.Missing)
                {
                    Notifications.ShowInformation(Strings.DeleteFromDisk, MessageStrings.FileDoesNotExist);
                }
                else if (outcome == ProjectDiskDeletionOutcome.Changed)
                {
                    Notifications.ShowError(Strings.DeleteFromDisk, MessageStrings.OperationFailed);
                }
            });
        }
        finally
        {
            // Checking the recent files can block on an unrelated one, as on a disconnected network
            // drive, so it waits until the gate and the workspace are free again.
            if (attempted is not null)
            {
                await ForgetDeletedFilesAsync(editorService.AppServices.GetRequiredService<GlobalConfiguration>().ViewConfig, attempted);
            }
        }
    }

    // Returns null when the project file no longer exists.
    internal static ProjectDiskDeletionTarget? Resolve(
        string projectFile,
        IReadOnlyCollection<string> protectedFolders)
    {
        if (!File.Exists(projectFile))
        {
            return null;
        }

        string? folder = Path.GetDirectoryName(projectFile);
        return folder is not null && IsProjectsOwnFolder(projectFile, folder, protectedFolders)
            ? new ProjectDiskDeletionTarget(projectFile, folder, IsFolder: true)
            : new ProjectDiskDeletionTarget(projectFile, projectFile, IsFolder: false);
    }

    // Resolves the project again and deletes it only if it still resolves to what was confirmed. Both
    // happen in one step, as late as possible: the path is all that can be checked, since .NET offers
    // no way to bind a recursive deletion to the folder the user saw.
    internal static ProjectDiskDeletionOutcome DeleteIfUnchanged(
        string projectFile,
        ProjectDiskDeletionTarget confirmed,
        IReadOnlyCollection<string> protectedFolders)
    {
        ProjectDiskDeletionTarget? current = Resolve(projectFile, protectedFolders);
        if (current is null)
        {
            return ProjectDiskDeletionOutcome.Missing;
        }

        if (current != confirmed)
        {
            return ProjectDiskDeletionOutcome.Changed;
        }

        Delete(current);
        return ProjectDiskDeletionOutcome.Deleted;
    }

    internal static void Delete(ProjectDiskDeletionTarget target)
    {
        // The project file goes first. If it cannot be deleted nothing else is touched, and a failure
        // after it leaves stray files instead of a listed project whose scenes are gone.
        ClearReadOnly(target.ProjectFile);
        File.Delete(target.ProjectFile);
        if (!target.IsFolder)
        {
            DeleteSidecar(ProjectThumbnailService.GetPath(target.ProjectFile));
            DeleteSidecar(ProjectViewState.GetPath(target.ProjectFile));
            return;
        }

        // Git keeps its objects read-only, and Windows refuses to delete read-only entries.
        ClearReadOnly(target.Path);
        foreach (string entry in Directory.EnumerateFileSystemEntries(target.Path, "*", s_folderEntries))
        {
            ClearReadOnly(entry);
        }

        Directory.Delete(target.Path, recursive: true);
    }

    // A project deleted on its own leaves its folder behind, and a later project of the same name must not inherit
    // its picture or open on its scene.
    private static void DeleteSidecar(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            s_logger.LogDebug(ex, "Failed to delete {Path}.", path);
        }
    }

    // Folders a project folder must not contain, since deleting it would take them along.
    internal static IReadOnlyList<string> GetProtectedFolders()
    {
        var folders = new List<string>();
        foreach (Environment.SpecialFolder folder in Enum.GetValues<Environment.SpecialFolder>())
        {
            Add(Environment.GetFolderPath(folder, Environment.SpecialFolderOption.DoNotVerify));
        }

        Add(Path.GetTempPath());
        Add(AppContext.BaseDirectory);
        Add(BeutlEnvironment.GetHomeDirectoryPath());
        return folders.Distinct().ToArray();

        void Add(string? path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return;
            }

            try
            {
                folders.Add(Path.GetFullPath(path));
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                // A path that cannot be resolved names no folder a project could contain.
            }
        }
    }

    private static bool IsProjectsOwnFolder(
        string projectFile,
        string folder,
        IReadOnlyCollection<string> protectedFolders)
    {
        // The new-project dialog always creates <location>/<name>/<name>.bep in a new folder. A root
        // is never a project's own folder, whatever its name.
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
            // A link is deleted as a link. A linked folder would keep the files the confirmation
            // names, and a linked project file would leave its project behind while the rest of
            // the folder went; the scan below skips links, so it would not see that file either.
            if (IsLink(folder)
                || IsLink(projectFile)
                || protectedFolders.Any(path => FilePathComparison.IsSameOrDescendant(folder, path)))
            {
                return false;
            }

            // Another project inside would be deleted along with this one.
            return Directory
                .EnumerateFiles(folder, $"*.{EditorConstants.ProjectFileExtension}", s_projectScan)
                .All(file => FilePathComparison.AreSameCanonicalPath(file, projectFile));
        }
        catch (Exception ex) when (ex is IOException
                                   or UnauthorizedAccessException
                                   or ArgumentException
                                   or NotSupportedException)
        {
            // A folder that cannot be inspected is treated as shared.
            s_logger.LogWarning(ex, "Could not inspect the project folder {Folder}.", folder);
            return false;
        }
    }

    // Drops the recent entries of what is gone: the project file and, with the folder, its scenes.
    // The lists are read and changed on the UI thread, but checking their files can block, as on a
    // disconnected network drive.
    private async Task ForgetDeletedFilesAsync(ViewConfig viewConfig, ProjectDiskDeletionTarget target)
    {
        // The gate is free during the check, so a project can be opened or created at a deleted path
        // meanwhile; an entry listed again since the check started is newer than its answer.
        var listedAgain = new HashSet<string>(StringComparer.Ordinal);
        void OnListChanged(object? sender, NotifyCollectionChangedEventArgs e)
        {
            foreach (string file in e.NewItems?.OfType<string>() ?? [])
            {
                listedAgain.Add(file);
            }
        }

        viewConfig.RecentFiles.CollectionChanged += OnListChanged;
        viewConfig.RecentProjects.CollectionChanged += OnListChanged;
        try
        {
            string[] recent = viewConfig.RecentFiles.Concat(viewConfig.RecentProjects).Distinct().ToArray();
            Func<string, bool> exists = RecentFileExists;
            string[] deleted = await Task.Run(() => recent
                .Where(file => !exists(file) && WasDeleted(target, file))
                .ToArray());
            foreach (string file in deleted.Where(file => !listedAgain.Contains(file)))
            {
                viewConfig.RecentFiles.Remove(file);
                viewConfig.RecentProjects.Remove(file);
            }
        }
        finally
        {
            viewConfig.RecentFiles.CollectionChanged -= OnListChanged;
            viewConfig.RecentProjects.CollectionChanged -= OnListChanged;
        }
    }

    private static bool IsLink(string path)
    {
        return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
    }

    private static void ClearReadOnly(string path)
    {
        FileAttributes attributes = File.GetAttributes(path);
        // A link is removed, not written through, so its target keeps its attributes.
        if ((attributes & (FileAttributes.ReadOnly | FileAttributes.ReparsePoint)) != FileAttributes.ReadOnly)
        {
            return;
        }

        attributes &= ~FileAttributes.ReadOnly;
        File.SetAttributes(path, attributes == 0 ? FileAttributes.Normal : attributes);
    }

    private static bool WasDeleted(ProjectDiskDeletionTarget target, string file)
    {
        try
        {
            return target.IsFolder
                ? FilePathComparison.IsSameOrDescendant(target.Path, file)
                : FilePathComparison.AreSameCanonicalPath(target.Path, file);
        }
        catch (Exception ex) when (ex is IOException
                                   or UnauthorizedAccessException
                                   or ArgumentException
                                   or NotSupportedException)
        {
            return false;
        }
    }

    private static FAContentDialog CreateConfirmation(ProjectDiskDeletionTarget target)
    {
        return new FAContentDialog
        {
            Title = Strings.DeleteFromDisk,
            Content = new StackPanel
            {
                Spacing = 8,
                Children =
                {
                    new TextBlock
                    {
                        Text = target.IsFolder
                            ? MessageStrings.ConfirmDeleteProjectFolderFromDisk
                            : MessageStrings.ConfirmDeleteProjectFileFromDisk,
                        TextWrapping = TextWrapping.Wrap,
                    },
                    new SelectableTextBlock { Text = target.Path, TextWrapping = TextWrapping.Wrap },
                },
            },
            PrimaryButtonText = Strings.Delete,
            CloseButtonText = Strings.Cancel,
            // Enter must not delete.
            DefaultButton = FAContentDialogButton.Close,
        };
    }

    private bool IsInUse(ProjectDiskDeletionTarget target)
    {
        try
        {
            // Only what this deletion removes counts: every file under the folder, or the project
            // file alone, whose scenes stay on disk and may stay open.
            if (!editorService.IsFileInUse(target.Path, target.IsFolder))
            {
                return false;
            }

            Notifications.ShowError(Strings.DeleteFromDisk, MessageStrings.ProjectInUseCannotDeleteFromDisk);
        }
        catch (Exception ex)
        {
            s_logger.LogWarning(ex, "Could not verify whether {Path} is in use.", target.Path);
            Notifications.ShowError(Strings.DeleteFromDisk, MessageStrings.OperationFailed);
        }

        return true;
    }
}

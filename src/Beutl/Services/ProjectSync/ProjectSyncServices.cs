using Beutl.Agents;
using Beutl.Media;
using Beutl.Serialization;
using Beutl.Services.ComputerExports;

namespace Beutl.Services.ProjectSync;

// What keeping projects the same needs of the app.
internal abstract class ProjectSyncServices(FontManager fonts, ContentHashes hashes)
{
    public FontManager Fonts => fonts;

    public ContentHashes Hashes => hashes;

    public virtual SharedMediaFolders SharedMediaFolders => SharedMediaFolders.Default;

    // A project in one of these has no folder of its own.
    public virtual IReadOnlyCollection<string> ProtectedFolders { get; } = ProjectDiskDeletion.GetProtectedFolders();

    // What this computer is called in the names of projects.
    public virtual string ComputerName => Environment.MachineName;

    // Null when nothing is known about it, as with some network drives. Writing says it then.
    public virtual long? GetFreeSpace(string folder)
    {
        try
        {
            return new DriveInfo(folder).AvailableFreeSpace;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    // The folder in which a project of another computer gets a folder.
    public abstract Task<string> GetProjectsFolderAsync();

    // The project files that the user sees in the list.
    public abstract Task<IReadOnlyList<string>> GetProjectsAsync();

    public abstract Task AddProjectAsync(string file);

    public abstract Task RemoveProjectAsync(string file);

    // The project has another name now.
    public abstract Task RenameProjectAsync(string file, string renamed);

    // Calls tell with whether a window shows the project, while no window begins or ends to.
    public abstract Task LookAtWindowsAsync(string file, Action<bool> tell);

    // Runs change while no window has the project, and none opens it meanwhile. False when a window has it, and nothing has happened
    // then.
    public abstract Task<bool> TryChangeAsync(string file, Func<Task> change);

    // The same, except that a window that has the project closes it for the change, and opens it again afterwards when it showed it.
    // change returns the project file, which can have another name by then. False when it could not be closed.
    public abstract Task<bool> ReplaceAsync(string file, Func<Task<string>> change);

    // These files of the project are there now, are other ones than before, or do not come any more. A window can have the project.
    public abstract void OnFilesArrived(string file, IReadOnlyList<string> files);

    // Whether what is in the project now can be brought back from its version history.
    public abstract Task<bool> IsInHistoryAsync(string file, CancellationToken cancellationToken);

    // Whether Git is on this computer, without which there are no version histories, and Git LFS.
    public abstract Task<(bool HasGit, bool HasLfs)> FindGitAsync(CancellationToken cancellationToken);

    // The conversations that the user has with agents about the projects. Null where there are none.
    public virtual AgentThreadStore? Threads => null;

    // What agents may do in a conversation that is new on this computer.
    public virtual AgentPermissionMode ThreadPermission => AgentPermissionMode.Supervised;

    // See ProjectHistory.OpenAsync.
    public abstract Task<ProjectHistory?> OpenHistoryAsync(string file, CancellationToken cancellationToken);
}

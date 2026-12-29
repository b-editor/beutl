using Beutl.Editor.VersionControl;

namespace Beutl.Services.ProjectSync;

// The version history of a project, for whoever keeps the project the same on several computers. CanUseLfs is false when media in Git LFS
// would be of no use here. Whether Beutl is to use it for other projects does not matter: this one has some already.
internal sealed class ProjectHistory : IDisposable
{
    private ProjectHistory(GitCliVersionControlService git, bool canUseLfs)
    {
        Git = git;
        CanUseLfs = canUseLfs;
    }

    public GitCliVersionControlService Git { get; }

    public bool CanUseLfs { get; }

    // The project has one.
    public bool Exists => Git.Repository is not null;

    // Whether the folder of the project has a repository of its own, without asking Git.
    public static bool IsThere(string file) => Directory.Exists(Path.Combine(Path.GetDirectoryName(file)!, ".git"));

    // Null without Git, and when the project is in a repository together with other things.
    public static async Task<ProjectHistory?> OpenAsync(
        string file, GitInstallationLocator installation, Func<string, IGitCliRunner> createRunner, CancellationToken cancellationToken)
    {
        string folder = Path.GetDirectoryName(file)!;
        GitAvailability availability = await installation.LocateAsync(cancellationToken).ConfigureAwait(false);
        if (availability.State != GitAvailabilityState.Installed) return null;

        RepositoryInfo? repository = IsThere(file) ? new RepositoryInfo(folder, folder) : null;
        if (repository is null && Directory.Exists(folder))
        {
            using var discovery = new GitCliVersionControlService(installation, repository: null, watcher: null, createRunner);
            if (await discovery.DiscoverRepositoryAsync(folder, cancellationToken).ConfigureAwait(false) is not null) return null;
        }

        return new ProjectHistory(
            new GitCliVersionControlService(installation, repository, watcher: null, createRunner),
            availability.LfsInstalled);
    }

    public void Dispose() => Git.Dispose();
}

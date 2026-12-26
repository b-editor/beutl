using Beutl.Api.Clients;
using Beutl.Editor.VersionControl;
using Beutl.Serialization;

namespace Beutl.Services;

internal static class SharedMediaHostedRepositories
{
    public static bool IsMedia(GitRepositorySummary repository) =>
        string.Equals(repository.Kind, GitRepositoryKinds.Media, StringComparison.Ordinal);

    public static Task<HashSet<Guid>> FindLocalAsync(
        SharedMediaFolders folders,
        IReadOnlyList<GitRepositorySummary> repositories,
        CancellationToken cancellationToken
    ) => Task.Run(() => FindLocal(folders, repositories, cancellationToken), cancellationToken);

    private static HashSet<Guid> FindLocal(
        SharedMediaFolders folders,
        IReadOnlyList<GitRepositorySummary> repositories,
        CancellationToken cancellationToken
    )
    {
        var listed = new Dictionary<Guid, GitRepositorySummary>();
        foreach (GitRepositorySummary repository in repositories)
        {
            if (Guid.TryParseExact(repository.Id, "D", out Guid id))
                listed.TryAdd(id, repository);
        }

        var found = new HashSet<Guid>();
        foreach ((string name, string remote) in folders.Remotes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (
                !HostedGitRemoteUrl.TryGetRepositoryId(remote, out Guid id)
                || !listed.TryGetValue(id, out GitRepositorySummary? repository)
                || IsMedia(repository)
                || !HostedGitRemoteUrl.TryParseAdvertised(remote, repository, out _)
            )
            {
                continue;
            }

            try
            {
                string location = folders.GetLocation(name);
                if (
                    !Directory.Exists(location)
                    || GitRepositoryCloner.FindProjectFiles(location, cancellationToken).Count != 0
                )
                {
                    continue;
                }

                found.Add(id);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A folder that cannot be read does not count.
            }
        }

        return found;
    }
}

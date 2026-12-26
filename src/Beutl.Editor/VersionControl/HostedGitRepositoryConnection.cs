using Beutl.Api.Clients;
using Beutl.Api.Objects;
using Beutl.Api.Services;
using Beutl.Language;

namespace Beutl.Editor.VersionControl;

internal static class HostedGitRepositoryConnection
{
    public static Task ConfigureAsync(
        HostedGitRepositoryService service,
        AuthenticatedUser owner,
        GitRepositorySummary repository,
        Func<GitRemoteUrl, CancellationToken, Task> configure,
        CancellationToken cancellationToken
    ) =>
        ConfigureAsync(
            service,
            owner,
            repository,
            async (remote, token) =>
            {
                await configure(remote, token).ConfigureAwait(false);
                return true;
            },
            cancellationToken
        );

    public static Task<T> ConfigureAsync<T>(
        HostedGitRepositoryService service,
        AuthenticatedUser owner,
        GitRepositorySummary repository,
        Func<GitRemoteUrl, CancellationToken, Task<T>> configure,
        CancellationToken cancellationToken
    )
    {
        if (!HostedGitRemoteUrl.TryGetAdvertisedUrl(repository, out Uri? url, out Guid id))
        {
            throw new InvalidOperationException(Strings.HostedGit_InvalidRepositoryUrl);
        }

        return service.UseDesktopTokenAsync(
            id,
            owner,
            (token, ct) => configure(GitRemoteUrl.WithHostedCredentials(url, token), ct),
            cancellationToken
        );
    }
}

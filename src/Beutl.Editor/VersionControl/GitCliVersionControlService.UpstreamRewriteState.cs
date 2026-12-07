using System.Security.Cryptography;
using System.Text;

namespace Beutl.Editor.VersionControl;

internal sealed partial class GitCliVersionControlService
{
    private const string UpstreamRewriteRefPrefix = "refs/beutl/upstream-rewrites/";

    // Keeps the pre-rewrite upstream commit until the user resets this copy or chooses to keep it.
    // The fetch in the first check already moved the remote-tracking ref, so without this marker a
    // failed reset would make the next check see equal refs and lose the retry.
    private static string GetRewriteMarkerRef(string upstreamRef)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(upstreamRef));
        return $"{UpstreamRewriteRefPrefix}{Convert.ToHexString(hash)[..16].ToLowerInvariant()}";
    }

    public Task ClearPendingUpstreamRewriteAsync(
        string upstreamRef,
        CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        return RunSerializedAsync(
            async () =>
            {
                RepositoryInfo repository = GetRepository();
                IGitCliRunner runner = await GetInstalledRunnerCoreAsync(cancellationToken)
                    .ConfigureAwait(false);
                await TryDeleteRewriteMarkerAsync(
                        repository,
                        runner,
                        GetRewriteMarkerRef(upstreamRef),
                        cancellationToken)
                    .ConfigureAwait(false);
            },
            cancellationToken);
    }

    private async Task TryWriteRewriteMarkerAsync(
        RepositoryInfo repository,
        IGitCliRunner runner,
        string refName,
        string commit,
        CancellationToken cancellationToken)
    {
        try
        {
            await runner.RunAsync(
                repository,
                ["update-ref", refName, commit],
                GitCommandOptions.Local,
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is GitOperationException
                                   or IOException
                                   or UnauthorizedAccessException)
        {
            LogWarningBestEffort(ex, "Could not remember the previous remote history.");
        }
    }

    private async Task TryDeleteRewriteMarkerAsync(
        RepositoryInfo repository,
        IGitCliRunner runner,
        string refName,
        CancellationToken cancellationToken)
    {
        try
        {
            await runner.RunAsync(
                repository,
                ["update-ref", "-d", refName],
                GitCommandOptions.Local,
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is GitOperationException
                                   or IOException
                                   or UnauthorizedAccessException)
        {
            LogWarningBestEffort(ex, "Could not clear the pending remote rewrite.");
        }
    }
}

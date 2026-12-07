using System.Security.Cryptography;
using System.Text;

namespace Beutl.Editor.VersionControl;

internal sealed partial class GitCliVersionControlService
{
    private const string UpstreamRewriteRefPrefix = "refs/beutl/upstream-rewrites/";

    // Keeps the pre-rewrite upstream commit until every affected local branch has handled it. The
    // key is the upstream ref: several local branches can track it, and each must still see the
    // pending rewrite after another branch resets or is dismissed.
    private static string GetRewriteMarkerRef(string upstreamRef)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(upstreamRef));
        return $"{UpstreamRewriteRefPrefix}{Convert.ToHexString(hash)[..16].ToLowerInvariant()}";
    }

    // A dismissal is per local branch and per rewritten upstream commit. Choosing Keep This Copy on
    // main must not hide the prompt from topic, and a later rewrite is offered again.
    private static string GetRewriteDismissalRef(string upstreamRef, string localRef)
    {
        byte[] hash = SHA256.HashData(
            Encoding.UTF8.GetBytes($"dismiss\0{localRef}\0{upstreamRef}"));
        return $"{UpstreamRewriteRefPrefix}dismissed/{Convert.ToHexString(hash)[..16].ToLowerInvariant()}";
    }

    public Task ClearPendingUpstreamRewriteAsync(
        string upstreamRef,
        string localRef,
        string upstreamCommit,
        CancellationToken cancellationToken)
    {
        GitRevisionValidator.ValidateCommitId(upstreamCommit, nameof(upstreamCommit));
        ThrowIfDisposed();
        return RunSerializedAsync(
            async () =>
            {
                RepositoryInfo repository = GetRepository();
                IGitCliRunner runner = await GetInstalledRunnerCoreAsync(cancellationToken)
                    .ConfigureAwait(false);
                await TryWriteRewriteMarkerAsync(
                        repository,
                        runner,
                        GetRewriteDismissalRef(upstreamRef, localRef),
                        upstreamCommit,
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

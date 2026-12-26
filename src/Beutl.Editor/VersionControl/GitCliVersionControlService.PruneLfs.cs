using Beutl.Language;

namespace Beutl.Editor.VersionControl;

internal sealed partial class GitCliVersionControlService
{
    public Task<RemoteOpResult> PruneLocalLfsAsync(CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        return RunSerializedAsync(() => PruneLocalLfsCoreAsync(cancellationToken), cancellationToken);
    }

    private async Task<RemoteOpResult> PruneLocalLfsCoreAsync(CancellationToken cancellationToken)
    {
        RepositoryInfo repository = GetRepository();
        if (repository.IsNestedInForeignRepo)
            return new RemoteOpResult.Failed(Strings.VersionControl_PruneLocalLfsEnclosing);

        IGitCliRunner runner = await GetInstalledRunnerCoreAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (await GetOriginUrlAsync(repository, runner, cancellationToken).ConfigureAwait(false) is null)
                return new RemoteOpResult.Failed(Strings.VersionControl_PruneLocalLfsNoOrigin);
            if (!await IsLfsInstalledForRepositoryAsync(repository, runner, cancellationToken).ConfigureAwait(false))
                return new RemoteOpResult.Failed(Strings.VersionControl_PruneLocalLfsLfsUnavailable);
            if (
                await HasSharedLfsStorageAsync(repository, runner).ConfigureAwait(false)
                || await UsesLinkedLfsStoreAsync(repository, runner, cancellationToken).ConfigureAwait(false)
            )
            {
                return new RemoteOpResult.Failed(Strings.VersionControl_PruneLocalLfsShared);
            }

            GitCommandResult version = await runner
                .RunAsync(repository, ["lfs", "version"], GitCommandOptions.Local, cancellationToken)
                .ConfigureAwait(false);
            if (!SupportsVerifiedLfsPrune(version.Stdout))
                return new RemoteOpResult.Failed(Strings.VersionControl_PruneLocalLfsUpgrade);

            string[] config =
            [
                .. s_lfsPathFilterOverrides,
                "-c",
                "lfs.pruneremotetocheck=origin",
                "-c",
                "lfs.basictransfersonly=true",
                "-c",
                "lfs.standalonetransferagent=",
            ];
            GitCommandResult environment = await runner
                .RunAsync(repository, [.. config, "lfs", "env"], GitCommandOptions.Local, cancellationToken)
                .ConfigureAwait(false);
            if (!IsHttpLfsEndpoint(environment.Stdout))
                return new RemoteOpResult.Failed(Strings.VersionControl_PruneLocalLfsUnsupportedEndpoint);

            // The ordinary prune policy preserves current/recent and unpushed objects. Verify even
            // unreachable candidates: they can belong to an orphaned commit or material staged and then dropped.
            // Refuse to delete anything if the remote cannot confirm every candidate. Never touch refs or reflogs.
            await runner
                .RunAsync(
                    repository,
                    [.. config, "lfs", "prune", "--verify-remote", "--verify-unreachable", "--when-unverified=halt"],
                    GitCommandOptions.Network,
                    cancellationToken
                )
                .ConfigureAwait(false);
            return new RemoteOpResult.Success();
        }
        catch (GitOperationException ex)
        {
            return MapRemoteFailure(ex);
        }
    }

    internal static bool SupportsVerifiedLfsPrune(string output)
    {
        const string prefix = "git-lfs/";
        if (!output.StartsWith(prefix, StringComparison.Ordinal))
            return false;
        ReadOnlySpan<char> version = output.AsSpan(prefix.Length);
        int end = version.IndexOfAny(" -+\r\n");
        return Version.TryParse(end < 0 ? version : version[..end], out var parsed) && parsed >= new Version(3, 5);
    }

    private static bool IsHttpLfsEndpoint(string output)
    {
        // A file/standalone adapter can report successful verification for absent objects.
        // Use only a standard HTTP(S) batch endpoint. Do not emit the endpoint or credentials.
        const string prefix = "Endpoint=";
        const string originPrefix = "Endpoint (origin)=";
        string[] lines = output.Split('\n');
        string? line = lines.FirstOrDefault(value => value.StartsWith(originPrefix, StringComparison.Ordinal))
            ?? lines.FirstOrDefault(value => value.StartsWith(prefix, StringComparison.Ordinal));
        if (line is null)
            return false;
        string endpoint = line[(line.IndexOf('=') + 1)..].TrimEnd();
        int auth = endpoint.LastIndexOf(" (auth=", StringComparison.Ordinal);
        if (auth >= 0)
            endpoint = endpoint[..auth];
        return Uri.TryCreate(endpoint, UriKind.Absolute, out Uri? uri)
            && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
            && !string.IsNullOrEmpty(uri.Host);
    }

    private static async Task<bool> UsesLinkedLfsStoreAsync(
        RepositoryInfo repository,
        IGitCliRunner runner,
        CancellationToken cancellationToken
    )
    {
        GitCommandResult directory = await runner
            .RunAsync(
                repository,
                ["rev-parse", "--path-format=absolute", "--git-common-dir"],
                GitCommandOptions.Local,
                cancellationToken
            )
            .ConfigureAwait(false);
        string commonDir = directory.Stdout.TrimEnd('\r', '\n');
        if (!Path.IsPathFullyQualified(commonDir))
            return true;

        string lfs = Path.Combine(commonDir, "lfs");
        return IsLinked(lfs) || IsLinked(Path.Combine(lfs, "objects"));

        static bool IsLinked(string path)
        {
            try
            {
                return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                return false;
            }
        }
    }
}

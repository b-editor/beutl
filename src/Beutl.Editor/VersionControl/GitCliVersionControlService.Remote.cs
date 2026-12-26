using Beutl.Language;

namespace Beutl.Editor.VersionControl;

internal sealed partial class GitCliVersionControlService
{
    private const string PullStashMessage = "beutl: local changes before pull";

    private enum PullRelation
    {
        Equal,
        LocalBehind,
        LocalAhead,
        Diverged,
    }

    private sealed record PullFetchTarget(
        IReadOnlyList<string> Arguments,
        string UpstreamRef,
        RemoteOpResult? Refusal = null
    );

    private sealed record BranchUpstreamConfiguration(string RemoteName, string RemoteRef);

    private sealed record FetchedUpstream(string Commit, PullRelation Relation, RemoteOpResult? Failure = null);

    private async Task SetRemoteCoreAsync(
        GitRemoteUrl remote,
        CancellationToken cancellationToken,
        bool verifyOrigin = false,
        string? expectedOrigin = null
    )
    {
        // Like plain Git, configuring the remote and pushing leave the worktree and the index alone, so
        // an unresolved conflict does not block them.
        RepositoryInfo repository = GetRepository();
        IGitCliRunner runner = await GetInstalledRunnerCoreAsync(cancellationToken).ConfigureAwait(false);
        string? origin = await GetOriginUrlAsync(repository, runner, cancellationToken).ConfigureAwait(false);
        VerifyOrigin(origin);
        string url = remote.Url;
        Dictionary<string, string[]>? previousCredentials = null;
        try
        {
            if (remote.IsHostedConnection)
                await VerifyHostedPushDestinationAsync(repository, runner, url, cancellationToken)
                    .ConfigureAwait(false);
            if (remote.HasCredentials)
            {
                string? helper = await remote
                    .StoreCredentialsAsync(repository, runner, cancellationToken)
                    .ConfigureAwait(false);
                Dictionary<string, string[]> config = remote.GetLocalCredentialConfig(helper);
                if (remote.IsHostedConnection)
                {
                    previousCredentials = await GitRemoteUrl
                        .ReadLocalCredentialConfigAsync(repository, runner, config.Keys, cancellationToken)
                        .ConfigureAwait(false);
                }
                await GitRemoteUrl
                    .WriteLocalCredentialConfigAsync(repository, runner, config, cancellationToken)
                    .ConfigureAwait(false);
            }

            if (origin is not null && verifyOrigin)
                VerifyOrigin(await GetOriginUrlAsync(repository, runner, cancellationToken).ConfigureAwait(false));

            cancellationToken.ThrowIfCancellationRequested();
            // The final hosted config write and token selection commit together.
            string[] arguments = origin is null
                ? ["remote", "add", "origin", "--", url]
                : ["config", "--local", "--replace-all", "remote.origin.url", url];
            await runner
                .RunAsync(
                    repository,
                    arguments,
                    GitCommandOptions.Local,
                    remote.IsHostedConnection ? CancellationToken.None : cancellationToken
                )
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            if (previousCredentials is not null)
            {
                try
                {
                    await GitRemoteUrl
                        .WriteLocalCredentialConfigAsync(
                            repository,
                            runner,
                            previousCredentials,
                            CancellationToken.None
                        )
                        .ConfigureAwait(false);
                }
                catch (Exception cleanupFailure)
                {
                    LogWarningBestEffort(cleanupFailure, "Failed to restore local Git credential configuration.");
                }
            }
            if (ex is GitOperationException gitError && remote.HasCredentials)
                throw new GitOperationException(gitError.ExitCode, remote.RedactDiagnostics(gitError.Stderr));
            throw;
        }

        await TryRaiseLfsQuotaNoticeIfNeededAsync(repository, runner).ConfigureAwait(false);

        await TryQueueStatusChangedCoreAsync(cancellationToken).ConfigureAwait(false);

        void VerifyOrigin(string? actual)
        {
            if (verifyOrigin && !string.Equals(expectedOrigin, actual, StringComparison.Ordinal))
                throw new InvalidOperationException(Strings.HostedGit_OriginChanged);
        }
    }

    private static async Task VerifyHostedPushDestinationAsync(
        RepositoryInfo repository,
        IGitCliRunner runner,
        string url,
        CancellationToken cancellationToken
    )
    {
        bool hasPushUrls = true;
        try
        {
            await runner
                .RunAsync(
                    repository,
                    ["config", "--get-all", "remote.origin.pushurl"],
                    GitCommandOptions.Local,
                    cancellationToken
                )
                .ConfigureAwait(false);
        }
        catch (GitOperationException ex) when (ex.ExitCode == 1)
        {
            hasPushUrls = false;
        }

        // Let Git apply insteadOf and pushInsteadOf. With no explicit push URLs,
        // inspect the proposed fetch URL and the effective origin URLs that survive the local
        // --replace-all write (for example, ones from included configuration scopes).
        string probe = $"beutl-origin-{Guid.NewGuid():N}";
        GitCommandResult effective;
        if (hasPushUrls)
        {
            effective = await runner
                .RunAsync(
                    repository,
                    ["remote", "get-url", "--push", "--all", "origin"],
                    GitCommandOptions.Local,
                    cancellationToken
                )
                .ConfigureAwait(false);
        }
        else
        {
            var arguments = new List<string> { "-c", $"remote.{probe}.url={url}" };
            string? localConfigPath = null;
            try
            {
                GitCommandResult configPath = await runner
                    .RunAsync(
                        repository,
                        ["rev-parse", "--git-path", "config"],
                        GitCommandOptions.Local,
                        cancellationToken
                    )
                    .ConfigureAwait(false);
                string path = configPath.Stdout.Trim();
                if (path.Length > 0)
                {
                    localConfigPath = Path.GetFullPath(
                        Path.IsPathRooted(path) ? path : Path.Combine(repository.RepoRoot, path)
                    );
                }
            }
            catch (GitOperationException)
            {
                // Without the local config path, keep every origin URL to stay conservative.
            }

            try
            {
                GitCommandResult configured = await runner
                    .RunAsync(
                        repository,
                        ["config", "--show-origin", "--null", "--get-all", "remote.origin.url"],
                        GitCommandOptions.Local,
                        cancellationToken
                    )
                    .ConfigureAwait(false);
                string[] records = configured.Stdout.Split('\0');
                int recordCount = records.Length;
                if (recordCount > 0 && records[^1].Length == 0)
                    recordCount--;
                if (recordCount % 2 != 0)
                {
                    throw new InvalidOperationException(Strings.HostedGit_PushDestinationMismatch);
                }

                for (int i = 0; i < recordCount; i += 2)
                {
                    string origin = records[i];
                    string originUrl = records[i + 1];
                    if (origin.Length == 0)
                    {
                        throw new InvalidOperationException(Strings.HostedGit_PushDestinationMismatch);
                    }

                    if (localConfigPath is not null && origin.StartsWith("file:", StringComparison.Ordinal))
                    {
                        string file = origin[5..];
                        string fullPath = Path.GetFullPath(
                            Path.IsPathRooted(file) ? file : Path.Combine(repository.RepoRoot, file)
                        );
                        StringComparison comparison = OperatingSystem.IsWindows()
                            ? StringComparison.OrdinalIgnoreCase
                            : StringComparison.Ordinal;
                        if (string.Equals(fullPath, localConfigPath, comparison))
                        {
                            // The final local --replace-all write removes this entry.
                            continue;
                        }
                    }

                    if (originUrl.Length == 0)
                    {
                        throw new InvalidOperationException(Strings.HostedGit_PushDestinationMismatch);
                    }

                    if (!string.Equals(originUrl, url, StringComparison.Ordinal))
                    {
                        arguments.Add("-c");
                        arguments.Add($"remote.{probe}.url={originUrl}");
                    }
                }
            }
            catch (GitOperationException ex) when (ex.ExitCode == 1)
            {
                // No existing origin URL; the proposed URL is the only destination.
            }

            arguments.Add("remote");
            arguments.Add("--verbose");
            effective = await runner
                .RunAsync(repository, arguments, GitCommandOptions.Local, cancellationToken)
                .ConfigureAwait(false);
        }

        string[] destinations = effective.Stdout.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        if (!hasPushUrls)
        {
            // Verbose listing includes remotes supplied only through command configuration.
            string prefix = probe + "\t";
            const string suffix = " (push)";
            destinations = destinations
                .Where(line =>
                    line.StartsWith(prefix, StringComparison.Ordinal) && line.EndsWith(suffix, StringComparison.Ordinal)
                )
                .Select(line => line[prefix.Length..^suffix.Length])
                .ToArray();
        }

        if (
            !HostedGitRemoteUrl.TryParse(url, url, out HostedGitRemoteUrl? target)
            || destinations.Length == 0
            || destinations.Any(destination =>
                !HostedGitRemoteUrl.TryParse(destination, url, out HostedGitRemoteUrl? actual)
                || actual.RepositoryId != target.RepositoryId
            )
        )
        {
            throw new InvalidOperationException(Strings.HostedGit_PushDestinationMismatch);
        }
    }

    private async Task<RemoteOpResult> PushCoreAsync(IProgress<string>? progress, CancellationToken cancellationToken)
    {
        RepositoryInfo repository = GetRepository();
        IGitCliRunner runner = await GetInstalledRunnerCoreAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            CheckedOutBranchTip currentTip = await GetCheckedOutBranchTipCoreAsync(
                    repository,
                    runner,
                    cancellationToken
                )
                .ConfigureAwait(false);
            BranchUpstreamConfiguration? upstream = await GetBranchUpstreamConfigurationAsync(
                    repository,
                    runner,
                    currentTip.RefName,
                    cancellationToken
                )
                .ConfigureAwait(false);
            string branchName = GetBranchShortName(currentTip.RefName);
            string remoteRef =
                upstream is not null
                && string.Equals(upstream.RemoteName, "origin", StringComparison.Ordinal)
                && IsValidLocalBranchRef(upstream.RemoteRef)
                    ? upstream.RemoteRef
                    : $"refs/heads/{branchName}";
            // A config write interrupted between the remote and merge keys leaves a non-null
            // upstream that the next push would otherwise accept. Repair that half too.
            if (
                await CheckPushAgainstCombinedHistoryAsync(
                        repository,
                        runner,
                        currentTip,
                        remoteRef,
                        progress,
                        cancellationToken
                    )
                    .ConfigureAwait(false) is
                { } refusal
            )
            {
                return refusal;
            }

            bool needsUpstream =
                upstream is null
                || upstream.RemoteName.Length == 0
                || (
                    string.Equals(upstream.RemoteName, "origin", StringComparison.Ordinal)
                    && (upstream.RemoteRef.Length == 0 || !IsValidLocalBranchRef(upstream.RemoteRef))
                );
            var arguments = new List<string>(s_lfsUploadAgentOverrides) { "push", "--progress" };
            arguments.Add("origin");
            // Both attempts push the tip captured before the first one. A branch that advances
            // while the retry waits must not publish a commit the user has not seen pushed.
            arguments.Add($"{currentTip.Commit}:{remoteRef}");
            string? originUrl = await GetOriginUrlAsync(repository, runner, cancellationToken).ConfigureAwait(false);
            IReadOnlyList<string> pushUrls = await GetOriginPushUrlsAsync(repository, runner, cancellationToken)
                .ConfigureAwait(false);
            // A failed retry reaches the catch below like a failed first attempt.
            await RunPushWithLfsRetryAsync(
                    repository,
                    runner,
                    arguments,
                    IsHostedOrigin(pushUrls, originUrl),
                    progress,
                    cancellationToken
                )
                .ConfigureAwait(false);

            if (needsUpstream)
            {
                try
                {
                    // The push has already completed; a local config lock must not turn it into a
                    // canceled or failed operation. The next push repairs the tracking if this fails.
                    await SetPushUpstreamAsync(repository, runner, branchName, remoteRef, CancellationToken.None)
                        .ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    LogWarningBestEffort(ex, "Failed to set the push upstream after a completed push.");
                }
            }

            await TryQueueStatusChangedCoreAsync(cancellationToken).ConfigureAwait(false);
            return new RemoteOpResult.Success(pushUrls);
        }
        catch (GitOperationException ex)
        {
            CaptureRecoverableLock(ex);
            return MapRemoteFailure(ex);
        }
    }

    private static async Task SetPushUpstreamAsync(
        RepositoryInfo repository,
        IGitCliRunner runner,
        string branchName,
        string remoteRef,
        CancellationToken cancellationToken
    )
    {
        try
        {
            await runner
                .RunAsync(
                    repository,
                    ["config", "--local", "--replace-all", $"branch.{branchName}.remote", "origin"],
                    GitCommandOptions.Local,
                    cancellationToken
                )
                .ConfigureAwait(false);
            await runner
                .RunAsync(
                    repository,
                    ["config", "--local", "--replace-all", $"branch.{branchName}.merge", remoteRef],
                    GitCommandOptions.Local,
                    cancellationToken
                )
                .ConfigureAwait(false);
        }
        catch
        {
            await TryUnsetUpstreamAsync(repository, runner, branchName).ConfigureAwait(false);
            throw;
        }
    }

    private static async Task TryUnsetUpstreamAsync(RepositoryInfo repository, IGitCliRunner runner, string branchName)
    {
        foreach (string key in new[] { $"branch.{branchName}.remote", $"branch.{branchName}.merge" })
        {
            try
            {
                await runner
                    .RunAsync(
                        repository,
                        ["config", "--local", "--unset-all", key],
                        GitCommandOptions.Local,
                        CancellationToken.None
                    )
                    .ConfigureAwait(false);
            }
            catch (GitOperationException ex) when (ex.ExitCode == 5)
            {
                // The key was not written.
            }
            catch (Exception)
            {
                // A failed rollback must not replace the completed push's result.
            }
        }
    }

    internal static bool IsHostedRemote(string? url)
    {
        return url is not null
            && (HostedGitRemoteUrl.TryParse(url, out _) || HostedGitRemoteUrl.TryGetRepositoryId(url, out _));
    }

    // A hosted repository can advertise a Git origin on another host. Its push URLs are the effective
    // destinations; the fetch URL is the fallback when Git reports none.
    private static bool IsHostedOrigin(IReadOnlyList<string> pushUrls, string? originUrl) =>
        pushUrls.Count > 0 ? pushUrls.Any(IsHostedRemote) : IsHostedRemote(originUrl);

    // Git LFS keeps the parts hosted Git already stored, so one more push resumes the failed object
    // instead of uploading the whole project again.
    private static async Task RunPushWithLfsRetryAsync(
        RepositoryInfo repository,
        IGitCliRunner runner,
        IReadOnlyList<string> arguments,
        bool isHosted,
        IProgress<string>? progress,
        CancellationToken cancellationToken
    )
    {
        try
        {
            await runner
                .RunAsync(repository, arguments, NetworkOptions(progress), cancellationToken, progress)
                .ConfigureAwait(false);
        }
        catch (GitOperationException ex) when (isHosted && IsTransientLfsFailure(ex.Stderr))
        {
            progress?.Report(Strings.VersionControl_PushRetryingAfterLfsFailure);
            await runner
                .RunAsync(repository, arguments, NetworkOptions(progress), cancellationToken, progress)
                .ConfigureAwait(false);
        }
    }

    private static bool IsTransientLfsFailure(string stderr)
    {
        return !HasPermanentLfsFailure(stderr)
            && ContainsAny(
                stderr,
                "Hosted Git did not accept an LFS part",
                "Hosted Git did not accept every LFS part",
                "Hosted Git did not confirm the upload",
                "The tus upload did not advance",
                "The LFS upload stalled",
                "Hosted Git did not answer the LFS request",
                "Hosted Git rejected the LFS upload: HTTP 5",
                "Hosted Git rejected the LFS upload: HTTP 408",
                "Hosted Git rejected the LFS upload: HTTP 429"
            );
    }

    // One push can report a transient failure for one object and a permanent one for another.
    // A permanent or quota failure makes the whole push fail again, so do not retry it.
    private static bool HasPermanentLfsFailure(string stderr)
    {
        if (
            ContainsAny(
                stderr,
                "quota",
                "10,000 LFS objects",
                "LFS objects are limited",
                "LFS objects over 5 GB",
                "LFS SHA-256 mismatch"
            )
        )
        {
            return true;
        }

        // Any 4xx status other than 408 and 429.
        const string Rejected = "Hosted Git rejected the LFS upload: HTTP 4";
        for (
            int index = stderr.IndexOf(Rejected, StringComparison.Ordinal);
            index >= 0;
            index = stderr.IndexOf(Rejected, index + 1, StringComparison.Ordinal)
        )
        {
            int code = index + Rejected.Length;
            if (
                code + 1 < stderr.Length
                && char.IsAsciiDigit(stderr[code])
                && char.IsAsciiDigit(stderr[code + 1])
                && stderr.AsSpan(code, 2) is not ("08" or "29")
            )
            {
                return true;
            }
        }

        return false;
    }

    private static async Task<BranchUpstreamConfiguration?> GetBranchUpstreamConfigurationAsync(
        RepositoryInfo repository,
        IGitCliRunner runner,
        string localBranchRef,
        CancellationToken cancellationToken
    )
    {
        // Read both branch configuration values in one Git call so an external config write cannot create a
        // mixed pair, and keep the NUL-delimited value intact (a trailing space or NBSP is part of the value).
        string branchName = GetBranchShortName(localBranchRef);
        string remoteKey = $"branch.{branchName}.remote";
        string mergeKey = $"branch.{branchName}.merge";
        GitCommandResult result;
        try
        {
            result = await runner
                .RunAsync(
                    repository,
                    ["config", "--null", "--get-regexp", "^branch\\."],
                    GitCommandOptions.Local,
                    cancellationToken
                )
                .ConfigureAwait(false);
        }
        catch (GitOperationException ex) when (ex.ExitCode == 1)
        {
            return null;
        }

        string? remoteName = null;
        string? remoteRef = null;
        foreach (string record in result.Stdout.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            int newline = record.IndexOf('\n');
            string key = newline < 0 ? record : record[..newline];
            if (
                !string.Equals(key, remoteKey, StringComparison.Ordinal)
                && !string.Equals(key, mergeKey, StringComparison.Ordinal)
            )
            {
                continue;
            }

            if (newline < 0)
            {
                // Git rejects a valueless branch.<name>.remote or .merge key as an invalid upstream.
                return new BranchUpstreamConfiguration(string.Empty, string.Empty);
            }

            string value = record[(newline + 1)..];
            if (string.Equals(key, remoteKey, StringComparison.Ordinal))
                remoteName = value;
            else if (string.Equals(key, mergeKey, StringComparison.Ordinal) && remoteRef is null)
                remoteRef = value;
        }

        if (string.IsNullOrEmpty(remoteName) && string.IsNullOrEmpty(remoteRef))
            return null;

        return new BranchUpstreamConfiguration(remoteName ?? string.Empty, remoteRef ?? string.Empty);
    }

    private static async Task<BranchUpstreamConfiguration?> TryGetBranchUpstreamConfigurationAsync(
        RepositoryInfo repository,
        IGitCliRunner runner,
        string localBranchRef,
        CancellationToken cancellationToken
    )
    {
        BranchUpstreamConfiguration? upstream = await GetBranchUpstreamConfigurationAsync(
                repository,
                runner,
                localBranchRef,
                cancellationToken
            )
            .ConfigureAwait(false);
        return
            upstream is { RemoteName.Length: > 0, RemoteRef.Length: > 0 } && IsValidLocalBranchRef(upstream.RemoteRef)
            ? upstream
            : null;
    }

    private async Task<PullPreflightResult> PreflightPullCoreAsync(
        CheckedOutBranchTip expectedCurrent,
        CancellationToken cancellationToken,
        IProgress<string>? progress
    )
    {
        await EnsureNotConflictedCoreAsync(cancellationToken).ConfigureAwait(false);
        ValidateAttachedBranchTip(expectedCurrent, nameof(expectedCurrent));
        RepositoryInfo repository = GetRepository();
        IGitCliRunner runner = await GetInstalledRunnerCoreAsync(cancellationToken).ConfigureAwait(false);
        await EnsureNoExternalRepositoryOperationAsync(repository, runner, cancellationToken).ConfigureAwait(false);
        await EnsureCheckedOutTipUnchangedAsync(
                repository,
                runner,
                expectedCurrent,
                "The checked-out branch changed before the pull preflight started.",
                cancellationToken
            )
            .ConfigureAwait(false);

        FetchedUpstream upstream = await FetchUpstreamAsync(
                repository,
                runner,
                expectedCurrent,
                cancellationToken,
                progress
            )
            .ConfigureAwait(false);
        if (upstream.Failure is not null)
        {
            return new PullPreflightResult(upstream.Failure, RequiresTransition: false, UpstreamCommit: null);
        }

        string upstreamCommit = upstream.Commit;
        PullRelation relation = upstream.Relation;

        await EnsureCheckedOutTipUnchangedAsync(
                repository,
                runner,
                expectedCurrent,
                "The checked-out branch changed while the pull preflight was running.",
                cancellationToken
            )
            .ConfigureAwait(false);

        await EnsureNoExternalRepositoryOperationAsync(repository, runner, cancellationToken).ConfigureAwait(false);

        // Histories that only look diverged because another copy combined them are taken over.
        CombinedHistoryAdoption? adoption =
            relation == PullRelation.Diverged
                ? await TryPlanCombinedHistoryAdoptionAsync(
                        repository,
                        runner,
                        expectedCurrent,
                        upstreamCommit,
                        cancellationToken
                    )
                    .ConfigureAwait(false)
                : null;
        if (
            (relation == PullRelation.LocalBehind || adoption is { ChangesFiles: true })
            && repository.Pathspec != "."
            && !await IsOutsideProjectCleanAsync(repository, runner, cancellationToken).ConfigureAwait(false)
        )
        {
            // The pull refuses unrelated changes elsewhere in the repository, but only after the
            // project has been closed for it. Report them while the project is still open.
            return new PullPreflightResult(
                new RemoteOpResult.RepositoryDirty(),
                RequiresTransition: false,
                UpstreamCommit: null
            );
        }

        if (adoption is not null)
        {
            return new PullPreflightResult(
                new RemoteOpResult.Success(),
                RequiresTransition: true,
                upstreamCommit,
                adoption
            );
        }

        return relation switch
        {
            PullRelation.LocalBehind => new PullPreflightResult(
                new RemoteOpResult.Success(),
                RequiresTransition: true,
                upstreamCommit
            ),
            PullRelation.Equal or PullRelation.LocalAhead => new PullPreflightResult(
                new RemoteOpResult.Success(),
                RequiresTransition: false,
                UpstreamCommit: null
            ),
            _ => new PullPreflightResult(
                new RemoteOpResult.Diverged(string.Empty),
                RequiresTransition: false,
                UpstreamCommit: null
            ),
        };
    }

    // Fast-forwards to the commit the preflight fetched. The project's local changes would stop the
    // merge whenever the pull touches the same files, so they wait in a stash entry and come back
    // afterwards. When they cannot come back, Git keeps that entry and leaves the conflicts in the
    // worktree, and the user resolves them as with any stash.
    private async Task<RemoteOpResult> PullFastForwardCoreAsync(
        string upstreamCommit,
        CancellationToken cancellationToken
    )
    {
        GitRevisionValidator.ValidateCommitId(upstreamCommit, nameof(upstreamCommit));
        await EnsureNotConflictedCoreAsync(cancellationToken).ConfigureAwait(false);
        RepositoryInfo repository = GetRepository();
        IGitCliRunner runner = await GetInstalledRunnerCoreAsync(cancellationToken).ConfigureAwait(false);
        await GetAttachedBranchRefCoreAsync(repository, runner, cancellationToken).ConfigureAwait(false);
        await EnsureNoExternalRepositoryOperationAsync(repository, runner, cancellationToken).ConfigureAwait(false);
        EnsureWorktreeMutationAllowed();

        // Like the branch switch, the merge refuses to overwrite an ignored file the pull adds.
        RemoteOpResult result = await RunKeepingProjectChangesAsync(
                repository,
                runner,
                [.. s_lfsPathFilterOverrides, "merge", "--ff-only", "--no-overwrite-ignore", upstreamCommit],
                cancellationToken
            )
            .ConfigureAwait(false);
        await TryQueueStatusChangedCoreAsync(cancellationToken).ConfigureAwait(false);
        return result;
    }

    // Runs a Git command that changes the project's files while its local changes wait in a stash entry.
    private async Task<RemoteOpResult> RunKeepingProjectChangesAsync(
        RepositoryInfo repository,
        IGitCliRunner runner,
        string[] arguments,
        CancellationToken cancellationToken
    )
    {
        bool stashed = await StashProjectChangesAsync(repository, runner, cancellationToken).ConfigureAwait(false);
        try
        {
            await runner
                .RunAsync(
                    repository,
                    arguments,
                    new GitCommandOptions(GitCommandExecutionKind.LocalWithLfs),
                    cancellationToken
                )
                .ConfigureAwait(false);
        }
        catch (GitOperationException failure)
        {
            CaptureRecoverableLock(failure);
            string? failedPop = stashed ? await TryPopStashAsync(repository, runner).ConfigureAwait(false) : null;
            return failedPop is null
                ? MapRemoteFailure(failure)
                : new RemoteOpResult.Failed(
                    JoinMessages(
                        failure.Stderr,
                        string.Format(
                            System.Globalization.CultureInfo.CurrentCulture,
                            Strings.VersionControl_PullFailedChangesKeptInStashFormat,
                            PullStashMessage
                        ),
                        failedPop
                    )
                );
        }
        catch when (stashed)
        {
            // A failure that is not Git's own still puts the local changes back.
            await TryPopStashAsync(repository, runner).ConfigureAwait(false);
            throw;
        }

        string? failedRestore = stashed ? await TryPopStashAsync(repository, runner).ConfigureAwait(false) : null;
        return failedRestore is null
            ? new RemoteOpResult.Success()
            : new RemoteOpResult.Failed(
                JoinMessages(
                    string.Format(
                        System.Globalization.CultureInfo.CurrentCulture,
                        Strings.VersionControl_PullChangesKeptInStashFormat,
                        PullStashMessage
                    ),
                    failedRestore
                )
            );
    }

    // Returns whether Git made a stash entry: git stash push succeeds without one when the project has
    // nothing to stash. The snapshot pathspecs keep .beutl state and .tmp files where they are.
    private async Task<bool> StashProjectChangesAsync(
        RepositoryInfo repository,
        IGitCliRunner runner,
        CancellationToken cancellationToken
    )
    {
        string? previous = await TryResolveCommitAsync(repository, runner, "refs/stash", cancellationToken)
            .ConfigureAwait(false);
        await runner
            .RunAsync(
                repository,
                [
                    .. s_lfsPathFilterOverrides,
                    "stash",
                    "push",
                    "--include-untracked",
                    "-m",
                    PullStashMessage,
                    "--",
                    .. CreateSnapshotPathspecs(repository),
                ],
                new GitCommandOptions(GitCommandExecutionKind.LocalWithLfs) { UseLiteralPathspecs = false },
                cancellationToken
            )
            .ConfigureAwait(false);
        string? current = await TryResolveCommitAsync(repository, runner, "refs/stash", CancellationToken.None)
            .ConfigureAwait(false);
        return !string.Equals(previous, current, StringComparison.OrdinalIgnoreCase);
    }

    // Returns null once the stash entry is applied and dropped. Otherwise git stash pop keeps the entry
    // and this returns what Git reported, which is empty for a plain conflict because Git names the
    // conflicted files on its standard output.
    private async Task<string?> TryPopStashAsync(RepositoryInfo repository, IGitCliRunner runner)
    {
        try
        {
            await runner
                .RunAsync(
                    repository,
                    [.. s_lfsPathFilterOverrides, "stash", "pop"],
                    new GitCommandOptions(GitCommandExecutionKind.LocalWithLfs),
                    CancellationToken.None
                )
                .ConfigureAwait(false);
            return null;
        }
        catch (GitOperationException ex)
        {
            LogWarningBestEffort(
                ex,
                "The project's local changes could not be reapplied after the pull and stay in the stash."
            );
            return ex.Stderr;
        }
    }

    private static string JoinMessages(params string[] messages)
    {
        return string.Join(
            " ",
            messages
                .Where(static message => !string.IsNullOrWhiteSpace(message))
                .Select(static message => message.Trim())
        );
    }

    // Fetches the branch's upstream and relates it to the expected tip. A refused or failed fetch comes back as
    // Failure, which each caller reports in its own result.
    private async Task<FetchedUpstream> FetchUpstreamAsync(
        RepositoryInfo repository,
        IGitCliRunner runner,
        CheckedOutBranchTip expectedCurrent,
        CancellationToken cancellationToken,
        IProgress<string>? progress
    )
    {
        bool hasOrigin = (await GetRemotesCoreAsync(cancellationToken).ConfigureAwait(false)).Count > 0;
        PullFetchTarget fetchTarget = await ResolvePullFetchTargetAsync(
                repository,
                runner,
                hasOrigin,
                expectedCurrent.RefName,
                cancellationToken
            )
            .ConfigureAwait(false);
        if (fetchTarget.Refusal is not null)
        {
            return new FetchedUpstream(string.Empty, default, fetchTarget.Refusal);
        }

        try
        {
            await runner
                .RunAsync(
                    repository,
                    progress is null
                        ? ["fetch", .. fetchTarget.Arguments]
                        : ["fetch", "--progress", .. fetchTarget.Arguments],
                    GitCommandOptions.Network,
                    cancellationToken,
                    progress
                )
                .ConfigureAwait(false);
        }
        catch (GitOperationException ex)
        {
            CaptureRecoverableLock(ex);
            return new FetchedUpstream(string.Empty, default, MapRemoteFailure(ex));
        }

        string upstreamRef = fetchTarget.UpstreamRef;
        GitCommandResult upstreamResult;
        try
        {
            upstreamResult = await runner
                .RunAsync(
                    repository,
                    ["rev-parse", "--verify", $"{upstreamRef}^{{commit}}"],
                    GitCommandOptions.Local,
                    cancellationToken
                )
                .ConfigureAwait(false);
        }
        catch (GitOperationException ex)
        {
            CaptureRecoverableLock(ex);
            return new FetchedUpstream(string.Empty, default, MapRemoteFailure(ex));
        }

        string upstreamCommit = upstreamResult.Stdout.Trim();
        PullRelation relation = await GetPullRelationAsync(
                repository,
                runner,
                expectedCurrent.Commit,
                upstreamCommit,
                cancellationToken
            )
            .ConfigureAwait(false);
        return new FetchedUpstream(upstreamCommit, relation);
    }

    private static async Task<PullFetchTarget> ResolvePullFetchTargetAsync(
        RepositoryInfo repository,
        IGitCliRunner runner,
        bool hasOrigin,
        string localBranchRef,
        CancellationToken cancellationToken
    )
    {
        string? configuredUpstream = await TryGetUpstreamRefAsync(repository, runner, cancellationToken)
            .ConfigureAwait(false);
        string branchName = GetBranchShortName(localBranchRef);
        string upstreamRef = $"{OriginRefPrefix}{branchName}";
        if (configuredUpstream is null)
        {
            // A branch configuration written before its remote-tracking ref exists (for example by an
            // interrupted first push or by a branch --set-upstream-to without fetching) is still the branch
            // this branch follows. Resolve the same configuration HasConfiguredUpstreamAsync accepts rather than
            // silently falling back to origin/<local branch>.
            BranchUpstreamConfiguration? configured = await TryGetBranchUpstreamConfigurationAsync(
                    repository,
                    runner,
                    localBranchRef,
                    cancellationToken
                )
                .ConfigureAwait(false);
            if (configured is not null)
            {
                if (!string.Equals(configured.RemoteName, "origin", StringComparison.Ordinal))
                {
                    return new PullFetchTarget(
                        [],
                        upstreamRef,
                        new RemoteOpResult.Failed(Strings.VersionControl_PullUpstreamOnAnotherRemote)
                    );
                }

                branchName = GetBranchShortName(configured.RemoteRef);
                upstreamRef = $"{OriginRefPrefix}{branchName}";
            }
        }

        if (configuredUpstream is not null && !configuredUpstream.StartsWith(OriginRefPrefix, StringComparison.Ordinal))
        {
            // Beutl pulls only from origin, whether or not the repository has one. Fast-forwarding to
            // origin's branch of the same name would follow history this branch does not track.
            return new PullFetchTarget(
                [],
                upstreamRef,
                new RemoteOpResult.Failed(Strings.VersionControl_PullUpstreamOnAnotherRemote)
            );
        }

        if (!hasOrigin)
        {
            return new PullFetchTarget([], "@{upstream}");
        }

        if (configuredUpstream is not null && configuredUpstream.Length > OriginRefPrefix.Length)
        {
            upstreamRef = configuredUpstream;
            branchName = configuredUpstream[OriginRefPrefix.Length..];
        }

        return new PullFetchTarget(["origin", $"+refs/heads/{branchName}:{upstreamRef}"], upstreamRef);
    }
}

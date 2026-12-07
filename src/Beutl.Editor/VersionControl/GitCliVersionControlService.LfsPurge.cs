using Beutl.Language;

namespace Beutl.Editor.VersionControl;

internal sealed partial class GitCliVersionControlService
{
    private const string LfsPurgeOriginalRefsPrefix = "refs/original/";
    private const string LfsPurgeIndexFilterVariable = "GIT_LITERAL_PATHSPECS";

    private async Task<LfsPurgePreview> PreviewUnusedLfsFilesCoreAsync(
        IProgress<string>? progress,
        CancellationToken cancellationToken)
    {
        RepositoryInfo repository = GetRepository();
        (GitAvailability availability, IGitCliRunner runner) =
            await GetInstalledRuntimeCoreAsync(cancellationToken).ConfigureAwait(false);
        if (!availability.LfsInstalled)
        {
            throw new InvalidOperationException(
                "Git LFS is not installed. Install Git LFS to delete unused LFS files from the remote.");
        }

        await EnsureNoExternalRepositoryOperationAsync(repository, runner, cancellationToken)
            .ConfigureAwait(false);

        progress?.Report(Strings.VersionControl_CheckingUnusedLfsFiles);
        string pushUrl = await ResolveLfsPurgePushUrlAsync(repository, runner, cancellationToken)
            .ConfigureAwait(false);
        await FetchOriginForLfsPurgeAsync(repository, runner, cancellationToken)
            .ConfigureAwait(false);

        IReadOnlyList<LfsPurgeRefSnapshot> refs =
            await GetLfsPurgeRefsAsync(repository, runner, cancellationToken)
                .ConfigureAwait(false);
        if (refs.Count == 0)
        {
            return new LfsPurgePreview([], 0, 0, [], [], pushUrl);
        }

        IReadOnlyList<LfsPurgeRefSnapshot> tipRefs =
            await GetLfsPurgeTipRefsAsync(repository, runner, refs, cancellationToken)
                .ConfigureAwait(false);
        HashSet<string> tipPaths =
            await GetPathsAtRefTipsAsync(
                    repository,
                    runner,
                    tipRefs,
                    cancellationToken)
                .ConfigureAwait(false);
        IReadOnlyList<LfsHistoryEntry> history =
            await GetLfsHistoryAsync(repository, runner, cancellationToken)
                .ConfigureAwait(false);

        string[] unusedPaths = history
            .Select(static entry => entry.Path)
            .Where(path => !tipPaths.Contains(path))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();
        if (unusedPaths.Length == 0)
        {
            return new LfsPurgePreview([], 0, 0, refs, [], pushUrl, tipRefs);
        }

        var unusedPathSet = new HashSet<string>(unusedPaths, StringComparer.Ordinal);
        var usedOids = new HashSet<string>(
            history
                .Where(entry => tipPaths.Contains(entry.Path))
                .Select(static entry => entry.Oid),
            StringComparer.Ordinal);
        (string Oid, long Size)[] unusedObjects = history
            .Where(entry => unusedPathSet.Contains(entry.Path) && !usedOids.Contains(entry.Oid))
            .GroupBy(static entry => entry.Oid, StringComparer.Ordinal)
            .Select(static group => (
                group.Key,
                group.Max(static entry => entry.Size)))
            .ToArray();
        long unusedBytes = unusedObjects.Aggregate(
            0L,
            static (total, item) => total > long.MaxValue - item.Size
                ? long.MaxValue
                : total + item.Size);

        IReadOnlyList<LfsPurgePushTarget> targets = await GetLfsPurgePushTargetsAsync(
                repository,
                runner,
                refs,
                cancellationToken)
            .ConfigureAwait(false);
        return new LfsPurgePreview(
            unusedPaths,
            unusedObjects.Length,
            unusedBytes,
            refs,
            targets,
            pushUrl,
            tipRefs);
    }

    private async Task<LfsPurgeResult> PurgeUnusedLfsFilesCoreAsync(
        LfsPurgePreview preview,
        IProgress<string>? progress,
        CancellationToken cancellationToken)
    {
        RepositoryInfo repository = GetRepository();
        (GitAvailability availability, IGitCliRunner runner) =
            await GetInstalledRuntimeCoreAsync(cancellationToken).ConfigureAwait(false);
        if (!availability.LfsInstalled)
        {
            throw new InvalidOperationException(
                "Git LFS is not installed. Install Git LFS to delete unused LFS files from the remote.");
        }

        if (preview.Paths.Count == 0)
        {
            return new LfsPurgeResult(0, 0, 0, 0, LocalCleanupFailed: false);
        }

        await EnsureNoExternalRepositoryOperationAsync(repository, runner, cancellationToken)
            .ConfigureAwait(false);
        await EnsureNoLfsPurgeBackupsAsync(repository, runner, cancellationToken)
            .ConfigureAwait(false);
        string currentPushUrl = await ResolveLfsPurgePushUrlAsync(
                repository,
                runner,
                cancellationToken)
            .ConfigureAwait(false);
        string effectivePushUrl = preview.PushUrl.Length > 0
            ? preview.PushUrl
            : currentPushUrl;
        if (preview.PushUrl.Length > 0
            && !string.Equals(preview.PushUrl, currentPushUrl, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "The remote push URL changed while the LFS history rewrite was waiting for confirmation.");
        }

        IReadOnlyList<LfsPurgeRefSnapshot> currentRefs =
            await GetLfsPurgeRefsAsync(repository, runner, cancellationToken)
                .ConfigureAwait(false);
        EnsureLfsPurgeRefsUnchanged(preview.Refs, currentRefs);
        if (preview.TipRefs is { Count: > 0 } expectedTips)
        {
            IReadOnlyList<LfsPurgeRefSnapshot> currentTips =
                await GetLfsPurgeTipRefsAsync(repository, runner, currentRefs, cancellationToken)
                    .ConfigureAwait(false);
            EnsureLfsPurgeRefsUnchanged(expectedTips, currentTips);
        }

        IReadOnlyList<LfsPurgePushTarget> currentTargets =
            await GetLfsPurgePushTargetsAsync(
                    repository,
                    runner,
                    currentRefs,
                    cancellationToken)
                .ConfigureAwait(false);
        EnsureLfsPurgePushTargetsUnchanged(preview.PushTargets, currentTargets);

        string pathsFile = await GetLfsPurgePathsFileAsync(
                repository,
                runner,
                cancellationToken)
            .ConfigureAwait(false);
        bool rewritten = false;
        IReadOnlyList<LfsPurgeRefSnapshot>? rewrittenRefs = null;
        IReadOnlyDictionary<string, string>? pushSources = null;
        bool pushStarted = false;
        try
        {
            await File.WriteAllBytesAsync(
                    pathsFile,
                    BuildLfsPurgePathSpecFile(preview.Paths),
                    cancellationToken)
                .ConfigureAwait(false);
            progress?.Report(Strings.VersionControl_RewritingLfsHistory);
            await RunLfsPurgeFilterBranchAsync(
                    repository,
                    runner,
                    preview.Refs,
                    pathsFile,
                    cancellationToken)
                .ConfigureAwait(false);
            rewritten = true;
            rewrittenRefs = await GetLfsPurgeRewrittenRefsAsync(
                    repository,
                    runner,
                    preview.Refs,
                    cancellationToken)
                .ConfigureAwait(false);

            if (preview.PushTargets.Count > 0)
            {
                if (preview.PushUrl.Length > 0)
                {
                    // Re-check right before the push, but print no URL: the configured one may carry
                    // credentials that must not appear in the process list.
                    string pushUrlBeforePush = await ResolveLfsPurgePushUrlAsync(
                            repository,
                            runner,
                            CancellationToken.None)
                        .ConfigureAwait(false);
                    if (!string.Equals(
                            preview.PushUrl,
                            pushUrlBeforePush,
                            StringComparison.Ordinal))
                    {
                        throw new InvalidOperationException(
                            "The remote push URL changed while the LFS history rewrite was waiting for confirmation.");
                    }
                }

                progress?.Report(Strings.VersionControl_ForcePushingLfsHistory);
                string? resolvedPushUrl = await ResolveEffectiveLfsPurgePushUrlAsync(
                        repository,
                        runner,
                        effectivePushUrl,
                        CancellationToken.None)
                    .ConfigureAwait(false);
                if (!string.Equals(
                        resolvedPushUrl,
                        effectivePushUrl,
                        StringComparison.Ordinal))
                {
                    throw new InvalidOperationException(
                        "The push URL resolves to a different endpoint than the one verified.");
                }

                pushSources = CreateLfsPurgeSourceMap(
                    preview.Refs,
                    rewrittenRefs ?? []);
                pushStarted = true;
                await PushLfsPurgeRefsAsync(
                        repository,
                        runner,
                        preview.PushTargets,
                        pushSources,
                        effectivePushUrl,
                        CancellationToken.None)
                    .ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            bool? published = pushStarted && pushSources is not null
                ? await RemoteHasLfsPurgeTargetsAsync(
                        repository,
                        runner,
                        preview.PushTargets,
                        pushSources,
                        effectivePushUrl,
                        CancellationToken.None)
                    .ConfigureAwait(false)
                : false;
            if (published is null)
            {
                // The push may have reached the remote. Keep the rewritten refs and their backups
                // for reconciliation instead of restoring over a publication we cannot see.
                throw new InvalidOperationException(
                    "The push outcome could not be confirmed. Local refs and backups were kept for reconciliation.",
                    ex);
            }

            if (published == false)
            {
                if (rewritten || await HasLfsPurgeOriginalRefsAsync(repository, runner, CancellationToken.None)
                        .ConfigureAwait(false))
                {
                    try
                    {
                        IReadOnlyList<LfsPurgeRefSnapshot> rewrittenSnapshots = rewrittenRefs
                            ?? await GetLfsPurgeRewrittenRefsAsync(
                                    repository,
                                    runner,
                                    preview.Refs,
                                    CancellationToken.None)
                                .ConfigureAwait(false);
                        await RestoreLfsPurgeRefsAsync(
                                repository,
                                runner,
                                preview.Refs,
                                rewrittenSnapshots,
                                CancellationToken.None)
                            .ConfigureAwait(false);
                    }
                    catch (Exception rollbackFailure)
                    {
                        throw new AggregateException(
                            "The history rewrite failed and the original refs could not be restored.",
                            ex,
                            rollbackFailure);
                    }
                }

                throw;
            }

            // The atomic push reached the remote even though the client lost the acknowledgement.
            // Keep the rewritten local refs and finish the local cleanup.
        }
        finally
        {
            TryDeleteFile(pathsFile);
        }

        bool localCleanupFailed = false;
        try
        {
            await DeleteLfsPurgeOriginalRefsAsync(repository, runner, preview.Refs, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            LogWarningBestEffort(
                ex,
                "Could not remove the history-rewrite backup refs after an LFS purge.");
            localCleanupFailed = true;
        }

        int? prunedObjectCount = null;
        if (!localCleanupFailed)
        {
            try
            {
                progress?.Report(Strings.VersionControl_DeletingUnusedLfsFiles);
                LfsPruneResult prune = await PruneLfsFilesCoreAsync(cancellationToken)
                    .ConfigureAwait(false);
                prunedObjectCount = prune.DeletedObjectCount;
            }
            catch (Exception ex)
            {
                LogWarningBestEffort(
                    ex,
                    "Could not prune local LFS objects after a remote LFS purge.");
                localCleanupFailed = true;
            }
        }

        return new LfsPurgeResult(
            preview.Paths.Count,
            preview.Refs.Count,
            preview.PushTargets.Count,
            prunedObjectCount,
            localCleanupFailed);
    }

    private static async Task<string> ResolveLfsPurgePushUrlAsync(
        RepositoryInfo repository,
        IGitCliRunner runner,
        CancellationToken cancellationToken)
    {
        GitCommandResult fetch = await runner.RunAsync(
                repository,
                ["remote", "get-url", "--all", "origin"],
                GitCommandOptions.Local,
                cancellationToken)
            .ConfigureAwait(false);
        string[] fetchUrls = fetch.Stdout
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(static line => line.Trim())
            .Where(static line => line.Length > 0)
            .ToArray();
        IReadOnlyList<string> pushUrls = await GetOriginPushUrlsAsync(
                repository,
                runner,
                cancellationToken)
            .ConfigureAwait(false);
        if (fetchUrls.Length != 1
            || pushUrls.Count != 1
            || !string.Equals(fetchUrls[0], pushUrls[0], StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                Strings.VersionControl_LfsPurgePushUrlMismatch);
        }

        return pushUrls[0];
    }

    private static async Task FetchOriginForLfsPurgeAsync(
        RepositoryInfo repository,
        IGitCliRunner runner,
        CancellationToken cancellationToken)
    {
        try
        {
            await runner.RunAsync(
                    repository,
                    ["fetch", "--prune", "--tags", "origin"],
                    new GitCommandOptions(
                        GitCommandExecutionKind.Network,
                        MaxStdoutBytes: MaxLfsPurgeGitOutputBytes),
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (GitOperationException ex)
        {
            throw new InvalidOperationException(
                $"The remote could not be fetched before rewriting history. {ex.Stderr}".TrimEnd(),
                ex);
        }
    }

    private static async Task<IReadOnlyList<LfsPurgeRefSnapshot>> GetLfsPurgeRefsAsync(
        RepositoryInfo repository,
        IGitCliRunner runner,
        CancellationToken cancellationToken)
    {
        GitCommandResult result = await runner.RunAsync(
                repository,
                [
                    "for-each-ref",
                    "--format=%(refname)%00%(objectname)%00%(symref)",
                    "refs/heads",
                    "refs/tags",
                    "refs/remotes/origin",
                ],
                GitCommandOptions.Local,
                cancellationToken)
            .ConfigureAwait(false);
        var refs = new List<LfsPurgeRefSnapshot>();
        foreach (string rawLine in result.Stdout.Split('\n'))
        {
            string line = rawLine.TrimEnd('\r');
            if (line.Length == 0)
            {
                continue;
            }

            string[] fields = line.Split('\0');
            if (fields.Length != 3)
            {
                throw new InvalidOperationException(
                    "Git returned a malformed ref while preparing the LFS history rewrite.");
            }

            // A symbolic ref such as refs/remotes/origin/HEAD follows the branch it names.
            if (fields[2].Length != 0)
            {
                continue;
            }

            string refName = fields[0];
            if (!IsLfsPurgeRef(refName))
            {
                continue;
            }

            GitRevisionValidator.ValidateCommitId(fields[1], nameof(result));
            refs.Add(new LfsPurgeRefSnapshot(refName, fields[1]));
        }

        refs.Sort(static (left, right) =>
            string.CompareOrdinal(left.RefName, right.RefName));
        return refs;
    }

    private static async Task<IReadOnlyList<LfsPurgeRefSnapshot>> GetLfsPurgeRewrittenRefsAsync(
        RepositoryInfo repository,
        IGitCliRunner runner,
        IReadOnlyList<LfsPurgeRefSnapshot> originalRefs,
        CancellationToken cancellationToken)
    {
        var rewritten = new List<LfsPurgeRefSnapshot>(originalRefs.Count);
        foreach (LfsPurgeRefSnapshot original in originalRefs)
        {
            string? commit = await TryGetFilterBranchOutputAsync(
                    repository,
                    runner,
                    original,
                    cancellationToken)
                .ConfigureAwait(false);
            if (commit is null)
            {
                // If filter-branch left a backup but its output could not be read, keep the backup
                // and fail before publication instead of using the pre-rewrite object.
                string? current = await TryResolveRawRefAsync(
                        repository,
                        runner,
                        original.RefName,
                        cancellationToken)
                    .ConfigureAwait(false);
                if (current is null
                    || !string.Equals(
                        current,
                        original.ObjectName,
                        StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException(
                        $"The rewrite output for '{original.RefName}' could not be determined.");
                }

                continue;
            }

            if (!string.Equals(commit, original.ObjectName, StringComparison.OrdinalIgnoreCase))
            {
                rewritten.Add(new LfsPurgeRefSnapshot(original.RefName, commit));
            }
        }

        return rewritten;
    }

    private static async Task<string?> TryResolveRawRefAsync(
        RepositoryInfo repository,
        IGitCliRunner runner,
        string refName,
        CancellationToken cancellationToken)
    {
        try
        {
            GitCommandResult result = await runner.RunAsync(
                    repository,
                    ["rev-parse", "--verify", "--quiet", "--end-of-options", refName],
                    GitCommandOptions.Local,
                    cancellationToken)
                .ConfigureAwait(false);
            string value = result.Stdout.Trim();
            return value.Length == 0 ? null : value;
        }
        catch (GitOperationException ex) when (ex.ExitCode is 1 or 128)
        {
            return null;
        }
    }

    private static async Task<string?> TryGetFilterBranchOutputAsync(
        RepositoryInfo repository,
        IGitCliRunner runner,
        LfsPurgeRefSnapshot original,
        CancellationToken cancellationToken)
    {
        for (int index = 0; index < 64; index++)
        {
            string? newValue = await TryResolveReflogValueAsync(
                    repository,
                    runner,
                    original.RefName,
                    index,
                    cancellationToken)
                .ConfigureAwait(false);
            if (newValue is null)
            {
                return null;
            }

            string? oldValue = await TryResolveReflogValueAsync(
                    repository,
                    runner,
                    original.RefName,
                    index + 1,
                    cancellationToken)
                .ConfigureAwait(false);
            if (oldValue is null)
            {
                return null;
            }

            if (string.Equals(oldValue, original.ObjectName, StringComparison.OrdinalIgnoreCase))
            {
                return newValue;
            }
        }

        return null;
    }

    // Git resolves reflog selectors through the repository's storage backend, including reftable.
    // Reading .git/logs directly would miss reflogs that are not stored as loose files.
    private static async Task<string?> TryResolveReflogValueAsync(
        RepositoryInfo repository,
        IGitCliRunner runner,
        string refName,
        int index,
        CancellationToken cancellationToken)
    {
        try
        {
            GitCommandResult result = await runner.RunAsync(
                    repository,
                    ["rev-parse", "--verify", "--quiet", $"{refName}@{{{index}}}"],
                    GitCommandOptions.Local,
                    cancellationToken)
                .ConfigureAwait(false);
            string value = result.Stdout.Trim();
            return value.Length == 0 ? null : value;
        }
        catch (GitOperationException ex) when (ex.ExitCode is 1 or 128)
        {
            // An out-of-range selector exits 128 even with --quiet. Treat the exhausted reflog as
            // no match; a branch that never contained the removed files has no rewrite entry.
            return null;
        }
    }

    private static bool IsLfsPurgeRef(string refName)
    {
        return refName.StartsWith("refs/heads/", StringComparison.Ordinal)
               || refName.StartsWith("refs/tags/", StringComparison.Ordinal)
               || (refName.StartsWith(OriginRefPrefix, StringComparison.Ordinal)
                   && refName.Length > OriginRefPrefix.Length
                   && !string.Equals(
                       refName,
                       $"{OriginRefPrefix}HEAD",
                       StringComparison.Ordinal));
    }

    private static async Task<IReadOnlyList<LfsPurgeRefSnapshot>> GetLfsPurgeTipRefsAsync(
        RepositoryInfo repository,
        IGitCliRunner runner,
        IReadOnlyList<LfsPurgeRefSnapshot> rewriteRefs,
        CancellationToken cancellationToken)
    {
        var tips = new Dictionary<string, LfsPurgeRefSnapshot>(StringComparer.Ordinal);
        foreach (LfsPurgeRefSnapshot snapshot in rewriteRefs)
        {
            tips[snapshot.RefName] = snapshot;
        }

        GitCommandResult remotes = await runner.RunAsync(
                repository,
                ["for-each-ref", "--format=%(refname)%00%(objectname)%00%(symref)", "refs/remotes"],
                GitCommandOptions.Local,
                cancellationToken)
            .ConfigureAwait(false);
        foreach (string rawLine in remotes.Stdout.Split('\n'))
        {
            string line = rawLine.TrimEnd('\r');
            if (line.Length == 0)
            {
                continue;
            }

            string[] fields = line.Split('\0');
            if (fields.Length != 3)
            {
                throw new InvalidOperationException(
                    "Git returned a malformed remote-tracking ref while preparing the LFS history rewrite.");
            }

            if (fields[2].Length == 0)
            {
                GitRevisionValidator.ValidateCommitId(fields[1], nameof(remotes));
                if (tips.TryGetValue(fields[0], out LfsPurgeRefSnapshot? existing)
                    && !string.Equals(
                        existing.ObjectName,
                        fields[1],
                        StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException(
                        $"The remote-tracking ref '{fields[0]}' changed while preparing the LFS history rewrite.");
                }

                tips[fields[0]] = new LfsPurgeRefSnapshot(fields[0], fields[1]);
            }
        }

        return tips.Values
            .OrderBy(static snapshot => snapshot.RefName, StringComparer.Ordinal)
            .ToArray();
    }

    private static async Task<HashSet<string>> GetPathsAtRefTipsAsync(
        RepositoryInfo repository,
        IGitCliRunner runner,
        IReadOnlyList<LfsPurgeRefSnapshot> tips,
        CancellationToken cancellationToken)
    {
        var paths = new HashSet<string>(StringComparer.Ordinal);
        foreach (LfsPurgeRefSnapshot tip in tips)
        {
            GitCommandResult tree;
            try
            {
                // Use the object ID captured before the scan, not the ref name: another process can
                // move a branch while the scan runs.
                tree = await runner.RunAsync(
                        repository,
                        ["ls-tree", "-r", "-z", "--name-only", tip.ObjectName],
                        new GitCommandOptions(
                            GitCommandExecutionKind.LocalUnbounded,
                            MaxStdoutBytes: MaxLfsPurgeTreeOutputBytes),
                        cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (GitOperationException ex)
            {
                throw new InvalidOperationException(
                    $"The files at '{tip.RefName}' could not be listed.",
                    ex);
            }

            if (tree.StdoutTruncated)
            {
                throw new InvalidOperationException(
                    "The repository has too many files to find unused LFS files safely.");
            }

            foreach (string path in GitCliRunner.SplitNullSeparated(tree.Stdout))
            {
                paths.Add(path);
            }
        }

        return paths;
    }

    private static async Task<IReadOnlyList<LfsHistoryEntry>> GetLfsHistoryAsync(
        RepositoryInfo repository,
        IGitCliRunner runner,
        CancellationToken cancellationToken)
    {
        GitCommandResult result;
        try
        {
            result = await runner.RunAsync(
                    repository,
                    ["lfs", "ls-files", "--all", "--json"],
                    new GitCommandOptions(
                        GitCommandExecutionKind.LocalUnbounded,
                        MaxStdoutBytes: MaxLfsPurgeHistoryOutputBytes),
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (GitOperationException ex)
        {
            throw new InvalidOperationException(
                "The Git LFS history could not be read. Git LFS 3.2 or newer is required to delete unused LFS files from the remote. "
                + ex.Stderr,
                ex);
        }

        if (result.StdoutTruncated
            || !GitLfsFormat.TryParseLfsHistory(result.Stdout, out IReadOnlyList<LfsHistoryEntry> history))
        {
            throw new InvalidOperationException(
                "The repository's Git LFS history could not be listed safely.");
        }

        return history;
    }

    private static async Task<IReadOnlyList<LfsPurgePushTarget>> GetLfsPurgePushTargetsAsync(
        RepositoryInfo repository,
        IGitCliRunner runner,
        IReadOnlyList<LfsPurgeRefSnapshot> refs,
        CancellationToken cancellationToken)
    {
        GitCommandResult remote = await runner.RunAsync(
                repository,
                ["ls-remote", "--heads", "--tags", "origin"],
                new GitCommandOptions(GitCommandExecutionKind.Network),
                cancellationToken)
            .ConfigureAwait(false);
        var refsByName = refs.ToDictionary(
            static snapshot => snapshot.RefName,
            StringComparer.Ordinal);
        var targets = new List<LfsPurgePushTarget>();
        foreach (string rawLine in remote.Stdout.Split('\n'))
        {
            string line = rawLine.TrimEnd('\r');
            if (line.Length == 0)
            {
                continue;
            }

            int separator = line.IndexOf('\t');
            if (separator <= 0 || separator == line.Length - 1)
            {
                throw new InvalidOperationException(
                    "Git returned a malformed remote ref while preparing the LFS history rewrite.");
            }

            string objectName = line[..separator];
            string remoteRef = line[(separator + 1)..];
            if (remoteRef.EndsWith("^{}", StringComparison.Ordinal))
            {
                // The peeled line of an annotated tag names the commit, not the ref's object.
                continue;
            }

            GitRevisionValidator.ValidateCommitId(objectName, nameof(remote));
            if (remoteRef.StartsWith("refs/heads/", StringComparison.Ordinal))
            {
                string branchName = remoteRef["refs/heads/".Length..];
                if (branchName.Length == 0)
                {
                    throw new InvalidOperationException(
                        "Git returned an empty remote branch name while preparing the LFS history rewrite.");
                }

                string sourceRef = $"{OriginRefPrefix}{branchName}";
                if (!refsByName.TryGetValue(sourceRef, out LfsPurgeRefSnapshot? source))
                {
                    throw new InvalidOperationException(
                        $"The remote branch '{branchName}' is not available locally after fetching.");
                }

                if (!string.Equals(
                        source.ObjectName,
                        objectName,
                        StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException(
                        $"The remote branch '{branchName}' changed while preparing the LFS history rewrite. Fetch it and try again.");
                }

                targets.Add(new LfsPurgePushTarget(sourceRef, remoteRef, objectName));
            }
            else if (remoteRef.StartsWith("refs/tags/", StringComparison.Ordinal))
            {
                if (!refsByName.TryGetValue(remoteRef, out LfsPurgeRefSnapshot? source))
                {
                    throw new InvalidOperationException(
                        $"The remote tag '{remoteRef["refs/tags/".Length..]}' is not available locally after fetching.");
                }

                if (!string.Equals(
                        source.ObjectName,
                        objectName,
                        StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException(
                        $"The remote tag '{remoteRef["refs/tags/".Length..]}' changed while preparing the LFS history rewrite. Fetch it and try again.");
                }

                targets.Add(new LfsPurgePushTarget(remoteRef, remoteRef, objectName));
            }
        }

        targets.Sort(static (left, right) =>
            string.CompareOrdinal(left.DestinationRef, right.DestinationRef));
        return targets;
    }

    private static void EnsureLfsPurgeRefsUnchanged(
        IReadOnlyList<LfsPurgeRefSnapshot> expected,
        IReadOnlyList<LfsPurgeRefSnapshot> current)
    {
        if (expected.Count != current.Count)
        {
            throw new InvalidOperationException(
                "The repository refs changed while the LFS history rewrite was waiting for confirmation.");
        }

        for (int i = 0; i < expected.Count; i++)
        {
            if (!string.Equals(expected[i].RefName, current[i].RefName, StringComparison.Ordinal)
                || !string.Equals(
                    expected[i].ObjectName,
                    current[i].ObjectName,
                    StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    "The repository refs changed while the LFS history rewrite was waiting for confirmation.");
            }
        }
    }

    private static void EnsureLfsPurgePushTargetsUnchanged(
        IReadOnlyList<LfsPurgePushTarget> expected,
        IReadOnlyList<LfsPurgePushTarget> current)
    {
        if (expected.Count != current.Count)
        {
            throw new InvalidOperationException(
                "The remote changed while the LFS history rewrite was waiting for confirmation.");
        }

        for (int i = 0; i < expected.Count; i++)
        {
            if (!string.Equals(
                    expected[i].SourceRef,
                    current[i].SourceRef,
                    StringComparison.Ordinal)
                || !string.Equals(
                    expected[i].DestinationRef,
                    current[i].DestinationRef,
                    StringComparison.Ordinal)
                || !string.Equals(
                    expected[i].ExpectedObjectName,
                    current[i].ExpectedObjectName,
                    StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    "The remote changed while the LFS history rewrite was waiting for confirmation.");
            }
        }
    }

    private static async Task EnsureNoLfsPurgeBackupsAsync(
        RepositoryInfo repository,
        IGitCliRunner runner,
        CancellationToken cancellationToken)
    {
        if (await HasLfsPurgeOriginalRefsAsync(repository, runner, cancellationToken)
                .ConfigureAwait(false))
        {
            throw new InvalidOperationException(
                "A previous history rewrite left backup refs under refs/original. Remove them before trying again.");
        }
    }

    private static async Task<bool> HasLfsPurgeOriginalRefsAsync(
        RepositoryInfo repository,
        IGitCliRunner runner,
        CancellationToken cancellationToken)
    {
        GitCommandResult originals = await runner.RunAsync(
                repository,
                ["for-each-ref", "--format=%(refname)", "refs/original"],
                GitCommandOptions.Local,
                cancellationToken)
            .ConfigureAwait(false);
        return originals.Stdout.Trim().Length != 0;
    }

    private static async Task RunLfsPurgeFilterBranchAsync(
        RepositoryInfo repository,
        IGitCliRunner runner,
        IReadOnlyList<LfsPurgeRefSnapshot> refs,
        string pathsFile,
        CancellationToken cancellationToken)
    {
        string quotedPath = QuoteForPosixShell(pathsFile.Replace('\\', '/'));
        string indexFilter =
            $"{LfsPurgeIndexFilterVariable}=1 git rm --cached --ignore-unmatch "
            + $"--pathspec-from-file={quotedPath} --pathspec-file-nul";
        var arguments = new List<string>
        {
            // Give tags a reflog too, so the exact commit filter-branch produced can be recovered
            // even if another client moves the ref before the push or the rollback.
            "-c",
            "core.logAllRefUpdates=always",
            "filter-branch",
            "--index-filter",
            indexFilter,
            "--tag-name-filter",
            "cat",
            "--",
        };
        arguments.AddRange(refs.Select(static snapshot => snapshot.RefName));
        await runner.RunAsync(
                repository,
                arguments,
                new GitCommandOptions(
                    GitCommandExecutionKind.LocalUnbounded,
                    MaxStdoutBytes: MaxLfsPurgeGitOutputBytes,
                    EnvironmentOverrides: new Dictionary<string, string?>
                    {
                        ["FILTER_BRANCH_SQUELCH_WARNING"] = "1",
                    }),
                cancellationToken)
            .ConfigureAwait(false);
    }

    private static Dictionary<string, string> CreateLfsPurgeSourceMap(
        IReadOnlyList<LfsPurgeRefSnapshot> originalRefs,
        IReadOnlyList<LfsPurgeRefSnapshot> rewrittenRefs)
    {
        var sources = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (LfsPurgeRefSnapshot snapshot in originalRefs)
        {
            sources[snapshot.RefName] = snapshot.ObjectName;
        }

        foreach (LfsPurgeRefSnapshot snapshot in rewrittenRefs)
        {
            sources[snapshot.RefName] = snapshot.ObjectName;
        }

        return sources;
    }

    private static GitCommandOptions CreateLfsPurgeNetworkOptions(
        string pushUrl,
        int? maxStdoutBytes = null)
    {
        var options = new GitCommandOptions(
            GitCommandExecutionKind.Network,
            MaxStdoutBytes: maxStdoutBytes);
        if (pushUrl.Length == 0)
        {
            return options;
        }

        // Bind this invocation to the URL that the preview verified. Environment configuration
        // keeps a URL with credentials out of the process arguments.
        return options with
        {
            EnvironmentOverrides = new Dictionary<string, string?>
            {
                ["GIT_CONFIG_COUNT"] = "1",
                ["GIT_CONFIG_KEY_0"] = "remote.origin.pushurl",
                ["GIT_CONFIG_VALUE_0"] = pushUrl,
            },
        };
    }

    private static async Task<string?> ResolveEffectiveLfsPurgePushUrlAsync(
        RepositoryInfo repository,
        IGitCliRunner runner,
        string pushUrl,
        CancellationToken cancellationToken)
    {
        try
        {
            GitCommandResult result = await runner.RunAsync(
                    repository,
                    ["remote", "get-url", "--push", "origin"],
                    CreateLfsPurgeNetworkOptions(pushUrl),
                    cancellationToken)
                .ConfigureAwait(false);
            string value = result.Stdout.Trim();
            return value.Length == 0 ? null : value;
        }
        catch (GitOperationException)
        {
            return null;
        }
    }

    private static async Task<bool?> RemoteHasLfsPurgeTargetsAsync(
        RepositoryInfo repository,
        IGitCliRunner runner,
        IReadOnlyList<LfsPurgePushTarget> targets,
        IReadOnlyDictionary<string, string> sources,
        string pushUrl,
        CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            GitCommandResult remote = await runner.RunAsync(
                    repository,
                    ["ls-remote", "--heads", "--tags", "origin"],
                    CreateLfsPurgeNetworkOptions(pushUrl),
                    timeout.Token)
                .ConfigureAwait(false);
            var remoteRefs = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (string rawLine in remote.Stdout.Split('\n'))
            {
                string line = rawLine.TrimEnd('\r');
                int separator = line.IndexOf('\t');
                if (separator <= 0 || separator == line.Length - 1)
                {
                    continue;
                }

                string objectName = line[..separator];
                string refName = line[(separator + 1)..];
                if (!refName.EndsWith("^{}", StringComparison.Ordinal))
                {
                    remoteRefs[refName] = objectName;
                }
            }

            foreach (LfsPurgePushTarget target in targets)
            {
                if (!sources.TryGetValue(target.SourceRef, out string? sourceObject)
                    || !remoteRefs.TryGetValue(target.DestinationRef, out string? remoteObject)
                    || !string.Equals(
                        sourceObject,
                        remoteObject,
                        StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }

            return true;
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception ex) when (ex is GitOperationException
                                   or IOException
                                   or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static async Task PushLfsPurgeRefsAsync(
        RepositoryInfo repository,
        IGitCliRunner runner,
        IReadOnlyList<LfsPurgePushTarget> targets,
        IReadOnlyDictionary<string, string> sources,
        string pushUrl,
        CancellationToken cancellationToken)
    {
        var arguments = new List<string>(s_lfsUploadAgentOverrides)
        {
            "push",
            "--progress",
            "--atomic",
        };
        foreach (LfsPurgePushTarget target in targets)
        {
            arguments.Add(
                $"--force-with-lease={target.DestinationRef}:{target.ExpectedObjectName}");
        }

        arguments.Add("origin");
        foreach (LfsPurgePushTarget target in targets)
        {
            if (!sources.TryGetValue(target.SourceRef, out string? sourceObject))
            {
                throw new InvalidOperationException(
                    $"The rewritten object for '{target.SourceRef}' is not available.");
            }

            // Push the object the rewrite produced, not the mutable ref that another process can
            // move between the rewrite and the push.
            arguments.Add($"{sourceObject}:{target.DestinationRef}");
        }

        await runner.RunAsync(
                repository,
                arguments,
                CreateLfsPurgeNetworkOptions(pushUrl, MaxLfsPurgeGitOutputBytes),
                cancellationToken)
            .ConfigureAwait(false);
    }

    private static async Task RestoreLfsPurgeRefsAsync(
        RepositoryInfo repository,
        IGitCliRunner runner,
        IReadOnlyList<LfsPurgeRefSnapshot> refs,
        IReadOnlyList<LfsPurgeRefSnapshot> rewrittenRefs,
        CancellationToken cancellationToken)
    {
        var rewritten = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (LfsPurgeRefSnapshot snapshot in rewrittenRefs)
        {
            rewritten[snapshot.RefName] = snapshot.ObjectName;
        }

        List<Exception>? failures = null;
        List<string>? conflicts = null;
        List<string>? unresolved = null;
        foreach (LfsPurgeRefSnapshot snapshot in refs)
        {
            if (!rewritten.TryGetValue(snapshot.RefName, out string? rewrittenObject))
            {
                // If filter-branch left a backup but its output could not be read, keep the backup
                // and report the ref instead of deleting the only recovery point.
                string backupRef = $"{LfsPurgeOriginalRefsPrefix}{snapshot.RefName}";
                if (await TryResolveCommitAsync(
                            repository,
                            runner,
                            backupRef,
                            cancellationToken)
                        .ConfigureAwait(false)
                    is not null)
                {
                    (unresolved ??= []).Add(snapshot.RefName);
                }

                continue;
            }

            try
            {
                // The expected old value makes Git refuse if another process moved the ref while the
                // rewrite or push was running. Such a ref must keep the new value.
                await runner.RunAsync(
                        repository,
                        [
                            "update-ref",
                            snapshot.RefName,
                            snapshot.ObjectName,
                            rewrittenObject,
                        ],
                        GitCommandOptions.Local,
                        cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (GitOperationException)
            {
                (conflicts ??= []).Add(snapshot.RefName);
            }
            catch (Exception ex)
            {
                (failures ??= []).Add(ex);
            }
        }

        if (unresolved is not null)
        {
            throw new InvalidOperationException(
                "The rewrite output for these refs could not be determined, so their backups were kept: "
                + string.Join(", ", unresolved));
        }

        if (conflicts is not null)
        {
            throw new InvalidOperationException(
                "These refs changed while the history rewrite was running, so they were left as they are: "
                + string.Join(", ", conflicts));
        }

        if (failures is not null)
        {
            throw new AggregateException(
                "Some refs could not be restored after the history rewrite failed.",
                failures);
        }

        await DeleteLfsPurgeOriginalRefsAsync(repository, runner, refs, cancellationToken)
            .ConfigureAwait(false);
    }

    private static async Task DeleteLfsPurgeOriginalRefsAsync(
        RepositoryInfo repository,
        IGitCliRunner runner,
        IReadOnlyList<LfsPurgeRefSnapshot> refs,
        CancellationToken cancellationToken)
    {
        foreach (LfsPurgeRefSnapshot snapshot in refs)
        {
            // Delete only the backups filter-branch made for the refs this operation rewrote.
            // Another process may have added its own recovery refs under refs/original.
            string backupRef = $"{LfsPurgeOriginalRefsPrefix}{snapshot.RefName}";
            await runner.RunAsync(
                    repository,
                    ["update-ref", "-d", backupRef],
                    GitCommandOptions.Local,
                    cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private static async Task<string> GetLfsPurgeGitDirectoryAsync(
        RepositoryInfo repository,
        IGitCliRunner runner,
        CancellationToken cancellationToken)
    {
        GitCommandResult gitDirectory = await runner.RunAsync(
                repository,
                ["rev-parse", "--git-dir"],
                GitCommandOptions.Local,
                cancellationToken)
            .ConfigureAwait(false);
        string value = gitDirectory.Stdout.Trim();
        if (value.Length == 0)
        {
            throw new InvalidOperationException(
                "Git returned an empty directory while preparing the LFS history rewrite.");
        }

        return Path.GetFullPath(
            Path.IsPathFullyQualified(value)
                ? value
                : Path.Combine(repository.RepoRoot, value));
    }

    private static async Task<string> GetLfsPurgePathsFileAsync(
        RepositoryInfo repository,
        IGitCliRunner runner,
        CancellationToken cancellationToken)
    {
        string root = await GetLfsPurgeGitDirectoryAsync(
                repository,
                runner,
                cancellationToken)
            .ConfigureAwait(false);
        return Path.Combine(root, $"beutl-lfs-purge-{Guid.NewGuid():N}");
    }

    private static byte[] BuildLfsPurgePathSpecFile(IReadOnlyList<string> paths)
    {
        using var output = new MemoryStream();
        foreach (string path in paths)
        {
            if (path.Length == 0 || path.Contains('\0'))
            {
                throw new InvalidOperationException(
                    "The Git LFS history names a path that cannot be rewritten safely.");
            }

            byte[] bytes = s_strictUtf8.GetBytes(path);
            output.Write(bytes);
            output.WriteByte(0);
        }

        return output.ToArray();
    }

    private static string QuoteForPosixShell(string value)
    {
        return "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}

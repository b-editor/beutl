using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Beutl.Language;

namespace Beutl.Editor.VersionControl;

// Combines a snapshot and everything before it into one parentless snapshot, on every branch and tag
// of the repository and of origin, so the media only the earlier snapshots used is no longer
// referenced and the host can free it. The trees stay; only new commit and tag objects are written.
internal sealed partial class GitCliVersionControlService
{
    // Other copies of the repository recognize the rewrite by this trailer (#5537).
    internal const string CombinedHistoryTrailerKey = "Beutl-History-Combined";
    internal const string CombineBackupRefPrefix = "refs/beutl/combine-backup/";
    internal const string CombineRemoteTagRefPrefix = "refs/beutl/combine-remote/tags/";
    internal const string CombinePendingRefPrefix = "refs/beutl/combine-pending/";
    private const string CombineJournalGitPath = "beutl/combine-history.json";
    private const string CombineObjectsGitPath = "beutl/combine-objects";

    private static readonly byte[][] s_signatureHeaders =
    [
        "gpgsig "u8.ToArray(),
        "gpgsig-sha256 "u8.ToArray(),
        "mergetag "u8.ToArray(),
    ];

    private static readonly byte[][] s_tagSignatureStarts =
    [
        "-----BEGIN PGP SIGNATURE-----"u8.ToArray(),
        "-----BEGIN PGP MESSAGE-----"u8.ToArray(),
        "-----BEGIN SSH SIGNATURE-----"u8.ToArray(),
        "-----BEGIN SIGNED MESSAGE-----"u8.ToArray(),
    ];

    private static readonly GitCommandOptions s_unbounded = new(GitCommandExecutionKind.LocalUnbounded);

    private sealed record CombineContext(
        RepositoryInfo Repository,
        IGitCliRunner Runner,
        bool HasOrigin,
        CheckedOutBranchTip Head,
        IReadOnlyList<CombineRef> Refs,
        IReadOnlyDictionary<string, CombineCommitNode> Graph,
        CombineHistoryPlan Plan
    );

    private async Task<CombineHistoryPreview> PreviewCombineHistoryCoreAsync(
        string sha,
        bool fetch,
        IProgress<string>? progress,
        CancellationToken cancellationToken
    )
    {
        (RepositoryInfo repository, IGitCliRunner runner, _, CombineHistoryJournal? journal) = await BeginCombineAsync(
                sha,
                mutates: false,
                cancellationToken
            )
            .ConfigureAwait(false);
        if (journal is not null)
        {
            return new CombineHistoryPreview(
                journal.BaseCommit,
                DateTimeOffset.MinValue,
                CombinedSnapshotCount: 0,
                FreedLfsBytes: 0,
                RemovedTags: [],
                HasChanges: true,
                ResumesPendingPush: true
            );
        }

        bool hasOrigin =
            await GetOriginUrlAsync(repository, runner, cancellationToken).ConfigureAwait(false) is not null;
        if (hasOrigin && fetch)
        {
            await FetchForCombineAsync(repository, runner, progress, cancellationToken).ConfigureAwait(false);
        }

        CombineContext context = await CreateCombineContextAsync(repository, runner, hasOrigin, sha, cancellationToken)
            .ConfigureAwait(false);
        CombineHistoryPlan plan = context.Plan;
        long freed = plan.HasChanges
            ? await EstimateFreedLfsBytesAsync(context, cancellationToken).ConfigureAwait(false)
            : 0;
        // The plan holds the full id an abbreviated one resolved to.
        return new CombineHistoryPreview(
            plan.BaseCommit,
            DateTimeOffset.FromUnixTimeSeconds(context.Graph[plan.BaseCommit].CommitterTime),
            plan.CombinedSnapshotCount,
            freed,
            plan.RemovedTagNames,
            plan.HasChanges,
            ResumesPendingPush: false
        );
    }

    // Rewrites the local refs. Nothing here reaches the network, so it can run while the project is
    // closed; PublishCombinedHistoryCoreAsync sends the result afterwards.
    private async Task CombineHistoryCoreAsync(string sha, CancellationToken cancellationToken)
    {
        (RepositoryInfo repository, IGitCliRunner runner, string journalPath, CombineHistoryJournal? pending) =
            await BeginCombineAsync(sha, mutates: true, cancellationToken).ConfigureAwait(false);
        if (pending is not null)
        {
            throw new InvalidOperationException(Strings.VersionControl_CombineHistoryResume);
        }

        bool hasOrigin =
            await GetOriginUrlAsync(repository, runner, cancellationToken).ConfigureAwait(false) is not null;
        CombineContext context = await CreateCombineContextAsync(repository, runner, hasOrigin, sha, cancellationToken)
            .ConfigureAwait(false);
        CombineHistoryPlan plan = context.Plan;
        if (!plan.HasChanges)
        {
            throw new InvalidOperationException(Strings.VersionControl_CombineHistoryNothingToCombine);
        }

        bool sha256 = await IsSha256RepositoryAsync(repository, runner, cancellationToken).ConfigureAwait(false);
        var rewrites = new Dictionary<string, string>(StringComparer.Ordinal);
        var commitObjects = new List<(string Id, byte[] Content)>();
        IReadOnlyDictionary<string, byte[]> raw = await ReadRawObjectsAsync(
                repository,
                runner,
                plan.Roots.Concat(plan.Rewritten),
                cancellationToken
            )
            .ConfigureAwait(false);
        var rootIds = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string root in plan.Roots)
        {
            byte[] content = CreateCombinedRootCommit(raw[root], root);
            string id = HashGitObject("commit", content, sha256);
            commitObjects.Add((id, content));
            rootIds[root] = id;
        }

        foreach ((string commit, string root) in plan.CombinedInto)
        {
            rewrites[commit] = rootIds[root];
        }

        // A root of its own wins over the range that took its commit, so its ref keeps its files.
        foreach ((string root, string id) in rootIds)
        {
            rewrites[root] = id;
        }

        RewriteCommits(plan.Rewritten, context.Graph, raw, rewrites, commitObjects, sha256);

        IReadOnlyDictionary<string, byte[]> rawTags = await ReadRawObjectsAsync(
                repository,
                runner,
                plan.TouchedRefs.Where(reference => reference.IsAnnotatedTag && !plan.IsRemovedTag(reference))
                    .Select(static reference => reference.Value),
                cancellationToken
            )
            .ConfigureAwait(false);
        var tagObjects = new List<(string Id, byte[] Content)>();
        foreach ((string tag, byte[] content) in rawTags)
        {
            byte[] rewritten = RewriteTagObject(content, rewrites[PeelTagObject(content)]);
            string id = HashGitObject("tag", rewritten, sha256);
            tagObjects.Add((id, rewritten));
            rewrites[tag] = id;
        }

        await WriteGitObjectsAsync(repository, runner, "commit", commitObjects, cancellationToken)
            .ConfigureAwait(false);
        await WriteGitObjectsAsync(repository, runner, "tag", tagObjects, cancellationToken).ConfigureAwait(false);

        string? NewValue(CombineRef reference) => plan.IsRemovedTag(reference) ? null : rewrites[reference.Value];

        CombineRef current = plan.TouchedRefs.Single(reference =>
            string.Equals(reference.Name, context.Head.RefName, StringComparison.Ordinal)
        );
        var journal = new CombineHistoryJournal
        {
            BaseCommit = plan.BaseCommit,
            CheckedOutRef = current.Name,
            CheckedOutOld = current.Value,
            CheckedOutNew = NewValue(current)!,
            Rewrites = rewrites,
        };
        var transaction = new StringBuilder();
        foreach (CombineRef reference in plan.TouchedRefs.Where(static reference => !reference.IsRemote))
        {
            string backup = CombineBackupRefPrefix + reference.Name;
            journal.BackupRefs.Add(backup);
            transaction.Append(CultureInfo.InvariantCulture, $"update {backup} {reference.Value}\n");
            transaction.Append(
                NewValue(reference) is { } value
                    ? $"update {reference.Name} {value} {reference.Value}\n"
                    : $"delete {reference.Name} {reference.Value}\n"
            );
        }

        if (context.HasOrigin)
        {
            foreach (
                CombineRef reference in plan
                    .TouchedRefs.Where(static reference => reference.IsRemote)
                    .OrderBy(static reference => reference.IsTag)
                    .ThenBy(static reference => reference.Name, StringComparer.Ordinal)
            )
            {
                journal.Pushes.Add(
                    new CombineHistoryPush
                    {
                        RemoteRef = reference.RemoteRef!,
                        TrackingRef = reference.Name,
                        Old = reference.Value,
                        New = NewValue(reference),
                        IsBranch = !reference.IsTag,
                    }
                );
            }
        }

        // No local ref reaches a rewritten tip only origin has, so a pending ref keeps it from
        // being collected until its push succeeds.
        foreach (CombineHistoryPush push in journal.Pushes.Where(static push => push.New is not null))
        {
            transaction.Append(
                CultureInfo.InvariantCulture,
                $"update {CombinePendingRefPrefix}{push.TrackingRef} {push.New}\n"
            );
        }

        // The journal is written first, so a crash after the refs moved still leaves it.
        await journal.SaveAsync(journalPath).ConfigureAwait(false);
        try
        {
            await runner
                .RunAsync(
                    repository,
                    ["update-ref", "--stdin"],
                    GitCommandOptions.Local with
                    {
                        StandardInput = transaction.ToString(),
                    },
                    CancellationToken.None
                )
                .ConfigureAwait(false);
        }
        catch
        {
            // A failure can come after the transaction committed, such as a timeout while a hook
            // runs. The journal goes only when the checked-out branch shows it did not.
            string? value = await TryResolveRefAsync(repository, runner, current.Name, CancellationToken.None)
                .ConfigureAwait(false);
            if (string.Equals(value, current.Value, StringComparison.Ordinal))
            {
                File.Delete(journalPath);
            }

            throw;
        }

        journal.LocalRefsUpdated = true;
        await journal.SaveAsync(journalPath).ConfigureAwait(false);

        // The checked-out branch keeps its tree, so the index still matches the new HEAD.
        try
        {
            await runner
                .RunAsync(
                    repository,
                    ["diff-index", "--cached", "--quiet", "HEAD", "--"],
                    GitCommandOptions.Local,
                    CancellationToken.None
                )
                .ConfigureAwait(false);
        }
        catch (GitOperationException ex) when (ex.ExitCode == 1)
        {
            throw new InvalidOperationException(
                "The index no longer matches the combined history. The old history is kept under "
                    + CombineBackupRefPrefix
                    + "."
            );
        }

        await TryQueueStatusChangedCoreAsync(CancellationToken.None).ConfigureAwait(false);
    }

    // Sends a combined history to origin one ref at a time, then drops the backups and shrinks the
    // local copy. A failure keeps the journal, so the next combine resumes here.
    private async Task<RemoteOpResult> PublishCombinedHistoryCoreAsync(
        IProgress<string>? progress,
        CancellationToken cancellationToken
    )
    {
        RepositoryInfo repository = GetRepository();
        IGitCliRunner runner = await GetInstalledRunnerCoreAsync(cancellationToken).ConfigureAwait(false);
        string journalPath = await ResolveGitPathAsync(repository, runner, CombineJournalGitPath, cancellationToken)
            .ConfigureAwait(false);
        CombineHistoryJournal? journal = await LoadAppliedJournalAsync(
                repository,
                runner,
                journalPath,
                cancellationToken
            )
            .ConfigureAwait(false);
        if (journal is null)
        {
            return new RemoteOpResult.Success();
        }

        if (journal.Pushes.Any(static push => !push.Done))
        {
            RemoteOpResult? failure = await PushCombinedRefsAsync(
                    repository,
                    runner,
                    journal,
                    journalPath,
                    progress,
                    cancellationToken
                )
                .ConfigureAwait(false);
            if (failure is not null)
            {
                await TryQueueStatusChangedCoreAsync(CancellationToken.None).ConfigureAwait(false);
                return failure;
            }
        }

        await CleanUpCombinedHistoryAsync(repository, runner, journal, journalPath).ConfigureAwait(false);
        await TryQueueStatusChangedCoreAsync(CancellationToken.None).ConfigureAwait(false);
        return new RemoteOpResult.Success();
    }

    // The journal of a combine whose refs moved. One whose refs never moved, because the process
    // stopped between writing it and moving them, changed nothing and is discarded.
    private static async Task<CombineHistoryJournal?> LoadAppliedJournalAsync(
        RepositoryInfo repository,
        IGitCliRunner runner,
        string journalPath,
        CancellationToken cancellationToken
    )
    {
        CombineHistoryJournal? journal = await CombineHistoryJournal
            .LoadAsync(journalPath, cancellationToken)
            .ConfigureAwait(false);
        if (journal is null || journal.LocalRefsUpdated)
        {
            return journal;
        }

        string? value = await TryResolveRefAsync(repository, runner, journal.CheckedOutRef, cancellationToken)
            .ConfigureAwait(false);
        if (!string.Equals(value, journal.CheckedOutNew, StringComparison.Ordinal))
        {
            File.Delete(journalPath);
            return null;
        }

        journal.LocalRefsUpdated = true;
        await journal.SaveAsync(journalPath).ConfigureAwait(false);
        return journal;
    }

    private async Task<RemoteOpResult?> PushCombinedRefsAsync(
        RepositoryInfo repository,
        IGitCliRunner runner,
        CombineHistoryJournal journal,
        string journalPath,
        IProgress<string>? progress,
        CancellationToken cancellationToken
    )
    {
        string? originUrl = await GetOriginUrlAsync(repository, runner, cancellationToken).ConfigureAwait(false);
        if (originUrl is null)
        {
            return new RemoteOpResult.Failed(Strings.VersionControl_CombineHistoryOriginMissing);
        }

        try
        {
            await FetchForCombineAsync(repository, runner, progress, cancellationToken).ConfigureAwait(false);
        }
        catch (GitOperationException ex)
        {
            CaptureRecoverableLock(ex);
            return MapRemoteFailure(ex);
        }

        // Someone may have pushed since the history was combined. Their commits are recreated on the
        // combined history, exactly as the combine would have done, and the lease follows them.
        foreach (CombineHistoryPush push in journal.Pushes.Where(static push => !push.Done))
        {
            string? current = await TryResolveRefAsync(repository, runner, push.TrackingRef, cancellationToken)
                .ConfigureAwait(false);
            if (string.Equals(current, push.New, StringComparison.Ordinal))
            {
                push.Done = true;
            }
            else if (current is null)
            {
                // Origin no longer has the ref, so it reaches nothing old there.
                push.Done = true;
            }
            else if (!string.Equals(current, push.Old, StringComparison.Ordinal))
            {
                if (!push.IsBranch)
                {
                    return new RemoteOpResult.Failed(
                        string.Format(
                            CultureInfo.CurrentCulture,
                            Strings.VersionControl_CombineHistoryRemoteChangedFormat,
                            push.RemoteRef
                        )
                    );
                }

                // Only commits added on top are carried over. A branch reset to something else is the
                // user's to look at, so the journal stays and the combine reports it.
                if (
                    !await IsAncestorAsync(repository, runner, push.Old, current, cancellationToken)
                        .ConfigureAwait(false)
                )
                {
                    return new RemoteOpResult.Failed(
                        string.Format(
                            CultureInfo.CurrentCulture,
                            Strings.VersionControl_CombineHistoryRemoteChangedFormat,
                            push.RemoteRef
                        )
                    );
                }

                push.New = await RewriteMovedBranchAsync(repository, runner, journal, current, cancellationToken)
                    .ConfigureAwait(false);
                push.Old = current;
                await runner
                    .RunAsync(
                        repository,
                        ["update-ref", CombinePendingRefPrefix + push.TrackingRef, push.New],
                        GitCommandOptions.Local,
                        CancellationToken.None
                    )
                    .ConfigureAwait(false);
            }
        }

        await journal.SaveAsync(journalPath).ConfigureAwait(false);

        IReadOnlyList<string> pushUrls = await GetOriginPushUrlsAsync(repository, runner, cancellationToken)
            .ConfigureAwait(false);
        bool isHosted = IsHostedOrigin(pushUrls, originUrl);
        foreach (CombineHistoryPush push in journal.Pushes.Where(static push => !push.Done))
        {
            progress?.Report(
                string.Format(
                    CultureInfo.CurrentCulture,
                    Strings.VersionControl_CombineHistorySendingFormat,
                    push.RemoteRef
                )
            );
            string[] arguments =
            [
                .. s_lfsUploadAgentOverrides,
                "push",
                "--progress",
                // Only the journaled ref goes, whatever push.followTags says.
                "--no-follow-tags",
                $"--force-with-lease={push.RemoteRef}:{push.Old}",
                "origin",
                push.New is null ? $":{push.RemoteRef}" : $"{push.New}:{push.RemoteRef}",
            ];
            try
            {
                await RunPushWithLfsRetryAsync(repository, runner, arguments, isHosted, progress, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (GitOperationException ex)
            {
                CaptureRecoverableLock(ex);
                if (ex.Stderr.Contains("stale info", StringComparison.Ordinal))
                {
                    return new RemoteOpResult.Failed(
                        string.Format(
                            CultureInfo.CurrentCulture,
                            Strings.VersionControl_CombineHistoryRemoteChangedFormat,
                            push.RemoteRef
                        )
                    );
                }

                return MapRemoteFailure(ex);
            }

            string pending = CombinePendingRefPrefix + push.TrackingRef;
            await runner
                .RunAsync(
                    repository,
                    ["update-ref", "--stdin"],
                    GitCommandOptions.Local with
                    {
                        StandardInput = push.New is null
                            ? $"delete {push.TrackingRef}\n"
                            : $"update {push.TrackingRef} {push.New}\ndelete {pending}\n",
                    },
                    CancellationToken.None
                )
                .ConfigureAwait(false);
            push.Done = true;
            await journal.SaveAsync(journalPath).ConfigureAwait(false);
        }

        return null;
    }

    private async Task<string> RewriteMovedBranchAsync(
        RepositoryInfo repository,
        IGitCliRunner runner,
        CombineHistoryJournal journal,
        string tip,
        CancellationToken cancellationToken
    )
    {
        if (journal.Rewrites.TryGetValue(tip, out string? mapped))
        {
            return mapped;
        }

        IEnumerable<string> known = journal
            .Pushes.Select(static push => push.Old)
            .Concat(journal.Rewrites.Keys)
            .Distinct(StringComparer.Ordinal);
        Dictionary<string, CombineCommitNode> graph = await ReadCommitGraphAsync(
                repository,
                runner,
                [tip, .. known.Select(static commit => "^" + commit)],
                cancellationToken
            )
            .ConfigureAwait(false);
        string[] commits = graph.Keys.OrderBy(commit => graph[commit].Order).ToArray();
        IReadOnlyDictionary<string, byte[]> raw = await ReadRawObjectsAsync(
                repository,
                runner,
                commits,
                cancellationToken
            )
            .ConfigureAwait(false);
        bool sha256 = await IsSha256RepositoryAsync(repository, runner, cancellationToken).ConfigureAwait(false);
        var objects = new List<(string Id, byte[] Content)>();
        RewriteCommits(commits, graph, raw, journal.Rewrites, objects, sha256);
        await WriteGitObjectsAsync(repository, runner, "commit", objects, cancellationToken).ConfigureAwait(false);
        return journal.Rewrites[tip];
    }

    private async Task CleanUpCombinedHistoryAsync(
        RepositoryInfo repository,
        IGitCliRunner runner,
        CombineHistoryJournal journal,
        string journalPath
    )
    {
        GitCommandResult privateRefs = await runner
            .RunAsync(
                repository,
                [
                    "for-each-ref",
                    "--format=%(refname)",
                    CombineBackupRefPrefix,
                    CombineRemoteTagRefPrefix,
                    CombinePendingRefPrefix,
                ],
                GitCommandOptions.Local,
                CancellationToken.None
            )
            .ConfigureAwait(false);
        string deletions = string.Concat(
            privateRefs
                .Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Concat(journal.BackupRefs)
                .Distinct(StringComparer.Ordinal)
                .Select(static name => $"delete {name}\n")
        );
        if (deletions.Length > 0)
        {
            await runner
                .RunAsync(
                    repository,
                    ["update-ref", "--stdin"],
                    GitCommandOptions.Local with
                    {
                        StandardInput = deletions,
                    },
                    CancellationToken.None
                )
                .ConfigureAwait(false);
        }

        File.Delete(journalPath);

        // The reflogs still reach the old commits. The stash keeps its entries in its reflog, so it
        // is left alone.
        string[] names = [];
        try
        {
            GitCommandResult refs = await runner
                .RunAsync(
                    repository,
                    ["for-each-ref", "--format=%(refname)"],
                    GitCommandOptions.Local,
                    CancellationToken.None
                )
                .ConfigureAwait(false);
            names = refs
                .Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(static name => !string.Equals(name, "refs/stash", StringComparison.Ordinal))
                .Prepend("HEAD")
                .ToArray();
        }
        catch (GitOperationException ex)
        {
            LogWarningBestEffort(ex, "Failed to list the refs after combining the history.");
        }

        await ShrinkLocalCopyAsync(repository, runner, names, "combining the history").ConfigureAwait(false);
    }

    // Expires the given reflogs and prunes Git LFS objects no snapshot needs any more, so the local
    // copy shrinks after a rewrite. Best effort: a failure only leaves the copy larger.
    private async Task ShrinkLocalCopyAsync(
        RepositoryInfo repository,
        IGitCliRunner runner,
        IReadOnlyList<string> reflogs,
        string operation
    )
    {
        try
        {
            if (reflogs.Count > 0)
            {
                await runner
                    .RunAsync(
                        repository,
                        ["reflog", "expire", "--expire=now", "--expire-unreachable=now", .. reflogs],
                        s_unbounded,
                        CancellationToken.None
                    )
                    .ConfigureAwait(false);
            }
        }
        catch (GitOperationException ex)
        {
            LogWarningBestEffort(ex, $"Failed to expire the reflogs after {operation}.");
        }

        try
        {
            // A store set with lfs.storage can be shared with other repositories, whose media a
            // prune here would delete; only the repository's own store is pruned.
            if (
                await IsLfsInstalledForRepositoryAsync(repository, runner, CancellationToken.None).ConfigureAwait(false)
                && !await HasSharedLfsStorageAsync(repository, runner).ConfigureAwait(false)
            )
            {
                await runner
                    .RunAsync(repository, ["lfs", "prune"], s_unbounded, CancellationToken.None)
                    .ConfigureAwait(false);
            }
        }
        catch (GitOperationException ex)
        {
            LogWarningBestEffort(ex, $"Failed to prune Git LFS objects after {operation}.");
        }
    }

    // The checks a preview and a combine share, and the journal an earlier combine left.
    private async Task<(
        RepositoryInfo Repository,
        IGitCliRunner Runner,
        string JournalPath,
        CombineHistoryJournal? Journal
    )> BeginCombineAsync(string sha, bool mutates, CancellationToken cancellationToken)
    {
        GitRevisionValidator.ValidateCommitId(sha, nameof(sha));
        RepositoryInfo repository = GetRepository();
        EnsureCombineAllowed(repository);
        if (mutates)
        {
            EnsureWorktreeMutationAllowed();
        }

        await EnsureNotConflictedCoreAsync(cancellationToken).ConfigureAwait(false);
        IGitCliRunner runner = await GetInstalledRunnerCoreAsync(cancellationToken).ConfigureAwait(false);
        await EnsureNoExternalRepositoryOperationAsync(repository, runner, cancellationToken).ConfigureAwait(false);
        string journalPath = await ResolveGitPathAsync(repository, runner, CombineJournalGitPath, cancellationToken)
            .ConfigureAwait(false);
        CombineHistoryJournal? journal = await LoadAppliedJournalAsync(
                repository,
                runner,
                journalPath,
                cancellationToken
            )
            .ConfigureAwait(false);
        return (repository, runner, journalPath, journal);
    }

    private static void EnsureCombineAllowed(RepositoryInfo repository)
    {
        // An enclosing repository holds files that are not the project's, and its history is not
        // Beutl's to rewrite.
        if (repository.IsNestedInForeignRepo)
        {
            throw new InvalidOperationException(Strings.VersionControl_CombineHistoryEnclosingRepository);
        }
    }

    // Fetches every branch of origin into the remote-tracking refs and its tags into a private
    // namespace, so local tags origin does not have are neither pruned nor overwritten.
    private static Task FetchForCombineAsync(
        RepositoryInfo repository,
        IGitCliRunner runner,
        IProgress<string>? progress,
        CancellationToken cancellationToken
    )
    {
        string[] arguments =
        [
            "fetch",
            .. (progress is null ? Array.Empty<string>() : new[] { "--progress" }),
            "--no-tags",
            "--prune",
            "origin",
            $"+refs/heads/*:{OriginRefPrefix}*",
            $"+refs/tags/*:{CombineRemoteTagRefPrefix}*",
        ];
        return runner.RunAsync(repository, arguments, GitCommandOptions.Network, cancellationToken, progress);
    }

    private async Task<CombineContext> CreateCombineContextAsync(
        RepositoryInfo repository,
        IGitCliRunner runner,
        bool hasOrigin,
        string sha,
        CancellationToken cancellationToken
    )
    {
        GitCommandResult shallow = await runner
            .RunAsync(repository, ["rev-parse", "--is-shallow-repository"], GitCommandOptions.Local, cancellationToken)
            .ConfigureAwait(false);
        if (string.Equals(shallow.Stdout.Trim(), "true", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("The history of a shallow clone cannot be combined.");
        }

        CheckedOutBranchTip head = await GetCheckedOutBranchTipCoreAsync(repository, runner, cancellationToken)
            .ConfigureAwait(false);
        IReadOnlyList<CombineRef> refs = await ReadCombineRefsAsync(repository, runner, hasOrigin, cancellationToken)
            .ConfigureAwait(false);
        Dictionary<string, CombineCommitNode> graph = await ReadCommitGraphAsync(
                repository,
                runner,
                refs.Select(static reference => reference.Commit).Distinct(StringComparer.Ordinal).ToArray(),
                cancellationToken
            )
            .ConfigureAwait(false);
        string resolved = (
            await runner
                .RunAsync(
                    repository,
                    ["rev-parse", "--verify", $"{sha}^{{commit}}"],
                    GitCommandOptions.Local,
                    cancellationToken
                )
                .ConfigureAwait(false)
        ).Stdout.Trim();
        CombineHistoryPlan plan = CombineHistoryPlan.Create(graph, refs, head.RefName, resolved);
        await EnsureNoMovedBranchInOtherWorktreeAsync(repository, runner, plan, head, cancellationToken)
            .ConfigureAwait(false);
        return new CombineContext(repository, runner, hasOrigin, head, refs, graph, plan);
    }

    private static async Task<IReadOnlyList<CombineRef>> ReadCombineRefsAsync(
        RepositoryInfo repository,
        IGitCliRunner runner,
        bool hasOrigin,
        CancellationToken cancellationToken
    )
    {
        string[] patterns = hasOrigin
            ? ["refs/heads/", "refs/tags/", OriginRefPrefix, CombineRemoteTagRefPrefix]
            : ["refs/heads/", "refs/tags/"];
        GitCommandResult result = await runner
            .RunAsync(
                repository,
                [
                    "for-each-ref",
                    "--format=%(refname)%00%(objectname)%00%(objecttype)%00%(*objectname)%00%(*objecttype)%00%(symref)",
                    .. patterns,
                ],
                GitCommandOptions.Local,
                cancellationToken
            )
            .ConfigureAwait(false);
        // origin/HEAD and other symbolic refs follow the ref they name, so they are left out.
        string[][] records = result
            .Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(static line => line.TrimEnd('\r').Split('\0'))
            .Where(static fields => fields.Length == 6 && fields[5].Length == 0)
            .ToArray();

        // %(*objecttype) peels a tag of a tag down to its commit too, so whether a tag points at a
        // commit itself is read from the tag object's own type header.
        IReadOnlyDictionary<string, byte[]> tagObjects = await ReadRawObjectsAsync(
                repository,
                runner,
                records.Where(static fields => fields[2] == "tag").Select(static fields => fields[1]),
                cancellationToken
            )
            .ConfigureAwait(false);

        var refs = new List<CombineRef>();
        foreach (string[] fields in records)
        {
            string name = fields[0];
            string value = fields[1];
            string? commit = fields[2] switch
            {
                "commit" => value,
                "tag" when tagObjects.TryGetValue(value, out byte[]? tag) && GetTagTargetType(tag) == "commit" =>
                    PeelTagObject(tag),
                _ => null,
            };
            if (commit is null)
            {
                // A tag of a tree, a blob or another tag is left as it is.
                continue;
            }

            bool annotated = fields[2] == "tag";
            if (name.StartsWith("refs/heads/", StringComparison.Ordinal))
            {
                refs.Add(new CombineRef(name, CombineRefKind.LocalBranch, value, commit, false));
            }
            else if (name.StartsWith("refs/tags/", StringComparison.Ordinal))
            {
                refs.Add(new CombineRef(name, CombineRefKind.LocalTag, value, commit, annotated));
            }
            else if (name.StartsWith(OriginRefPrefix, StringComparison.Ordinal))
            {
                refs.Add(
                    new CombineRef(
                        name,
                        CombineRefKind.RemoteBranch,
                        value,
                        commit,
                        false,
                        "refs/heads/" + name[OriginRefPrefix.Length..]
                    )
                );
            }
            else if (name.StartsWith(CombineRemoteTagRefPrefix, StringComparison.Ordinal))
            {
                refs.Add(
                    new CombineRef(
                        name,
                        CombineRefKind.RemoteTag,
                        value,
                        commit,
                        annotated,
                        "refs/tags/" + name[CombineRemoteTagRefPrefix.Length..]
                    )
                );
            }
        }

        return refs;
    }

    // Reads the commits the revisions reach, parents before children.
    private static async Task<Dictionary<string, CombineCommitNode>> ReadCommitGraphAsync(
        RepositoryInfo repository,
        IGitCliRunner runner,
        IReadOnlyList<string> revisions,
        CancellationToken cancellationToken
    )
    {
        var graph = new Dictionary<string, CombineCommitNode>(StringComparer.Ordinal);
        if (revisions.Count == 0)
        {
            return graph;
        }

        GitCommandResult result = await runner
            .RunAsync(
                repository,
                ["rev-list", "--no-commit-header", "--format=%H %ct %P", "--topo-order", "--reverse", "--stdin"],
                s_unbounded with
                {
                    StandardInput = string.Join('\n', revisions) + "\n",
                },
                cancellationToken
            )
            .ConfigureAwait(false);
        int order = 0;
        foreach (string line in result.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            string[] fields = line.TrimEnd('\r').Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length < 2)
            {
                continue;
            }

            graph[fields[0]] = new CombineCommitNode(
                fields[2..],
                long.Parse(fields[1], NumberStyles.Integer, CultureInfo.InvariantCulture),
                order++
            );
        }

        return graph;
    }

    private static void RewriteCommits(
        IEnumerable<string> commits,
        IReadOnlyDictionary<string, CombineCommitNode> graph,
        IReadOnlyDictionary<string, byte[]> raw,
        Dictionary<string, string> rewrites,
        List<(string Id, byte[] Content)> objects,
        bool sha256
    )
    {
        foreach (string commit in commits)
        {
            // A parent nothing rewrote, such as one only a ref this combine leaves alone reaches,
            // stays as it is.
            string[] parents = graph[commit]
                .Parents.Select(parent => rewrites.GetValueOrDefault(parent, parent))
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            byte[] content = RewriteCommitObject(raw[commit], parents);
            string id = HashGitObject("commit", content, sha256);
            objects.Add((id, content));
            rewrites[commit] = id;
        }
    }

    private async Task<long> EstimateFreedLfsBytesAsync(CombineContext context, CancellationToken cancellationToken)
    {
        CombineHistoryPlan plan = context.Plan;
        string[] removed = plan.RemovedCommits.ToArray();
        if (removed.Length == 0)
        {
            return 0;
        }

        // Only the trees of the commits that stay count, not everything below them: a file removed
        // at the picked snapshot and added back later is still referenced.
        string[] kept = plan
            .Roots.Concat(plan.Rewritten)
            .Concat(plan.KeptByUntouchedRefs)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        IReadOnlySet<string> removedBlobs = await ListPointerSizedBlobsAsync(context, removed, cancellationToken)
            .ConfigureAwait(false);
        IReadOnlySet<string> keptBlobs = await ListPointerSizedBlobsAsync(context, kept, cancellationToken)
            .ConfigureAwait(false);
        IReadOnlyDictionary<string, long> removedPointers = await ReadLfsPointersAsync(
                context,
                removedBlobs.Where(blob => !keptBlobs.Contains(blob)),
                cancellationToken
            )
            .ConfigureAwait(false);
        if (removedPointers.Count == 0)
        {
            return 0;
        }

        IReadOnlyDictionary<string, long> keptPointers = await ReadLfsPointersAsync(
                context,
                keptBlobs,
                cancellationToken
            )
            .ConfigureAwait(false);
        return removedPointers
            .Where(pointer => !keptPointers.ContainsKey(pointer.Key))
            .Sum(static pointer => pointer.Value);
    }

    // The blobs small enough to be an LFS pointer in the trees of the given commits.
    private static async Task<IReadOnlySet<string>> ListPointerSizedBlobsAsync(
        CombineContext context,
        IReadOnlyList<string> commits,
        CancellationToken cancellationToken
    )
    {
        var blobs = new HashSet<string>(StringComparer.Ordinal);
        if (commits.Count == 0)
        {
            return blobs;
        }

        GitCommandResult objects = await context
            .Runner.RunAsync(
                context.Repository,
                [
                    "rev-list",
                    "--objects",
                    "--no-walk",
                    $"--filter=blob:limit={GitLfsFormat.MaxPointerBytes + 1}",
                    "--stdin",
                ],
                s_unbounded with
                {
                    StandardInput = string.Join('\n', commits) + "\n",
                },
                cancellationToken
            )
            .ConfigureAwait(false);
        string ids = string.Concat(
            objects
                .Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(static line => line.TrimEnd('\r'))
                .Where(static line => line.Contains(' ', StringComparison.Ordinal))
                .Select(static line => line[..line.IndexOf(' ', StringComparison.Ordinal)] + "\n")
                .Distinct(StringComparer.Ordinal)
        );
        if (ids.Length == 0)
        {
            return blobs;
        }

        GitCommandResult types = await context
            .Runner.RunAsync(
                context.Repository,
                ["cat-file", "--batch-check=%(objectname) %(objecttype) %(objectsize)"],
                s_unbounded with
                {
                    StandardInput = ids,
                },
                cancellationToken
            )
            .ConfigureAwait(false);
        foreach (string line in types.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            string[] fields = line.TrimEnd('\r').Split(' ');
            if (
                fields.Length == 3
                && fields[1] == "blob"
                && long.TryParse(fields[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out long size)
                && size <= GitLfsFormat.MaxPointerBytes
            )
            {
                blobs.Add(fields[0]);
            }
        }

        return blobs;
    }

    // Maps each LFS object id the blobs point to onto its size.
    private static async Task<IReadOnlyDictionary<string, long>> ReadLfsPointersAsync(
        CombineContext context,
        IEnumerable<string> blobs,
        CancellationToken cancellationToken
    )
    {
        var pointers = new Dictionary<string, long>(StringComparer.Ordinal);
        IReadOnlyDictionary<string, byte[]> contents = await ReadRawObjectsAsync(
                context.Repository,
                context.Runner,
                blobs,
                cancellationToken
            )
            .ConfigureAwait(false);
        foreach (byte[] content in contents.Values)
        {
            if (TryParseLfsPointer(content, out string? oid, out long size))
            {
                pointers[oid] = size;
            }
        }

        return pointers;
    }

    internal static bool TryParseLfsPointer(byte[] content, [NotNullWhen(true)] out string? oid, out long size)
    {
        oid = null;
        size = 0;
        if (!GitLfsFormat.IsLfsPointer(content))
        {
            return false;
        }

        bool hasSize = false;
        foreach (string line in Encoding.UTF8.GetString(content).Split('\n'))
        {
            string trimmed = line.TrimEnd('\r');
            if (trimmed.StartsWith("oid sha256:", StringComparison.Ordinal))
            {
                oid = trimmed["oid sha256:".Length..];
            }
            else if (trimmed.StartsWith("size ", StringComparison.Ordinal))
            {
                hasSize = long.TryParse(
                    trimmed["size ".Length..],
                    NumberStyles.None,
                    CultureInfo.InvariantCulture,
                    out size
                );
            }
        }

        return oid is { Length: > 0 } && hasSize;
    }

    // Reads whole objects with one git cat-file --batch.
    private static async Task<IReadOnlyDictionary<string, byte[]>> ReadRawObjectsAsync(
        RepositoryInfo repository,
        IGitCliRunner runner,
        IEnumerable<string> ids,
        CancellationToken cancellationToken
    )
    {
        var objects = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        string input = string.Concat(ids.Distinct(StringComparer.Ordinal).Select(static id => id + "\n"));
        if (input.Length == 0)
        {
            return objects;
        }

        GitCommandResult result = await runner
            .RunAsync(
                repository,
                ["cat-file", "--batch"],
                s_unbounded with
                {
                    StandardInput = input,
                    CaptureStdoutBytes = true,
                },
                cancellationToken
            )
            .ConfigureAwait(false);
        byte[] output = result.StdoutBytes ?? Encoding.UTF8.GetBytes(result.Stdout);
        int position = 0;
        while (position < output.Length)
        {
            int lineEnd = Array.IndexOf(output, (byte)'\n', position);
            if (lineEnd < 0)
            {
                break;
            }

            string[] header = Encoding.ASCII.GetString(output, position, lineEnd - position).Split(' ');
            if (header.Length != 3)
            {
                throw new InvalidOperationException(
                    $"Git could not read the object {header[0]} while combining the history."
                );
            }

            int size = int.Parse(header[2], NumberStyles.Integer, CultureInfo.InvariantCulture);
            objects[header[0]] = output.AsSpan(lineEnd + 1, size).ToArray();
            position = lineEnd + 1 + size + 1;
        }

        return objects;
    }

    private static async Task WriteGitObjectsAsync(
        RepositoryInfo repository,
        IGitCliRunner runner,
        string type,
        IReadOnlyList<(string Id, byte[] Content)> objects,
        CancellationToken cancellationToken
    )
    {
        if (objects.Count == 0)
        {
            return;
        }

        // One git hash-object writes them all. Its ids must be the ones computed here, which the
        // parents and tags already point to.
        string directory = Path.Combine(
            await ResolveGitPathAsync(repository, runner, CombineObjectsGitPath, cancellationToken)
                .ConfigureAwait(false),
            Guid.NewGuid().ToString("N")
        );
        Directory.CreateDirectory(directory);
        try
        {
            var paths = new StringBuilder();
            for (int index = 0; index < objects.Count; index++)
            {
                string path = Path.Combine(directory, index.ToString(CultureInfo.InvariantCulture));
                await File.WriteAllBytesAsync(path, objects[index].Content, cancellationToken).ConfigureAwait(false);
                paths.Append(path.Replace('\\', '/')).Append('\n');
            }

            GitCommandResult result = await runner
                .RunAsync(
                    repository,
                    ["hash-object", "-w", "--no-filters", "--literally", "-t", type, "--stdin-paths"],
                    s_unbounded with
                    {
                        StandardInput = paths.ToString(),
                    },
                    cancellationToken
                )
                .ConfigureAwait(false);
            string[] written = result.Stdout.Split(
                '\n',
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries
            );
            if (
                written.Length != objects.Count
                || written.Where((id, index) => !string.Equals(id, objects[index].Id, StringComparison.Ordinal)).Any()
            )
            {
                throw new InvalidOperationException("Git wrote different objects than the combine computed.");
            }
        }
        finally
        {
            try
            {
                Directory.Delete(directory, recursive: true);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static async Task<bool> IsSha256RepositoryAsync(
        RepositoryInfo repository,
        IGitCliRunner runner,
        CancellationToken cancellationToken
    )
    {
        GitCommandResult result = await runner
            .RunAsync(repository, ["rev-parse", "--show-object-format"], GitCommandOptions.Local, cancellationToken)
            .ConfigureAwait(false);
        return string.Equals(result.Stdout.Trim(), "sha256", StringComparison.Ordinal);
    }

    private static async Task<string?> TryResolveRefAsync(
        RepositoryInfo repository,
        IGitCliRunner runner,
        string name,
        CancellationToken cancellationToken
    )
    {
        try
        {
            GitCommandResult result = await runner
                .RunAsync(
                    repository,
                    ["rev-parse", "--verify", "--quiet", name],
                    GitCommandOptions.Local,
                    cancellationToken
                )
                .ConfigureAwait(false);
            return result.Stdout.Trim();
        }
        catch (GitOperationException ex) when (ex.ExitCode == 1)
        {
            return null;
        }
    }

    // Moving a branch another worktree has checked out would leave that worktree's index and files
    // on the old commit, so its status would show changes nobody made.
    private static async Task EnsureNoMovedBranchInOtherWorktreeAsync(
        RepositoryInfo repository,
        IGitCliRunner runner,
        CombineHistoryPlan plan,
        CheckedOutBranchTip head,
        CancellationToken cancellationToken
    )
    {
        GitCommandResult result = await runner
            .RunAsync(repository, ["worktree", "list", "--porcelain"], GitCommandOptions.Local, cancellationToken)
            .ConfigureAwait(false);
        HashSet<string> checkedOut = result
            .Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(static line => line.StartsWith("branch ", StringComparison.Ordinal))
            .Select(static line => line["branch ".Length..])
            .Where(name => !string.Equals(name, head.RefName, StringComparison.Ordinal))
            .ToHashSet(StringComparer.Ordinal);
        if (
            plan.TouchedRefs.FirstOrDefault(reference =>
                reference.Kind == CombineRefKind.LocalBranch && checkedOut.Contains(reference.Name)
            ) is
            { } busy
        )
        {
            throw new InvalidOperationException(
                string.Format(
                    CultureInfo.CurrentCulture,
                    Strings.VersionControl_CombineHistoryOtherWorktreeFormat,
                    GetBranchShortName(busy.Name)
                )
            );
        }
    }

    private static async Task<bool> HasSharedLfsStorageAsync(RepositoryInfo repository, IGitCliRunner runner)
    {
        try
        {
            GitCommandResult result = await runner
                .RunAsync(
                    repository,
                    ["config", "--get", "lfs.storage"],
                    GitCommandOptions.Local,
                    CancellationToken.None
                )
                .ConfigureAwait(false);
            return result.Stdout.Trim().Length > 0;
        }
        catch (GitOperationException ex) when (ex.ExitCode == 1)
        {
            return false;
        }
    }

    internal static string HashGitObject(string type, byte[] content, bool sha256)
    {
        byte[] header = Encoding.ASCII.GetBytes($"{type} {content.Length.ToString(CultureInfo.InvariantCulture)}\0");
        byte[] data = [.. header, .. content];
        byte[] hash = sha256 ? SHA256.HashData(data) : SHA1.HashData(data);
        return Convert.ToHexStringLower(hash);
    }

    // The root keeps the picked commit's tree, author and committer, and names it in a trailer.
    internal static byte[] CreateCombinedRootCommit(byte[] baseCommit, string baseId)
    {
        (List<Range> headers, _) = SplitObject(baseCommit);
        Range tree = headers.First(line => StartsWith(baseCommit, line, "tree "u8));
        Range author = headers.First(line => StartsWith(baseCommit, line, "author "u8));
        Range committer = headers.First(line => StartsWith(baseCommit, line, "committer "u8));
        string date = FormatIdentityDate(Encoding.UTF8.GetString(baseCommit.AsSpan(committer)));
        var output = new List<byte>(baseCommit.Length);
        foreach (Range line in (Range[])[tree, author, committer])
        {
            output.AddRange(baseCommit.AsSpan(line));
            output.Add((byte)'\n');
        }

        output.AddRange(
            Encoding.UTF8.GetBytes($"\nCombined history up to {date}\n\n{CombinedHistoryTrailerKey}: {baseId}\n")
        );
        return [.. output];
    }

    // The commit with new parents, byte for byte otherwise. Signatures cover the old parents, so they
    // are dropped.
    internal static byte[] RewriteCommitObject(byte[] commit, IReadOnlyList<string> parents)
    {
        (List<Range> headers, int messageStart) = SplitObject(commit);
        var output = new List<byte>(commit.Length);
        Range tree = headers.First(line => StartsWith(commit, line, "tree "u8));
        output.AddRange(commit.AsSpan(tree));
        output.Add((byte)'\n');
        foreach (string parent in parents)
        {
            output.AddRange(Encoding.ASCII.GetBytes($"parent {parent}\n"));
        }

        AppendKeptHeaders(output, commit, headers, line =>
            StartsWith(commit, line, "tree "u8) || StartsWith(commit, line, "parent "u8)
        );
        output.AddRange(commit.AsSpan(messageStart));
        return [.. output];
    }

    internal static byte[] RewriteTagObject(byte[] tag, string target)
    {
        (List<Range> headers, int messageStart) = SplitObject(tag);
        var output = new List<byte>(tag.Length);
        output.AddRange(Encoding.ASCII.GetBytes($"object {target}\n"));
        AppendKeptHeaders(output, tag, headers, line => StartsWith(tag, line, "object "u8));
        ReadOnlySpan<byte> message = tag.AsSpan(messageStart);
        output.AddRange(message[..FindTagSignature(message)]);
        return [.. output];
    }

    private static string? GetTagTargetType(byte[] tag) => ReadHeader(tag, "type "u8);

    private static string PeelTagObject(byte[] tag) =>
        ReadHeader(tag, "object "u8) ?? throw new InvalidOperationException("The tag object has no object header.");

    // The rest of the first header line that starts with name, which includes its trailing space.
    private static string? ReadHeader(byte[] content, ReadOnlySpan<byte> name)
    {
        (List<Range> headers, _) = SplitObject(content);
        foreach (Range line in headers)
        {
            if (StartsWith(content, line, name))
            {
                return Encoding.ASCII.GetString(content.AsSpan(line)[name.Length..]);
            }
        }

        return null;
    }

    // Copies the headers in their order, leaving out the replaced ones and signature headers with
    // their continuation lines.
    private static void AppendKeptHeaders(
        List<byte> output,
        byte[] content,
        List<Range> headers,
        Func<Range, bool> replaced
    )
    {
        bool skippingContinuation = false;
        foreach (Range line in headers)
        {
            if (content.AsSpan(line) is [(byte)' ', ..])
            {
                if (!skippingContinuation)
                {
                    output.AddRange(content.AsSpan(line));
                    output.Add((byte)'\n');
                }

                continue;
            }

            skippingContinuation = s_signatureHeaders.Any(name => StartsWith(content, line, name));
            if (!skippingContinuation && !replaced(line))
            {
                output.AddRange(content.AsSpan(line));
                output.Add((byte)'\n');
            }
        }
    }

    private static bool StartsWith(byte[] content, Range line, ReadOnlySpan<byte> prefix) =>
        content.AsSpan(line).StartsWith(prefix);

    // Splits a commit or tag into its header lines and the offset of the blank line before the
    // message, so the message keeps its exact bytes and encoding.
    private static (List<Range> Headers, int MessageStart) SplitObject(byte[] content)
    {
        int start = 0;
        var headers = new List<Range>();
        while (start < content.Length)
        {
            int lineEnd = Array.IndexOf(content, (byte)'\n', start);
            if (lineEnd < 0)
            {
                headers.Add(start..content.Length);
                return (headers, content.Length);
            }

            if (lineEnd == start)
            {
                return (headers, start);
            }

            headers.Add(start..lineEnd);
            start = lineEnd + 1;
        }

        return (headers, content.Length);
    }

    // Where a signature appended to a tag message starts, or the message's length without one.
    private static int FindTagSignature(ReadOnlySpan<byte> message)
    {
        int earliest = message.Length;
        foreach (byte[] marker in s_tagSignatureStarts)
        {
            int newline = message.IndexOf([(byte)'\n', .. marker]);
            int index =
                message.StartsWith(marker) ? 0
                : newline >= 0 ? newline + 1
                : -1;
            if (index >= 0 && index < earliest)
            {
                earliest = index;
            }
        }

        return earliest;
    }

    // "committer Name <email> 1700000000 +0900" as the committer's own calendar date.
    private static string FormatIdentityDate(string identity)
    {
        string[] fields = identity.Split(' ');
        long seconds = long.Parse(fields[^2], NumberStyles.Integer, CultureInfo.InvariantCulture);
        string zone = fields[^1];
        int sign = zone.StartsWith('-') ? -1 : 1;
        string digits = zone.TrimStart('+', '-');
        TimeSpan offset =
            digits.Length == 4
                ? new TimeSpan(
                    int.Parse(digits[..2], CultureInfo.InvariantCulture),
                    int.Parse(digits[2..], CultureInfo.InvariantCulture),
                    0
                ) * sign
                : TimeSpan.Zero;
        // DateTimeOffset accepts offsets up to 14 hours.
        if (offset.Duration() > TimeSpan.FromHours(14))
        {
            offset = TimeSpan.Zero;
        }

        return DateTimeOffset
            .FromUnixTimeSeconds(seconds)
            .ToOffset(offset)
            .ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    }
}

using System.Globalization;
using System.Text;
using Beutl.Language;

namespace Beutl.Editor.VersionControl;

// Another copy combined the history and force-pushed it (#5537). Here the branch and origin's look
// diverged, but origin's root names the snapshot it was combined from: this copy takes the combined
// history over instead of reporting a divergence, and never sends the old one back.
internal sealed partial class GitCliVersionControlService
{
    internal const string AdoptBackupRefPrefix = "refs/beutl/adopt-backup/";

    // Null when the remote is not a combined version of the local history, or when origin went on
    // after the combine while this copy has snapshots of its own: that is a real divergence.
    private async Task<CombinedHistoryAdoption?> TryPlanCombinedHistoryAdoptionAsync(
        RepositoryInfo repository,
        IGitCliRunner runner,
        CheckedOutBranchTip local,
        string remoteTip,
        CancellationToken cancellationToken)
    {
        string[] remote = await ListFirstParentLineAsync(repository, runner, remoteTip, cancellationToken)
            .ConfigureAwait(false);
        if (remote.Length == 0)
        {
            return null;
        }

        string root = remote[0];
        IReadOnlyDictionary<string, byte[]> roots = await ReadRawObjectsAsync(repository, runner, [root], cancellationToken)
            .ConfigureAwait(false);
        if (!roots.TryGetValue(root, out byte[]? rootObject)
            || ReadCombinedHistoryTrailer(rootObject) is not { } combinedFrom)
        {
            return null;
        }

        string[] localLine = await ListFirstParentLineAsync(repository, runner, local.Commit, cancellationToken)
            .ConfigureAwait(false);
        int start = Array.IndexOf(localLine, combinedFrom);
        if (start < 0)
        {
            return null;
        }

        IReadOnlyDictionary<string, byte[]> raw = await ReadRawObjectsAsync(
                repository,
                runner,
                remote.Concat(localLine[start..]),
                cancellationToken)
            .ConfigureAwait(false);
        if (!string.Equals(ReadTreeId(raw[root]), ReadTreeId(raw[combinedFrom]), StringComparison.Ordinal))
        {
            return null;
        }

        // The combine recreated every later snapshot byte for byte except for its parents and any
        // signature, so a snapshot and its counterpart compare equal without those.
        int matched = 1;
        while (start + matched < localLine.Length
               && matched < remote.Length
               && IsSameSnapshot(raw[localLine[start + matched]], raw[remote[matched]]))
        {
            matched++;
        }

        string[] unpushed = localLine[(start + matched)..];
        if (unpushed.Length > 0 && matched < remote.Length)
        {
            return null;
        }

        bool changesFiles = unpushed.Length == 0
            && !string.Equals(ReadTreeId(raw[remoteTip]), ReadTreeId(raw[local.Commit]), StringComparison.Ordinal);
        return new CombinedHistoryAdoption(local.RefName, local.Commit, remoteTip, unpushed, changesFiles);
    }

    // Moves the branch onto the combined history origin has, recreating the snapshots origin does not
    // have yet on top. The old tip stays in a backup ref until the branch has moved.
    private async Task<RemoteOpResult> AdoptCombinedHistoryCoreAsync(
        CombinedHistoryAdoption adoption,
        CancellationToken cancellationToken)
    {
        GitRevisionValidator.ValidateCommitId(adoption.LocalTip, nameof(adoption));
        GitRevisionValidator.ValidateCommitId(adoption.RemoteTip, nameof(adoption));
        await EnsureNotConflictedCoreAsync(cancellationToken).ConfigureAwait(false);
        RepositoryInfo repository = GetRepository();
        IGitCliRunner runner = await GetInstalledRunnerCoreAsync(cancellationToken).ConfigureAwait(false);
        await EnsureNoExternalRepositoryOperationAsync(repository, runner, cancellationToken).ConfigureAwait(false);
        EnsureWorktreeMutationAllowed();
        await EnsureCheckedOutTipUnchangedAsync(
                repository,
                runner,
                new CheckedOutBranchTip(adoption.BranchRef, adoption.LocalTip),
                "The checked-out branch changed before the combined history was taken over.",
                cancellationToken)
            .ConfigureAwait(false);

        string target = await RecreateUnpushedSnapshotsAsync(repository, runner, adoption, cancellationToken)
            .ConfigureAwait(false);
        string backup = AdoptBackupRefPrefix + GetBranchShortName(adoption.BranchRef);
        await runner.RunAsync(
                repository,
                ["update-ref", backup, adoption.LocalTip],
                GitCommandOptions.Local,
                CancellationToken.None)
            .ConfigureAwait(false);

        if (adoption.ChangesFiles)
        {
            RemoteOpResult moved = await MoveBranchKeepingProjectChangesAsync(repository, runner, adoption.BranchRef, target, cancellationToken)
                .ConfigureAwait(false);
            if (moved is not RemoteOpResult.Success)
            {
                await TryQueueStatusChangedCoreAsync(CancellationToken.None).ConfigureAwait(false);
                return moved;
            }
        }
        else
        {
            // The tree stays, so the index and the files still match the new tip as they did the old.
            await runner.RunAsync(
                    repository,
                    [
                        "update-ref",
                        "-m",
                        "beutl: take over the combined history",
                        adoption.BranchRef,
                        target,
                        adoption.LocalTip,
                    ],
                    GitCommandOptions.Local,
                    CancellationToken.None)
                .ConfigureAwait(false);
        }

        await runner.RunAsync(
                repository,
                ["update-ref", "-d", backup],
                GitCommandOptions.Local,
                CancellationToken.None)
            .ConfigureAwait(false);

        // Only this branch moved off the old history; other branches and tags keep it, so only the
        // reflogs that reached it through this branch go.
        string? upstream = await TryGetUpstreamRefAsync(repository, runner, CancellationToken.None)
            .ConfigureAwait(false);
        await ShrinkLocalCopyAsync(
                repository,
                runner,
                upstream is null ? ["HEAD", adoption.BranchRef] : ["HEAD", adoption.BranchRef, upstream],
                "taking over the combined history")
            .ConfigureAwait(false);
        await TryQueueStatusChangedCoreAsync(CancellationToken.None).ConfigureAwait(false);
        return new RemoteOpResult.Success();
    }

    // Returns the commit the branch moves to: origin's tip, or the last recreated snapshot.
    private static async Task<string> RecreateUnpushedSnapshotsAsync(
        RepositoryInfo repository,
        IGitCliRunner runner,
        CombinedHistoryAdoption adoption,
        CancellationToken cancellationToken)
    {
        string target = adoption.RemoteTip;
        if (adoption.UnpushedSnapshots.Count == 0)
        {
            return target;
        }

        IReadOnlyDictionary<string, byte[]> raw = await ReadRawObjectsAsync(
                repository,
                runner,
                adoption.UnpushedSnapshots,
                cancellationToken)
            .ConfigureAwait(false);
        bool sha256 = await IsSha256RepositoryAsync(repository, runner, cancellationToken).ConfigureAwait(false);
        var objects = new List<(string Id, byte[] Content)>(adoption.UnpushedSnapshots.Count);
        foreach (string snapshot in adoption.UnpushedSnapshots)
        {
            // Snapshots are whole trees, so each keeps its own on the new parent; nothing is merged.
            byte[] content = RewriteCommitObject(raw[snapshot], [target]);
            target = HashGitObject("commit", content, sha256);
            objects.Add((target, content));
        }

        await WriteGitObjectsAsync(repository, runner, "commit", objects, cancellationToken).ConfigureAwait(false);
        return target;
    }

    // Like the pull, the project's local changes wait in a stash entry while the files change, and an
    // ignored file the new tip adds is not overwritten.
    private async Task<RemoteOpResult> MoveBranchKeepingProjectChangesAsync(
        RepositoryInfo repository,
        IGitCliRunner runner,
        string branchRef,
        string target,
        CancellationToken cancellationToken)
    {
        bool stashed = await StashProjectChangesAsync(repository, runner, cancellationToken).ConfigureAwait(false);
        try
        {
            await runner.RunAsync(
                    repository,
                    [
                        .. s_lfsPathFilterOverrides,
                        "checkout",
                        "--quiet",
                        "--no-overwrite-ignore",
                        "-B",
                        GetBranchShortName(branchRef),
                        target,
                    ],
                    new GitCommandOptions(GitCommandExecutionKind.LocalWithLfs),
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (GitOperationException moveFailure)
        {
            CaptureRecoverableLock(moveFailure);
            string? failedPop = stashed ? await TryPopStashAsync(repository, runner).ConfigureAwait(false) : null;
            return failedPop is null
                ? MapRemoteFailure(moveFailure)
                : new RemoteOpResult.Failed(JoinMessages(
                    moveFailure.Stderr,
                    string.Format(
                        CultureInfo.CurrentCulture,
                        Strings.VersionControl_PullFailedChangesKeptInStashFormat,
                        PullStashMessage),
                    failedPop));
        }
        catch when (stashed)
        {
            await TryPopStashAsync(repository, runner).ConfigureAwait(false);
            throw;
        }

        string? failedRestore = stashed ? await TryPopStashAsync(repository, runner).ConfigureAwait(false) : null;
        return failedRestore is null
            ? new RemoteOpResult.Success()
            : new RemoteOpResult.Failed(JoinMessages(
                string.Format(
                    CultureInfo.CurrentCulture,
                    Strings.VersionControl_PullChangesKeptInStashFormat,
                    PullStashMessage),
                failedRestore));
    }

    // Null when the push may go. Origin's branches are fetched first, so a combine another copy sent
    // since the last fetch is seen. A push that reaches a snapshot a combined root replaced would put
    // the old history and its media back on origin.
    private async Task<RemoteOpResult?> CheckPushAgainstCombinedHistoryAsync(
        RepositoryInfo repository,
        IGitCliRunner runner,
        CheckedOutBranchTip currentTip,
        string remoteRef,
        IProgress<string>? progress,
        CancellationToken cancellationToken)
    {
        if (await GetOriginUrlAsync(repository, runner, cancellationToken).ConfigureAwait(false) is null)
        {
            return null;
        }

        try
        {
            await runner.RunAsync(
                    repository,
                    [
                        "fetch",
                        .. (progress is null ? Array.Empty<string>() : new[] { "--progress" }),
                        "--no-tags",
                        "origin",
                        $"+refs/heads/*:{OriginRefPrefix}*",
                    ],
                    GitCommandOptions.Network,
                    cancellationToken,
                    progress)
                .ConfigureAwait(false);
        }
        catch (GitOperationException ex) when (!ex.IsRepositoryLockFailure)
        {
            // Origin can fetch from somewhere the push does not go, or be unreachable, which the
            // push then reports itself. The refs the last fetch left are checked instead.
            LogWarningBestEffort(ex, "Failed to fetch origin before pushing; checking the last fetched refs.");
        }

        GitCommandResult rootList = await runner.RunAsync(
                repository,
                ["rev-list", "--max-parents=0", $"--glob={OriginRefPrefix}*"],
                s_unbounded,
                cancellationToken)
            .ConfigureAwait(false);
        string[] roots = rootList.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        IReadOnlyDictionary<string, byte[]> raw = await ReadRawObjectsAsync(repository, runner, roots, cancellationToken)
            .ConfigureAwait(false);
        bool reachesReplacedHistory = false;
        foreach (byte[] root in raw.Values)
        {
            // A fresh clone of the combined history never had the old snapshot.
            if (ReadCombinedHistoryTrailer(root) is { } combinedFrom
                && await TryResolveCommitAsync(repository, runner, combinedFrom, cancellationToken).ConfigureAwait(false)
                    is not null
                && await IsAncestorAsync(repository, runner, combinedFrom, currentTip.Commit, cancellationToken)
                    .ConfigureAwait(false))
            {
                reachesReplacedHistory = true;
                break;
            }
        }

        if (!reachesReplacedHistory)
        {
            return null;
        }

        // When origin's own branch is the combined version of this one, taking it over first lets
        // the push go; the coordinator does that for a Diverged push.
        if (remoteRef.StartsWith("refs/heads/", StringComparison.Ordinal)
            && await TryResolveCommitAsync(
                    repository,
                    runner,
                    OriginRefPrefix + remoteRef["refs/heads/".Length..],
                    cancellationToken)
                .ConfigureAwait(false) is { } upstreamTip
            && await TryPlanCombinedHistoryAdoptionAsync(repository, runner, currentTip, upstreamTip, cancellationToken)
                .ConfigureAwait(false) is not null)
        {
            return new RemoteOpResult.Diverged(string.Empty);
        }

        return new RemoteOpResult.Failed(Strings.VersionControl_PushRefusedCombinedHistory);
    }

    // The commits along the first parents of a revision, root first.
    private static async Task<string[]> ListFirstParentLineAsync(
        RepositoryInfo repository,
        IGitCliRunner runner,
        string revision,
        CancellationToken cancellationToken)
    {
        GitCommandResult result = await runner.RunAsync(
                repository,
                ["rev-list", "--first-parent", "--reverse", revision, "--"],
                s_unbounded,
                cancellationToken)
            .ConfigureAwait(false);
        return result.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    // The snapshot a combined root was made from, named by its trailer.
    internal static string? ReadCombinedHistoryTrailer(byte[] commit)
    {
        (_, int messageStart) = SplitObject(commit);
        string prefix = CombinedHistoryTrailerKey + ": ";
        string? value = null;
        foreach (string line in Encoding.UTF8.GetString(commit, messageStart, commit.Length - messageStart).Split('\n'))
        {
            string trimmed = line.TrimEnd('\r');
            if (trimmed.StartsWith(prefix, StringComparison.Ordinal))
            {
                value = trimmed[prefix.Length..].Trim();
            }
        }

        return value is { Length: 40 or 64 } && value.All(char.IsAsciiHexDigitLower) ? value : null;
    }

    private static bool IsSameSnapshot(byte[] local, byte[] remote)
        => RewriteCommitObject(local, []).AsSpan().SequenceEqual(RewriteCommitObject(remote, []));

    private static string ReadTreeId(byte[] commit)
    {
        (List<Range> headers, _) = SplitObject(commit);
        Range tree = headers.First(line => StartsWith(commit, line, "tree "));
        return Encoding.ASCII.GetString(commit.AsSpan(tree)["tree ".Length..]);
    }
}

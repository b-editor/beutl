namespace Beutl.Editor.VersionControl;

internal interface IProjectVersionControlService
{
    RepositoryInfo? Repository { get; }

    Task<GitAvailability> GetAvailabilityAsync(CancellationToken cancellationToken);

    Task<WorkspaceStatus> GetStatusAsync(CancellationToken cancellationToken);

    Task<IReadOnlyList<CommitInfo>> GetHistoryAsync(
        int skip,
        int take,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<FileChange>> GetCommitFilesAsync(
        string sha,
        CancellationToken cancellationToken);

    Task<string> GetDiffAsync(
        string sha,
        string? path,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<BranchInfo>> GetBranchesAsync(
        CancellationToken cancellationToken);

    Task<IReadOnlyList<RemoteInfo>> GetRemotesAsync(
        CancellationToken cancellationToken);

    event EventHandler<WorkspaceStatus>? StatusChanged;
}

internal interface IProjectVersionControlBackend :
    IProjectVersionControlService,
    IRepositoryLockRecoveryService,
    IDisposable
{
    Task<RepositoryInfo?> DiscoverRepositoryAsync(
        string projectRoot,
        CancellationToken cancellationToken);

    /// <summary>
    /// Lists the repository-relative <c>.beutl/</c> and <c>*.tmp</c> entries the repository already
    /// tracks. Generated ignore rules cannot untrack these, and snapshot status hides their
    /// modifications, so they leave the repository permanently dirty for the pull precondition.
    /// </summary>
    Task<IReadOnlyList<string>> GetTrackedReservedPathsAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Drops the given entries from the index and records that in its own commit. The files stay on
    /// disk. Requires the user's consent: a repository may be sharing them deliberately.
    /// </summary>
    Task UntrackReservedPathsAsync(
        IReadOnlyList<string> reservedPaths,
        CancellationToken cancellationToken);

    Task InitializeAsync(InitOptions options, CancellationToken cancellationToken);

    Task EnsureRepositoryHygieneAsync(CancellationToken cancellationToken);

    // Without a watcher, status changes made outside Beutl show only after its next operation.
    Exception? RepositoryWatcherFailure { get; }

    /// <summary>
    /// Reports whether this repository already records an opt-in for the project: either the
    /// generated ignore and attribute rules are in place, or its history already carries a
    /// snapshot Beutl committed for the project. That record is what distinguishes a repository
    /// version tracking was enabled for from one the user created and Beutl has never managed.
    /// </summary>
    Task<bool> HasVersionTrackingOptInAsync(
        RepositoryInfo repository,
        CancellationToken cancellationToken);

    /// <summary>
    /// Reports whether HEAD resolves to a commit. Hygiene requires a checked-out commit, so a
    /// repository whose branch has none yet cannot resume tracking; it can only be initialized,
    /// which accepts the unborn branch and records the first version.
    /// </summary>
    Task<bool> HasCheckedOutCommitAsync(
        RepositoryInfo repository,
        CancellationToken cancellationToken);

    /// <summary>Checks known Git refusals before the caller saves project files for a manual commit.</summary>
    Task CheckManualCommitBeforeSaveAsync(bool interactive, CancellationToken cancellationToken);

    Task<CommitResult> CommitAllAsync(
        string message,
        SnapshotKind kind,
        CancellationToken cancellationToken);
    Task<CommitResult> CommitNonInteractiveAsync(string message, CancellationToken cancellationToken);

    // Test setup only: unlike the GitRemoteUrl overload, this replaces the origin without checking it.
    Task SetRemoteAsync(string url, CancellationToken cancellationToken);

    Task SetRemoteAsync(GitRemoteUrl remote, string? expectedOrigin, CancellationToken cancellationToken);

    Task<RemoteOpResult> PruneLocalLfsAsync(CancellationToken cancellationToken);

    Task<RemoteOpResult> PushAsync(
        IProgress<string>? progress,
        CancellationToken cancellationToken);

    Task SetLocalIdentityAsync(
        GitIdentity identity,
        CancellationToken cancellationToken);

    Task<TResult> ExecuteExclusiveAsync<TResult>(
        Func<IProjectVersionControlTransaction, Task<TResult>> operation,
        CancellationToken cancellationToken);

    Task<CommitResult?> RetireAsync(ProjectVersionControlFinalSnapshot? finalSnapshot);
}

internal interface IRepositoryLockRecoveryService
{
    RepositoryLockInfo? RecoverableLock { get; }

    event EventHandler<RepositoryLockInfo>? RecoverableLockAvailable;
}

internal interface IProjectVersionControlTransaction
{
    Task<CommitResult> CommitAllAsync(
        string message,
        SnapshotKind kind,
        CancellationToken cancellationToken);

    Task<CheckedOutBranchTip> GetCheckedOutBranchTipAsync(CancellationToken cancellationToken);

    Task<PullPreflightResult> PreflightPullAsync(
        CheckedOutBranchTip expectedCurrent,
        CancellationToken cancellationToken,
        IProgress<string>? progress = null);

    /// <summary>
    /// Replaces the project's files with their state at <paramref name="sourceCommit"/> and records
    /// that as a snapshot of <paramref name="kind"/>. Files the commit does not have are deleted;
    /// Beutl's own state and temporary files stay. A failure before the snapshot is recorded puts the
    /// project's files back to HEAD.
    /// </summary>
    Task<CommitResult> RestoreProjectTreeAsync(
        string sourceCommit,
        string message,
        SnapshotKind kind,
        CancellationToken cancellationToken);

    Task<bool> RevisionContainsProjectFileAsync(
        string sha,
        string projectFile,
        CancellationToken cancellationToken);

    Task<WorkspaceStatus> GetStatusAsync(CancellationToken cancellationToken);

    Task<IReadOnlyList<BranchInfo>> GetBranchesAsync(CancellationToken cancellationToken);

    Task<bool> CanCreateBranchAsync(
        string name,
        CancellationToken cancellationToken);

    Task CreateBranchAsync(
        string name,
        string startPoint,
        CancellationToken cancellationToken);

    /// <summary>
    /// Downloads the Git LFS objects the named branch needs, so a later switch does not have to
    /// reach the network while the project is closed. Best effort: a failure leaves the switch to
    /// fall back to whatever is already cached.
    /// </summary>
    Task PrefetchBranchLfsObjectsAsync(string name, CancellationToken cancellationToken);

    /// <summary>
    /// The same prefetch for a target commit, so pull and restore do not reach the network while
    /// the project is closed either. A pull uses <see cref="LfsPrefetchScope.RepositoryWide"/>
    /// because it moves the whole repository; a restore uses
    /// <see cref="LfsPrefetchScope.ProjectPathspec"/> because it changes only the project tree.
    /// Best effort, exactly like the branch variant.
    /// </summary>
    Task PrefetchCommitLfsObjectsAsync(
        string sha,
        LfsPrefetchScope scope,
        CancellationToken cancellationToken,
        IProgress<string>? progress = null);

    Task SwitchBranchAsync(string name, CancellationToken cancellationToken);

    /// <summary>
    /// Fast-forwards the checked-out branch to <paramref name="upstreamCommit"/> with
    /// <c>git merge --ff-only</c>. The project's local changes are stashed for the merge and popped
    /// afterwards; when they cannot be popped, Git keeps the stash entry and the result says so.
    /// </summary>
    Task<RemoteOpResult> PullFastForwardAsync(
        string upstreamCommit,
        CancellationToken cancellationToken);

    /// <summary>
    /// Moves the checked-out branch onto the combined history <see cref="PreflightPullAsync"/> found
    /// on origin, recreating the snapshots origin does not have yet on top of its tip. The old tip
    /// stays in <c>refs/beutl/adopt-backup/&lt;branch&gt;</c> until the branch has moved; afterwards the
    /// branch's reflogs expire and Git LFS objects nothing needs are pruned. Does not reach the
    /// network.
    /// </summary>
    Task<RemoteOpResult> AdoptCombinedHistoryAsync(
        CombinedHistoryAdoption adoption,
        CancellationToken cancellationToken);

    /// <summary>
    /// Reports what combining the history up to <paramref name="sha"/> would do. Local branches, local
    /// tags, the index and the worktree stay unchanged. With <paramref name="fetch"/>, origin is
    /// fetched first with <c>--prune</c>: its branches refresh the <c>refs/remotes/origin/*</c>
    /// tracking refs and its tags a private <c>refs/beutl/combine-remote/tags/*</c> namespace, so a
    /// tracking ref origin no longer has is removed even when the combine is cancelled. Without it,
    /// the refs an earlier fetch left are read. When an earlier combine has
    /// not sent everything to origin yet, the preview says that instead.
    /// </summary>
    Task<CombineHistoryPreview> PreviewCombineHistoryAsync(
        string sha,
        bool fetch,
        IProgress<string>? progress,
        CancellationToken cancellationToken);

    /// <summary>
    /// Combines <paramref name="sha"/> and every snapshot before it into one parentless snapshot on
    /// every local branch and tag, recreating the later snapshots on top. The old tips are kept as
    /// backup refs until <see cref="PublishCombinedHistoryAsync"/> succeeds. Does not reach the
    /// network.
    /// </summary>
    Task CombineHistoryAsync(
        string sha,
        CancellationToken cancellationToken);

    /// <summary>
    /// Force-pushes each ref a combine rewrote to origin with a lease, resuming an earlier attempt,
    /// then removes the backups and shrinks the local copy. Without an origin it only does the latter.
    /// </summary>
    Task<RemoteOpResult> PublishCombinedHistoryAsync(
        IProgress<string>? progress,
        CancellationToken cancellationToken);
}

internal enum LfsPrefetchScope
{
    RepositoryWide,
    ProjectPathspec,
}

internal sealed record ProjectVersionControlFinalSnapshot(
    string Message,
    SnapshotKind Kind);

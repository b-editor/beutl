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

    /// <summary>
    /// Deletes local copies of Git LFS objects that the current checkout, stashes and unpushed work do
    /// not need, including copies that only old history still references. History and the remote keep
    /// their copies, so a later checkout downloads them again.
    /// </summary>
    Task<LfsPruneResult> PruneLfsFilesAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Fetches the remote and finds the Git LFS paths that no branch or tag tip still uses. The preview
    /// captures the local refs and remote refs so <see cref="PurgeUnusedLfsFilesAsync"/> can refuse to
    /// rewrite anything if they changed while the user was deciding.
    /// </summary>
    Task<LfsPurgePreview> PreviewUnusedLfsFilesAsync(
        IProgress<string>? progress,
        CancellationToken cancellationToken);

    /// <summary>
    /// Rewrites every branch and tag to remove the previewed paths from history, force-pushes the
    /// rewritten remote refs, and prunes the local objects that are no longer referenced.
    /// </summary>
    Task<LfsPurgeResult> PurgeUnusedLfsFilesAsync(
        LfsPurgePreview preview,
        IProgress<string>? progress,
        CancellationToken cancellationToken);

    /// <summary>
    /// Fetches the current branch's upstream and reports whether the remote branch was force-updated
    /// to a history this checkout is not based on. Used for a quiet check when the version-control tab
    /// is opened; network failures leave <see cref="UpstreamRewriteCheck.Succeeded"/> false so a later
    /// check can retry.
    /// </summary>
    Task<UpstreamRewriteCheck> CheckUpstreamRewriteAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Forgets a pending remote rewrite after the user chooses to keep this copy. Without this, the
    /// same reset prompt would return on the next check.
    /// </summary>
    Task ClearPendingUpstreamRewriteAsync(
        string upstreamRef,
        string localRef,
        string upstreamCommit,
        CancellationToken cancellationToken);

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
    /// Makes the checked-out branch and worktree match <paramref name="upstreamCommit"/> with
    /// <c>git reset --hard</c>. The caller keeps local history elsewhere before calling this.
    /// </summary>
    Task<RemoteOpResult> ResetCheckedOutBranchAsync(
        string localRef,
        string expectedLocalCommit,
        string upstreamCommit,
        CancellationToken cancellationToken);

    /// <summary>
    /// Whether the repository has no uncommitted changes outside this project's pathspec. A reset
    /// rewrites the whole worktree, so a nested project must not erase a sibling's work.
    /// </summary>
    Task<bool> IsOutsideProjectCleanAsync(CancellationToken cancellationToken);
}

internal enum LfsPrefetchScope
{
    RepositoryWide,
    ProjectPathspec,
}

internal sealed record ProjectVersionControlFinalSnapshot(
    string Message,
    SnapshotKind Kind);

namespace Beutl.Editor.VersionControl;

internal interface IProjectVersionControlCoordinator
{
    Task<CommitResult> CommitManualAsync(
        string message,
        CancellationToken cancellationToken);

    Task<bool> RestoreAsync(
        string sha,
        CancellationToken cancellationToken);

    Task<bool> RestoreToNewBranchAsync(
        string sha,
        string branchName,
        CancellationToken cancellationToken);

    Task<bool> CreateBranchAsync(
        string branchName,
        CancellationToken cancellationToken);

    Task<bool> SwitchBranchAsync(
        string branchName,
        CancellationToken cancellationToken);

    Task SetRemoteAsync(GitRemoteUrl remote, string? expectedOrigin, CancellationToken cancellationToken);

    Task<RemoteOpResult> PushAsync(
        IProgress<string>? progress,
        CancellationToken cancellationToken);

    Task<RemoteOpResult> PullAsync(
        IProgress<string>? progress,
        CancellationToken cancellationToken);

    /// <summary>
    /// Deletes local copies of Git LFS objects that the current checkout and unpushed work do not need.
    /// Returns null when the user declines the confirmation.
    /// </summary>
    Task<LfsPruneResult?> PruneLfsFilesAsync(
        IProgress<string>? progress,
        CancellationToken cancellationToken);

    /// <summary>
    /// Removes the LFS files that no branch or tag tip uses from history, force-pushes the rewritten
    /// refs to origin, and prunes the local objects that are no longer referenced. Returns false when
    /// the user declines, the repository is not ready, or the operation fails.
    /// </summary>
    Task<bool> PurgeUnusedLfsFilesFromRemoteAsync(
        IProgress<string>? progress,
        CancellationToken cancellationToken);

    /// <summary>
    /// Fetches the current branch's upstream and, when the remote history was rewritten, asks whether
    /// to reset this copy to it. Returns false when the check could not run and should be retried.
    /// </summary>
    Task<bool> CheckUpstreamRewriteAsync(CancellationToken cancellationToken);
}

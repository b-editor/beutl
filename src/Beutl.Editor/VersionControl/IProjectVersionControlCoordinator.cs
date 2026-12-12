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

    Task<RemoteOpResult> PruneLocalLfsAsync(CancellationToken cancellationToken);

    Task<RemoteOpResult> PushAsync(
        IProgress<string>? progress,
        CancellationToken cancellationToken);

    Task<RemoteOpResult> PullAsync(
        IProgress<string>? progress,
        CancellationToken cancellationToken);

    /// <summary>
    /// Reports what combining the history up to <paramref name="sha"/> would do, fetching origin
    /// first when <paramref name="fetch"/> is set.
    /// </summary>
    Task<CombineHistoryPreview> PreviewCombineHistoryAsync(
        string sha,
        bool fetch,
        CancellationToken cancellationToken);

    /// <summary>
    /// Combines <paramref name="sha"/> and every snapshot before it into one snapshot and sends the
    /// result to origin. The caller has already shown what goes and the user accepted it.
    /// </summary>
    Task<RemoteOpResult> CombineHistoryAsync(
        string sha,
        IProgress<string>? progress,
        CancellationToken cancellationToken);
}

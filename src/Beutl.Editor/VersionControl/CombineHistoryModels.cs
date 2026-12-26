namespace Beutl.Editor.VersionControl;

/// <summary>
/// What combining the history up to a snapshot would do, computed after fetching every branch and
/// tag of origin and before anything changes.
/// </summary>
/// <param name="BaseCommit">The picked snapshot, which becomes the first snapshot of the history.</param>
/// <param name="BaseDate">The committer date of <paramref name="BaseCommit"/>.</param>
/// <param name="CombinedSnapshotCount">
/// How many snapshots, on every branch and tag, become one: the picked one and every snapshot before
/// it that nothing else keeps.
/// </param>
/// <param name="FreedLfsBytes">
/// The size of the Git LFS files that only the combined snapshots point to, read from their pointer
/// files.
/// </param>
/// <param name="RemovedTags">The tags that point into the combined range, which are removed.</param>
/// <param name="HasChanges">
/// False when the picked snapshot is already the first one and no other branch or tag reaches
/// anything older.
/// </param>
/// <param name="ResumesPendingPush">
/// True when an earlier combine rewrote the local history but has not sent it all to the remote; the
/// combine then finishes that one instead of starting another.
/// </param>
internal sealed record CombineHistoryPreview(
    string BaseCommit,
    DateTimeOffset BaseDate,
    int CombinedSnapshotCount,
    long FreedLfsBytes,
    IReadOnlyList<string> RemovedTags,
    bool HasChanges,
    bool ResumesPendingPush
);

/// <summary>
/// How the checked-out branch takes over a history another copy of the repository combined and sent
/// to origin: its snapshots map onto origin's, and the ones origin does not have yet are recreated on
/// top of origin's tip.
/// </summary>
/// <param name="BranchRef">The checked-out branch.</param>
/// <param name="LocalTip">The branch's tip when the adoption was planned.</param>
/// <param name="RemoteTip">Origin's tip of the branch, a descendant of the combined root.</param>
/// <param name="UnpushedSnapshots">
/// The branch's snapshots origin has no counterpart for, oldest first. They are recreated on top of
/// <paramref name="RemoteTip"/> with the same trees, messages, authors and committers.
/// </param>
/// <param name="ChangesFiles">
/// True when the branch ends on a different tree afterwards, because origin has snapshots this copy
/// has not seen and nothing here is waiting to be sent.
/// </param>
internal sealed record CombinedHistoryAdoption(
    string BranchRef,
    string LocalTip,
    string RemoteTip,
    IReadOnlyList<string> UnpushedSnapshots,
    bool ChangesFiles
);

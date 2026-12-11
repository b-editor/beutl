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
    bool ResumesPendingPush);

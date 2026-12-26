namespace Beutl.Editor.VersionControl;

internal abstract record ProjectRevision
{
    private ProjectRevision() { }

    // The checked-out commit.
    public sealed record Head : ProjectRevision;

    // A commit by its object ID (GitRevisionValidator.ValidateCommitId).
    public sealed record Commit(string Sha) : ProjectRevision;

    // A commit's first parent. A root commit has none: every path reads as missing.
    public sealed record ParentOf(string Sha) : ProjectRevision;
}

internal interface IProjectRevisionReader
{
    // Reads each repository-relative path (forward slashes, as FileChange.Path) at the revision.
    // A path the revision lacks, or one that names a tree, maps to null. An unknown commit throws
    // GitOperationException, and RevisionReadLimitExceededException is thrown instead of partial content.
    Task<IReadOnlyDictionary<string, byte[]?>> ReadFilesAsync(
        ProjectRevision revision,
        IReadOnlyCollection<string> paths,
        CancellationToken cancellationToken
    );

    // Project files that differ between the revision and the working tree, untracked files included.
    // Added, Modified or Deleted; renames are not detected. Non-document rows carry a file type when known.
    Task<IReadOnlyList<FileChange>> GetChangesAgainstWorkingTreeAsync(
        ProjectRevision revision,
        CancellationToken cancellationToken
    );

    // Project files that differ between two revisions; renames are not detected.
    // Non-document rows carry a file type when known.
    // GetChangesBetweenAsync(ParentOf(root), Commit(root)) lists every file of the root commit as Added.
    Task<IReadOnlyList<FileChange>> GetChangesBetweenAsync(
        ProjectRevision from,
        ProjectRevision to,
        CancellationToken cancellationToken
    );

    // The line diff of one repository-relative path from the revision to the working tree, cut like GetDiffAsync's.
    // An untracked file, which git diff leaves out, reads as added in full.
    Task<string> GetDiffAgainstWorkingTreeAsync(
        ProjectRevision revision,
        string path,
        CancellationToken cancellationToken
    );
}

internal sealed class RevisionReadLimitExceededException : InvalidOperationException
{
    public RevisionReadLimitExceededException(long limitBytes)
        : base($"The files read from Git exceed {limitBytes} bytes.")
    {
        LimitBytes = limitBytes;
    }

    public long LimitBytes { get; }
}

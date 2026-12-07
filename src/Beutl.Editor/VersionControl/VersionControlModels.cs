using System.Text.RegularExpressions;

namespace Beutl.Editor.VersionControl;

internal enum GitAvailabilityState
{
    Installed,
    NotInstalled,
    VersionTooOld,
}

internal sealed record GitAvailability(
    GitAvailabilityState State,
    string? GitPath,
    Version? Version,
    bool LfsInstalled)
{
    public static GitAvailability NotInstalled { get; } = new(
        GitAvailabilityState.NotInstalled,
        GitPath: null,
        Version: null,
        LfsInstalled: false);
}

internal sealed record RepositoryInfo
{
    private readonly string _canonicalRepoRoot;
    private readonly string _canonicalProjectRoot;

    public RepositoryInfo(string repoRoot, string projectRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repoRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(projectRoot);

        string normalizedRepoRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(repoRoot));
        string normalizedProjectRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(projectRoot));

        // Containment and identity are decided on canonical paths compared ordinally.
        // ResolveCanonicalPath follows symbolic links and rewrites each existing component to its
        // on-disk casing, so two spellings of one directory converge while two directories that a
        // case-insensitive rule would merge stay apart on a case-sensitive volume. Comparing the
        // given paths under a per-platform rule gets one of those two cases wrong either way.
        string canonicalRepoRoot = Path.TrimEndingDirectorySeparator(
            FilePathComparison.ResolveCanonicalPath(normalizedRepoRoot));
        string canonicalProjectRoot = Path.TrimEndingDirectorySeparator(
            FilePathComparison.ResolveCanonicalPath(normalizedProjectRoot));
        string relativeProject = GetContainedRelativePath(canonicalRepoRoot, canonicalProjectRoot)
                                 ?? throw new ArgumentException(
                                     "The project root must be inside the repository root.",
                                     nameof(projectRoot));
        bool nested = relativeProject != ".";

        RepoRoot = normalizedRepoRoot;
        ProjectRoot = normalizedProjectRoot;
        _canonicalRepoRoot = canonicalRepoRoot;
        _canonicalProjectRoot = canonicalProjectRoot;
        IsNestedInForeignRepo = nested;
        Pathspec = nested ? NormalizePathspec(relativeProject) : ".";
    }

    // Returns null when path is not inside root. Both are fully qualified and trimmed, so an
    // ordinal prefix test is exact; Path.GetRelativePath cannot be used because it applies the
    // per-platform casing rule this type deliberately avoids.
    private static string? GetContainedRelativePath(string root, string path)
    {
        if (string.Equals(root, path, StringComparison.Ordinal))
        {
            return ".";
        }

        string prefix = root.EndsWith(Path.DirectorySeparatorChar)
            ? root
            : root + Path.DirectorySeparatorChar;
        return path.StartsWith(prefix, StringComparison.Ordinal)
            ? path[prefix.Length..]
            : null;
    }

    private static string NormalizePathspec(string path)
        => OperatingSystem.IsWindows() ? path.Replace('\\', '/') : path;

    public string RepoRoot { get; }

    public string ProjectRoot { get; }

    public bool IsNestedInForeignRepo { get; }

    public string Pathspec { get; }

    public bool Equals(RepositoryInfo? other)
    {
        return other is not null
               && string.Equals(_canonicalRepoRoot, other._canonicalRepoRoot, StringComparison.Ordinal)
               && string.Equals(_canonicalProjectRoot, other._canonicalProjectRoot, StringComparison.Ordinal);
    }

    public override int GetHashCode()
    {
        return HashCode.Combine(
            StringComparer.Ordinal.GetHashCode(_canonicalRepoRoot),
            StringComparer.Ordinal.GetHashCode(_canonicalProjectRoot));
    }
}

internal enum SnapshotKind
{
    Manual,
    Save,
    Close,
    Safety,
    Restore,
    Recovery,
    Init,
}

internal sealed record CheckedOutBranchTip(string RefName, string Commit);

internal sealed record PullPreflightResult(
    RemoteOpResult Result,
    bool RequiresTransition,
    // The fetched upstream commit a transition would fast-forward to. Null whenever no transition
    // is required, because then nothing was verified to fast-forward to.
    string? UpstreamCommit);

internal sealed record CommitInfo(
    string Sha,
    string ShortSha,
    string Subject,
    string AuthorName,
    DateTimeOffset AuthorDate,
    SnapshotKind Kind);

internal enum FileChangeStatus
{
    Added,
    Modified,
    Deleted,
    Renamed,
}

internal sealed record FileChange(
    string Path,
    FileChangeStatus Status,
    string? OldPath = null)
{
    // A rename, such as a staged one the status lists as one change, removed one file and added another.
    public static IEnumerable<FileChange> SplitRenames(IEnumerable<FileChange> changes)
    {
        foreach (FileChange change in changes)
        {
            if (change is { Status: FileChangeStatus.Renamed, OldPath: { } oldPath })
            {
                yield return new FileChange(oldPath, FileChangeStatus.Deleted);
                yield return new FileChange(change.Path, FileChangeStatus.Added);
            }
            else
            {
                yield return change;
            }
        }
    }
}

[Flags]
internal enum RepositoryChangeKind
{
    Worktree = 1,
    Metadata = 2,
    All = Worktree | Metadata,
}

internal sealed record WorkspaceStatus(
    string? Branch,
    int Ahead,
    int Behind,
    IReadOnlyList<FileChange> Changes,
    bool HasConflicts,
    bool IsDetachedHead = false)
{
    public bool IsClean => Changes.Count == 0;

    // Unclassified providers retain full refresh behavior. Positive sequences order notifications
    // within a service; direct reads carry the last captured sequence to reject delayed events.
    // Zero denotes an unsequenced provider or a service that has not published a notification yet.
    public RepositoryChangeKind ChangeKind { get; init; } = RepositoryChangeKind.All;
    public long NotificationSequence { get; init; }
    public string? HeadCommit { get; init; }
}

internal abstract record CommitResult
{
    private CommitResult()
    {
    }

    public sealed record NoChanges : CommitResult;

    public sealed record Committed(string Sha) : CommitResult;

    public sealed record SkippedNoIdentity : CommitResult;
}

internal abstract record RemoteOpResult
{
    private RemoteOpResult()
    {
    }

    public sealed record Success(IReadOnlyList<string>? PushUrls = null) : RemoteOpResult;

    public sealed record AuthFailed(string Guidance, string Stderr) : RemoteOpResult;

    public sealed record Diverged(
        string Stderr,
        string? UpstreamRef = null,
        string? UpstreamCommit = null) : RemoteOpResult;

    public sealed record Offline(string Stderr) : RemoteOpResult;

    public sealed record RepositoryDirty : RemoteOpResult;

    public sealed record Failed(string Stderr) : RemoteOpResult;

    // The remote branch was force-updated to a history this checkout is not based on, such as after
    // another computer removed unused LFS files. The reset must stay on the local branch and commit
    // the check observed.
    public sealed record HistoryRewritten(
        string LocalRef,
        string LocalCommit,
        string UpstreamRef,
        string UpstreamCommit,
        string? PreviousUpstreamCommit) : RemoteOpResult;
}

// Succeeded is false when the upstream could not be fetched or read, so a background check can try
// again later without treating a network failure as "no rewrite".
internal sealed record UpstreamRewriteCheck(
    bool Succeeded,
    RemoteOpResult.HistoryRewritten? Rewritten);

// The number of local Git LFS objects a prune deleted, or null when Git LFS pruned successfully but
// its summary was not in the form this client understands.
internal sealed record LfsPruneResult(int? DeletedObjectCount);

// One ref a history rewrite rewrites and its object ID before the rewrite. The object ID can name a
// commit or, for an annotated tag, a tag object.
internal sealed record LfsPurgeRefSnapshot(string RefName, string ObjectName);

// A remote ref to force-update after the rewrite, its rewritten local source, and the object ID the
// remote ref had when the preview was taken, which the push uses as its lease.
internal sealed record LfsPurgePushTarget(
    string SourceRef,
    string DestinationRef,
    string ExpectedObjectName);

// What removing unused LFS paths from history would do, captured before the user is asked.
internal sealed record LfsPurgePreview(
    IReadOnlyList<string> Paths,
    int ObjectCount,
    long ObjectSizeBytes,
    IReadOnlyList<LfsPurgeRefSnapshot> Refs,
    IReadOnlyList<LfsPurgePushTarget> PushTargets,
    string PushUrl = "",
    IReadOnlyList<LfsPurgeRefSnapshot>? TipRefs = null);

// The outcome of a remote purge. LocalCleanupFailed is true when the remote refs were rewritten but
// the local backups or LFS objects could not be cleaned up afterwards.
internal sealed record LfsPurgeResult(
    int RemovedPathCount,
    int RewrittenRefCount,
    int PushedRefCount,
    int? PrunedObjectCount,
    bool LocalCleanupFailed);

// IsRemote marks a branch that so far exists only on origin; switching to it creates the local branch.
internal sealed record BranchInfo(string Name, bool IsCurrent, bool IsRemote = false);

internal sealed record RemoteInfo(string Name, string Url);

internal sealed record GitIdentity(string Name, string Email);

internal abstract record VersionControlPolicyNotice
{
    private VersionControlPolicyNotice()
    {
    }

    internal sealed record LfsRemoteQuota : VersionControlPolicyNotice;

    internal sealed record LfsInstallFailed : VersionControlPolicyNotice;

    internal sealed record LargeMediaWithoutLfs(
        string Path,
        long SizeBytes) : VersionControlPolicyNotice;

    internal sealed record MissingIdentity : VersionControlPolicyNotice;

    internal sealed record IgnoredProjectFiles(IReadOnlyList<string> Paths) : VersionControlPolicyNotice;
}

/// <summary>A specific stale-lock recovery offer whose identity is its object reference.</summary>
internal sealed class RepositoryLockInfo
{
    public RepositoryLockInfo(string lockPath, DateTimeOffset lastWriteTimeUtc)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(lockPath);
        LockPath = lockPath;
        LastWriteTimeUtc = lastWriteTimeUtc;
    }

    public string LockPath { get; }

    public DateTimeOffset LastWriteTimeUtc { get; }
}

internal sealed record InitOptions(
    RepositoryInfo TargetRepository,
    bool UseLfsWhenAvailable = true)
{
    public GitIdentity? Identity { get; init; }
}

internal static partial class GitDiagnosticSanitizer
{
    internal static string RedactCredentials(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return value;
        }

        string redacted = CredentialUrlRegex().Replace(value, "${scheme}***@");
        return UrlQueryOrFragmentRegex().Replace(
            redacted,
            "${url}${separator}***");
    }

    [GeneratedRegex(
        @"(?<scheme>[a-z][a-z0-9+.-]*://)[^/\s@]+@",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CredentialUrlRegex();

    [GeneratedRegex(
        @"(?<url>[a-z][a-z0-9+.-]*://[^\s?#'\""<>]*)(?<separator>[?#])[^\s'\""<>]*",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UrlQueryOrFragmentRegex();
}

internal sealed class GitOperationException : Exception
{
    public GitOperationException(int exitCode, string stderr)
        : base(CreateMessage(exitCode, GitDiagnosticSanitizer.RedactCredentials(stderr)))
    {
        ExitCode = exitCode;
        Stderr = GitDiagnosticSanitizer.RedactCredentials(stderr);
    }

    public int ExitCode { get; }

    public string Stderr { get; }

    public bool IsRepositoryLockFailure
        => Stderr.Contains("another git process seems to be running", StringComparison.OrdinalIgnoreCase)
           || Stderr.Contains("index.lock", StringComparison.OrdinalIgnoreCase)
           || Stderr.Contains("HEAD.lock", StringComparison.OrdinalIgnoreCase)
           || Stderr.Contains("config.lock", StringComparison.OrdinalIgnoreCase)
           || Stderr.Contains("could not lock config file", StringComparison.OrdinalIgnoreCase);

    private static string CreateMessage(int exitCode, string stderr)
    {
        return string.IsNullOrEmpty(stderr)
            ? $"Git exited with code {exitCode}."
            : $"Git exited with code {exitCode}: {stderr}";
    }

}

internal sealed class GitIdentityRequiredException : InvalidOperationException
{
    public GitIdentityRequiredException()
        : base("A Git user name and email address are required to create this commit.")
    {
    }
}

internal sealed class GitInteractiveSigningException : InvalidOperationException
{
    public GitInteractiveSigningException()
        : base("The repository requires Git commit signing. Create the signed commit in the Beutl editor.")
    {
    }
}

internal sealed class EnclosingRepositoryConsentRequiredException : InvalidOperationException
{
    public EnclosingRepositoryConsentRequiredException(RepositoryInfo repository)
        : base(
            $"The project is inside the Git repository at '{repository.RepoRoot}'. "
            + "Explicit consent is required before Beutl can use that repository.")
    {
    }
}

internal sealed class VersionControlConflictedException : InvalidOperationException
{
    public VersionControlConflictedException(string guidance)
        : base(guidance)
    {
        Guidance = guidance;
    }

    public string Guidance { get; }
}

internal sealed class DetachedHeadNotSupportedException : InvalidOperationException
{
    public DetachedHeadNotSupportedException()
        : base("This operation requires a checked-out local branch; detached HEAD is not supported.")
    {
    }
}

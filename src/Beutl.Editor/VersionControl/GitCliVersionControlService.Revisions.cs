using System.Globalization;
using System.Text;

namespace Beutl.Editor.VersionControl;

internal sealed partial class GitCliVersionControlService
{
    // Bounds the memory one read can take; project documents stay far below it.
    internal int RevisionReadLimitBytes { get; set; } = 64 * 1024 * 1024;

    public Task<IReadOnlyDictionary<string, byte[]?>> ReadFilesAsync(
        ProjectRevision revision,
        IReadOnlyCollection<string> paths,
        CancellationToken cancellationToken
    )
    {
        ThrowIfDisposed();
        _ = ToGitRevision(revision, nameof(revision));
        string[] uniquePaths = ValidateRevisionPaths(paths);
        if (uniquePaths.Length == 0)
        {
            return Task.FromResult<IReadOnlyDictionary<string, byte[]?>>(
                new Dictionary<string, byte[]?>(StringComparer.Ordinal)
            );
        }

        return RunSerializedAsync(
            () => ReadFilesCoreAsync(revision, uniquePaths, cancellationToken),
            cancellationToken
        );
    }

    public Task<IReadOnlyList<FileChange>> GetChangesAgainstWorkingTreeAsync(
        ProjectRevision revision,
        CancellationToken cancellationToken
    )
    {
        ThrowIfDisposed();
        _ = ToGitRevision(revision, nameof(revision));
        return RunSerializedAsync(
            () => GetChangesAgainstWorkingTreeCoreAsync(revision, cancellationToken),
            cancellationToken
        );
    }

    public Task<IReadOnlyList<FileChange>> GetChangesBetweenAsync(
        ProjectRevision from,
        ProjectRevision to,
        CancellationToken cancellationToken
    )
    {
        ThrowIfDisposed();
        _ = ToGitRevision(from, nameof(from));
        _ = ToGitRevision(to, nameof(to));
        return RunSerializedAsync(() => GetChangesBetweenCoreAsync(from, to, cancellationToken), cancellationToken);
    }

    public Task<string> GetDiffAgainstWorkingTreeAsync(
        ProjectRevision revision,
        string path,
        CancellationToken cancellationToken
    )
    {
        ThrowIfDisposed();
        _ = ToGitRevision(revision, nameof(revision));
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return RunSerializedAsync(
            () => GetDiffAgainstWorkingTreeCoreAsync(revision, path, cancellationToken),
            cancellationToken
        );
    }

    private static string ToGitRevision(ProjectRevision revision, string paramName)
    {
        ArgumentNullException.ThrowIfNull(revision, paramName);
        switch (revision)
        {
            case ProjectRevision.Head:
                return "HEAD";
            case ProjectRevision.Commit commit:
                GitRevisionValidator.ValidateCommitId(commit.Sha, paramName);
                return commit.Sha;
            case ProjectRevision.ParentOf parentOf:
                GitRevisionValidator.ValidateCommitId(parentOf.Sha, paramName);
                return parentOf.Sha + "^1";
            default:
                throw new ArgumentOutOfRangeException(paramName);
        }
    }

    private static string[] ValidateRevisionPaths(IReadOnlyCollection<string> paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        var seen = new HashSet<string>(paths.Count, StringComparer.Ordinal);
        var uniquePaths = new List<string>(paths.Count);
        foreach (string path in paths)
        {
            ArgumentException.ThrowIfNullOrEmpty(path, nameof(paths));
            // cat-file reads one object name per line, as a C string. A line break or a NUL would make
            // it read a different path than the one the result is keyed by.
            if (path.AsSpan().IndexOfAny('\n', '\r', '\0') >= 0)
            {
                throw new ArgumentException("A path must not contain a line break or a NUL character.", nameof(paths));
            }

            if (seen.Add(path))
            {
                uniquePaths.Add(path);
            }
        }

        return [.. uniquePaths];
    }

    private async Task<IReadOnlyDictionary<string, byte[]?>> ReadFilesCoreAsync(
        ProjectRevision revision,
        IReadOnlyList<string> paths,
        CancellationToken cancellationToken
    )
    {
        RepositoryInfo repository = GetRepository();
        IGitCliRunner runner = await GetInstalledRunnerCoreAsync(cancellationToken).ConfigureAwait(false);
        // Resolved once, so every path comes from one commit even if HEAD moves during the read, and an
        // unknown commit fails instead of reading as a commit that lacks every path.
        string? commitId = await ResolveCommitIdCoreAsync(repository, runner, revision, cancellationToken)
            .ConfigureAwait(false);
        if (commitId is null)
        {
            var missing = new Dictionary<string, byte[]?>(paths.Count, StringComparer.Ordinal);
            foreach (string path in paths)
            {
                missing.Add(path, null);
            }

            return missing;
        }

        int limit = RevisionReadLimitBytes;
        var input = new StringBuilder();
        foreach (string path in paths)
        {
            input.Append(commitId).Append(':').Append(path).Append('\n');
        }

        GitCommandResult result = await runner
            .RunAsync(
                repository,
                ["cat-file", "--batch"],
                GitCommandOptions.Local with
                {
                    StandardInput = input.ToString(),
                    CaptureStdoutBytes = true,
                    MaxStdoutBytes = limit,
                },
                cancellationToken
            )
            .ConfigureAwait(false);
        if (result.StdoutTruncated)
        {
            throw new RevisionReadLimitExceededException(limit);
        }

        return ParseBatchOutput(paths, result.StdoutBytes!);
    }

    // Each reply is "<oid> <type> <size>\n<content>\n", or "<name> missing\n" when the revision lacks
    // the path. A missing reply echoes the path, which can contain spaces, so it is recognized by its
    // suffix before a header is split.
    private static Dictionary<string, byte[]?> ParseBatchOutput(IReadOnlyList<string> paths, byte[] output)
    {
        var files = new Dictionary<string, byte[]?>(paths.Count, StringComparer.Ordinal);
        int position = 0;
        foreach (string path in paths)
        {
            int headerLength = output.AsSpan(position).IndexOf((byte)'\n');
            if (headerLength < 0)
            {
                throw CreateUnexpectedBatchOutputException();
            }

            ReadOnlySpan<byte> header = output.AsSpan(position, headerLength);
            position += headerLength + 1;
            if (header.EndsWith(" missing"u8) || header.EndsWith(" ambiguous"u8))
            {
                files.Add(path, null);
                continue;
            }

            if (
                !TryParseBatchHeader(header, out bool isBlob, out long size)
                || size > output.Length - position - 1
                || output[position + (int)size] != (byte)'\n'
            )
            {
                throw CreateUnexpectedBatchOutputException();
            }

            files.Add(path, isBlob ? output.AsSpan(position, (int)size).ToArray() : null);
            position += (int)size + 1;
        }

        // Leftover bytes mean the replies no longer line up with the paths they answer.
        if (position != output.Length)
        {
            throw CreateUnexpectedBatchOutputException();
        }

        return files;
    }

    private static bool TryParseBatchHeader(ReadOnlySpan<byte> header, out bool isBlob, out long size)
    {
        isBlob = false;
        size = 0;
        int typeStart = header.IndexOf((byte)' ') + 1;
        int sizeStart = header.LastIndexOf((byte)' ') + 1;
        if (
            typeStart <= 1
            || sizeStart <= typeStart
            || !long.TryParse(header[sizeStart..], NumberStyles.None, CultureInfo.InvariantCulture, out size)
        )
        {
            return false;
        }

        ReadOnlySpan<byte> type = header[typeStart..(sizeStart - 1)];
        isBlob = type.SequenceEqual("blob"u8);
        return isBlob || type.SequenceEqual("tree"u8) || type.SequenceEqual("commit"u8) || type.SequenceEqual("tag"u8);
    }

    private static GitOperationException CreateUnexpectedBatchOutputException() =>
        new(-1, "Unexpected cat-file output.");

    private async Task<IReadOnlyList<FileChange>> GetChangesAgainstWorkingTreeCoreAsync(
        ProjectRevision revision,
        CancellationToken cancellationToken
    )
    {
        RepositoryInfo repository = GetRepository();
        IGitCliRunner runner = await GetInstalledRunnerCoreAsync(cancellationToken).ConfigureAwait(false);
        string treeish = await ResolveDiffTreeishCoreAsync(repository, runner, revision, cancellationToken)
            .ConfigureAwait(false);
        // Comparing with the working tree hashes each file whose stat data changed through its clean
        // filter, Git LFS included, so like status its time grows with the media.
        GitCommandResult diff = await runner
            .RunAsync(
                repository,
                [
                    "diff",
                    "--raw",
                    "--numstat",
                    "--abbrev=64",
                    "--no-ext-diff",
                    "--no-textconv",
                    "--no-renames",
                    "-z",
                    treeish,
                    "--",
                    repository.Pathspec,
                ],
                new GitCommandOptions(GitCommandExecutionKind.LocalUnbounded),
                cancellationToken
            )
            .ConfigureAwait(false);
        GitCommandResult untracked = await runner
            .RunAsync(
                repository,
                ["ls-files", "--others", "--exclude-standard", "-z", "--", repository.Pathspec],
                GitCommandOptions.Local,
                cancellationToken
            )
            .ConfigureAwait(false);

        List<RevisionFileChange> changes = ParseRevisionChanges(diff.Stdout);
        var indexes = new Dictionary<string, int>(changes.Count, StringComparer.Ordinal);
        for (int index = 0; index < changes.Count; index++)
        {
            indexes.TryAdd(changes[index].Change.Path, index);
        }

        foreach (string path in GitCliRunner.SplitNullSeparated(untracked.Stdout))
        {
            if (!indexes.TryGetValue(path, out int index))
            {
                indexes.Add(path, changes.Count);
                changes.Add(new RevisionFileChange(new FileChange(path, FileChangeStatus.Added), IsUntracked: true));
            }
            else if (changes[index].Change.Status == FileChangeStatus.Deleted)
            {
                // A file removed from the index but kept on disk (git rm --cached) is deleted for the
                // diff, which compares through the index, yet untracked here: it exists on both sides.
                RevisionFileChange previous = changes[index];
                changes[index] = previous with
                {
                    Change = previous.Change with { Status = FileChangeStatus.Modified },
                    IsUntracked = true,
                };
            }
        }

        return await ClassifyRevisionChangesAsync(
                repository,
                runner,
                changes,
                includesWorkingTree: true,
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<FileChange>> GetChangesBetweenCoreAsync(
        ProjectRevision from,
        ProjectRevision to,
        CancellationToken cancellationToken
    )
    {
        RepositoryInfo repository = GetRepository();
        IGitCliRunner runner = await GetInstalledRunnerCoreAsync(cancellationToken).ConfigureAwait(false);
        string fromTreeish = await ResolveDiffTreeishCoreAsync(repository, runner, from, cancellationToken)
            .ConfigureAwait(false);
        string toTreeish = await ResolveDiffTreeishCoreAsync(repository, runner, to, cancellationToken)
            .ConfigureAwait(false);
        GitCommandResult diff = await runner
            .RunAsync(
                repository,
                [
                    "diff",
                    "--raw",
                    "--numstat",
                    "--abbrev=64",
                    "--no-ext-diff",
                    "--no-textconv",
                    "--no-renames",
                    "-z",
                    fromTreeish,
                    toTreeish,
                    "--",
                    repository.Pathspec,
                ],
                GitCommandOptions.Local,
                cancellationToken
            )
            .ConfigureAwait(false);
        return await ClassifyRevisionChangesAsync(
                repository,
                runner,
                ParseRevisionChanges(diff.Stdout),
                includesWorkingTree: false,
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    private async Task<string> GetDiffAgainstWorkingTreeCoreAsync(
        ProjectRevision revision,
        string path,
        CancellationToken cancellationToken
    )
    {
        RepositoryInfo repository = GetRepository();
        string pathspec = ValidateDiffPath(repository, path);
        IGitCliRunner runner = await GetInstalledRunnerCoreAsync(cancellationToken).ConfigureAwait(false);
        string treeish = await ResolveDiffTreeishCoreAsync(repository, runner, revision, cancellationToken)
            .ConfigureAwait(false);
        // As for the list of changes, comparing with the working tree can refresh the index, so a canceled diff is
        // stopped gracefully.
        GitCommandResult diff = await runner
            .RunAsync(
                repository,
                ["diff", "--no-color", "--no-ext-diff", "--unified=3", treeish, "--", pathspec],
                new GitCommandOptions(GitCommandExecutionKind.LocalUnbounded, MaxStdoutBytes: MaxDiffBytes),
                cancellationToken
            )
            .ConfigureAwait(false);
        if (diff.StdoutTruncated)
        {
            return string.Concat(diff.Stdout, DiffTruncationMarker);
        }

        if (diff.Stdout.Length > 0)
        {
            return diff.Stdout;
        }

        GitCommandResult untracked = await runner
            .RunAsync(
                repository,
                ["ls-files", "--others", "--exclude-standard", "-z", "--", pathspec],
                GitCommandOptions.Local,
                cancellationToken
            )
            .ConfigureAwait(false);
        return GitCliRunner.SplitNullSeparated(untracked.Stdout).Contains(pathspec, StringComparer.Ordinal)
            ? await ReadUntrackedFileDiffAsync(repository, pathspec, cancellationToken).ConfigureAwait(false)
            : string.Empty;
    }

    // Written as git diff writes an added file. git diff --no-index would write it too, but it exits with 1 whenever
    // the sides differ, which the runner reports as a failure.
    private static async Task<string> ReadUntrackedFileDiffAsync(
        RepositoryInfo repository,
        string path,
        CancellationToken cancellationToken
    )
    {
        byte[] buffer;
        int count;
        bool truncated;
        try
        {
            string fullPath = Path.Combine(repository.RepoRoot, path);
            if ((File.GetAttributes(fullPath) & FileAttributes.ReparsePoint) != 0)
            {
                return string.Empty;
            }

            await using var stream = new FileStream(
                fullPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete
            );
            buffer = new byte[(int)Math.Min(stream.Length, MaxDiffBytes)];
            count = await stream
                .ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, cancellationToken)
                .ConfigureAwait(false);
            truncated = stream.Length > count;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return string.Empty;
        }

        var diff = new StringBuilder();
        diff.Append("diff --git a/").Append(path).Append(" b/").Append(path).Append('\n');
        diff.Append("new file mode 100644\n");
        if (buffer.AsSpan(0, Math.Min(count, BinaryProbeBytes)).Contains((byte)0))
        {
            return diff.Append("Binary files /dev/null and b/").Append(path).Append(" differ\n").ToString();
        }

        string text = Encoding.UTF8.GetString(buffer, 0, count);
        if (text.Length == 0)
        {
            return diff.ToString();
        }

        string[] lines = text.Split('\n');
        int lineCount = text.EndsWith('\n') ? lines.Length - 1 : lines.Length;
        diff.Append("--- /dev/null\n+++ b/").Append(path).Append('\n');
        diff.Append("@@ -0,0 +1");
        if (lineCount != 1)
        {
            diff.Append(',').Append(lineCount.ToString(CultureInfo.InvariantCulture));
        }

        diff.Append(" @@\n");
        for (int i = 0; i < lineCount; i++)
        {
            diff.Append('+').Append(lines[i]).Append('\n');
        }

        if (truncated)
        {
            diff.Append(DiffTruncationMarker);
        }
        else if (!text.EndsWith('\n'))
        {
            diff.Append("\\ No newline at end of file\n");
        }

        return diff.ToString();
    }

    // A root commit has no first parent to diff against. The empty tree stands in for it, so each file
    // of the commit reads as added.
    private static async Task<string> ResolveDiffTreeishCoreAsync(
        RepositoryInfo repository,
        IGitCliRunner runner,
        ProjectRevision revision,
        CancellationToken cancellationToken
    )
    {
        if (revision is not ProjectRevision.ParentOf)
        {
            return ToGitRevision(revision, nameof(revision));
        }

        if (
            await ResolveCommitIdCoreAsync(repository, runner, revision, cancellationToken).ConfigureAwait(false) is
            { } parent
        )
        {
            return parent;
        }

        // Hashed rather than hard-coded: a SHA-256 repository has a different empty tree.
        GitCommandResult emptyTree = await runner
            .RunAsync(
                repository,
                ["hash-object", "-t", "tree", "--stdin"],
                GitCommandOptions.Local with
                {
                    StandardInput = string.Empty,
                },
                cancellationToken
            )
            .ConfigureAwait(false);
        return emptyTree.Stdout.Trim();
    }

    // The commit ID a revision names, or null for a root commit's parent. An unknown commit fails rather
    // than passing for a root commit, whose files would all read as added.
    private static async Task<string?> ResolveCommitIdCoreAsync(
        RepositoryInfo repository,
        IGitCliRunner runner,
        ProjectRevision revision,
        CancellationToken cancellationToken
    )
    {
        string gitRevision = ToGitRevision(revision, nameof(revision));
        if (revision is ProjectRevision.ParentOf parentOf)
        {
            try
            {
                GitCommandResult parent = await runner
                    .RunAsync(
                        repository,
                        ["rev-parse", "--verify", "--quiet", $"{gitRevision}^{{commit}}"],
                        GitCommandOptions.Local,
                        cancellationToken
                    )
                    .ConfigureAwait(false);
                return parent.Stdout.Trim();
            }
            catch (GitOperationException ex) when (ex.ExitCode == 1) { }

            await runner
                .RunAsync(
                    repository,
                    ["rev-parse", "--verify", $"{parentOf.Sha}^{{commit}}"],
                    GitCommandOptions.Local,
                    cancellationToken
                )
                .ConfigureAwait(false);
            return null;
        }

        GitCommandResult commit = await runner
            .RunAsync(
                repository,
                ["rev-parse", "--verify", $"{gitRevision}^{{commit}}"],
                GitCommandOptions.Local,
                cancellationToken
            )
            .ConfigureAwait(false);
        return commit.Stdout.Trim();
    }
}

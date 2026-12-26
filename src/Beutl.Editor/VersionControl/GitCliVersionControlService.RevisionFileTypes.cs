using System.Globalization;
using Beutl.Editor.VersionControl.Changes;

namespace Beutl.Editor.VersionControl;

internal sealed partial class GitCliVersionControlService
{
    // Git's default binary test looks for a NUL in the first 8,000 bytes.
    private const int BinaryProbeBytes = 8000;
    private const int PointerProbeBatchSize = 128;

    private sealed record RevisionFileChange(
        FileChange Change,
        string? OldBlob = null,
        string? NewBlob = null,
        bool IsUntracked = false
    );

    // With --no-renames, Git gives raw status/path pairs followed by "added<TAB>deleted<TAB>path" records.
    // In -z mode, splitting only the first two tabs preserves even tabs and line breaks in the path.
    private static List<RevisionFileChange> ParseRevisionChanges(string output)
    {
        IReadOnlyList<string> fields = GitCliRunner.SplitNullSeparated(output);
        var changes = new List<RevisionFileChange>();
        var indexes = new Dictionary<string, int>(StringComparer.Ordinal);
        int i = 0;
        for (; i < fields.Count && fields[i].StartsWith(':'); i += 2)
        {
            string[] header = fields[i].Split(' ');
            if (header.Length != 5 || header[4].Length != 1 || i + 1 >= fields.Count)
            {
                throw new GitOperationException(-1, "Unexpected git diff --raw output.");
            }

            string path = fields[i + 1];
            indexes.Add(path, changes.Count);
            changes.Add(
                new RevisionFileChange(
                    new FileChange(path, MapNameStatus(header[4][0])),
                    GetBlobId(header[0].AsSpan(1), header[2]),
                    GetBlobId(header[1], header[3])
                )
            );
        }

        for (; i < fields.Count; i++)
        {
            string record = fields[i];
            int first = record.IndexOf('\t');
            int second = first < 0 ? -1 : record.IndexOf('\t', first + 1);
            if (second < 0 || !indexes.TryGetValue(record[(second + 1)..], out int index))
            {
                throw new GitOperationException(-1, "Unexpected git diff --numstat output.");
            }

            RevisionFileChange change = changes[index];
            if (!ProjectChangeDetector.IsDocument(change.Change.Path))
            {
                bool isBinary = record.AsSpan(0, second).SequenceEqual("-\t-");
                changes[index] = change with { Change = change.Change with { IsText = !isBinary } };
            }
        }

        return changes;
    }

    private static string? GetBlobId(ReadOnlySpan<char> mode, string id) =>
        mode.StartsWith("100", StringComparison.Ordinal) && id.AsSpan().IndexOfAnyExcept('0') >= 0 ? id : null;

    private static async Task<IReadOnlyList<FileChange>> ClassifyRevisionChangesAsync(
        RepositoryInfo repository,
        IGitCliRunner runner,
        List<RevisionFileChange> changes,
        bool includesWorkingTree,
        CancellationToken cancellationToken
    )
    {
        RevisionFileChange[] candidates =
        [
            .. changes.Where(change =>
                !ProjectChangeDetector.IsDocument(change.Change.Path) && change.Change.IsText != false
            ),
        ];
        if (candidates.Length == 0)
        {
            return changes.Select(change => change.Change).ToArray();
        }

        HashSet<string> lfsPaths = await GetEffectiveLfsPathsAsync(
                repository,
                runner,
                [.. candidates.Select(change => change.Change.Path)],
                cancellationToken
            )
            .ConfigureAwait(false);
        // Attributes in old commits can differ from the checked-out ones. Inspect only pointer-sized committed blobs,
        // never the media, and don't depend on newer git check-attr --source or on having Git LFS installed.
        HashSet<string> pointers = await FindRevisionLfsPointersAsync(
                repository,
                runner,
                candidates.Where(change => !lfsPaths.Contains(change.Change.Path)),
                cancellationToken
            )
            .ConfigureAwait(false);

        var result = new List<FileChange>(changes.Count);
        foreach (RevisionFileChange entry in changes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            FileChange change = entry.Change;
            if (!ProjectChangeDetector.IsDocument(change.Path) && change.IsText != false)
            {
                if (
                    lfsPaths.Contains(change.Path)
                    || entry.OldBlob is { } oldBlob && pointers.Contains(oldBlob)
                    || entry.NewBlob is { } newBlob && pointers.Contains(newBlob)
                )
                {
                    change = change with { IsText = false };
                }
                else if (includesWorkingTree && change.Status != FileChangeStatus.Deleted && entry.NewBlob is null)
                {
                    // Git has no new object ID for an unstaged file. Check for a pointer on disk without
                    // overriding the numstat verdict, except for untracked files which have no verdict yet.
                    bool? isText = await ProbeWorkingFileAsync(
                            repository,
                            change.Path,
                            classifyText: entry.IsUntracked,
                            cancellationToken
                        )
                        .ConfigureAwait(false);
                    change = change with { IsText = isText ?? change.IsText };
                }
            }

            result.Add(change);
        }

        return result;
    }

    private static async Task<HashSet<string>> FindRevisionLfsPointersAsync(
        RepositoryInfo repository,
        IGitCliRunner runner,
        IEnumerable<RevisionFileChange> candidates,
        CancellationToken cancellationToken
    )
    {
        var pointers = new HashSet<string>(StringComparer.Ordinal);
        IEnumerable<string> ids = candidates
            .SelectMany(change => new[] { change.OldBlob, change.NewBlob })
            .OfType<string>()
            .Distinct(StringComparer.Ordinal);
        foreach (string[] idsBatch in ids.Chunk(PointerProbeBatchSize))
        {
            GitCommandResult sizes = await runner
                .RunAsync(
                    repository,
                    ["cat-file", "--batch-check"],
                    GitCommandOptions.Local with
                    {
                        StandardInput = ToBatchInput(idsBatch),
                    },
                    cancellationToken
                )
                .ConfigureAwait(false);

            string[] small = sizes
                .Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(line => line.Split(' ', 3))
                .Where(fields =>
                    fields.Length == 3
                    && fields[1] == "blob"
                    && idsBatch.Contains(fields[0], StringComparer.Ordinal)
                    && int.TryParse(fields[2], NumberStyles.None, CultureInfo.InvariantCulture, out int size)
                    && size is > 0 and <= GitLfsFormat.MaxPointerBytes
                )
                .Select(fields => fields[0])
                .ToArray();
            if (small.Length == 0)
            {
                continue;
            }

            GitCommandResult blobs = await runner
                .RunAsync(
                    repository,
                    ["cat-file", "--batch"],
                    GitCommandOptions.Local with
                    {
                        StandardInput = ToBatchInput(small),
                        CaptureStdoutBytes = true,
                        MaxStdoutBytes = small.Length * (GitLfsFormat.MaxPointerBytes + 128),
                    },
                    cancellationToken
                )
                .ConfigureAwait(false);
            foreach ((string id, byte[]? blob) in ParseBatchOutput(small, blobs.StdoutBytes!))
            {
                if (blob is not null && GitLfsFormat.IsLfsPointer(blob))
                {
                    pointers.Add(id);
                }
            }
        }

        return pointers;
    }

    private static string ToBatchInput(string[] ids) => string.Join('\n', ids) + '\n';

    // Untracked files need a text probe; unstaged tracked files only need a pointer check.
    private static async Task<bool?> ProbeWorkingFileAsync(
        RepositoryInfo repository,
        string path,
        bool classifyText,
        CancellationToken cancellationToken
    )
    {
        try
        {
            var file = new FileInfo(Path.Combine(repository.RepoRoot, path));
            if ((file.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                return classifyText ? false : null;
            }

            if (!classifyText && file.Length > GitLfsFormat.MaxPointerBytes)
            {
                return null;
            }

            await using var stream = new FileStream(
                file.FullName,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete
            );
            // Read one extra byte when only checking for a pointer, in case the file grew after the stat.
            var sample = new byte[classifyText ? BinaryProbeBytes : GitLfsFormat.MaxPointerBytes + 1];
            int count = await stream
                .ReadAtLeastAsync(sample, sample.Length, false, cancellationToken)
                .ConfigureAwait(false);
            if (count <= GitLfsFormat.MaxPointerBytes && GitLfsFormat.IsLfsPointer(sample[..count]))
            {
                return false;
            }

            return classifyText ? !sample.AsSpan(0, count).Contains((byte)0) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}

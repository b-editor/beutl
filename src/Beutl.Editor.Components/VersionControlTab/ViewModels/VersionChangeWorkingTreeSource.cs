using Beutl.Editor.VersionControl;
using Beutl.Editor.VersionControl.Changes;
using Beutl.Logging;
using Microsoft.Extensions.Logging;

namespace Beutl.Editor.Components.VersionControlTab.ViewModels;

// What a change list shows. Revision is the side the changes were compared from, which a file's line diff reads too.
internal sealed record VersionChangeListContent(
    ProjectChangeSet Changes,
    ProjectRevision Revision,
    int OmittedFileCount = 0,
    bool IsFileListOnly = false
);

// Reads the changes from a commit to the working tree (from HEAD for the changes since the last version): the files Git
// lists against the working tree, each scene and element file from the commit and from disk, classified off the UI
// thread. A file is read again only when its commit or the file on disk changed, and a result whose files are all
// unchanged is reused as it is.
internal sealed class VersionChangeWorkingTreeSource
{
    internal const int MaxDocumentFiles = 500;

    private readonly ILogger _logger = Log.CreateLogger<VersionChangeWorkingTreeSource>();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ProjectChangeDetector _detector = new();
    private readonly Dictionary<string, byte[]?> _oldFiles = new(StringComparer.Ordinal);
    private readonly Dictionary<string, WorkingTreeFile> _newFiles = new(StringComparer.Ordinal);
    private string? _oldFilesCommit;
    private Detection? _lastDetection;

    // Test seam: reads a file of the working tree.
    internal Func<string, byte[]> ReadFile { get; set; } = ReadSharedFile;

    // commit is null for HEAD. fallbackChanges are listed, as files alone, when Git cannot list the changes.
    public async Task<VersionChangeListContent> ComputeAsync(
        IProjectRevisionReader reader,
        string repositoryRoot,
        string? commit,
        ProjectChangeContext context,
        IReadOnlyList<FileChange> fallbackChanges,
        CancellationToken cancellationToken
    )
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await ComputeCoreAsync(reader, repositoryRoot, commit, context, fallbackChanges, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    // Without the contents of the files, the files alone are listed: scene and element files as text, which the
    // repository stores them as, and the others as the detector lists them.
    internal static VersionChangeListContent ListFilesOnly(IReadOnlyList<FileChange> changes, ProjectRevision revision)
    {
        ProjectChangeSet files = WithOtherFiles(new ProjectChangeSet([], []), FileChange.SplitRenames(changes));
        return new VersionChangeListContent(files, revision, IsFileListOnly: true);
    }

    private async Task<VersionChangeListContent> ComputeCoreAsync(
        IProjectRevisionReader reader,
        string repositoryRoot,
        string? commit,
        ProjectChangeContext context,
        IReadOnlyList<FileChange> fallbackChanges,
        CancellationToken cancellationToken
    )
    {
        // HEAD can move between two reads, as when a save records a version, so both read the commit the caller named.
        ProjectRevision revision = commit is null ? new ProjectRevision.Head() : new ProjectRevision.Commit(commit);
        IReadOnlyList<FileChange> changes;
        try
        {
            changes = await reader.GetChangesAgainstWorkingTreeAsync(revision, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Failed to list the files changed since a version.");
            return ListFilesOnly(fallbackChanges, revision);
        }

        var documents = new List<FileChange>();
        var others = new List<FileChange>();
        int omitted = SplitDocuments(changes, documents, others);

        try
        {
            await ReadOldFilesAsync(reader, revision, commit, documents, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Failed to read the changed files at a version.");
            return ListFilesOnly(changes, revision);
        }

        var oldSide = new Dictionary<string, byte[]?>(StringComparer.Ordinal);
        var newSide = new Dictionary<string, byte[]?>(StringComparer.Ordinal);
        foreach (FileChange document in documents)
        {
            cancellationToken.ThrowIfCancellationRequested();
            byte[]? newBytes = null;
            if (
                document.Status != FileChangeStatus.Deleted
                && !TryReadNewFile(repositoryRoot, document.Path, out newBytes)
            )
            {
                continue;
            }

            oldSide[document.Path] =
                document.Status == FileChangeStatus.Added ? null : _oldFiles.GetValueOrDefault(document.Path);
            newSide[document.Path] = newBytes;
        }

        ForgetNewFilesOutside(documents);
        if (_lastDetection is { } last && last.Matches(context, oldSide, newSide, others))
        {
            return new VersionChangeListContent(last.Changes, revision, omitted);
        }

        ProjectChangeSet detected = await Task.Run(
                () =>
                    _detector.Detect(
                        new ProjectFileSnapshot(oldSide),
                        new ProjectFileSnapshot(newSide),
                        context,
                        cancellationToken
                    ),
                cancellationToken
            )
            .ConfigureAwait(false);
        detected = WithOtherFiles(detected, others);
        _lastDetection = new Detection(context, oldSide, newSide, others, detected);
        return new VersionChangeListContent(detected, revision, omitted);
    }

    // A file of a commit never changes, so what was read from it is kept while the same commit is compared.
    private async Task ReadOldFilesAsync(
        IProjectRevisionReader reader,
        ProjectRevision revision,
        string? commit,
        List<FileChange> documents,
        CancellationToken cancellationToken
    )
    {
        if (commit is null || !string.Equals(_oldFilesCommit, commit, StringComparison.Ordinal))
        {
            _oldFiles.Clear();
            _oldFilesCommit = commit;
        }

        var wanted = new HashSet<string>(StringComparer.Ordinal);
        foreach (FileChange document in documents)
        {
            if (document.Status != FileChangeStatus.Added)
            {
                wanted.Add(document.Path);
            }
        }

        foreach (string path in _oldFiles.Keys.Where(path => !wanted.Contains(path)).ToArray())
        {
            _oldFiles.Remove(path);
        }

        string[] missing = wanted.Where(path => !_oldFiles.ContainsKey(path)).ToArray();
        if (missing.Length == 0)
        {
            return;
        }

        IReadOnlyDictionary<string, byte[]?> read = await reader
            .ReadFilesAsync(revision, missing, cancellationToken)
            .ConfigureAwait(false);
        foreach (string path in missing)
        {
            _oldFiles[path] = read.GetValueOrDefault(path);
        }
    }

    // A file that cannot be read now, as while another program has it open, keeps what was read from it before until
    // the next notification reads it again. A file never read before is left out until then.
    private bool TryReadNewFile(string repositoryRoot, string path, out byte[]? bytes)
    {
        try
        {
            var info = new FileInfo(Path.Combine(repositoryRoot, path));
            if (!info.Exists)
            {
                _newFiles.Remove(path);
                bytes = null;
                return true;
            }

            if (
                _newFiles.TryGetValue(path, out WorkingTreeFile? cached)
                && cached.Length == info.Length
                && cached.LastWriteTimeUtc == info.LastWriteTimeUtc
            )
            {
                bytes = cached.Bytes;
                return true;
            }

            bytes = ReadFile(info.FullName);
            // Kept with the size and time seen before the read, so a file written during it is read again next time.
            _newFiles[path] = new WorkingTreeFile(info.Length, info.LastWriteTimeUtc, bytes);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(ex, "Could not read {Path} from the working tree.", path);
            if (_newFiles.TryGetValue(path, out WorkingTreeFile? previous))
            {
                bytes = previous.Bytes;
                return true;
            }

            bytes = null;
            return false;
        }
    }

    private void ForgetNewFilesOutside(List<FileChange> documents)
    {
        var current = new HashSet<string>(documents.Select(document => document.Path), StringComparer.Ordinal);
        foreach (string path in _newFiles.Keys.Where(path => !current.Contains(path)).ToArray())
        {
            _newFiles.Remove(path);
        }
    }

    // Scene and element files, which are read, at most MaxDocumentFiles of them in path order, and the other files.
    // Returns how many scene and element files were left out.
    internal static int SplitDocuments(
        IReadOnlyList<FileChange> changes,
        List<FileChange> documents,
        List<FileChange> others
    )
    {
        foreach (FileChange change in changes)
        {
            (ProjectChangeDetector.IsDocument(change.Path) ? documents : others).Add(change);
        }

        documents.Sort(static (x, y) => string.CompareOrdinal(x.Path, y.Path));
        int omitted = Math.Max(0, documents.Count - MaxDocumentFiles);
        if (omitted > 0)
        {
            documents.RemoveRange(MaxDocumentFiles, omitted);
        }

        return omitted;
    }

    internal static ProjectChangeSet WithOtherFiles(ProjectChangeSet detected, IEnumerable<FileChange> others)
    {
        IEnumerable<OtherFileChange> files = others.Select(static change => new OtherFileChange(
            change.Path,
            change.Status,
            change.IsText ?? ProjectChangeDetector.IsText(change.Path)
        ));
        return detected with
        {
            OtherFiles = [.. detected.OtherFiles.Concat(files).OrderBy(file => file.Path, StringComparer.Ordinal)],
        };
    }

    // Opened so that a save can still move a new file over this one while it is read.
    private static byte[] ReadSharedFile(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return memory.ToArray();
    }

    private sealed record WorkingTreeFile(long Length, DateTime LastWriteTimeUtc, byte[] Bytes);

    private sealed record Detection(
        ProjectChangeContext Context,
        Dictionary<string, byte[]?> OldSide,
        Dictionary<string, byte[]?> NewSide,
        List<FileChange> OtherFiles,
        ProjectChangeSet Changes
    )
    {
        // Both caches hand out the same array while a file is unchanged.
        public bool Matches(
            ProjectChangeContext context,
            Dictionary<string, byte[]?> oldSide,
            Dictionary<string, byte[]?> newSide,
            List<FileChange> others
        ) =>
            Context.Scenes.SequenceEqual(context.Scenes)
            && Same(OldSide, oldSide)
            && Same(NewSide, newSide)
            && OtherFiles.SequenceEqual(others);

        private static bool Same(Dictionary<string, byte[]?> first, Dictionary<string, byte[]?> second) =>
            first.Count == second.Count
            && first.All(pair => second.TryGetValue(pair.Key, out byte[]? bytes) && ReferenceEquals(bytes, pair.Value));
    }
}

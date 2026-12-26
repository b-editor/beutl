using Beutl.Editor.VersionControl;
using Beutl.Editor.VersionControl.Changes;
using Beutl.Logging;
using Microsoft.Extensions.Logging;

namespace Beutl.Editor.Components.VersionControlTab.ViewModels;

// Reads a version's own changes: the files Git lists between the version's first parent and the version, each scene and
// element file read from both commits, classified off the UI thread. A root commit's parent holds no files, so
// everything the root commit holds is added.
internal static class VersionChangeCommitSource
{
    private static readonly ILogger s_logger = Log.CreateLogger(typeof(VersionChangeCommitSource));

    // Throws when Git cannot list the files. When it cannot read them, the files are listed alone.
    public static async Task<VersionChangeListContent> ComputeAsync(
        IProjectRevisionReader reader,
        string commit,
        ProjectChangeContext context,
        CancellationToken cancellationToken
    )
    {
        var parent = new ProjectRevision.ParentOf(commit);
        var version = new ProjectRevision.Commit(commit);
        IReadOnlyList<FileChange> changes = await reader
            .GetChangesBetweenAsync(parent, version, cancellationToken)
            .ConfigureAwait(false);
        var documents = new List<FileChange>();
        var others = new List<FileChange>();
        int omitted = VersionChangeWorkingTreeSource.SplitDocuments(changes, documents, others);

        IReadOnlyDictionary<string, byte[]?> before;
        IReadOnlyDictionary<string, byte[]?> after;
        try
        {
            before = await reader
                .ReadFilesAsync(parent, PathsExcept(documents, FileChangeStatus.Added), cancellationToken)
                .ConfigureAwait(false);
            after = await reader
                .ReadFilesAsync(version, PathsExcept(documents, FileChangeStatus.Deleted), cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            s_logger.LogWarning(ex, "Failed to read the files a version changed.");
            return VersionChangeWorkingTreeSource.ListFilesOnly(changes, parent);
        }

        var oldSide = new Dictionary<string, byte[]?>(StringComparer.Ordinal);
        var newSide = new Dictionary<string, byte[]?>(StringComparer.Ordinal);
        foreach (FileChange document in documents)
        {
            oldSide[document.Path] = before.GetValueOrDefault(document.Path);
            newSide[document.Path] = after.GetValueOrDefault(document.Path);
        }

        ProjectChangeSet detected = await Task.Run(
                () =>
                    new ProjectChangeDetector().Detect(
                        new ProjectFileSnapshot(oldSide),
                        new ProjectFileSnapshot(newSide),
                        context,
                        cancellationToken
                    ),
                cancellationToken
            )
            .ConfigureAwait(false);
        return new VersionChangeListContent(
            VersionChangeWorkingTreeSource.WithOtherFiles(detected, others),
            parent,
            omitted
        );
    }

    private static string[] PathsExcept(List<FileChange> documents, FileChangeStatus status) =>
        [.. documents.Where(document => document.Status != status).Select(document => document.Path)];
}

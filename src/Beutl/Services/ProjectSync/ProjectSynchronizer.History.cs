using System.Text.Json;
using Beutl.Editor;
using Beutl.Editor.VersionControl;
using Beutl.RemoteControl;
using Beutl.Serialization;
using Beutl.Services.ComputerExports;
using Microsoft.Extensions.Logging;

namespace Beutl.Services.ProjectSync;

// The version history goes along with a project. It is the same Git history on every computer, so each one gets the commits that it lacks.
// Whatever goes wrong with it, the project itself is taken in.
internal sealed partial class ProjectSynchronizer
{
    // Commits and threads that are not larger come before the project is opened, and others when its files are there.
    internal const long MaxBytesAtOnce = 32_000_000;
    private const int MaxMedia = 100_000;
    private const int MaxAttempts = 3;
    private const string SafetyMessage = "beutl: safety snapshot before the version of another computer";
    // Asked with every exchange, as the user can install them meanwhile. Without Git, nobody is asked for a history.
    private volatile bool _hasGit = true, _hasLfs;

    private static bool IsGitFailure(Exception exception)
        => exception is GitOperationException or InvalidOperationException or IOException or UnauthorizedAccessException or TimeoutException or ArgumentException or JsonException;

    // The commit that the history of the project ends with.
    private async Task<string?> ReadCommitAsync(string file, CancellationToken cancellationToken)
    {
        if (!ProjectHistory.IsThere(file)) return null;

        try
        {
            using ProjectHistory? history = await _services.OpenHistoryAsync(file, cancellationToken).ConfigureAwait(false);
            return history is { Exists: true } ? (await history.Git.GetSharedTipAsync(cancellationToken).ConfigureAwait(false))?.Commit : null;
        }
        catch (Exception ex) when (IsGitFailure(ex))
        {
            _logger.LogWarning(ex, "Could not read the version history of a project. File: {File}", file);
            return null;
        }
    }

    // ---- as the one that gives it

    // What another computer gets of the history when it has the commits that are known there, or null when it cannot have one. HasFailed is
    // set when it can have one the next time.
    private async Task<(RemoteComputerProjectHistory? History, RemoteContentFile? Commits, IReadOnlyList<RemoteContentFile> Media, bool HasFailed)> ExportHistoryAsync(
        Guid id, string file, IReadOnlyList<string>? known, CancellationToken cancellationToken)
    {
        if (!ProjectHistory.IsThere(file)) return (null, null, [], false);

        string path = _files.GetOfferPath(id);
        try
        {
            using ProjectHistory? own = await _services.OpenHistoryAsync(file, cancellationToken).ConfigureAwait(false);
            if (own is not { Exists: true }) return (null, null, [], false);

            SharedHistory? history = known is null ? null : await own.Git.ExportHistoryAsync(path, known, cancellationToken).ConfigureAwait(false);
            return (
                history is null ? null : new RemoteComputerProjectHistory(
                    history.Commit, history.Branch, history.Branches, history.UsesLfs, own.CanUseLfs, history.Deleted, _services.ComputerName, history.Computers),
                history is { HasBundle: true } ? new RemoteContentFile(await ContentHashes.ComputeAsync(path, cancellationToken).ConfigureAwait(false), path) : null,
                [
                    // It asks for them once it has the versions.
                    .. (history?.Media ?? await own.Git.FindMediaAsync(cancellationToken).ConfigureAwait(false))
                        .Select(media => (media.Value.Sha256, File: new FileInfo(media.Key))).Where(media => media.File.Exists)
                        .Select(media => new RemoteContentFile(new RemoteContent(media.Sha256, media.File.Length), media.File.FullName)).Where(file => file.Content.IsValid),
                ], false);
        }
        catch (Exception ex) when (IsGitFailure(ex))
        {
            _logger.LogWarning(ex, "Could not give the version history of a project to another computer. File: {File}", file);
            Delete(path);
            return (null, null, [], true);
        }
    }

    // ---- as the one that gets it

    // The other computer has versions that this one has not looked at yet.
    private bool LacksCommit(SyncedProject project, SyncedPartner partner)
        => _hasGit && partner.State?.Commit is { } commit && commit != project.Commit && commit != partner.Parts?.Commit
            && (partner.NeedsLfs ? _hasLfs : commit != partner.SeenCommit);

    // The commits that are here, for the other computer to leave out. Null when there can be no history.
    private async Task<IReadOnlyList<string>?> FindKnownCommitsAsync(Entry entry, CancellationToken cancellationToken)
    {
        if (!_hasGit) return null;
        if (entry.Info.File is not { } file || !ProjectHistory.IsThere(file)) return [];

        try
        {
            using ProjectHistory? own = await _services.OpenHistoryAsync(file, cancellationToken).ConfigureAwait(false);
            return own is { Exists: true } ? await own.Git.GetSharedCommitsAsync(cancellationToken).ConfigureAwait(false) : [];
        }
        catch (Exception ex) when (IsGitFailure(ex))
        {
            _logger.LogWarning(ex, "Could not read the version history of a project. File: {File}", file);
            return [];
        }
    }

    // Records what is in the project as a version before something else takes its place, when Beutl records versions of it at all. Whoever
    // needs to know whether that has worked asks for it.
    private async Task RecordAsync(string file, string message, SnapshotKind kind)
    {
        if (!ProjectHistory.IsThere(file)) return;

        try
        {
            using ProjectHistory? own = await _services.OpenHistoryAsync(file, _closing.Token).ConfigureAwait(false);
            if (own?.Git.Repository is { } repository && await own.Git.HasVersionTrackingOptInAsync(repository, _closing.Token).ConfigureAwait(false))
                await own.Git.CommitAllAsync(message, kind, _closing.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsGitFailure(ex))
        {
            _logger.LogWarning(ex, "Could not record a version of a project before another one takes its place. File: {File}", file);
        }
    }

    // The files that somebody has changed since the last version, before anything else is written. Null when nobody can tell.
    private async Task<IReadOnlySet<string>?> FindChangedAsync(string file)
    {
        if (!ProjectHistory.IsThere(file)) return new HashSet<string>();

        try
        {
            using ProjectHistory? own = await _services.OpenHistoryAsync(file, _closing.Token).ConfigureAwait(false);
            return own is { Exists: true }
                ? FileChange.SplitRenames((await own.Git.GetStatusAsync(_closing.Token).ConfigureAwait(false)).Changes).Select(change => change.Path).ToHashSet(StringComparer.Ordinal)
                : new HashSet<string>();
        }
        catch (Exception ex) when (IsGitFailure(ex))
        {
            _logger.LogWarning(ex, "Could not find out what was changed in a project. File: {File}", file);
            return null;
        }
    }

    // The documents that have come with the history, as when the user has brought back a version of another computer. When nobody can tell,
    // none of them gives anything away.
    private async Task<IReadOnlySet<string>> FindDocumentsOfOthersAsync(string file, CancellationToken cancellationToken)
    {
        if (!ProjectHistory.IsThere(file)) return new HashSet<string>();

        try
        {
            using ProjectHistory? own = await _services.OpenHistoryAsync(file, cancellationToken).ConfigureAwait(false);
            return own is { Exists: true } ? await own.Git.FindDocumentsOfOthersAsync(cancellationToken).ConfigureAwait(false) : new HashSet<string>();
        }
        catch (Exception ex) when (IsGitFailure(ex))
        {
            throw new ProjectNotSyncableException(file, ProjectNotSyncableReason.Unreadable, ex);
        }
    }

    // Where the project is once its history is one with that of the other computer, and what is still to come of it.
    private sealed record Joined(string File, string Commit, IReadOnlyDictionary<string, RemoteContent> Awaited, IReadOnlyDictionary<string, RemoteContent> Media);

    // Everything that the version has in the folder of the project is there without Git, or on its way.
    private static Func<string, bool> FindOwnFiles(RemoteComputerProjectVersion version)
    {
        HashSet<string> own = [.. version.Documents.Select(document => document.Path), .. version.Files.Concat(version.Extras).Select(file => file.Path)];
        return path => IsProjectFile(path) || own.Contains(path);
    }

    // Every document but those that Beutl makes by itself.
    private static bool IsOwnDocument(string path)
        => IsProjectFile(path) || path.EndsWith($".{EditorConstants.SceneFileExtension}", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith($".{EditorConstants.ElementFileExtension}", StringComparison.OrdinalIgnoreCase)
            || ProjectTranscriptFiles.IsTranscript(path);

    // It can have another name on another computer.
    private static bool IsProjectFile(string path)
        => !path.Contains('/') && (path.EndsWith($".{EditorConstants.ProjectFileExtension}", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith(ProjectColorPaletteFile.Suffix, StringComparison.OrdinalIgnoreCase));

    // Makes the history of the project one with that of another computer, whose version is theirs. isTaken is set when the project has that
    // version now, and null when the two are the same. Under entry.Files. Null when nothing has come of it.
    private async Task<Joined?> JoinHistoryAsync(
        Entry entry, string file, RemotePublicKey computer, RemoteComputerProjectVersion theirs, bool? isTaken, bool isChosen, Func<string, bool> isOwn, IReadOnlySet<string>? changed)
    {
        if (entry.Info.Partners.GetValueOrDefault(computer.Value)?.Parts is not { Commit: { } commit } parts || theirs.History is not { } history) return null;

        string commits = _files.GetCommitsPath(entry.Id, computer), folder = Path.GetDirectoryName(file)!;
        // It goes on once they are here.
        if (parts.Commits is not null && !File.Exists(commits)) return null;

        Joined? joined = null;
        bool isMade = false, needsLfs = false, isAgain = false;
        try
        {
            using ProjectHistory? own = await _services.OpenHistoryAsync(file, _closing.Token).ConfigureAwait(false);
            if (own is null || (history.UsesLfs && !own.CanUseLfs))
            {
                needsLfs = own is not null;
                _logger.LogInformation("The version history of another computer cannot be here. File: {File}", file);
            }
            else
            {
                string from = computer.Fingerprint[..16];
                if (!own.Exists)
                {
                    isMade = true;
                    await own.Git.CreateSharedRepositoryAsync(folder, history.Branch, _closing.Token).ConfigureAwait(false);
                }

                if (parts.Commits is not null)
                    await own.Git.ImportHistoryAsync(commits, from, history.Computer, history.Computers, _services.ComputerName, _closing.Token).ConfigureAwait(false);
                if (await own.Git.JoinHistoryAsync(
                        new SharedHistoryJoin(commit, history.Branch, history.Branches, isTaken, isChosen, isOwn, changed, history.Deleted), from, _closing.Token)
                        .ConfigureAwait(false) is { } result)
                {
                    lock (_gate) entry.Failures.Remove((computer, nameof(SyncedParts.Commit)));
                    joined = new Joined(
                        result.ProjectFile is { } name ? RenameToHistory(file, name) : file, result.Commit,
                        result.Missing.Where(missing => new RemoteContent(missing.Value.Sha256, missing.Value.Size).IsValid).ToDictionary(
                            missing => Path.GetFullPath(Path.Combine(folder, missing.Key)), missing => new RemoteContent(missing.Value.Sha256, missing.Value.Size), SyncedFiles.PathComparer),
                        history.UsesLfs
                            ? (await own.Git.FindMediaAsync(_closing.Token).ConfigureAwait(false)).Where(media => !File.Exists(media.Key))
                                .Select(media => (media.Key, Content: new RemoteContent(media.Value.Sha256, media.Value.Size))).Where(media => media.Content.IsValid).Take(MaxMedia)
                                .ToDictionary(media => media.Key, media => media.Content)
                            : new Dictionary<string, RemoteContent>());
                }
            }
        }
        catch (Exception ex) when (IsGitFailure(ex))
        {
            _logger.LogWarning(ex, "The version history of another computer could not be taken in. File: {File}", file);
            isAgain = IsForAnotherTime(entry, computer, nameof(SyncedParts.Commit));
        }

        if (joined is null && isMade) DeleteRepository(folder);
        Change(entry, project => project.With(computer.Value, partner => partner with
        {
            SeenCommit = isAgain ? partner.SeenCommit : commit,
            HasNoLfs = !history.HasLfs,
            NeedsLfs = needsLfs,
            Parts = partner.Parts is { } left && left.Commit == commit ? Without(left with { Commit = null, Commits = null }) : partner.Parts,
        }));
        Delete(commits);
        return joined;
    }

    private static SyncedParts? Without(SyncedParts parts) => parts.IsEmpty ? null : parts;

    // The history has one name for the project file, so every computer has that one. Returns where the file is.
    private string RenameToHistory(string file, string name)
    {
        string renamed = Path.Combine(Path.GetDirectoryName(file)!, name);
        if (Path.GetFileName(file) == name) return file;

        // On most systems it is the same file when only the case is different.
        if (File.Exists(renamed) && !string.Equals(file, renamed, StringComparison.OrdinalIgnoreCase)) return file;

        File.Move(file, renamed);
        try
        {
            string palettes = ProjectColorPaletteFile.GetPath(file);
            if (File.Exists(palettes)) File.Move(palettes, ProjectColorPaletteFile.GetPath(renamed), overwrite: true);
            return renamed;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Both keep their names, or the project would have no colors.
            _logger.LogWarning(ex, "Could not give a project the name that it has in its history. File: {File}", file);
            File.Move(renamed, file);
            return file;
        }
    }

    // One that was just made and has got no history. Git keeps some of its files from being changed.
    private void DeleteRepository(string folder)
    {
        string repository = Path.Combine(folder, ".git");
        try
        {
            if (!Directory.Exists(repository)) return;

            foreach (string file in Directory.EnumerateFiles(repository, "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(repository, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Could not delete the repository of a project that has got no history.");
        }
    }

    // ---- files that are elsewhere on this computer

    private static string GetReference(string file, Uri document)
        => UriHelper.ToPersistedReference(UriHelper.ToSerializedUri(UriHelper.CreateFromPath(file), document));

    // Tells the version history where the files of this computer differ from those of the others, so that nobody has to have changed
    // anything. It is told again whenever that is different. Under entry.Files.
    private async Task UpdateSharedFilesAsync(Entry entry)
    {
        SyncedProject info = entry.Info;
        if (info.File is not { } file || !ProjectHistory.IsThere(file)) return;

        string folder = Path.GetDirectoryName(file)!;
        var references = new Dictionary<string, string>(StringComparer.Ordinal);
        var elsewhere = new List<string>();
        if (info.Partners.Count > 0)
        {
            Uri project = UriHelper.CreateFromPath(file);
            foreach (SyncedSource source in info.Sources.Values)
            {
                if (source.Reference is not { } reference || GetReference(source.Path, project) is not { } here || here == reference) continue;

                references.TryAdd(reference, here);
                // A page or a model has a folder of its own.
                if (SharedMediaFolders.IsBelow(folder, source.Path))
                    elsewhere.Add(GetPlace(source.Name.Contains('/') || Path.GetDirectoryName(Path.GetDirectoryName(source.Path)) != folder ? source.Root : source.Path));
            }
        }

        var files = new SharedHistoryFiles(
            references, elsewhere, [.. info.Awaited.Keys.Where(place => SharedMediaFolders.IsBelow(folder, place)).Select(GetPlace)],
            WithoutLfs: info.Partners.Values.Any(partner => partner.HasNoLfs));
        try
        {
            using ProjectHistory? own = await _services.OpenHistoryAsync(file, CancellationToken.None).ConfigureAwait(false);
            if (own is { Exists: true }) await own.Git.WriteSharedFilesAsync(files, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsGitFailure(ex))
        {
            _logger.LogWarning(ex, "The version history of a project does not know where its files are. File: {File}", file);
        }

        string GetPlace(string path) => Path.GetRelativePath(folder, path).Replace(Path.DirectorySeparatorChar, '/');
    }

    // Git has written documents as they are in the history, as when the user has restored a version of another computer. The files that they
    // name have other places here.
    private async Task PutOwnNamesAsync(Entry entry, CancellationToken cancellationToken)
    {
        if (entry.Info is not { File: { } file, Partners.Count: > 0 } info || !ProjectHistory.IsThere(file)) return;

        Uri project = UriHelper.CreateFromPath(file);
        if (!info.Sources.Values.Any(source => source.Reference is { } reference && GetReference(source.Path, project) != reference)) return;

        try
        {
            using ProjectHistory? own = await _services.OpenHistoryAsync(file, cancellationToken).ConfigureAwait(false);
            if (own is { Exists: true }) await own.Git.PutOwnNamesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsGitFailure(ex))
        {
            _logger.LogWarning(ex, "The documents of a project do not name the files of this computer. File: {File}", file);
        }
    }
}

using System.Globalization;
using System.Text;
using System.Text.Json;
using Beutl.ProjectSystem;
using Beutl.Serialization;

namespace Beutl.Editor.VersionControl;

// A project that linked computers keep the same has the same history on all of them (SharedHistory). The commits travel as a bundle, and
// the project's files travel without Git: they are in the folder already, or on their way, when the history arrives. So the branch and
// the index are moved here without a checkout, and Git only writes files that are no part of the project.
internal sealed partial class GitCliVersionControlService
{
    // Where the commits of other computers are until the history has them.
    private const string SharedRefPrefix = "refs/beutl/shared/";
    private const string SharedVersionMessage = "beutl: use the version of one computer";
    private const string SharedExcludeBegin = "# BEGIN BEUTL SHARED PROJECT";
    private const string SharedExcludeEnd = "# END BEUTL SHARED PROJECT";

    // ---- where the files here differ from those in the history

    // Asked for with every status, so Git is not started for it. Only the repository of a project alone is shared.
    private static string GetSharedPath(RepositoryInfo repository, string path) => Path.Combine(repository.RepoRoot, ".git", path);

    internal static SharedHistoryFiles? ReadSharedFiles(RepositoryInfo repository)
        => repository.IsNestedInForeignRepo ? null : ReadShared<SharedHistoryFiles>(repository, SharedHistoryFiles.Path);

    // Null as well when it cannot be read: a file is shown as changed then that is not.
    private static T? ReadShared<T>(RepositoryInfo repository, string path)
        where T : class
    {
        string file = GetSharedPath(repository, path);
        try
        {
            return File.Exists(file) ? JsonSerializer.Deserialize<T>(File.ReadAllBytes(file)) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    // Replaces what is known of it. Files that only this computer has are left out of its versions, too.
    internal Task WriteSharedFilesAsync(SharedHistoryFiles files, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        return RunSerializedAsync(
            () =>
            {
                RepositoryInfo repository = GetRepository();
                string path = GetSharedPath(repository, SharedHistoryFiles.Path);
                byte[] text = JsonSerializer.SerializeToUtf8Bytes(files);
                if (files.IsEmpty)
                {
                    File.Delete(path);
                }
                else if (!File.Exists(path) || !File.ReadAllBytes(path).AsSpan().SequenceEqual(text))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    WriteWhole(path, text);
                }

                ExcludeElsewhere(repository, files.Elsewhere);
                return Task.CompletedTask;
            },
            cancellationToken);
    }

    // Null when no version has come from another computer.
    private static async Task<SharedHistoryComputers?> ReadComputersAsync(RepositoryInfo repository, IGitCliRunner runner, CancellationToken cancellationToken)
    {
        string path = GetSharedPath(repository, SharedHistoryComputers.Path);
        if (!File.Exists(path)) return null;

        try
        {
            if (JsonSerializer.Deserialize<SharedHistoryComputers>(await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false)) is { } known) return known;
        }
        catch (JsonException)
        {
        }

        // Nobody knows any more who has made the versions that are there, so none of them counts as one of this computer.
        var unknown = new SharedHistoryComputers();
        foreach (string commit in SplitLines((await runner.RunAsync(repository, ["rev-list", "--all"], s_unbounded, cancellationToken).ConfigureAwait(false)).Stdout))
            unknown.Add(commit, null);
        WriteWhole(path, JsonSerializer.SerializeToUtf8Bytes(unknown));
        return unknown;
    }

    private static void WriteWhole(string path, byte[] contents)
    {
        string temporary = path + ".tmp";
        File.WriteAllBytes(temporary, contents);
        File.Move(temporary, path, overwrite: true);
    }

    // In the repository's own list of what Git leaves out, which no other copy gets.
    private static void ExcludeElsewhere(RepositoryInfo repository, IReadOnlyCollection<string> elsewhere)
    {
        string path = GetSharedPath(repository, "info/exclude");
        string[] before = File.Exists(path) ? File.ReadAllLines(path) : [];
        int begin = Array.IndexOf(before, SharedExcludeBegin), end = Array.IndexOf(before, SharedExcludeEnd);
        IEnumerable<string> kept = begin >= 0 && end > begin ? before[..begin].Concat(before[(end + 1)..]) : before;
        string[] after = elsewhere.Count == 0
            ? [.. kept]
            : [.. kept, SharedExcludeBegin, .. elsewhere.Order(StringComparer.Ordinal).Select(static file => "/" + EscapeGitGlobPath(file).Replace(" ", "\\ ")), SharedExcludeEnd];
        if (after.SequenceEqual(before)) return;

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        WriteWhole(path, Encoding.UTF8.GetBytes(string.Concat(after.Select(static line => line + "\n"))));
    }

    private static bool IsSharedDocument(string path)
        => ProjectPathRules.DocumentExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase)
           || Path.GetFileName(path) == MediaFingerprintFile.FileName
           || path.EndsWith(ProjectColorPaletteFile.Suffix, StringComparison.OrdinalIgnoreCase)
           || ProjectTranscriptFiles.IsTranscript(path);

    private static string GetWorktreePath(RepositoryInfo repository, string path)
        => Path.Combine(repository.RepoRoot, path.Replace('/', Path.DirectorySeparatorChar));

    private static byte[]? TryReadWorktreeFile(RepositoryInfo repository, string path)
    {
        try
        {
            return File.ReadAllBytes(GetWorktreePath(repository, path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // The files of a tree, or of the index, by path.
    private static async Task<Dictionary<string, (string Mode, string Id)>> ListFilesAsync(
        RepositoryInfo repository, IGitCliRunner runner, string? tree, CancellationToken cancellationToken)
    {
        GitCommandResult listed = await runner.RunAsync(
                repository, tree is null ? ["ls-files", "--stage", "-z"] : ["ls-tree", "-r", "-z", "--full-tree", tree], s_unbounded, cancellationToken)
            .ConfigureAwait(false);
        var files = new Dictionary<string, (string, string)>(StringComparer.Ordinal);
        foreach (string record in GitCliRunner.SplitNullSeparated(listed.Stdout))
        {
            // "mode type id<tab>path" for a tree and "mode id stage<tab>path" for the index.
            int tab = record.IndexOf('\t');
            if (tab > 0 && record[..tab].Split(' ') is [var mode, var second, var third]) files[record[(tab + 1)..]] = (mode, tree is null ? second : third);
        }

        return files;
    }

    // Those of the paths whose documents say the same as the last version does, with the names that this computer has for its files.
    private static async Task<HashSet<string>> FindSameDocumentsAsync(
        RepositoryInfo repository, IGitCliRunner runner, SharedHistoryFiles files, IEnumerable<string> paths, CancellationToken cancellationToken)
    {
        var same = new HashSet<string>(StringComparer.Ordinal);
        string[] documents = files.References.Count == 0 ? [] : [.. paths.Where(IsSharedDocument)];
        if (documents.Length == 0) return same;

        Dictionary<string, (string Mode, string Id)> committed = await ListFilesAsync(repository, runner, "HEAD", cancellationToken).ConfigureAwait(false);
        IReadOnlyDictionary<string, byte[]> contents = await ReadRawObjectsAsync(
                repository, runner, documents.Where(committed.ContainsKey).Select(document => committed[document].Id), cancellationToken)
            .ConfigureAwait(false);
        foreach (string document in documents)
        {
            if (committed.TryGetValue(document, out (string Mode, string Id) version) && contents.TryGetValue(version.Id, out byte[]? content)
                && TryReadWorktreeFile(repository, document) is { } text && files.ToHistory(document, text).AsSpan().SequenceEqual(content))
            {
                same.Add(document);
            }
        }

        return same;
    }

    // Leaves out of a status what nobody has changed.
    private static async Task<WorkspaceStatus> LeaveOutSharedFilesAsync(
        RepositoryInfo repository, IGitCliRunner runner, WorkspaceStatus status, CancellationToken cancellationToken)
    {
        if (status.IsClean || status.HasConflicts || status.HeadCommit is null || ReadSharedFiles(repository) is not { } files) return status;

        HashSet<string> same = await FindSameDocumentsAsync(
                repository, runner, files, status.Changes.Where(static change => change.Status == FileChangeStatus.Modified).Select(static change => change.Path),
                cancellationToken)
            .ConfigureAwait(false);
        return status with
        {
            Changes =
            [
                .. status.Changes.Where(change => !same.Contains(change.Path)
                    && !(change.Status == FileChangeStatus.Deleted && SharedHistoryFiles.Contains(files.Awaited, change.Path))),
            ],
        };
    }

    // What is staged goes into a version: documents name their files as the history does, and a file that is still on its way is not
    // recorded as deleted.
    private static async Task StageAsInHistoryAsync(RepositoryInfo repository, IGitCliRunner runner, CancellationToken cancellationToken)
    {
        if (ReadSharedFiles(repository) is not { } files) return;

        GitCommandResult staged = await runner.RunAsync(
                repository, ["diff", "--cached", "--name-status", "--no-renames", "-z"], GitCommandOptions.Local, cancellationToken)
            .ConfigureAwait(false);
        IReadOnlyList<FileChange> changes = ParseCommitFiles(staged.Stdout);
        var entries = new StringBuilder();
        string[] awaited = [.. changes.Where(change => change.Status == FileChangeStatus.Deleted && SharedHistoryFiles.Contains(files.Awaited, change.Path)).Select(static change => change.Path)];
        if (awaited.Length > 0)
        {
            Dictionary<string, (string Mode, string Id)> committed = await ListFilesAsync(repository, runner, "HEAD", cancellationToken).ConfigureAwait(false);
            foreach (string path in awaited.Where(committed.ContainsKey)) AddEntry(path, committed[path].Mode, committed[path].Id);
        }

        string[] documents = files.References.Count == 0
            ? [] : [.. changes.Where(static change => change.Status != FileChangeStatus.Deleted).Select(static change => change.Path).Where(IsSharedDocument)];
        if (documents.Length > 0)
        {
            Dictionary<string, (string Mode, string Id)> index = await ListFilesAsync(repository, runner, tree: null, cancellationToken).ConfigureAwait(false);
            IReadOnlyDictionary<string, byte[]> contents = await ReadRawObjectsAsync(
                    repository, runner, documents.Where(index.ContainsKey).Select(document => index[document].Id), cancellationToken)
                .ConfigureAwait(false);
            var objects = new List<(string Id, byte[] Content)>();
            foreach (string document in documents)
            {
                if (!index.TryGetValue(document, out (string Mode, string Id) entry) || !contents.TryGetValue(entry.Id, out byte[]? text)) continue;

                byte[] content = files.ToHistory(document, text);
                if (content.AsSpan().SequenceEqual(text)) continue;

                string id = HashGitObject("blob", content, IsSha256Id(entry.Id));
                objects.Add((id, content));
                AddEntry(document, entry.Mode, id);
            }

            await WriteGitObjectsAsync(repository, runner, "blob", objects, cancellationToken).ConfigureAwait(false);
        }

        if (entries.Length > 0)
        {
            await runner.RunAsync(
                    repository, ["update-index", "-z", "--index-info"], s_unbounded with { StandardInput = entries.ToString() }, cancellationToken)
                .ConfigureAwait(false);
        }

        void AddEntry(string path, string mode, string id) => entries.Append(mode).Append(' ').Append(id).Append('\t').Append(path).Append('\0');
    }

    private static bool IsSha256Id(string id) => id.Length == 64;

    // Before Git replaces files: it does not touch a document that has other names than its last version. PutOwnNamesAsync gives them back.
    private static async Task PutNamesOfHistoryAsync(RepositoryInfo repository, IGitCliRunner runner, CancellationToken cancellationToken)
    {
        if (ReadSharedFiles(repository) is not { References.Count: > 0 } files) return;

        GitCommandResult changed = await runner.RunAsync(repository, ["diff", "--name-only", "--no-renames", "-z"], s_unbounded, cancellationToken).ConfigureAwait(false);
        HashSet<string> same = await FindSameDocumentsAsync(repository, runner, files, GitCliRunner.SplitNullSeparated(changed.Stdout), cancellationToken).ConfigureAwait(false);
        await CheckOutAsync(repository, runner, same, cancellationToken).ConfigureAwait(false);
    }

    private static async Task CheckOutAsync(
        RepositoryInfo repository, IGitCliRunner runner, IReadOnlyCollection<string> paths, CancellationToken cancellationToken)
    {
        if (paths.Count == 0) return;

        await runner.RunAsync(
                repository,
                [.. s_lfsPathFilterOverrides, "checkout-index", "--force", "--index", "-z", "--stdin"],
                new GitCommandOptions(GitCommandExecutionKind.LocalWithLfs) { StandardInput = string.Concat(paths.Select(static path => path + "\0")) },
                cancellationToken)
            .ConfigureAwait(false);
    }

    // Gives the documents that Git has written the names that the files have on this computer. Those that Beutl has written have them.
    internal Task<bool> PutOwnNamesAsync(CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        return RunSerializedAsync(
            async () =>
            {
                RepositoryInfo repository = GetRepository();
                if (ReadSharedFiles(repository) is not { References.Count: > 0 } files) return false;

                IGitCliRunner runner = await GetInstalledRunnerCoreAsync(cancellationToken).ConfigureAwait(false);
                bool isAny = false;
                foreach ((string path, (_, string id)) in await ListFilesAsync(repository, runner, tree: null, cancellationToken).ConfigureAwait(false))
                {
                    if (!IsSharedDocument(path) || TryReadWorktreeFile(repository, path) is not { } text || HashGitObject("blob", text, IsSha256Id(id)) != id) continue;

                    byte[] own = files.ToThisComputer(path, text);
                    if (own.AsSpan().SequenceEqual(text)) continue;

                    WriteWhole(GetWorktreePath(repository, path), own);
                    isAny = true;
                }

                return isAny;
            },
            cancellationToken);
    }

    // The documents that are as the last version has them and that another computer has written. Nobody here has chosen what they name.
    internal Task<IReadOnlySet<string>> FindDocumentsOfOthersAsync(CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        return RunSerializedAsync<IReadOnlySet<string>>(
            async () =>
            {
                RepositoryInfo repository = GetRepository();
                IGitCliRunner runner = await GetInstalledRunnerCoreAsync(cancellationToken).ConfigureAwait(false);
                if (await ReadComputersAsync(repository, runner, cancellationToken).ConfigureAwait(false) is not { } computers) return new HashSet<string>();

                // Each commit, the first one first, and the files that it has changed: ":mode mode id id status<tab>path", with a mode and an ID
                // more for each other parent. A merge only has those that are as in none of its parents.
                GitCommandResult log = await runner.RunAsync(
                        repository, ["log", "--all", "--topo-order", "--reverse", "-c", "--root", "--raw", "--no-abbrev", "--no-renames", "--no-show-signature", "--format=commit %H"], s_unbounded, cancellationToken)
                    .ConfigureAwait(false);
                // By the commit that has had a document first. A later one can have brought it back.
                var own = new Dictionary<string, bool>(StringComparer.Ordinal);
                bool isOwn = false;
                foreach (string line in log.Stdout.Split('\n'))
                {
                    // Whatever has come from another computer counts as made there, no matter what that one says.
                    if (line.StartsWith("commit ", StringComparison.Ordinal)) isOwn = !computers.Commits.ContainsKey(line.TrimEnd('\r')["commit ".Length..]);
                    else if (line.StartsWith(':') && line.Split(' ') is { } parts && 2 * line.TakeWhile(static c => c == ':').Count() + 1 is var id && id < parts.Length)
                        own.TryAdd(parts[id], isOwn);
                }

                SharedHistoryFiles? files = ReadSharedFiles(repository);
                KeyValuePair<string, (string Mode, string Id)>[] others = [.. (await ListFilesAsync(repository, runner, tree: null, cancellationToken).ConfigureAwait(false))
                    .Where(file => IsSharedDocument(file.Key) && !own.GetValueOrDefault(file.Value.Id))];
                IReadOnlyDictionary<string, byte[]> contents = await ReadRawObjectsAsync(repository, runner, others.Select(static file => file.Value.Id).Distinct(), cancellationToken)
                    .ConfigureAwait(false);
                return others.Where(file => !contents.TryGetValue(file.Value.Id, out byte[]? content) || IsAsWritten(file.Key, content)).Select(static file => file.Key).ToHashSet(StringComparer.Ordinal);

                // With the names of the history or those of this computer.
                bool IsAsWritten(string path, byte[] content)
                    => TryReadWorktreeFile(repository, path) is { } text
                       && (text.AsSpan().SequenceEqual(content)
                           || (files is not null && (files.ToHistory(path, text).AsSpan().SequenceEqual(content) || text.AsSpan().SequenceEqual(files.ToThisComputer(path, content)))));
            },
            cancellationToken);
    }

    // ---- giving the history away

    // What the history ends with. Null when it cannot be shared: the repository has other things than the project in it, is not on a
    // branch, or Git is in the middle of something. One that Beutl records no versions in is nothing but the user's own.
    internal Task<SharedHistoryTip?> GetSharedTipAsync(CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        return RunSerializedAsync(
            async () => await GetSharedTipCoreAsync(GetRepository(), await GetInstalledRunnerCoreAsync(cancellationToken).ConfigureAwait(false), cancellationToken)
                .ConfigureAwait(false),
            cancellationToken);
    }

    private async Task<SharedHistoryTip?> GetSharedTipCoreAsync(RepositoryInfo repository, IGitCliRunner runner, CancellationToken cancellationToken)
    {
        // One that lacks its older commits cannot give them away.
        if (repository.IsNestedInForeignRepo || !Directory.Exists(Path.Combine(repository.RepoRoot, ".git")) || File.Exists(GetSharedPath(repository, "shallow"))) return null;

        try
        {
            string head = (await runner.RunAsync(repository, ["symbolic-ref", "--quiet", "HEAD"], GitCommandOptions.Local, cancellationToken).ConfigureAwait(false))
                .Stdout.TrimEnd('\r', '\n');
            if (!IsValidLocalBranchRef(head)) return null;

            await EnsureNoExternalRepositoryOperationAsync(repository, runner, cancellationToken).ConfigureAwait(false);
            string? commit = await TryResolveCommitAsync(repository, runner, "HEAD", cancellationToken).ConfigureAwait(false);
            return commit is null || await HasVersionTrackingOptInCoreAsync(repository, cancellationToken).ConfigureAwait(false)
                ? new SharedHistoryTip(GetBranchShortName(head), commit) : null;
        }
        catch (Exception ex) when (ex is GitOperationException { ExitCode: 1 } or VersionControlConflictedException)
        {
            return null;
        }
    }

    // The commits that a computer with this copy has, so that it only gets those that came after them.
    internal Task<IReadOnlyList<string>> GetSharedCommitsAsync(CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        return RunSerializedAsync<IReadOnlyList<string>>(
            async () =>
            {
                IGitCliRunner runner = await GetInstalledRunnerCoreAsync(cancellationToken).ConfigureAwait(false);
                GitCommandResult tips = await runner.RunAsync(
                        GetRepository(), ["for-each-ref", "--sort=-committerdate", "--format=%(objectname)", "refs/heads/", SharedRefPrefix],
                        GitCommandOptions.Local, cancellationToken)
                    .ConfigureAwait(false);
                return [.. SplitLines(tips.Stdout).Distinct(StringComparer.Ordinal).Take(MaxSharedCommits)];
            },
            cancellationToken);
    }

    // A command line has room for these, and a message.
    private const int MaxSharedCommits = 200;

    private static string[] SplitLines(string text) => text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    // Writes the commits that the other computer lacks into the file. Null when there is no history to give.
    internal Task<SharedHistory?> ExportHistoryAsync(string bundle, IReadOnlyCollection<string> known, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        return RunSerializedAsync(
            async () =>
            {
                RepositoryInfo repository = GetRepository();
                IGitCliRunner runner = await GetInstalledRunnerCoreAsync(cancellationToken).ConfigureAwait(false);
                if (await GetSharedTipCoreAsync(repository, runner, cancellationToken).ConfigureAwait(false) is not { Commit: { } commit } tip) return null;

                if (!await CanBeSharedAsync(repository, runner, commit, cancellationToken).ConfigureAwait(false)) return null;

                Dictionary<string, string> branches = await ListBranchTipsAsync(repository, runner, "refs/heads/", cancellationToken).ConfigureAwait(false);
                // Git does not know those that only the other computer has.
                string[] theirs = await FindCommitsAsync(repository, runner, known.Take(MaxSharedCommits), cancellationToken).ConfigureAwait(false);
                string[] range = ["--branches", .. theirs.Select(static other => "^" + other)];
                string[] added = SplitLines((await runner.RunAsync(repository, ["rev-list", .. range], s_unbounded, cancellationToken).ConfigureAwait(false)).Stdout);
                if (added.Length > 0)
                    await runner.RunAsync(repository, ["bundle", "create", "--quiet", bundle, .. range], s_unbounded, cancellationToken).ConfigureAwait(false);

                WorkspaceStatus status = await GetStatusCoreAsync(repository, runner, cancellationToken).ConfigureAwait(false);
                SharedHistoryComputers? computers = ReadShared<SharedHistoryComputers>(repository, SharedHistoryComputers.Path);
                IReadOnlyDictionary<string, SharedHistoryMedia> media = await FindMediaCoreAsync(repository, runner, cancellationToken).ConfigureAwait(false);
                return new SharedHistory(
                    commit, tip.Branch, branches, added.Length > 0, media.Count > 0 || UsesLfs(repository),
                    [.. FileChange.SplitRenames(status.Changes).Where(static change => change.Status == FileChangeStatus.Deleted).Select(static change => change.Path)],
                    added.Where(version => computers?.Find(version) is not null).ToDictionary(static version => version, version => computers!.Find(version)!))
                { Media = media };
            },
            cancellationToken);
    }

    // Not with another project in the folder, which nobody has given to the other computer. Not every system can have links, either, and one
    // that another computer has put into the folder would lead what is written there to any place.
    private static async Task<bool> CanBeSharedAsync(RepositoryInfo repository, IGitCliRunner runner, string tree, CancellationToken cancellationToken)
    {
        Dictionary<string, (string Mode, string Id)> files = await ListFilesAsync(repository, runner, tree, cancellationToken).ConfigureAwait(false);
        return files.Values.All(static file => IsRegularFile(file.Mode)) && files.Keys.Count(IsProjectFile) <= 1;
    }

    private static bool IsProjectFile(string path) => path.EndsWith($".{EditorConstants.ProjectFileExtension}", StringComparison.OrdinalIgnoreCase);

    private static bool IsRegularFile(string mode) => mode is "100644" or "100755";

    // Its media are only pointers for a computer without Git LFS.
    private static bool UsesLfs(RepositoryInfo repository)
        => TryReadWorktreeFile(repository, ".gitattributes") is { } attributes && Encoding.UTF8.GetString(attributes).Contains("filter=lfs", StringComparison.Ordinal);

    // Without the prefix.
    private static async Task<Dictionary<string, string>> ListBranchTipsAsync(
        RepositoryInfo repository, IGitCliRunner runner, string prefix, CancellationToken cancellationToken)
    {
        GitCommandResult listed = await runner.RunAsync(
                repository, ["for-each-ref", "--format=%(objectname) %(refname)", prefix], GitCommandOptions.Local, cancellationToken)
            .ConfigureAwait(false);
        return SplitLines(listed.Stdout).Select(static line => line.Split(' ', 2)).Where(static fields => fields.Length == 2)
            .ToDictionary(fields => fields[1][prefix.Length..], static fields => fields[0], StringComparer.Ordinal);
    }

    private static async Task<string[]> FindCommitsAsync(
        RepositoryInfo repository, IGitCliRunner runner, IEnumerable<string> ids, CancellationToken cancellationToken)
    {
        string input = string.Concat(ids.Where(IsCommitId).Distinct(StringComparer.Ordinal).Select(static id => id + "\n"));
        if (input.Length == 0) return [];

        GitCommandResult found = await runner.RunAsync(
                repository, ["cat-file", "--batch-check=%(objecttype) %(objectname)"], s_unbounded with { StandardInput = input }, cancellationToken)
            .ConfigureAwait(false);
        return [.. SplitLines(found.Stdout).Where(static line => line.StartsWith("commit ", StringComparison.Ordinal)).Select(static line => line["commit ".Length..])];
    }

    private static bool IsCommitId(string id) => id.Length is 40 or 64 && id.All(char.IsAsciiHexDigitLower);

    // Where Git LFS has the contents of a file.
    internal static string GetSharedMediaPath(string folder, string sha256) => Path.Combine(folder, sha256[..2], sha256[2..4], sha256);

    // ---- taking the history of another computer in

    // Whether the commit is part of what the checked-out branch ends with.
    internal Task<bool> HasSharedCommitAsync(string commit, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        return RunSerializedAsync(
            async () =>
            {
                RepositoryInfo repository = GetRepository();
                IGitCliRunner runner = await GetInstalledRunnerCoreAsync(cancellationToken).ConfigureAwait(false);
                return (await FindCommitsAsync(repository, runner, [commit], cancellationToken).ConfigureAwait(false)).Length > 0
                       && await TryResolveCommitAsync(repository, runner, "HEAD", cancellationToken).ConfigureAwait(false) is { } tip
                       && await IsAncestorAsync(repository, runner, commit, tip, cancellationToken).ConfigureAwait(false);
            },
            cancellationToken);
    }

    // Makes the repository of a project that has none yet. Its history comes with ImportHistoryAsync and JoinHistoryAsync.
    internal Task CreateSharedRepositoryAsync(string projectRoot, string branch, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        return RunSerializedAsync(
            async () =>
            {
                IGitCliRunner runner = await GetInstalledRunnerCoreAsync(cancellationToken).ConfigureAwait(false);
                var repository = new RepositoryInfo(projectRoot, projectRoot);
                if (!await IsValidInitialBranchNameAsync(repository, runner, branch, cancellationToken).ConfigureAwait(false)) branch = "main";
                await runner.RunAsync(repository, ["init", "--quiet", $"--initial-branch={branch}"], GitCommandOptions.Local, cancellationToken).ConfigureAwait(false);
                Repository = repository;
            },
            cancellationToken);
    }

    // Gets the commits of a computer out of its file. from is what this computer knows it by, and computer its name.
    internal Task ImportHistoryAsync(
        string bundle, string from, string computer, IReadOnlyDictionary<string, string> computers, string thisComputer, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        return RunSerializedAsync(
            async () =>
            {
                RepositoryInfo repository = GetRepository();
                IGitCliRunner runner = await GetInstalledRunnerCoreAsync(cancellationToken).ConfigureAwait(false);
                SharedHistoryComputers known = await ReadComputersAsync(repository, runner, cancellationToken).ConfigureAwait(false) ?? new SharedHistoryComputers();
                string prefix = $"{SharedRefPrefix}{from}/";
                await runner.RunAsync(
                        repository,
                        ["-c", "gc.auto=0", "-c", "maintenance.auto=false", "fetch", "--quiet", "--no-tags", "--no-write-fetch-head", "--no-recurse-submodules", bundle, $"+refs/heads/*:{prefix}*"],
                        s_unbounded, cancellationToken)
                    .ConfigureAwait(false);

                string[] added = SplitLines((await runner.RunAsync(
                        repository, ["rev-list", $"--glob={prefix}*", "--not", "--branches"], s_unbounded, cancellationToken).ConfigureAwait(false)).Stdout);
                int before = known.Commits.Count;
                foreach (string commit in added.Where(commit => !known.Commits.ContainsKey(commit)))
                {
                    // What this computer has made can come back, as after its copy was deleted.
                    string name = computers.GetValueOrDefault(commit, computer);
                    known.Add(commit, name == thisComputer ? null : name);
                }

                if (known.Commits.Count == before) return;

                string path = GetSharedPath(repository, SharedHistoryComputers.Path);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                WriteWhole(path, JsonSerializer.SerializeToUtf8Bytes(known));
            },
            cancellationToken);
    }

    // Moves the branch to where both histories are, and the index with it. The files of the project stay as they are, whoever has written
    // them. No version of either computer gets lost. Null when it cannot be done.
    internal Task<SharedHistoryJoined?> JoinHistoryAsync(SharedHistoryJoin join, string from, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        return RunSerializedAsync(
            async () =>
            {
                RepositoryInfo repository = GetRepository();
                (GitAvailability availability, IGitCliRunner runner) = await GetInstalledRuntimeCoreAsync(cancellationToken).ConfigureAwait(false);
                if (await GetSharedTipCoreAsync(repository, runner, cancellationToken).ConfigureAwait(false) is not { } tip
                    || (await FindCommitsAsync(repository, runner, [join.Commit], cancellationToken).ConfigureAwait(false)).Length == 0
                    || !await CanBeSharedAsync(repository, runner, join.Commit, cancellationToken).ConfigureAwait(false)
                    || (tip.Commit is not null && !await CanBeSharedAsync(repository, runner, tip.Commit, cancellationToken).ConfigureAwait(false)))
                {
                    return null;
                }

                await PrepareSharedRepositoryAsync(repository, runner, availability, join.Commit, cancellationToken).ConfigureAwait(false);
                JoinedBranches goal = await JoinBranchesAsync(repository, runner, tip, join, cancellationToken).ConfigureAwait(false);
                string result = goal.Commit;
                // The branch goes last: somebody else can be using the index or one of the files, or this system cannot have a file with one of
                // the names. The history is as it was then.
                await runner.RunAsync(repository, ["read-tree", "-i", "-m", result], s_unbounded, cancellationToken).ConfigureAwait(false);
                IReadOnlyDictionary<string, SharedHistoryMedia> missing;
                try
                {
                    missing = await WriteOtherFilesAsync(repository, runner, tip.Commit, result, join, cancellationToken).ConfigureAwait(false);
                    await MoveBranchesAsync(repository, runner, tip.Branch, goal, cancellationToken).ConfigureAwait(false);
                }
                catch
                {
                    await runner.RunAsync(repository, tip.Commit is { } before ? ["read-tree", "-i", "-m", before] : ["read-tree", "--empty"], s_unbounded, CancellationToken.None).ConfigureAwait(false);
                    throw;
                }

                await ForgetSharedRefsAsync(repository, runner, from, cancellationToken).ConfigureAwait(false);
                await TryQueueStatusChangedCoreAsync(cancellationToken).ConfigureAwait(false);
                string[] projects =
                [
                    .. (await ListFilesAsync(repository, runner, result, cancellationToken).ConfigureAwait(false)).Keys.Where(static path => !path.Contains('/') && IsProjectFile(path)),
                ];
                return new SharedHistoryJoined(result, missing, projects is [var project] ? project : null);
            },
            cancellationToken);
    }

    // Git LFS, and whoever makes versions here when nobody has told Git yet: the user is the same on both computers.
    private async Task PrepareSharedRepositoryAsync(
        RepositoryInfo repository, IGitCliRunner runner, GitAvailability availability, string commit, CancellationToken cancellationToken)
    {
        // A file that came without Git has no other rights than any file has here.
        // Neither is a link made of what another computer calls one, in whatever version.
        foreach (string setting in new[] { "core.fileMode", "core.symlinks" })
        {
            if (await TryGetConfigValueAsync(repository, runner, setting, cancellationToken).ConfigureAwait(false) != "false")
                await SetLocalConfigValueAsync(repository, runner, setting, "false", cancellationToken).ConfigureAwait(false);
        }

        if (availability.LfsInstalled) await TryInstallLfsLocallyAsync(repository, runner, cancellationToken).ConfigureAwait(false);
        if (await GetIdentityCoreAsync(repository, runner, cancellationToken).ConfigureAwait(false) is null
            && await ReadIdentityAsync(repository, runner, commit, cancellationToken).ConfigureAwait(false) is { } identity)
        {
            await SetLocalIdentityCoreAsync(repository, runner, identity, cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task<GitIdentity?> ReadIdentityAsync(
        RepositoryInfo repository, IGitCliRunner runner, string commit, CancellationToken cancellationToken)
    {
        GitCommandResult author = await runner.RunAsync(
                repository, ["log", "--no-show-signature", "-1", "--format=%an%x00%ae", commit, "--"], GitCommandOptions.Local, cancellationToken)
            .ConfigureAwait(false);
        return author.Stdout.TrimEnd('\r', '\n').Split('\0') is [{ Length: > 0 } name, { Length: > 0 } email] ? new GitIdentity(name, email) : null;
    }

    // Where the project goes on, and what all branches end with, before and after.
    private sealed record JoinedBranches(string Branch, string Commit, IReadOnlyDictionary<string, string> Before, IReadOnlyDictionary<string, string> After);

    private async Task<JoinedBranches> JoinBranchesAsync(
        RepositoryInfo repository, IGitCliRunner runner, SharedHistoryTip tip, SharedHistoryJoin join, CancellationToken cancellationToken)
    {
        Dictionary<string, string> before = await ListBranchTipsAsync(repository, runner, "refs/heads/", cancellationToken).ConfigureAwait(false);
        string[] here = await FindCommitsAsync(repository, runner, join.Branches.Values, cancellationToken).ConfigureAwait(false);
        var theirs = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach ((string name, string end) in join.Branches.Append(KeyValuePair.Create(join.Branch, join.Commit)))
        {
            if ((end == join.Commit || here.Contains(end)) && await CanHaveAsync(name).ConfigureAwait(false)) theirs[name] = end;
        }

        bool isKnown = theirs.ContainsKey(join.Branch);
        string branch = tip.Branch, commit;
        if (tip.Commit is null)
        {
            commit = join.Commit;
            if (isKnown) branch = join.Branch;
        }
        else if (join.IsChosen || !isKnown || join.Branch == tip.Branch)
        {
            // The version that a user has not chosen stays in sight, whatever branch it is in.
            commit = await JoinCommitsAsync(repository, runner, branch, tip.Commit, join.Commit, join.IsTaken, join.IsChosen, isInFolder: true, cancellationToken).ConfigureAwait(false);
            if (isKnown && join.IsTaken != false && (!before.TryGetValue(join.Branch, out string? end) || await IsAncestorAsync(repository, runner, end, commit, cancellationToken).ConfigureAwait(false)))
                branch = join.Branch;
        }
        else
        {
            // The project has gone on in another branch there. This computer follows, and each branch keeps its own versions.
            if (join.IsTaken == true || (join.IsTaken is null && tip.Commit != join.Commit
                    && await IsAncestorAsync(repository, runner, tip.Commit, join.Commit, cancellationToken).ConfigureAwait(false)))
                branch = join.Branch;
            commit = !before.TryGetValue(branch, out string? own) ? join.Commit
                : !theirs.TryGetValue(branch, out string? other) ? own
                : await JoinCommitsAsync(repository, runner, branch, own, other, join.IsTaken, isChosen: false, isInFolder: true, cancellationToken).ConfigureAwait(false);
        }

        var after = new Dictionary<string, string>(StringComparer.Ordinal) { [branch] = commit };
        foreach ((string name, string other) in theirs.Where(their => their.Key != branch))
        {
            after[name] = !before.TryGetValue(name, out string? own) ? other
                : await JoinCommitsAsync(repository, runner, name, own, other, isTaken: null, isChosen: false, isInFolder: false, cancellationToken).ConfigureAwait(false);
        }

        return new JoinedBranches(branch, commit, before, after);

        // Not every system tells names apart that differ only in case, and none has a branch in another one.
        async Task<bool> CanHaveAsync(string name)
            => before.ContainsKey(name)
               || (IsValidLocalBranchRef($"refs/heads/{name}") && await IsValidInitialBranchNameAsync(repository, runner, name, cancellationToken).ConfigureAwait(false)
                   && !before.Keys.Concat(theirs.Keys.Where(their => their != name)).Any(other => string.Equals(other, name, StringComparison.OrdinalIgnoreCase)
                       || other.StartsWith(name + "/", StringComparison.OrdinalIgnoreCase) || name.StartsWith(other + "/", StringComparison.OrdinalIgnoreCase)));
    }

    // Returns the commit that has both histories. isInFolder is set for those of the project as it is in the folder.
    private async Task<string> JoinCommitsAsync(
        RepositoryInfo repository, IGitCliRunner runner, string branch, string own, string other, bool? isTaken, bool isChosen, bool isInFolder,
        CancellationToken cancellationToken)
    {
        if (own == other || await IsAncestorAsync(repository, runner, other, own, cancellationToken).ConfigureAwait(false)) return own;
        if (await IsAncestorAsync(repository, runner, own, other, cancellationToken).ConfigureAwait(false)) return other;

        // One of the two has combined its older versions. They do not come back by way of the other one.
        if (await TryPlanCombinedHistoryAdoptionAsync(repository, runner, new CheckedOutBranchTip($"refs/heads/{branch}", own), other, cancellationToken).ConfigureAwait(false)
                is { } plan
            || (plan = await TryPlanCombinedHistoryAdoptionAsync(repository, runner, new CheckedOutBranchTip($"refs/heads/{branch}", other), own, cancellationToken)
                .ConfigureAwait(false)) is not null)
        {
            return await RecreateUnpushedSnapshotsAsync(repository, runner, plan, cancellationToken).ConfigureAwait(false);
        }

        IReadOnlyDictionary<string, byte[]> raw = await ReadRawObjectsAsync(repository, runner, [own, other], cancellationToken).ConfigureAwait(false);
        (long ownTime, long otherTime) = (ReadCommitTime(raw[own]), ReadCommitTime(raw[other]));
        // Both computers can do this at the same time without a user. Then they have to come to the same commit. The project is the same on
        // both, and the clocks of the computers need not be.
        bool isOwn = isTaken == false, isOther = isTaken == true;
        // When both have joined the same two versions already, they have not come to the same answer.
        if (isTaken is null && isInFolder && !(ReadParents(raw[own]) is { Count: > 1 } joined && joined.SetEquals(ReadParents(raw[other]))))
        {
            isOwn = await HasDocumentsOfAsync(repository, runner, own, cancellationToken).ConfigureAwait(false);
            isOther = await HasDocumentsOfAsync(repository, runner, other, cancellationToken).ConfigureAwait(false);
        }

        string used = isOwn != isOther ? isOwn ? own : other
            : ownTime != otherTime ? ownTime > otherTime ? own : other : string.CompareOrdinal(own, other) > 0 ? own : other;
        string identity = ReadHeader(raw[used], "author "u8) is { } author && author.LastIndexOf('>') is > 0 and var end ? author[..(end + 1)] : "Beutl <>";
        long time = Math.Max(ownTime, otherTime);
        if (isChosen)
        {
            if (await GetIdentityCoreAsync(repository, runner, cancellationToken).ConfigureAwait(false) is { } user) identity = $"{user.Name} <{user.Email}>";
            time = Math.Max(time, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        }

        string[] parents = isChosen ? [own, other] : [.. new[] { own, other }.Order(StringComparer.Ordinal)];
        string stamp = $"{identity} {time.ToString(CultureInfo.InvariantCulture)} +0000";
        string kind = nameof(SnapshotKind.Sync).ToLowerInvariant();
        byte[] content = Encoding.UTF8.GetBytes(
            $"tree {ReadTreeId(raw[used])}\n{string.Concat(parents.Select(static parent => $"parent {parent}\n"))}author {stamp}\ncommitter {stamp}\n\n"
            + $"{SharedVersionMessage}\n\n{SnapshotTrailer}: {kind} {used}\n");
        string id = HashGitObject("commit", content, IsSha256Id(own));
        await WriteGitObjectsAsync(repository, runner, "commit", [(id, content)], cancellationToken).ConfigureAwait(false);
        return id;
    }

    private static HashSet<string> ReadParents(byte[] commit)
        => [.. Encoding.UTF8.GetString(commit).Split('\n').TakeWhile(static line => line.Length > 0).Where(static line => line.StartsWith("parent ", StringComparison.Ordinal))];

    // Whether the version has the project as it is in the folder now. What every computer writes by itself does not count, so that both come
    // to the same answer: the version of Beutl in the project file, and what only helps to find files again.
    private static async Task<bool> HasDocumentsOfAsync(RepositoryInfo repository, IGitCliRunner runner, string commit, CancellationToken cancellationToken)
    {
        SharedHistoryFiles? files = ReadSharedFiles(repository);
        KeyValuePair<string, (string Mode, string Id)>[] documents = [.. (await ListFilesAsync(repository, runner, commit, cancellationToken).ConfigureAwait(false))
            .Where(static file => IsSharedDocument(file.Key) && Path.GetFileName(file.Key) != MediaFingerprintFile.FileName)];
        IReadOnlyDictionary<string, byte[]> projects = await ReadRawObjectsAsync(
                repository, runner, documents.Where(static file => IsProjectFile(file.Key)).Select(static file => file.Value.Id), cancellationToken)
            .ConfigureAwait(false);
        return documents.All(file =>
        {
            if (TryReadWorktreeFile(repository, file.Key) is not { } text) return false;

            text = files?.ToHistory(file.Key, text) ?? text;
            return projects.TryGetValue(file.Value.Id, out byte[]? project)
                ? WithoutAppVersion(text).AsSpan().SequenceEqual(WithoutAppVersion(project)) : HashGitObject("blob", text, IsSha256Id(file.Value.Id)) == file.Value.Id;
        });
    }

    private static byte[] WithoutAppVersion(byte[] project)
    {
        try
        {
            return JsonStrings.ReplaceMember(project, FileFormat.AppVersionKey, "");
        }
        catch (JsonException)
        {
            return project;
        }
    }

    private static long ReadCommitTime(byte[] commit)
        => ReadHeader(commit, "committer "u8)?.Split(' ') is [.., var time, _] && long.TryParse(time, CultureInfo.InvariantCulture, out long parsed) ? parsed : 0;

    // All of them or none.
    private static async Task MoveBranchesAsync(
        RepositoryInfo repository, IGitCliRunner runner, string current, JoinedBranches goal, CancellationToken cancellationToken)
    {
        var moves = new StringBuilder();
        foreach ((string name, string commit) in goal.After)
        {
            // Nobody has moved it meanwhile.
            if (!goal.Before.TryGetValue(name, out string? before)) moves.Append($"create refs/heads/{name}\0{commit}\0");
            else if (before != commit) moves.Append($"update refs/heads/{name}\0{commit}\0{before}\0");
        }

        if (moves.Length > 0)
        {
            await runner.RunAsync(
                    repository, ["update-ref", "-m", "beutl: the history of another computer", "--stdin", "-z"],
                    GitCommandOptions.Local with { StandardInput = moves.ToString() }, cancellationToken)
                .ConfigureAwait(false);
        }

        if (goal.Branch != current)
            await runner.RunAsync(repository, ["symbolic-ref", "HEAD", $"refs/heads/{goal.Branch}"], GitCommandOptions.Local, cancellationToken).ConfigureAwait(false);
    }

    // Git writes the files that are no part of the project, such as notes in its folder, where nobody has changed them here. Returns those
    // whose contents are still to come.
    private static async Task<IReadOnlyDictionary<string, SharedHistoryMedia>> WriteOtherFilesAsync(
        RepositoryInfo repository, IGitCliRunner runner, string? before, string after, SharedHistoryJoin join, CancellationToken cancellationToken)
    {
        IReadOnlyList<FileChange> changes = before is null
            ? [.. (await ListFilesAsync(repository, runner, after, cancellationToken).ConfigureAwait(false)).Keys.Select(static path => new FileChange(path, FileChangeStatus.Added))]
            : ParseCommitFiles((await runner.RunAsync(
                repository, ["diff", "--name-status", "--no-renames", "-z", before, after], s_unbounded, cancellationToken).ConfigureAwait(false)).Stdout);
        ILookup<bool, FileChange> others = changes
            .Where(change => !join.IsOwn(change.Path) && join.Changed?.Contains(change.Path) != true && !ProjectPathRules.IsReserved(change.Path))
            .ToLookup(static change => change.Status == FileChangeStatus.Deleted);
        // They go first, as something else can take the place of one, or of its folder.
        foreach (FileChange change in join.Changed is null ? [] : others[true]) DeleteWithFolders(repository, change.Path);
        // The other computer can have had a file no longer. And what is here and in no version is the user's, whatever it is.
        string[] written =
        [
            .. others[false].Where(change => !join.Deleted.Contains(change.Path)
                && !((change.Status == FileChangeStatus.Added || join.Changed is null) && IsTaken(repository, change.Path))).Select(static change => change.Path),
        ];

        var missing = new Dictionary<string, SharedHistoryMedia>(StringComparer.Ordinal);
        if (written.Length > 0)
        {
            Dictionary<string, (string Mode, string Id)> files = await ListFilesAsync(repository, runner, after, cancellationToken).ConfigureAwait(false);
            string folder = await GetLfsObjectStorageAsync(repository, runner, cancellationToken).ConfigureAwait(false);
            foreach ((string id, SharedHistoryMedia media) in await ReadMediaAsync(repository, runner, written.Select(path => files[path].Id), cancellationToken).ConfigureAwait(false))
            {
                if (File.Exists(GetSharedMediaPath(folder, media.Sha256))) continue;
                foreach (string path in written.Where(path => files[path].Id == id)) missing[path] = media;
            }
        }

        await CheckOutAsync(repository, runner, [.. written.Where(path => !missing.ContainsKey(path))], cancellationToken).ConfigureAwait(false);
        return missing;
    }

    // As Git does, together with the folders that have nothing else in them.
    private static void DeleteWithFolders(RepositoryInfo repository, string path)
    {
        string file = GetWorktreePath(repository, path);
        if (!Directory.Exists(Path.GetDirectoryName(file))) return;

        File.Delete(file);
        for (int end = path.LastIndexOf('/'); end > 0; end = path.LastIndexOf('/', end - 1))
        {
            string folder = GetWorktreePath(repository, path[..end]);
            if (Directory.EnumerateFileSystemEntries(folder).Any()) return;

            Directory.Delete(folder);
        }
    }

    // Whether there is something at the place, or a file where a folder of it would have to be.
    private static bool IsTaken(RepositoryInfo repository, string path)
    {
        if (Directory.Exists(GetWorktreePath(repository, path))) return true;

        for (string place = path; place.Length > 0; place = place.LastIndexOf('/') is > 0 and var end ? place[..end] : "")
        {
            if (File.Exists(GetWorktreePath(repository, place))) return true;
        }

        return false;
    }

    // Those of the files that are pointers of Git LFS, with what they point to.
    private static async Task<IReadOnlyDictionary<string, SharedHistoryMedia>> ReadMediaAsync(
        RepositoryInfo repository, IGitCliRunner runner, IEnumerable<string> blobs, CancellationToken cancellationToken)
    {
        string input = string.Concat(blobs.Distinct(StringComparer.Ordinal).Select(static id => id + "\n"));
        var media = new Dictionary<string, SharedHistoryMedia>(StringComparer.Ordinal);
        if (input.Length == 0) return media;

        GitCommandResult sizes = await runner.RunAsync(
                repository, ["cat-file", "--batch-check=%(objecttype) %(objectsize) %(objectname)"], s_unbounded with { StandardInput = input }, cancellationToken)
            .ConfigureAwait(false);
        IEnumerable<string> small = SplitLines(sizes.Stdout).Select(static line => line.Split(' '))
            .Where(static fields => fields is ["blob", var size, _] && long.TryParse(size, CultureInfo.InvariantCulture, out long bytes) && bytes <= GitLfsFormat.MaxPointerBytes)
            .Select(static fields => fields[2]);
        foreach ((string id, byte[] content) in await ReadRawObjectsAsync(repository, runner, small, cancellationToken).ConfigureAwait(false))
        {
            if (TryParseLfsPointer(content, out string? oid, out long size) && oid.Length == 64 && oid.All(char.IsAsciiHexDigitLower)) media[id] = new SharedHistoryMedia(oid, size);
        }

        return media;
    }

    // The contents in Git LFS that the versions need, by the paths that they have on this computer, whether they are there or not. Empty
    // when the history is not shared.
    internal Task<IReadOnlyDictionary<string, SharedHistoryMedia>> FindMediaAsync(CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        return RunSerializedAsync(
            async () =>
            {
                RepositoryInfo repository = GetRepository();
                IGitCliRunner runner = await GetInstalledRunnerCoreAsync(cancellationToken).ConfigureAwait(false);
                return await GetSharedTipCoreAsync(repository, runner, cancellationToken).ConfigureAwait(false) is { Commit: not null }
                    ? await FindMediaCoreAsync(repository, runner, cancellationToken).ConfigureAwait(false) : new Dictionary<string, SharedHistoryMedia>();
            },
            cancellationToken);
    }

    private static async Task<IReadOnlyDictionary<string, SharedHistoryMedia>> FindMediaCoreAsync(
        RepositoryInfo repository, IGitCliRunner runner, CancellationToken cancellationToken)
    {
        GitCommandResult objects = await runner.RunAsync(
                repository, ["rev-list", "--objects", $"--filter=blob:limit={GitLfsFormat.MaxPointerBytes + 1}", "--branches"], s_unbounded, cancellationToken)
            .ConfigureAwait(false);
        // A commit has no path.
        IEnumerable<string> blobs = SplitLines(objects.Stdout).Where(static line => line.Contains(' ')).Select(static line => line[..line.IndexOf(' ')]);
        string folder = await GetLfsObjectStorageAsync(repository, runner, cancellationToken).ConfigureAwait(false);
        return (await ReadMediaAsync(repository, runner, blobs, cancellationToken).ConfigureAwait(false)).Values.DistinctBy(static media => media.Sha256)
            .ToDictionary(media => GetSharedMediaPath(folder, media.Sha256), StringComparer.Ordinal);
    }

    private static async Task ForgetSharedRefsAsync(RepositoryInfo repository, IGitCliRunner runner, string from, CancellationToken cancellationToken)
    {
        string prefix = $"{SharedRefPrefix}{from}/";
        Dictionary<string, string> refs = await ListBranchTipsAsync(repository, runner, prefix, cancellationToken).ConfigureAwait(false);
        if (refs.Count == 0) return;

        await runner.RunAsync(
                repository, ["update-ref", "--stdin", "-z"],
                GitCommandOptions.Local with { StandardInput = string.Concat(refs.Keys.Select(name => $"delete {prefix}{name}\0\0")) }, cancellationToken)
            .ConfigureAwait(false);
    }
}

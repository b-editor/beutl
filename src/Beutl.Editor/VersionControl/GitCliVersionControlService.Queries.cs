using Beutl.Language;

namespace Beutl.Editor.VersionControl;

internal sealed partial class GitCliVersionControlService
{
    private async Task<bool> RevisionContainsProjectFileCoreAsync(
        string sha,
        string projectFile,
        CancellationToken cancellationToken)
    {
        RepositoryInfo repository = GetRepository();
        IGitCliRunner runner = await GetInstalledRunnerCoreAsync(cancellationToken)
            .ConfigureAwait(false);
        // Relative to the repository root, which a nested project's path in a commit starts at.
        string relativeProjectFile = GetRepositoryRelativeProjectFilePath(repository, projectFile);
        try
        {
            await runner.RunAsync(
                repository,
                ["cat-file", "-e", $"{sha}:{relativeProjectFile}"],
                GitCommandOptions.Local,
                cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (GitOperationException ex) when (ex.ExitCode == 128)
        {
            return false;
        }
    }

    private async Task<bool> HasCommittedCoreAsync(
        IReadOnlyCollection<string> projectRelativePaths,
        CancellationToken cancellationToken)
    {
        WorkspaceStatus status = await GetStatusCoreAsync(cancellationToken).ConfigureAwait(false);
        if (status is not { IsClean: true, HeadCommit: not null })
        {
            return false;
        }

        RepositoryInfo repository = GetRepository();
        IGitCliRunner runner = await GetInstalledRunnerCoreAsync(cancellationToken)
            .ConfigureAwait(false);
        GitCommandResult result = await runner.RunAsync(
                repository,
                ["ls-files", "--full-name", "-z", "--", CreateSnapshotBasePathspec(repository)],
                new GitCommandOptions(GitCommandExecutionKind.Local, UseLiteralPathspecs: false),
                cancellationToken)
            .ConfigureAwait(false);
        HashSet<string> tracked = GitCliRunner.SplitNullSeparated(result.Stdout).ToHashSet(StringComparer.Ordinal);
        string prefix = GetProjectPathPrefix(repository);
        return projectRelativePaths.All(path => tracked.Contains(prefix + NormalizeGitPath(path)));
    }

    internal static WorkspaceStatus ParseStatus(string output)
    {
        string? branch = null;
        string? headCommit = null;
        bool isDetachedHead = false;
        int ahead = 0;
        int behind = 0;
        bool hasConflicts = false;
        var changes = new List<FileChange>();
        IReadOnlyList<string> records = GitCliRunner.SplitNullSeparated(output);

        for (int index = 0; index < records.Count; index++)
        {
            string record = records[index];
            if (record.StartsWith("# branch.oid ", StringComparison.Ordinal))
            {
                string oid = record["# branch.oid ".Length..];
                headCommit = oid == "(initial)" ? null : oid;
            }
            else if (record.StartsWith("# branch.head ", StringComparison.Ordinal))
            {
                string head = record["# branch.head ".Length..];
                isDetachedHead = head == "(detached)";
                branch = isDetachedHead ? null : head;
            }
            else if (record.StartsWith("# branch.ab ", StringComparison.Ordinal))
            {
                string[] values = record["# branch.ab ".Length..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                foreach (string value in values)
                {
                    if (value.Length < 2)
                    {
                        continue;
                    }

                    if (value[0] == '+'
                        && int.TryParse(value.AsSpan(1), out int parsedAhead))
                    {
                        ahead = parsedAhead;
                    }
                    else if (value[0] == '-'
                             && int.TryParse(value.AsSpan(1), out int parsedBehind))
                    {
                        behind = parsedBehind;
                    }
                }
            }
            else if (record.StartsWith("1 ", StringComparison.Ordinal))
            {
                string statusCode = GetField(record, 1);
                string path = GetTailAfterSpaces(record, 8);
                changes.Add(new FileChange(path, MapStatus(statusCode)));
            }
            else if (record.StartsWith("2 ", StringComparison.Ordinal))
            {
                string renameOrCopy = GetField(record, 8);
                string path = GetTailAfterSpaces(record, 9);
                string? oldPath = ++index < records.Count ? records[index] : null;
                changes.Add(renameOrCopy.StartsWith('C')
                    ? new FileChange(path, FileChangeStatus.Added)
                    : new FileChange(path, FileChangeStatus.Renamed, oldPath));
            }
            else if (record.StartsWith("u ", StringComparison.Ordinal))
            {
                string path = GetTailAfterSpaces(record, 10);
                changes.Add(new FileChange(path, FileChangeStatus.Modified));
                hasConflicts = true;
            }
            else if (record.StartsWith("? ", StringComparison.Ordinal))
            {
                changes.Add(new FileChange(record[2..], FileChangeStatus.Added));
            }
        }

        return new WorkspaceStatus(branch, ahead, behind, changes, hasConflicts, isDetachedHead)
        {
            HeadCommit = headCommit,
        };
    }

    internal static IReadOnlyList<CommitInfo> ParseHistory(string output)
    {
        string[] fields = output.Split('\0');
        var commits = new List<CommitInfo>(fields.Length / 6);
        int index = 0;
        while (index + 5 < fields.Length)
        {
            if (!DateTimeOffset.TryParse(
                    fields[index + 3],
                    System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.RoundtripKind,
                    out DateTimeOffset authorDate))
            {
                break;
            }

            commits.Add(new CommitInfo(
                fields[index],
                fields[index + 1],
                fields[index + 4],
                fields[index + 2],
                authorDate,
                ParseSnapshotKind(fields[index + 5], out string? usedCommit))
            {
                UsedCommit = usedCommit,
            });
            index += 6;
            while (index < fields.Length && fields[index].Length == 0)
            {
                index++;
            }
        }

        return commits;
    }

    internal static IReadOnlyList<FileChange> ParseCommitFiles(string output)
    {
        IReadOnlyList<string> fields = GitCliRunner.SplitNullSeparated(output);
        var changes = new List<FileChange>();
        for (int index = 0; index < fields.Count;)
        {
            string status = fields[index++].Trim();
            if (status.Length == 0 || index >= fields.Count)
            {
                break;
            }

            char statusCode = status[0];
            if (statusCode is 'R' or 'C')
            {
                if (index + 1 >= fields.Count)
                {
                    break;
                }

                string oldPath = fields[index++];
                string path = fields[index++];
                changes.Add(statusCode == 'C'
                    ? new FileChange(path, FileChangeStatus.Added)
                    : new FileChange(path, FileChangeStatus.Renamed, oldPath));
            }
            else
            {
                string path = fields[index++];
                changes.Add(new FileChange(path, MapNameStatus(statusCode)));
            }
        }

        return changes;
    }

    private static string GetField(string record, int fieldIndex)
    {
        string[] fields = record.Split(' ', fieldIndex + 2, StringSplitOptions.None);
        return fields.Length > fieldIndex ? fields[fieldIndex] : string.Empty;
    }

    private static string GetTailAfterSpaces(string record, int spaces)
    {
        int position = -1;
        for (int index = 0; index < spaces; index++)
        {
            position = record.IndexOf(' ', position + 1);
            if (position < 0)
            {
                return string.Empty;
            }
        }

        return record[(position + 1)..];
    }

    private static FileChangeStatus MapStatus(string statusCode)
    {
        if (statusCode.Contains('D'))
        {
            return FileChangeStatus.Deleted;
        }

        if (statusCode.Contains('A'))
        {
            return FileChangeStatus.Added;
        }

        return FileChangeStatus.Modified;
    }

    private async Task<WorkspaceStatus> GetStatusCoreAsync(CancellationToken cancellationToken)
    {
        RepositoryInfo repository = GetRepository();
        IGitCliRunner runner = await GetInstalledRunnerCoreAsync(cancellationToken).ConfigureAwait(false);
        WorkspaceStatus status = await GetStatusCoreAsync(
                repository,
                runner,
                cancellationToken,
                extraPathspecs: null)
            .ConfigureAwait(false);
        if (status.Branch is null
            || (await GetRemotesCoreAsync(cancellationToken).ConfigureAwait(false)).Count == 0)
        {
            return status;
        }

        // Counts stay against origin even when the branch tracks a different remote, but the origin
        // branch is whichever one this branch actually tracks: synthesizing it from the local name
        // answers for an unrelated branch whenever the two names differ.
        string? upstream = await TryGetUpstreamRefAsync(repository, runner, cancellationToken)
            .ConfigureAwait(false);
        if (upstream is not null && upstream.StartsWith(OriginRefPrefix, StringComparison.Ordinal))
        {
            // Porcelain status already counted against this upstream. Avoid starting two more
            // processes and walking the same history again on every background refresh.
            return status;
        }

        string originBranchRef = $"{OriginRefPrefix}{status.Branch}";
        if (!await RefExistsAsync(repository, runner, originBranchRef, cancellationToken)
                .ConfigureAwait(false))
        {
            return status with { Ahead = 0, Behind = 0 };
        }

        GitCommandResult counts = await runner.RunAsync(
            repository,
            ["rev-list", "--left-right", "--count", $"HEAD...{originBranchRef}"],
            GitCommandOptions.Local,
            cancellationToken).ConfigureAwait(false);
        (int ahead, int behind) = ParseAheadBehindCounts(counts.Stdout);
        return status with { Ahead = ahead, Behind = behind };
    }

    private static async Task<string?> TryGetUpstreamRefAsync(
        RepositoryInfo repository,
        IGitCliRunner runner,
        CancellationToken cancellationToken)
    {
        try
        {
            GitCommandResult result = await runner.RunAsync(
                repository,
                ["rev-parse", "--symbolic-full-name", "@{upstream}"],
                GitCommandOptions.Local,
                cancellationToken).ConfigureAwait(false);
            string upstream = result.Stdout.Trim();
            return upstream.Length == 0 ? null : upstream;
        }
        catch (GitOperationException)
        {
            // No upstream configured, which git reports as a failure rather than empty output.
            return null;
        }
    }

    internal Task<bool> HasConfiguredUpstreamAsync(CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        return RunSerializedAsync(
            async () =>
            {
                RepositoryInfo repository = GetRepository();
                IGitCliRunner runner = await GetInstalledRunnerCoreAsync(cancellationToken)
                    .ConfigureAwait(false);
                if (await TryGetUpstreamRefAsync(repository, runner, cancellationToken)
                        .ConfigureAwait(false) is not null)
                {
                    return true;
                }

                // A first push that stopped after setting the branch configuration but before Git recorded the
                // remote-tracking ref still leaves a configured upstream. Read that configuration directly.
                string branchRef;
                try
                {
                    branchRef = (await runner.RunAsync(
                        repository,
                        ["symbolic-ref", "--quiet", "HEAD"],
                        GitCommandOptions.Local,
                        cancellationToken).ConfigureAwait(false)).Stdout.Trim();
                }
                catch (GitOperationException)
                {
                    // A detached HEAD has no branch whose upstream could be configured.
                    return false;
                }

                if (branchRef.Length == 0)
                {
                    return false;
                }

                BranchUpstreamConfiguration? upstream = await TryGetBranchUpstreamConfigurationAsync(
                        repository,
                        runner,
                        branchRef,
                        cancellationToken)
                    .ConfigureAwait(false);
                return upstream is not null;
            },
            cancellationToken);
    }

    private static async Task<IReadOnlyList<string>> GetOriginPushUrlsAsync(
        RepositoryInfo repository, IGitCliRunner runner, CancellationToken cancellationToken)
    {
        try
        {
            GitCommandResult result = await runner.RunAsync(
                repository,
                ["remote", "get-url", "--push", "--all", "origin"],
                GitCommandOptions.Local,
                cancellationToken).ConfigureAwait(false);
            string[] urls = result.Stdout
                .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
                .Select(static line => line.Trim())
                .Where(static line => line.Length > 0)
                .ToArray();
            if (urls.Length == 1 && urls[0] == "origin")
            {
                bool explicitConfig = await HasConfigKeyAsync("remote.origin.pushurl").ConfigureAwait(false)
                    || await HasConfigKeyAsync("remote.origin.url").ConfigureAwait(false);
                if (!explicitConfig)
                    return [];
            }

            return urls;
        }
        catch (GitOperationException)
        {
            return [];
        }

        async Task<bool> HasConfigKeyAsync(string key)
        {
            try
            {
                GitCommandResult check = await runner.RunAsync(
                    repository,
                    ["config", "--get-all", key],
                    GitCommandOptions.Local,
                    cancellationToken).ConfigureAwait(false);
                return !string.IsNullOrWhiteSpace(check.Stdout);
            }
            catch (GitOperationException)
            {
                return false;
            }
        }
    }

    // Verified rather than matched: for-each-ref treats its operand as a pattern, so asking for
    // refs/remotes/origin/foo also succeeds when only refs/remotes/origin/foo/bar exists.
    internal static async Task<bool> RefExistsAsync(
        RepositoryInfo repository,
        IGitCliRunner runner,
        string refName,
        CancellationToken cancellationToken)
    {
        try
        {
            await runner.RunAsync(
                repository,
                ["show-ref", "--verify", "--quiet", refName],
                GitCommandOptions.Local,
                cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (GitOperationException)
        {
            return false;
        }
    }

    private async Task<WorkspaceStatus> GetSnapshotStatusCoreAsync(
        CancellationToken cancellationToken)
    {
        RepositoryInfo repository = GetRepository();
        IGitCliRunner runner = await GetInstalledRunnerCoreAsync(cancellationToken).ConfigureAwait(false);
        return await GetStatusCoreAsync(
                repository,
                runner,
                cancellationToken,
                CreateSnapshotExcludePathspecs(repository))
            .ConfigureAwait(false);
    }

    private static async Task<WorkspaceStatus> GetStatusCoreAsync(
        RepositoryInfo repository,
        IGitCliRunner runner,
        CancellationToken cancellationToken,
        IReadOnlyList<string>? extraPathspecs = null)
    {
        string projectPathspec = extraPathspecs is null
            ? repository.Pathspec
            : CreateSnapshotBasePathspec(repository);
        var arguments = new List<string>
        {
            "status",
            "--porcelain=v2",
            "--branch",
            "--ahead-behind",
            "--untracked-files=all",
            "-z",
            "--",
            projectPathspec,
        };
        if (extraPathspecs is not null)
        {
            arguments.AddRange(extraPathspecs);
        }

        // Status filters each file whose stat data changed, so its time grows with the media.
        GitCommandResult result = await runner.RunAsync(
            repository,
            arguments,
            new GitCommandOptions(
                GitCommandExecutionKind.LocalUnbounded,
                UseLiteralPathspecs: extraPathspecs is null),
            cancellationToken).ConfigureAwait(false);
        WorkspaceStatus status = await LeaveOutSharedFilesAsync(repository, runner, ParseStatus(result.Stdout), cancellationToken)
            .ConfigureAwait(false);
        if (!repository.IsNestedInForeignRepo || status.HasConflicts)
        {
            return status;
        }

        GitCommandResult unmerged = await runner.RunAsync(
            repository,
            ["ls-files", "--unmerged"],
            GitCommandOptions.Local,
            cancellationToken).ConfigureAwait(false);
        return string.IsNullOrWhiteSpace(unmerged.Stdout)
            ? status
            : status with { HasConflicts = true };
    }

    private async Task<IReadOnlyList<CommitInfo>> GetHistoryCoreAsync(
        int skip,
        int take,
        CancellationToken cancellationToken)
    {
        RepositoryInfo repository = GetRepository();
        IGitCliRunner runner = await GetInstalledRunnerCoreAsync(cancellationToken).ConfigureAwait(false);
        GitCommandResult result = await runner.RunAsync(
            repository,
            [
                "-c",
                "trailer.separators=:=",
                "log",
                "--no-show-signature",
                // Without this, a version that nobody uses, as after a choice between those of two computers, is not listed.
                "--full-history",
                "--format=%H%x00%h%x00%an%x00%aI%x00%s%x00%(trailers:key=Beutl-Snapshot,valueonly)%x00",
                "-z",
                $"--skip={skip}",
                "-n",
                take.ToString(System.Globalization.CultureInfo.InvariantCulture),
                "--",
                repository.Pathspec,
            ],
            GitCommandOptions.Local,
            cancellationToken).ConfigureAwait(false);
        IReadOnlyList<CommitInfo> history = ParseHistory(result.Stdout);
        return repository.IsNestedInForeignRepo || ReadShared<SharedHistoryComputers>(repository, SharedHistoryComputers.Path) is not { } computers
            ? history
            :
            [
                .. history.Select(commit => commit with
                {
                    Computer = computers.Find(commit.Sha),
                    UsedComputer = commit.UsedCommit is { } used ? computers.Find(used) : null,
                }),
            ];
    }

    private async Task<IReadOnlyList<FileChange>> GetCommitFilesCoreAsync(
        string sha,
        CancellationToken cancellationToken)
    {
        RepositoryInfo repository = GetRepository();
        IGitCliRunner runner = await GetInstalledRunnerCoreAsync(cancellationToken).ConfigureAwait(false);
        GitCommandResult result = await runner.RunAsync(
            repository,
            [
                "show",
                "--no-show-signature",
                "--first-parent",
                "--name-status",
                "--format=",
                "-z",
                sha,
                "--",
                repository.Pathspec,
            ],
            GitCommandOptions.Local,
            cancellationToken).ConfigureAwait(false);
        return ParseCommitFiles(result.Stdout);
    }

    private async Task<string> GetDiffCoreAsync(
        string sha,
        string? path,
        CancellationToken cancellationToken)
    {
        RepositoryInfo repository = GetRepository();
        IGitCliRunner runner = await GetInstalledRunnerCoreAsync(cancellationToken).ConfigureAwait(false);
        string pathspec = path is null
            ? repository.Pathspec
            : ValidateDiffPath(repository, path);
        GitCommandResult result = await runner.RunAsync(
            repository,
            [
                "show",
                "--no-show-signature",
                "--first-parent",
                "--no-color",
                "--format=",
                "--no-ext-diff",
                "--unified=3",
                sha,
                "--",
                pathspec,
            ],
            GitCommandOptions.Local with { MaxStdoutBytes = MaxDiffBytes },
            cancellationToken).ConfigureAwait(false);
        return result.StdoutTruncated
            ? string.Concat(result.Stdout, DiffTruncationMarker)
            : result.Stdout;
    }

    private async Task<IReadOnlyList<BranchInfo>> GetBranchesCoreAsync(
        CancellationToken cancellationToken)
    {
        RepositoryInfo repository = GetRepository();
        IGitCliRunner runner = await GetInstalledRunnerCoreAsync(cancellationToken).ConfigureAwait(false);
        GitCommandResult result = await runner.RunAsync(
            repository,
            ["for-each-ref", "--format=%(refname)%00%(HEAD)%00%(symref)",
                "refs/heads/", OriginRefPrefix],
            GitCommandOptions.Local,
            cancellationToken).ConfigureAwait(false);
        var locals = new List<BranchInfo>();
        // Branches that so far exist only on origin, the one remote Beutl works with, which git switch also
        // offers to check out. origin/HEAD only names the remote's default branch.
        var remotes = new List<string>();
        foreach (string record in result.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            string[] fields = record.TrimEnd('\r').Split('\0');
            if (fields.Length != 3)
            {
                continue;
            }
            if (fields[0].StartsWith("refs/heads/", StringComparison.Ordinal))
            {
                locals.Add(new BranchInfo(fields[0]["refs/heads/".Length..], fields[1].Trim() == "*"));
            }
            else if (fields[0].StartsWith(OriginRefPrefix, StringComparison.Ordinal) && fields[2].Length == 0)
            {
                remotes.Add(fields[0][OriginRefPrefix.Length..]);
            }
        }

        var localNames = locals.Select(static branch => branch.Name).ToHashSet(StringComparer.Ordinal);
        return [.. locals, .. remotes.Where(name => name.Length > 0 && !localNames.Contains(name))
            .Select(static name => new BranchInfo(name, false, IsRemote: true))];
    }

    private async Task<IReadOnlyList<RemoteInfo>> GetRemotesCoreAsync(
        CancellationToken cancellationToken)
    {
        RepositoryInfo repository = GetRepository();
        IGitCliRunner runner = await GetInstalledRunnerCoreAsync(cancellationToken).ConfigureAwait(false);
        string? url = await GetOriginUrlAsync(repository, runner, cancellationToken).ConfigureAwait(false);
        return url is null ? [] : [new RemoteInfo("origin", url)];
    }

    internal static async Task<string?> GetOriginUrlAsync(
        RepositoryInfo repository, IGitCliRunner runner, CancellationToken cancellationToken)
    {
        try
        {
            string url = await ReadUrlAsync(["remote", "get-url", "origin"]).ConfigureAwait(false);
            if (url.Length == 0)
                return null;
            if (url != "origin")
                return url;

            // A push-only origin has no fetch URL. Git reports the literal remote name
            // for get-url in that case, which is also a valid relative URL if explicit.
            try
            {
                if ((await ReadUrlAsync(["config", "--get", "remote.origin.url"]).ConfigureAwait(false)).Length > 0)
                    return url;
            }
            catch (GitOperationException ex) when (ex.ExitCode == 1)
            {
            }

            return await ReadUrlAsync(["remote", "get-url", "--push", "origin"]).ConfigureAwait(false);
        }
        catch (GitOperationException ex) when (IsMissingRemoteFailure(ex))
        {
            return null;
        }

        async Task<string> ReadUrlAsync(string[] arguments)
            => (await runner.RunAsync(repository, arguments, GitCommandOptions.Local, cancellationToken)
                .ConfigureAwait(false)).Stdout.Trim();
    }

    private static SnapshotKind ParseSnapshotKind(string trailer, out string? usedCommit)
    {
        usedCommit = null;
        string[] values = trailer.Split(
            ['\r', '\n'],
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (values.Length != 1)
        {
            return SnapshotKind.Manual;
        }

        if (values[0].Split(' ') is ["sync", var used])
        {
            usedCommit = used;
            return SnapshotKind.Sync;
        }

        return values[0].ToLowerInvariant() switch
        {
            "manual" => SnapshotKind.Manual,
            "save" => SnapshotKind.Save,
            "close" => SnapshotKind.Close,
            "safety" => SnapshotKind.Safety,
            "restore" => SnapshotKind.Restore,
            "recovery" => SnapshotKind.Recovery,
            "init" => SnapshotKind.Init,
            _ => SnapshotKind.Manual,
        };
    }

    private static bool IsNotRepositoryFailure(GitOperationException exception)
    {
        return exception.Stderr.Contains(
                   "not a git repository",
                   StringComparison.OrdinalIgnoreCase)
               || exception.Stderr.Contains(
                   "not in a git directory",
                   StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsMissingRemoteFailure(GitOperationException exception)
    {
        return exception.Stderr.Contains(
                   "No such remote",
                   StringComparison.OrdinalIgnoreCase)
               || exception.Stderr.Contains(
                   "does not appear to be a git repository",
                   StringComparison.OrdinalIgnoreCase);
    }

    internal static RemoteOpResult MapRemoteFailure(GitOperationException exception)
    {
        string stderr = exception.Stderr;
        if (ContainsAny(
                stderr,
                "non-fast-forward",
                "not possible to fast-forward",
                "fetch first",
                "divergent branches",
                "[rejected]"))
        {
            return new RemoteOpResult.Diverged(stderr);
        }

        if (ContainsAny(
                stderr,
                "authentication failed",
                "permission denied",
                "could not read username",
                "publickey",
                "access denied",
                "authorization failed"))
        {
            return new RemoteOpResult.AuthFailed(Strings.VersionControl_AuthenticationFailed, stderr);
        }

        if (ContainsAny(
                stderr,
                "could not resolve host",
                "failed to connect",
                "network is unreachable",
                "connection timed out",
                "connection refused"))
        {
            return new RemoteOpResult.Offline(stderr);
        }

        return new RemoteOpResult.Failed(stderr);
    }

    private static bool ContainsAny(string value, params string[] candidates)
    {
        foreach (string candidate in candidates)
        {
            if (value.Contains(candidate, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static FileChangeStatus MapNameStatus(char status)
    {
        return status switch
        {
            'A' => FileChangeStatus.Added,
            'D' => FileChangeStatus.Deleted,
            _ => FileChangeStatus.Modified,
        };
    }

    private static string ValidateDiffPath(RepositoryInfo repository, string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        string normalized = NormalizeGitPath(path);
        if (Path.IsPathFullyQualified(path)
            || normalized.StartsWith("/", StringComparison.Ordinal)
            || normalized.Split('/').Any(static segment => segment == ".."))
        {
            throw new ArgumentException("The diff path must be repository-relative.", nameof(path));
        }

        if (repository.Pathspec != "."
            && !string.Equals(normalized, repository.Pathspec, StringComparison.Ordinal)
            && !normalized.StartsWith($"{repository.Pathspec}/", StringComparison.Ordinal))
        {
            throw new ArgumentException(
                "The diff path must be inside the project pathspec.",
                nameof(path));
        }

        return normalized;
    }

    private static (int Ahead, int Behind) ParseAheadBehindCounts(string output)
    {
        string[] values = output.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (values.Length != 2
            || !int.TryParse(values[0], out int ahead)
            || !int.TryParse(values[1], out int behind))
        {
            throw new InvalidOperationException("Git returned invalid ahead/behind counts.");
        }

        return (ahead, behind);
    }
}

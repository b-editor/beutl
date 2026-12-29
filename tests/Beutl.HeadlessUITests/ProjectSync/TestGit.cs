using Beutl.Configuration;
using Beutl.Editor.VersionControl;
using Beutl.Services.ProjectSync;

namespace Beutl.HeadlessUITests.ProjectSync;

// Git as whoever runs the tests has it, without their settings.
internal static class TestGit
{
    private static readonly Dictionary<string, string?> s_environment = new()
    {
        ["GIT_CONFIG_GLOBAL"] = OperatingSystem.IsWindows() ? "NUL" : "/dev/null",
        ["GIT_CONFIG_NOSYSTEM"] = "1",
    };

    private sealed class Probe(bool hasLfs) : IGitInstallationProbe
    {
        public Task<IReadOnlyList<string>> FindOnPathAsync(string executableName, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<string>>(["git"]);

        public Task<bool> HasMacCommandLineToolsAsync(CancellationToken cancellationToken) => Task.FromResult(false);

        public Task<GitProbeResult> RunAsync(string executablePath, IReadOnlyList<string> arguments, CancellationToken cancellationToken)
            => Task.FromResult(string.Join(' ', arguments) switch
            {
                "--version" => new GitProbeResult(0, "git version 2.50.0", ""),
                "lfs version" when hasLfs => new GitProbeResult(0, "git-lfs/3.7.0", ""),
                _ => new GitProbeResult(1, "", "git-lfs unavailable"),
            });

        public bool FileExists(string path) => false;

        public string? GetEnvironmentVariable(string name) => null;
    }

    public static GitInstallationLocator CreateLocator(bool hasLfs) => new(new VersionControlConfig(), new Probe(hasLfs), GitHostPlatform.Linux);

    public static IGitCliRunner CreateRunner(string git) => new GitCliRunner(git, TestLimits.Hang, s_environment);

    // Fails once with a command, as while another program uses the repository.
    public sealed class FailingRunner(IGitCliRunner runner, string command, Action onFailed) : IGitCliRunner
    {
        public Task<GitCommandResult> RunAsync(
            RepositoryInfo repository, IReadOnlyList<string> arguments, GitCommandOptions options, CancellationToken cancellationToken, IProgress<string>? stderrProgress = null)
        {
            if (arguments[0] != command) return runner.RunAsync(repository, arguments, options, cancellationToken, stderrProgress);

            onFailed();
            throw new GitOperationException(128, "fatal: unable to create a file: File exists.");
        }

        public RepositoryLockInfo? GetRecoverableRepositoryLock(RepositoryInfo repository) => runner.GetRecoverableRepositoryLock(repository);
    }

    // Begins to record versions of a project.
    public static Task InitializeAsync(SyncedComputer computer, string file) => UseAsync(computer, file, git => git.InitializeAsync(
        new InitOptions(new RepositoryInfo(Path.GetDirectoryName(file)!, Path.GetDirectoryName(file)!), UseLfsWhenAvailable: false) { Identity = new GitIdentity($"User of {computer.Name}", "user@localhost") },
        CancellationToken.None));

    // As when the user closes the project.
    public static Task CommitAsync(SyncedComputer computer, string file, string message)
        => UseAsync(computer, file, git => git.CommitAllAsync(message, SnapshotKind.Close, CancellationToken.None));

    // The versions as the user sees them, the last one first: the message, and the computer unless it is this one.
    public static async Task<string[]> ReadVersionsAsync(SyncedComputer computer, string file)
        => [.. (await ListVersionsAsync(computer, file)).Select(version => version.Kind == SnapshotKind.Sync
            ? $"= {version.UsedComputer ?? "here"}" : version.Subject + (version.Computer is { } from ? $" ({from})" : ""))];

    public static async Task<IReadOnlyList<CommitInfo>> ListVersionsAsync(SyncedComputer computer, string file)
    {
        IReadOnlyList<CommitInfo> versions = [];
        if (ProjectHistory.IsThere(file)) await UseAsync(computer, file, async git => versions = await git.GetHistoryAsync(0, 50, CancellationToken.None));
        return versions;
    }

    // What the user is told to be changed since the last version.
    public static async Task<string[]> ReadChangesAsync(SyncedComputer computer, string file)
    {
        string[] changes = [];
        await UseAsync(computer, file, async git => changes = [.. (await git.GetStatusAsync(CancellationToken.None)).Changes.Select(change => $"{change.Status} {change.Path}")]);
        return changes;
    }

    // As when the user brings a version back, with the project closed meanwhile.
    public static async Task RestoreAsync(SyncedComputer computer, string file, string commit)
    {
        await UseAsync(computer, file, git => ((IProjectVersionControlBackend)git).ExecuteExclusiveAsync(
            transaction => transaction.RestoreProjectTreeAsync(commit, "restored", SnapshotKind.Restore, CancellationToken.None), CancellationToken.None));
        await computer.OpenAsync(file);
        await CloseAsync(computer, file);
    }

    // The computer knows what was changed once this is over.
    public static async Task CloseAsync(SyncedComputer computer, string file)
    {
        computer.Close(file);
        await computer.Sync.LookAsync(file);
    }

    public static async Task UseAsync(SyncedComputer computer, string file, Func<GitCliVersionControlService, Task> use)
    {
        using ProjectHistory history = (await ProjectHistory.OpenAsync(file, CreateLocator(computer.Drive.Services.HasGitLfs), CreateRunner, CancellationToken.None))!;
        await use(history.Git);
    }
}

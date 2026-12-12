using Beutl.Editor.VersionControl;
using Beutl.Language;

namespace Beutl.UnitTests.Editor.VersionControl;

[TestFixture]
public sealed class PruneLocalLfsTests : RealGitTestRepository
{
    [Test]
    public async Task Local_cleanup_requests_remote_verification_without_changing_history()
    {
        await PrepareAsync();
        string before = (await RunGitAsync("show-ref")).Stdout;
        string reflog = (await RunGitAsync("reflog", "show", "--all")).Stdout;
        var runner = new PruneRunner(Runner);
        using var service = CreateService(runner);

        Assert.That(await service.PruneLocalLfsAsync(CancellationToken.None), Is.TypeOf<RemoteOpResult.Success>());
        Assert.Multiple(() =>
        {
            Assert.That(runner.PruneArguments, Does.Contain("--verify-remote").And.Contain("--verify-unreachable")
                .And.Contain("--when-unverified=halt").And.Not.Contain("--force"));
            Assert.That(runner.PruneArguments, Does.Contain("lfs.pruneremotetocheck=origin"));
        });
        Assert.That((await RunGitAsync("show-ref")).Stdout, Is.EqualTo(before));
        Assert.That((await RunGitAsync("reflog", "show", "--all")).Stdout, Is.EqualTo(reflog));
    }

    [Test]
    public async Task Shared_storage_and_non_http_endpoints_are_never_pruned()
    {
        await PrepareAsync();
        var runner = new PruneRunner(Runner);
        using var service = CreateService(runner);

        await RunGitAsync("config", "lfs.storage", CreateTemporaryDirectory());
        Assert.That(await service.PruneLocalLfsAsync(CancellationToken.None),
            Is.EqualTo(new RemoteOpResult.Failed(Strings.VersionControl_PruneLocalLfsShared)));
        await RunGitAsync("config", "--unset", "lfs.storage");
        runner.Endpoint = "file:///tmp/shared";
        Assert.That(await service.PruneLocalLfsAsync(CancellationToken.None),
            Is.EqualTo(new RemoteOpResult.Failed(Strings.VersionControl_PruneLocalLfsUnsupportedEndpoint)));
        Assert.That(runner.PruneArguments, Is.Null);
    }

    [Test]
    public async Task An_unverified_object_surfaces_an_error_without_an_unverified_retry()
    {
        await PrepareAsync();
        var runner = new PruneRunner(Runner) { RejectPrune = true };
        using var service = CreateService(runner);

        Assert.That(await service.PruneLocalLfsAsync(CancellationToken.None),
            Is.EqualTo(new RemoteOpResult.Failed("Could not verify an LFS object on origin.")));
        Assert.That(runner.PruneCalls, Is.EqualTo(1));
    }

    private async Task PrepareAsync()
    {
        await CommitFileAsync("project.txt", "scene", "First version");
        await RunGitAsync("remote", "add", "origin", "https://example.invalid/repo.git");
        await RunGitAsync("config", "filter.lfs.clean", "git-lfs clean -- %f");
        await RunGitAsync("config", "filter.lfs.smudge", "git-lfs smudge -- %f");
        await RunGitAsync("config", "filter.lfs.process", "git-lfs filter-process");
        string hooks = Path.Combine(Root, ".git", "hooks");
        Directory.CreateDirectory(hooks);
        foreach (string hook in new[] { "pre-push", "post-checkout", "post-commit", "post-merge" })
        {
            string path = Path.Combine(hooks, hook);
            await File.WriteAllTextAsync(path, $"#!/bin/sh\ntrue || git lfs {hook}\n");
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    private GitCliVersionControlService CreateService(IGitCliRunner runner)
        => new(CreateInstalledLocator(lfsInstalled: true), Repository, watcher: null, _ => runner);

    private sealed class PruneRunner(IGitCliRunner inner) : DelegatingGitCliRunner(inner)
    {
        public string Endpoint { get; set; } = "https://example.invalid/repo.git/info/lfs";
        public bool RejectPrune { get; init; }
        public IReadOnlyList<string>? PruneArguments { get; private set; }
        public int PruneCalls { get; private set; }

        public override Task<GitCommandResult> RunAsync(
            RepositoryInfo repository, IReadOnlyList<string> arguments, GitCommandOptions options,
            CancellationToken cancellationToken, IProgress<string>? stderrProgress = null)
        {
            if (GetGitSubcommand(arguments) == "lfs" && arguments[^1] == "env")
                return Task.FromResult(new GitCommandResult(0, $"Endpoint={Endpoint} (auth=none)\n", string.Empty));
            if (GetGitSubcommand(arguments) == "lfs" && arguments.Contains("prune"))
            {
                PruneCalls++;
                PruneArguments = [.. arguments];
                return RejectPrune
                    ? Task.FromException<GitCommandResult>(new GitOperationException(1, "Could not verify an LFS object on origin."))
                    : Task.FromResult(new GitCommandResult(0, string.Empty, string.Empty));
            }

            return base.RunAsync(repository, arguments, options, cancellationToken, stderrProgress);
        }
    }
}

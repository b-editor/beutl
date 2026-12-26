using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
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
            Assert.That(
                runner.PruneArguments,
                Does.Contain("--verify-remote")
                    .And.Contain("--verify-unreachable")
                    .And.Contain("--when-unverified=halt")
                    .And.Not.Contain("--force")
            );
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
        Assert.That(
            await service.PruneLocalLfsAsync(CancellationToken.None),
            Is.EqualTo(new RemoteOpResult.Failed(Strings.VersionControl_PruneLocalLfsShared))
        );
        await RunGitAsync("config", "--unset", "lfs.storage");
        runner.Endpoint = "file:///tmp/shared";
        Assert.That(
            await service.PruneLocalLfsAsync(CancellationToken.None),
            Is.EqualTo(new RemoteOpResult.Failed(Strings.VersionControl_PruneLocalLfsUnsupportedEndpoint))
        );
        Assert.That(runner.PruneArguments, Is.Null);
    }

    [Test]
    public async Task An_unverified_object_surfaces_an_error_without_an_unverified_retry()
    {
        await PrepareAsync();
        var runner = new PruneRunner(Runner) { RejectPrune = true };
        using var service = CreateService(runner);

        Assert.That(
            await service.PruneLocalLfsAsync(CancellationToken.None),
            Is.EqualTo(new RemoteOpResult.Failed("Could not verify an LFS object on origin."))
        );
        Assert.That(runner.PruneCalls, Is.EqualTo(1));
    }

    [Test]
    public async Task Old_git_lfs_reports_an_upgrade_instead_of_pruning()
    {
        await PrepareAsync();
        var runner = new PruneRunner(Runner) { Version = "git-lfs/3.4.1 (GitHub)" };
        using var service = CreateService(runner);
        Assert.That(
            await service.PruneLocalLfsAsync(CancellationToken.None),
            Is.EqualTo(new RemoteOpResult.Failed(Strings.VersionControl_PruneLocalLfsUpgrade))
        );
        Assert.That(runner.PruneCalls, Is.Zero);
    }

    [Test]
    public async Task Real_cleanup_keeps_an_unverified_object_then_prunes_its_verified_copy()
    {
        try
        {
            string version = (await RunGitAsync("lfs", "version")).Stdout;
            if (!GitCliVersionControlService.SupportsVerifiedLfsPrune(version))
                Assert.Ignore("This fixture needs Git LFS 3.5 or newer.");
        }
        catch (GitOperationException)
        {
            Assert.Ignore("Git LFS is not installed.");
        }

        await PrepareAsync();
        using var reservation = new TcpListener(IPAddress.Loopback, 0);
        reservation.Start();
        int port = ((IPEndPoint)reservation.LocalEndpoint).Port;
        reservation.Stop();

        string url = $"http://127.0.0.1:{port}";
        using var listener = new HttpListener();
        listener.Prefixes.Add(url + "/");
        listener.Start();
        await RunGitAsync("remote", "set-url", "origin", url + "/repo.git");
        await RunGitAsync("config", "lfs.url", url);
        byte[] contents = "unreachable local test media"u8.ToArray();
        string oid = Convert.ToHexStringLower(SHA256.HashData(contents));
        string folder = Path.Combine(Root, ".git", "lfs", "objects", oid[..2], oid[2..4]);
        Directory.CreateDirectory(folder);
        string cached = Path.Combine(folder, oid);
        await File.WriteAllBytesAsync(cached, contents);
        string before = (await RunGitAsync("show-ref")).Stdout;
        string reflog = (await RunGitAsync("reflog", "show", "--all")).Stdout;

        using var service = CreateService(Runner);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        await Task.WhenAll(
            ReplyAsync(available: false),
            ExpectAsync<RemoteOpResult.Failed>(service.PruneLocalLfsAsync(timeout.Token))
        );
        Assert.That(await File.ReadAllBytesAsync(cached), Is.EqualTo(contents));

        await Task.WhenAll(
            ReplyAsync(available: true),
            ExpectAsync<RemoteOpResult.Success>(service.PruneLocalLfsAsync(timeout.Token))
        );
        Assert.That(File.Exists(cached), Is.False);
        Assert.That((await RunGitAsync("show-ref")).Stdout, Is.EqualTo(before));
        Assert.That((await RunGitAsync("reflog", "show", "--all")).Stdout, Is.EqualTo(reflog));

        async Task ReplyAsync(bool available)
        {
            HttpListenerContext context = await listener.GetContextAsync().WaitAsync(timeout.Token);
            await using Stream body = context.Request.InputStream;
            using var response = context.Response;
            using JsonDocument json = await JsonDocument.ParseAsync(body, cancellationToken: timeout.Token);
            var request = json.RootElement;
            Assert.That(context.Request.Url?.AbsolutePath, Is.EqualTo("/objects/batch"));
            Assert.That(request.GetProperty("operation").GetString(), Is.EqualTo("download"));
            Assert.That(request.GetProperty("objects")[0].GetProperty("oid").GetString(), Is.EqualTo(oid));
            object item = available
                ? new
                {
                    oid,
                    size = contents.Length,
                    actions = new { download = new { href = url + "/media/" + oid } },
                }
                : new
                {
                    oid,
                    size = contents.Length,
                    error = new { code = 404, message = "Missing" },
                };
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(new { transfer = "basic", objects = new[] { item } });
            response.ContentType = "application/vnd.git-lfs+json";
            response.ContentLength64 = bytes.Length;
            await response.OutputStream.WriteAsync(bytes, timeout.Token);
        }

        static async Task ExpectAsync<T>(Task<RemoteOpResult> operation) =>
            Assert.That(await operation, Is.TypeOf<T>());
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

    private GitCliVersionControlService CreateService(IGitCliRunner runner) =>
        new(CreateInstalledLocator(lfsInstalled: true), Repository, watcher: null, _ => runner);

    private sealed class PruneRunner(IGitCliRunner inner) : DelegatingGitCliRunner(inner)
    {
        public string Version { get; init; } = "git-lfs/3.6.1 (GitHub)";
        public string Endpoint { get; set; } = "https://example.invalid/repo.git/info/lfs";
        public bool RejectPrune { get; init; }
        public IReadOnlyList<string>? PruneArguments { get; private set; }
        public int PruneCalls { get; private set; }

        public override Task<GitCommandResult> RunAsync(
            RepositoryInfo repository,
            IReadOnlyList<string> arguments,
            GitCommandOptions options,
            CancellationToken cancellationToken,
            IProgress<string>? stderrProgress = null
        )
        {
            if (GetGitSubcommand(arguments) == "lfs" && arguments[^1] == "version")
                return Task.FromResult(new GitCommandResult(0, Version, string.Empty));
            if (GetGitSubcommand(arguments) == "lfs" && arguments[^1] == "env")
                return Task.FromResult(new GitCommandResult(0, $"Endpoint={Endpoint} (auth=none)\n", string.Empty));
            if (GetGitSubcommand(arguments) == "lfs" && arguments.Contains("prune"))
            {
                PruneCalls++;
                PruneArguments = [.. arguments];
                return RejectPrune
                    ? Task.FromException<GitCommandResult>(
                        new GitOperationException(1, "Could not verify an LFS object on origin.")
                    )
                    : Task.FromResult(new GitCommandResult(0, string.Empty, string.Empty));
            }

            return base.RunAsync(repository, arguments, options, cancellationToken, stderrProgress);
        }
    }
}

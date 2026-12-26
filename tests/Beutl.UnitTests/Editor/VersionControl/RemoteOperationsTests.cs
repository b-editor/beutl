using System.Reflection;
using System.Text.Json.Nodes;
using Beutl.Editor;
using Beutl.Editor.VersionControl;
using Beutl.Language;

namespace Beutl.UnitTests.Editor.VersionControl;

[TestFixture]
[Parallelizable(ParallelScope.Self)]
public sealed class RemoteOperationsTests : RealGitTestRepository
{
    [Test]
    public async Task Hosted_connection_checks_all_effective_push_destinations_before_changing_origin()
    {
        const string original = "https://example.invalid/other.git";
        const string selected = "https://git.example.invalid/api/v3/git/a3a8927c-bcf4-4f6e-91f4-64897320378e.git";
        await RunGitAsync("remote", "add", "origin", original);
        using var service = CreateService();
        GitRemoteUrl remote = GitRemoteUrl.WithHostedCredentials(new Uri(selected), "example-token");
        string rewrite = $"url.{original}.pushInsteadOf";
        await RunGitAsync("config", "--local", rewrite, selected);
        await AssertPushDestinationMismatchAsync();
        await RunGitAsync("config", "--local", "--unset", rewrite);

        await RunGitAsync("config", "--add", "remote.origin.pushurl", selected);
        await RunGitAsync("config", "--add", "remote.origin.pushurl", original);
        await AssertPushDestinationMismatchAsync();

        await service.SetRemoteAsync("https://example.invalid/custom.git", CancellationToken.None);
        Assert.That(
            (await RunGitAsync("remote", "get-url", "--push", "--all", "origin")).Stdout.Split(
                ['\r', '\n'],
                StringSplitOptions.RemoveEmptyEntries
            ),
            Is.EqualTo(new[] { selected, original })
        );

        async Task AssertPushDestinationMismatchAsync()
        {
            var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                service.SetRemoteAsync(remote, original, CancellationToken.None)
            );
            Assert.That(failure!.Message, Is.EqualTo(Strings.HostedGit_PushDestinationMismatch));
            Assert.That(
                (await RunGitAsync("config", "--get", "remote.origin.url")).Stdout.Trim(),
                Is.EqualTo(original)
            );
        }
    }

    // Storing a credential fails: a folder stands where the cache wants its socket.
    private async Task BlockCredentialCacheAsync()
    {
        // Git runs the helper in a shell, to which a backslash is an escape.
        string socket = Path.Combine(Root, "credential-socket").Replace('\\', '/');
        Directory.CreateDirectory(socket);
        await RunGitAsync("config", "--local", "credential.helper", $"cache --socket {socket} --timeout=3600");
    }

    [Test]
    public async Task Hosted_connection_does_not_reject_removed_local_origin_urls()
    {
        const string original = "https://example.invalid/other.git";
        const string selected = "https://git.example.invalid/api/v3/git/a3a8927c-bcf4-4f6e-91f4-64897320378e.git";
        await RunGitAsync("remote", "add", "origin", original);
        await BlockCredentialCacheAsync();
        using var service = CreateService();
        GitRemoteUrl remote = GitRemoteUrl.WithHostedCredentials(new Uri(selected), "example-token");

        await Assert.ThrowsAsync<GitCredentialStorageException>(() =>
            service.SetRemoteAsync(remote, original, CancellationToken.None)
        );

        Assert.That((await RunGitAsync("remote", "get-url", "origin")).Stdout.Trim(), Is.EqualTo(original));
    }

    [Test]
    public async Task Hosted_connection_checks_origin_urls_from_included_configuration()
    {
        const string selected = "https://git.example.invalid/api/v3/git/a3a8927c-bcf4-4f6e-91f4-64897320378e.git";
        const string extra = "https://example.invalid/other.git";
        await RunGitAsync("remote", "add", "origin", selected);
        string includePath = Path.Combine(Root, "extra.gitconfig");
        await File.WriteAllTextAsync(includePath, $"[remote \"origin\"]\n\turl = {extra}\n");
        await RunGitAsync("config", "--local", "include.path", includePath);
        using var service = CreateService();
        GitRemoteUrl remote = GitRemoteUrl.WithHostedCredentials(new Uri(selected), "example-token");
        string expectedOrigin = (await RunGitAsync("remote", "get-url", "origin")).Stdout.Trim();

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.SetRemoteAsync(remote, expectedOrigin, CancellationToken.None)
        );
        string originAfter = (await RunGitAsync("remote", "get-url", "origin")).Stdout.Trim();

        Assert.Multiple(() =>
        {
            Assert.That(failure!.Message, Is.EqualTo(Strings.HostedGit_PushDestinationMismatch));
            Assert.That(originAfter, Is.EqualTo(expectedOrigin));
        });
    }

    [Test]
    public async Task Hosted_connection_checks_included_origin_urls_after_empty_local_values()
    {
        const string selected = "https://git.example.invalid/api/v3/git/a3a8927c-bcf4-4f6e-91f4-64897320378e.git";
        const string extra = "https://example.invalid/other.git";
        await RunGitAsync("remote", "add", "origin", selected);
        await RunGitAsync("config", "--local", "--add", "remote.origin.url", "");
        string includePath = Path.Combine(Root, "extra.gitconfig");
        await File.WriteAllTextAsync(includePath, $"[remote \"origin\"]\n\turl = {extra}\n");
        await RunGitAsync("config", "--local", "include.path", includePath);
        using var service = CreateService();
        GitRemoteUrl remote = GitRemoteUrl.WithHostedCredentials(new Uri(selected), "example-token");
        string expectedOrigin = (await RunGitAsync("remote", "get-url", "origin")).Stdout.Trim();

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.SetRemoteAsync(remote, expectedOrigin, CancellationToken.None)
        );
        string originAfter = (await RunGitAsync("remote", "get-url", "origin")).Stdout.Trim();

        Assert.Multiple(() =>
        {
            Assert.That(failure!.Message, Is.EqualTo(Strings.HostedGit_PushDestinationMismatch));
            Assert.That(originAfter, Is.EqualTo(expectedOrigin));
        });
    }

    [Test]
    public async Task Hosted_connection_without_origin_checks_the_proposed_url()
    {
        const string selected = "https://git.example.invalid/api/v3/git/a3a8927c-bcf4-4f6e-91f4-64897320378e.git";
        await BlockCredentialCacheAsync();
        using var service = CreateService();
        GitRemoteUrl remote = GitRemoteUrl.WithHostedCredentials(new Uri(selected), "example-token");

        await Assert.ThrowsAsync<GitCredentialStorageException>(() =>
            service.SetRemoteAsync(remote, null, CancellationToken.None)
        );

        Assert.That((await RunGitAsync("remote")).Stdout.Trim(), Is.Empty);
    }

    [Test]
    public async Task Canceled_hosted_reconnect_restores_the_previous_credential_configuration()
    {
        const string url = "https://git.example.invalid/api/v3/git/a3a8927c-bcf4-4f6e-91f4-64897320378e.git";
        const string token = "example-reconnect-token";
        string prefix = $"credential.{url}.";
        await RunGitAsync("remote", "add", "origin", url);
        await RunGitAsync("config", "--local", "--add", prefix + "username", "previous-user");
        await RunGitAsync("config", "--local", "--add", prefix + "helper", "cache --timeout=700");
        await RunGitAsync("config", "--local", "--add", prefix + "helper", "");
        await RunGitAsync("config", "--local", "--add", prefix + "helper", "osxkeychain");

        using var cancellation = new CancellationTokenSource();
        GitRemoteUrl remote = GitRemoteUrl.WithHostedCredentials(new Uri(url), token);
        using var service = CreateService(runner: new CancelHostedReconnectRunner(Runner, remote, token, cancellation));
        await Assert.CatchAsync<OperationCanceledException>(() =>
            service.SetRemoteAsync(remote, url, cancellation.Token)
        );

        Assert.That(
            (await RunGitAsync("config", "--local", "--get", prefix + "username")).Stdout.Trim(),
            Is.EqualTo("previous-user")
        );
        Assert.That(
            (await RunGitAsync("config", "--local", "--null", "--get-all", prefix + "helper")).Stdout,
            Is.EqualTo("cache --timeout=700\0\0osxkeychain\0")
        );
        await Assert.ThrowsAsync<GitOperationException>(() =>
            RunGitAsync("config", "--local", "--get", prefix + "useHttpPath")
        );

        await service.SetRemoteAsync(remote, url, CancellationToken.None);
        Assert.That(
            (await RunGitAsync("config", "--local", "--get", prefix + "username")).Stdout.Trim(),
            Is.EqualTo(remote.Username)
        );
    }

    [Test]
    public async Task Push_only_origin_is_detected_and_protected_from_an_implicit_replacement()
    {
        const string original = "https://example.invalid/push.git";
        await RunGitAsync("config", "remote.origin.pushurl", original);
        using var service = new GitCliVersionControlService(CreateInstalledLocator(), Repository, watcher: null, _ =>
            Runner
        );

        Assert.That(
            await service.GetRemotesAsync(CancellationToken.None),
            Is.EqualTo(new[] { new RemoteInfo("origin", original) })
        );
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.SetRemoteAsync(
                GitRemoteUrl.Parse("https://example.invalid/other.git"),
                expectedOrigin: null,
                CancellationToken.None
            )
        );
        Assert.That(
            (await RunGitAsync("config", "--get", "remote.origin.pushurl")).Stdout.Trim(),
            Is.EqualTo(original)
        );
        await Assert.ThrowsAsync<GitOperationException>(() => RunGitAsync("config", "--get", "remote.origin.url"));
    }

    [Test]
    public async Task SetRemote_and_push_publish_head_with_progress_and_upstream()
    {
        await CommitFileAsync("project.bep", "initial\n", "initial");
        string remoteRoot = await CreateBareRemoteAsync();
        using var service = CreateService();
        var progress = new RecordingProgress();

        await service.SetRemoteAsync(remoteRoot, CancellationToken.None);
        RemoteOpResult result = await service.PushAsync(progress, CancellationToken.None);
        IReadOnlyList<RemoteInfo> remotes = await service.GetRemotesAsync(CancellationToken.None);
        string upstream = (
            await RunGitAsync("for-each-ref", "--format=%(upstream:short)", "refs/heads/main")
        ).Stdout.Trim();
        string localHead = (await RunGitAsync("rev-parse", "HEAD")).Stdout.Trim();
        string remoteHead = await ReadRemoteHeadAsync(remoteRoot);

        Assert.Multiple(() =>
        {
            Assert.That(result, Is.TypeOf<RemoteOpResult.Success>());
            Assert.That(remotes, Is.EqualTo(new[] { new RemoteInfo("origin", remoteRoot) }));
            Assert.That(upstream, Is.EqualTo("origin/main"));
            Assert.That(remoteHead, Is.EqualTo(localHead));
            Assert.That(progress.Messages, Is.Not.Empty);
        });
    }

    [Test]
    public async Task Hosted_push_retries_once_after_a_transient_LFS_failure()
    {
        await CommitFileAsync("project.bep", "initial\n", "initial");
        string remoteRoot = await CreateBareRemoteAsync();
        const string hostedUrl = "https://beutl.beditor.net/api/v3/git/a3a8927c-bcf4-4f6e-91f4-64897320378e.git";
        await RunGitAsync("remote", "add", "origin", hostedUrl);
        await RunGitAsync("remote", "set-url", "--add", "--push", "origin", remoteRoot);
        var runner = new FirstPushRejectedRunner(
            CreateRunner(),
            """
            error transferring "563b57327630e2e6bf7f4e3e40447406c5fafb39d5c98ab50e61127e42c41747": [2] Hosted Git did not accept an LFS part (connection reset)
            error: failed to push some refs to 'https://beutl.beditor.net/api/v3/git/a3a8927c-bcf4-4f6e-91f4-64897320378e.git'
            """,
            reportedPushUrl: hostedUrl
        );
        using var service = CreateService(runner: runner);

        RemoteOpResult result = await service.PushAsync(progress: null, CancellationToken.None);
        string localHead = (await RunGitAsync("rev-parse", "HEAD")).Stdout.Trim();
        string remoteHead = await ReadRemoteHeadAsync(remoteRoot);

        Assert.Multiple(() =>
        {
            Assert.That(result, Is.TypeOf<RemoteOpResult.Success>());
            Assert.That(runner.PushArguments, Has.Count.EqualTo(2));
            Assert.That(runner.PushArguments[1][^1], Is.EqualTo($"{localHead}:refs/heads/main"));
            Assert.That(remoteHead, Is.EqualTo(localHead));
        });
    }

    [Test]
    public async Task Hosted_push_retries_once_after_a_transient_LFS_upload_status()
    {
        await CommitFileAsync("project.bep", "initial\n", "initial");
        string remoteRoot = await CreateBareRemoteAsync();
        const string hostedUrl = "https://beutl.beditor.net/api/v3/git/a3a8927c-bcf4-4f6e-91f4-64897320378e.git";
        await RunGitAsync("remote", "add", "origin", hostedUrl);
        await RunGitAsync("remote", "set-url", "--add", "--push", "origin", remoteRoot);
        var runner = new FirstPushRejectedRunner(
            CreateRunner(),
            """error transferring "563b": [2] Hosted Git rejected the LFS upload: HTTP 503 ServiceUnavailable""",
            reportedPushUrl: hostedUrl
        );
        using var service = CreateService(runner: runner);

        RemoteOpResult result = await service.PushAsync(progress: null, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(result, Is.TypeOf<RemoteOpResult.Success>());
            Assert.That(runner.PushArguments, Has.Count.EqualTo(2));
        });
    }

    [Test]
    public async Task Non_hosted_push_does_not_retry_a_transient_LFS_failure()
    {
        await CommitFileAsync("project.bep", "initial\n", "initial");
        string remoteRoot = await CreateBareRemoteAsync();
        await RunGitAsync("remote", "add", "origin", remoteRoot);
        var runner = new FirstPushRejectedRunner(
            CreateRunner(),
            """error transferring "563b": [2] Hosted Git did not accept an LFS part"""
        );
        using var service = CreateService(runner: runner);

        RemoteOpResult result = await service.PushAsync(progress: null, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(result, Is.TypeOf<RemoteOpResult.Failed>());
            Assert.That(runner.PushArguments, Has.Count.EqualTo(1));
        });
    }

    [Test]
    public async Task Hosted_push_does_not_retry_a_rejected_LFS_upload()
    {
        await CommitFileAsync("project.bep", "initial\n", "initial");
        string remoteRoot = await CreateBareRemoteAsync();
        const string hostedUrl = "https://beutl.beditor.net/api/v3/git/a3a8927c-bcf4-4f6e-91f4-64897320378e.git";
        await RunGitAsync("remote", "add", "origin", hostedUrl);
        await RunGitAsync("remote", "set-url", "--add", "--push", "origin", remoteRoot);
        var runner = new FirstPushRejectedRunner(
            CreateRunner(),
            """error transferring "563b": [2] Hosted Git rejected the LFS upload: HTTP 422 LFS SHA-256 mismatch""",
            reportedPushUrl: hostedUrl
        );
        using var service = CreateService(runner: runner);

        RemoteOpResult result = await service.PushAsync(progress: null, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(result, Is.TypeOf<RemoteOpResult.Failed>());
            Assert.That(((RemoteOpResult.Failed)result).Stderr, Does.Contain("HTTP 422"));
            Assert.That(runner.PushArguments, Has.Count.EqualTo(1));
        });
    }

    [Test]
    public async Task Hosted_push_retries_after_an_advertised_Git_origin()
    {
        await CommitFileAsync("project.bep", "initial\n", "initial");
        string remoteRoot = await CreateBareRemoteAsync();
        const string advertised = "https://git.example.invalid/api/v3/git/a3a8927c-bcf4-4f6e-91f4-64897320378e.git";
        await RunGitAsync("remote", "add", "origin", advertised);
        await RunGitAsync("remote", "set-url", "--add", "--push", "origin", remoteRoot);
        // An empty push URL listing makes the service fall back to the advertised fetch origin.
        var runner = new FirstPushRejectedRunner(
            CreateRunner(),
            """error transferring "563b": [2] Hosted Git did not accept an LFS part""",
            reportedPushUrl: ""
        );
        using var service = CreateService(runner: runner);

        RemoteOpResult result = await service.PushAsync(progress: null, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(result, Is.TypeOf<RemoteOpResult.Success>());
            Assert.That(runner.PushArguments, Has.Count.EqualTo(2));
        });
    }

    [Test]
    public async Task Hosted_push_does_not_retry_when_the_effective_push_url_is_not_hosted()
    {
        await CommitFileAsync("project.bep", "initial\n", "initial");
        string remoteRoot = await CreateBareRemoteAsync();
        const string hostedUrl = "https://beutl.beditor.net/api/v3/git/a3a8927c-bcf4-4f6e-91f4-64897320378e.git";
        await RunGitAsync("remote", "add", "origin", hostedUrl);
        await RunGitAsync("remote", "set-url", "--add", "--push", "origin", remoteRoot);
        // The real push URL is the local bare path; the hosted fetch URL must not enable the retry.
        var runner = new FirstPushRejectedRunner(
            CreateRunner(),
            """error transferring "563b": [2] Hosted Git did not accept an LFS part"""
        );
        using var service = CreateService(runner: runner);

        RemoteOpResult result = await service.PushAsync(progress: null, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(result, Is.TypeOf<RemoteOpResult.Failed>());
            Assert.That(runner.PushArguments, Has.Count.EqualTo(1));
        });
    }

    [Test]
    public async Task Non_hosted_fetch_with_a_hosted_push_url_retries()
    {
        await CommitFileAsync("project.bep", "initial\n", "initial");
        string remoteRoot = await CreateBareRemoteAsync();
        await RunGitAsync("remote", "add", "origin", remoteRoot);
        await RunGitAsync("remote", "set-url", "--add", "--push", "origin", remoteRoot);
        const string hostedPushUrl = "https://git.example.invalid/api/v3/git/a3a8927c-bcf4-4f6e-91f4-64897320378e.git";
        var runner = new FirstPushRejectedRunner(
            CreateRunner(),
            """error transferring "563b": [2] Hosted Git did not accept an LFS part""",
            reportedPushUrl: hostedPushUrl
        );
        using var service = CreateService(runner: runner);

        RemoteOpResult result = await service.PushAsync(progress: null, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(result, Is.TypeOf<RemoteOpResult.Success>());
            Assert.That(runner.PushArguments, Has.Count.EqualTo(2));
        });
    }

    [Test]
    public async Task Hosted_push_does_not_retry_when_a_permanent_LFS_failure_accompanies_a_transient_one()
    {
        await CommitFileAsync("project.bep", "initial\n", "initial");
        string remoteRoot = await CreateBareRemoteAsync();
        const string hostedUrl = "https://beutl.beditor.net/api/v3/git/a3a8927c-bcf4-4f6e-91f4-64897320378e.git";
        await RunGitAsync("remote", "add", "origin", hostedUrl);
        await RunGitAsync("remote", "set-url", "--add", "--push", "origin", remoteRoot);
        var runner = new FirstPushRejectedRunner(
            CreateRunner(),
            """
            error transferring "a": [2] Hosted Git rejected the LFS upload: HTTP 422 LFS SHA-256 mismatch
            error transferring "b": [2] Hosted Git did not accept an LFS part
            """,
            reportedPushUrl: hostedUrl
        );
        using var service = CreateService(runner: runner);

        RemoteOpResult result = await service.PushAsync(progress: null, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(result, Is.TypeOf<RemoteOpResult.Failed>());
            Assert.That(runner.PushArguments, Has.Count.EqualTo(1));
        });
    }

    [Test]
    public async Task Hosted_push_does_not_retry_a_quota_failure()
    {
        await CommitFileAsync("project.bep", "initial\n", "initial");
        string remoteRoot = await CreateBareRemoteAsync();
        const string hostedUrl = "https://beutl.beditor.net/api/v3/git/a3a8927c-bcf4-4f6e-91f4-64897320378e.git";
        await RunGitAsync("remote", "add", "origin", hostedUrl);
        await RunGitAsync("remote", "set-url", "--add", "--push", "origin", remoteRoot);
        var runner = new FirstPushRejectedRunner(
            CreateRunner(),
            """
            error transferring "a": [2] Hosted Git did not accept an LFS part (HTTP 429)
            error: batch response: Account storage quota exceeded
            """,
            reportedPushUrl: hostedUrl
        );
        using var service = CreateService(runner: runner);

        RemoteOpResult result = await service.PushAsync(progress: null, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(result, Is.TypeOf<RemoteOpResult.Failed>());
            Assert.That(runner.PushArguments, Has.Count.EqualTo(1));
        });
    }

    [Test]
    public async Task HasConfiguredUpstream_rejects_a_valueless_remote_entry()
    {
        await RunGitAsync("config", "--local", "branch.main.remote", "origin");
        await RunGitAsync("config", "--local", "branch.main.merge", "refs/heads/main");
        await File.AppendAllTextAsync(Path.Combine(Root, ".git", "config"), "\tremote\n");
        using var service = CreateService();

        Assert.That(await service.HasConfiguredUpstreamAsync(CancellationToken.None), Is.False);
    }

    [Test]
    public async Task Push_repairs_a_half_written_upstream()
    {
        await CommitFileAsync("project.bep", "initial\n", "initial");
        string remoteRoot = await CreateBareRemoteAsync();
        using var service = CreateService();
        await service.SetRemoteAsync(remoteRoot, CancellationToken.None);
        await RunGitAsync("config", "--local", "branch.main.remote", "origin");

        RemoteOpResult result = await service.PushAsync(progress: null, CancellationToken.None);
        string remote = (await RunGitAsync("config", "--local", "--get", "branch.main.remote")).Stdout.Trim();
        string merge = (await RunGitAsync("config", "--local", "--get", "branch.main.merge")).Stdout.Trim();

        Assert.Multiple(() =>
        {
            Assert.That(result, Is.TypeOf<RemoteOpResult.Success>());
            Assert.That(remote, Is.EqualTo("origin"));
            Assert.That(merge, Is.EqualTo("refs/heads/main"));
        });
    }

    [Test]
    public async Task Push_succeeds_when_setting_the_upstream_fails()
    {
        await CommitFileAsync("project.bep", "initial\n", "initial");
        string remoteRoot = await CreateBareRemoteAsync();
        var runner = new FailingUpstreamRunner(CreateRunner());
        using var service = CreateService(runner: runner);
        await service.SetRemoteAsync(remoteRoot, CancellationToken.None);

        RemoteOpResult result = await service.PushAsync(progress: null, CancellationToken.None);
        GitOperationException? remote = await Assert.ThrowsAsync<GitOperationException>(() =>
            RunGitAsync("config", "--local", "--get", "branch.main.remote")
        );
        GitOperationException? merge = await Assert.ThrowsAsync<GitOperationException>(() =>
            RunGitAsync("config", "--local", "--get", "branch.main.merge")
        );

        Assert.Multiple(() =>
        {
            Assert.That(result, Is.TypeOf<RemoteOpResult.Success>());
            Assert.That(remote!.ExitCode, Is.EqualTo(1));
            Assert.That(merge!.ExitCode, Is.EqualTo(1));
        });
    }

    [Test]
    public async Task Hosted_push_retries_after_a_pushInsteadOf_rewrite()
    {
        await CommitFileAsync("project.bep", "initial\n", "initial");
        string remoteRoot = await CreateBareRemoteAsync();
        const string hostedUrl = "https://git.example.invalid/api/v3/git/a3a8927c-bcf4-4f6e-91f4-64897320378e.git";
        await RunGitAsync("remote", "add", "origin", remoteRoot);
        await RunGitAsync("config", "--local", $"url.{hostedUrl}.pushInsteadOf", remoteRoot);
        var runner = new FirstPushRejectedRunner(
            CreateRunner(),
            """error transferring "563b": [2] Hosted Git did not accept an LFS part""",
            succeedAfterFirst: true
        );
        using var service = CreateService(runner: runner);

        RemoteOpResult result = await service.PushAsync(progress: null, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(result, Is.TypeOf<RemoteOpResult.Success>());
            Assert.That(runner.PushArguments, Has.Count.EqualTo(2));
        });
    }

    [Test]
    public void Hosted_remote_classification_accepts_advertised_origins()
    {
        Assert.Multiple(() =>
        {
            Assert.That(
                GitCliVersionControlService.IsHostedRemote(
                    "https://beutl.beditor.net/api/v3/git/a3a8927c-bcf4-4f6e-91f4-64897320378e.git"
                ),
                Is.True
            );
            Assert.That(
                GitCliVersionControlService.IsHostedRemote(
                    "https://git.example.invalid/api/v3/git/a3a8927c-bcf4-4f6e-91f4-64897320378e.git"
                ),
                Is.True
            );
            Assert.That(GitCliVersionControlService.IsHostedRemote("https://example.invalid/other.git"), Is.False);
            Assert.That(GitCliVersionControlService.IsHostedRemote(null), Is.False);
        });
    }

    [Test]
    public async Task Push_offers_Beutls_LFS_agent_to_Git_LFS_for_uploads_only()
    {
        await CommitFileAsync("project.bep", "initial\n", "initial");
        string remoteRoot = await CreateBareRemoteAsync();
        var runner = new RecordingGitCliRunner(CreateRunner());
        using var service = CreateService(runner: runner);
        await service.SetRemoteAsync(remoteRoot, CancellationToken.None);

        RemoteOpResult result = await service.PushAsync(progress: null, CancellationToken.None);
        IReadOnlyList<string> expected = HostedGitLfsTransferAgent.GitConfigArguments(
            Environment.ProcessPath,
            Assembly.GetEntryAssembly()?.Location
        );
        IReadOnlyList<string> push = runner
            .Commands.Select(static command => command.Arguments)
            .Single(static arguments => GetGitSubcommand(arguments) == "push");
        Assert.Multiple(() =>
        {
            Assert.That(result, Is.TypeOf<RemoteOpResult.Success>());
            Assert.That(expected, Is.Not.Empty);
            Assert.That(push.Take(expected.Count), Is.EqualTo(expected));
        });

        // Git LFS reads the configuration and offers the agent for uploads, never downloads.
        try
        {
            await RunGitAsync("lfs", "version");
        }
        catch (GitOperationException)
        {
            Assert.Ignore("Git LFS is not installed");
        }

        GitCommandResult environment = await RunGitAsync([.. expected, "lfs", "env"]);

        Assert.Multiple(() =>
        {
            Assert.That(environment.Stdout, Does.Match(@"(?m)^UploadTransfers=.*\bbeutl-tus\b"));
            Assert.That(environment.Stdout, Does.Not.Match(@"(?m)^DownloadTransfers=.*\bbeutl-tus\b"));
        });
    }

    [Test]
    public async Task Branch_list_includes_origin_only_branches_without_blocking_a_local_name()
    {
        await CommitFileAsync("project.bep", "initial\n", "initial");
        string remoteRoot = await CreateBareRemoteAsync();
        using var service = CreateService();
        await PublishAsync(service, remoteRoot);
        await PublishOriginOnlyBranchAsync("feature", "feature\n");
        await RunGitAsync("remote", "set-head", "origin", "main");

        IReadOnlyList<BranchInfo> branches = await service.GetBranchesAsync(CancellationToken.None);
        bool canCreateSameName = await service.ExecuteExclusiveAsync(
            transaction => transaction.CanCreateBranchAsync("feature", CancellationToken.None),
            CancellationToken.None
        );

        await Assert.MultipleAsync(async () =>
        {
            // origin/HEAD only names the default branch, and origin/main already has a local branch.
            Assert.That(
                branches,
                Is.EqualTo(new[] { new BranchInfo("main", true), new BranchInfo("feature", false, IsRemote: true) })
            );
            Assert.That(canCreateSameName, Is.True);
            await Assert.ThrowsAsync<ArgumentException>(async () =>
                await service.ExecuteExclusiveAsync(
                    transaction => transaction.SwitchBranchAsync("origin/feature", CancellationToken.None),
                    CancellationToken.None
                )
            );
            await Assert.ThrowsAsync<ArgumentException>(async () =>
                await service.ExecuteExclusiveAsync(
                    transaction => transaction.SwitchBranchAsync("Feature", CancellationToken.None),
                    CancellationToken.None
                )
            );
        });
    }

    [Test]
    public async Task SwitchBranchAsync_checks_out_an_origin_only_branch_and_tracks_it()
    {
        await CommitFileAsync("project.bep", "initial\n", "initial");
        string remoteRoot = await CreateBareRemoteAsync();
        using var service = CreateService();
        await PublishAsync(service, remoteRoot);
        await PublishOriginOnlyBranchAsync("feature", "feature\n");
        string originTip = (await RunGitAsync("rev-parse", "refs/remotes/origin/feature")).Stdout.Trim();

        // A branch switch prefetches the LFS content of the target before it checks it out.
        await service.ExecuteExclusiveAsync(
            async transaction =>
            {
                await transaction.PrefetchBranchLfsObjectsAsync("feature", CancellationToken.None);
                await transaction.SwitchBranchAsync("feature", CancellationToken.None);
            },
            CancellationToken.None
        );

        string currentBranch = (await RunGitAsync("branch", "--show-current")).Stdout.Trim();
        string localTip = (await RunGitAsync("rev-parse", "refs/heads/feature")).Stdout.Trim();
        string upstream = (
            await RunGitAsync("for-each-ref", "--format=%(upstream:short)", "refs/heads/feature")
        ).Stdout.Trim();
        Assert.Multiple(() =>
        {
            Assert.That(currentBranch, Is.EqualTo("feature"));
            Assert.That(localTip, Is.EqualTo(originTip));
            Assert.That(upstream, Is.EqualTo("origin/feature"));
            Assert.That(File.ReadAllText(Path.Combine(Root, "project.bep")), Is.EqualTo("feature\n"));
        });
    }

    [Test]
    public async Task Push_uses_the_configured_origin_destination_when_branch_names_differ()
    {
        await CommitFileAsync("project.bep", "initial\n", "initial");
        string originRoot = await CreateBareRemoteAsync();
        var interceptingRunner = new InterceptingRunner(
            CreateRunner(),
            static (_, arguments, _) => GetGitSubcommand(arguments) == "push",
            async (_, _, _) => await RunGitAsync("switch", "main"),
            interceptOnMatch: 2
        );
        using var service = CreateService(runner: interceptingRunner);
        await PublishAsync(service, originRoot);
        await RunGitAsync("switch", "-c", "release");
        await RunGitAsync("branch", "--set-upstream-to=origin/main", "release");
        await RunGitAsync("update-ref", "-d", "refs/remotes/origin/main");
        await CommitFileAsync("project.bep", "release\n", "release update");
        string releaseTip = (await RunGitAsync("rev-parse", "refs/heads/release")).Stdout.Trim();

        RemoteOpResult result = await service.PushAsync(progress: null, CancellationToken.None);
        string originMain = await ReadRemoteRefAsync(originRoot, "refs/heads/main");
        string originRelease = await ListRemoteRefAsync(originRoot, "refs/heads/release");
        string upstream = (
            await RunGitAsync("for-each-ref", "--format=%(upstream:short)", "refs/heads/release")
        ).Stdout.Trim();
        string currentBranch = (await RunGitAsync("branch", "--show-current")).Stdout.Trim();

        Assert.Multiple(() =>
        {
            Assert.That(result, Is.TypeOf<RemoteOpResult.Success>());
            Assert.That(interceptingRunner.InterceptionCount, Is.EqualTo(1));
            Assert.That(currentBranch, Is.EqualTo("main"));
            Assert.That(originMain, Is.EqualTo(releaseTip));
            Assert.That(originRelease, Is.Empty);
            Assert.That(upstream, Is.EqualTo("origin/main"));
        });
    }

    [Test]
    public async Task Push_preserves_other_remote_tracking_and_targets_same_named_origin_branch()
    {
        await CommitFileAsync("project.bep", "initial\n", "initial");
        string originRoot = await CreateBareRemoteAsync();
        string upstreamRoot = await CreateBareRemoteAsync();
        using var service = CreateService();
        await PublishAsync(service, originRoot);
        string originMainBefore = await ReadRemoteRefAsync(originRoot, "refs/heads/main");
        await RunGitAsync("remote", "add", "upstream", upstreamRoot);
        await RunGitAsync("switch", "-c", "release");
        await RunGitAsync("push", "upstream", "refs/heads/release:refs/heads/integration");
        await RunGitAsync("branch", "--set-upstream-to=upstream/integration", "release");
        await RunGitAsync("update-ref", "-d", "refs/remotes/upstream/integration");
        string upstreamIntegrationBefore = await ReadRemoteRefAsync(upstreamRoot, "refs/heads/integration");
        await CommitFileAsync("project.bep", "release\n", "release update");
        string releaseTip = (await RunGitAsync("rev-parse", "refs/heads/release")).Stdout.Trim();

        RemoteOpResult result = await service.PushAsync(progress: null, CancellationToken.None);
        string originMainAfter = await ReadRemoteRefAsync(originRoot, "refs/heads/main");
        string originRelease = await ReadRemoteRefAsync(originRoot, "refs/heads/release");
        string upstreamIntegrationAfter = await ReadRemoteRefAsync(upstreamRoot, "refs/heads/integration");
        string upstream = (
            await RunGitAsync("for-each-ref", "--format=%(upstream:short)", "refs/heads/release")
        ).Stdout.Trim();

        Assert.Multiple(() =>
        {
            Assert.That(result, Is.TypeOf<RemoteOpResult.Success>());
            Assert.That(originMainAfter, Is.EqualTo(originMainBefore));
            Assert.That(originRelease, Is.EqualTo(releaseTip));
            Assert.That(upstreamIntegrationAfter, Is.EqualTo(upstreamIntegrationBefore));
            Assert.That(upstream, Is.EqualTo("upstream/integration"));
        });
    }

    [Test]
    public async Task SetRemote_keeps_separate_push_urls()
    {
        // Like git remote set-url, changing the URL leaves push URLs the user configured on purpose.
        await CommitFileAsync("project.bep", "initial\n", "initial");
        string originalRemote = await CreateBareRemoteAsync();
        string pushRemote = await CreateBareRemoteAsync();
        string secondPushRemote = await CreateBareRemoteAsync();
        string replacementRemote = await CreateBareRemoteAsync();
        using var service = CreateService();
        await service.SetRemoteAsync(originalRemote, CancellationToken.None);
        await RunGitAsync("remote", "set-url", "--push", "origin", pushRemote);
        await RunGitAsync("remote", "set-url", "--add", "--push", "origin", secondPushRemote);

        await service.SetRemoteAsync(replacementRemote, CancellationToken.None);
        string fetchUrl = (await RunGitAsync("remote", "get-url", "origin")).Stdout.Trim();
        string[] pushUrls = (await RunGitAsync("remote", "get-url", "--push", "--all", "origin")).Stdout.Split(
            '\n',
            StringSplitOptions.RemoveEmptyEntries
        );

        Assert.Multiple(() =>
        {
            Assert.That(fetchUrl, Is.EqualTo(replacementRemote));
            Assert.That(pushUrls, Is.EqualTo(new[] { pushRemote, secondPushRemote }));
        });
    }

    [Test]
    public async Task PullFastForward_updates_the_worktree_from_a_local_bare_remote()
    {
        await CommitFileAsync("project.bep", "initial\n", "initial");
        string remoteRoot = await CreateBareRemoteAsync();
        using var service = CreateService();
        await PublishAsync(service, remoteRoot);
        RepositoryInfo peer = await CloneRemoteAsync(remoteRoot);
        await CommitInRepositoryAsync(peer, "project.bep", "from peer\n", "peer update");
        var progress = new RecordingProgress();

        RemoteOpResult pull = await PullAsync(service, progress);

        Assert.Multiple(() =>
        {
            Assert.That(pull, Is.TypeOf<RemoteOpResult.Success>());
            Assert.That(progress.Messages, Has.Some.Contains("Counting objects:"));
            Assert.That(File.ReadAllText(Path.Combine(Root, "project.bep")), Is.EqualTo("from peer\n"));
        });
    }

    [Test]
    public async Task Lfs_upload_and_prefetch_report_progress_with_redirected_output()
    {
        try
        {
            await RunGitAsync("lfs", "version");
        }
        catch (GitOperationException)
        {
            Assert.Ignore("Git LFS is not installed");
        }

        await CommitFileAsync("project.bep", "initial\n", "initial");
        string remoteRoot = await CreateBareRemoteAsync();
        using var service = CreateService();
        await PublishAsync(service, remoteRoot);
        RepositoryInfo peer = await CloneRemoteAsync(remoteRoot);

        await RunGitAsync("lfs", "install", "--local");
        await RunGitAsync("lfs", "track", "*.mp4");
        await RunGitAsync("add", "--", ".gitattributes");
        await CommitFileAsync("media.mp4", "media bytes\n", "add LFS media");
        var uploadProgress = new RecordingProgress();
        RemoteOpResult push = await service.PushAsync(uploadProgress, CancellationToken.None);
        Assert.That(push, Is.TypeOf<RemoteOpResult.Success>());
        Assert.That(uploadProgress.Messages, Has.Some.StartsWith("Uploading LFS objects:"));

        using var peerService = new GitCliVersionControlService(
            CreateInstalledLocator(lfsInstalled: true),
            peer,
            watcher: null,
            _ => CreateRunner()
        );
        var downloadProgress = new RecordingProgress();
        await peerService.ExecuteExclusiveAsync(
            async transaction =>
            {
                CheckedOutBranchTip tip = await transaction.GetCheckedOutBranchTipAsync(CancellationToken.None);
                PullPreflightResult preflight = await transaction.PreflightPullAsync(tip, CancellationToken.None);
                Assert.That(preflight.UpstreamCommit, Is.Not.Null);
                await transaction.PrefetchCommitLfsObjectsAsync(
                    preflight.UpstreamCommit!,
                    LfsPrefetchScope.RepositoryWide,
                    CancellationToken.None,
                    downloadProgress
                );
            },
            CancellationToken.None
        );

        Assert.That(downloadProgress.Messages, Has.Some.StartsWith("Downloading LFS objects:"));
    }

    [Test]
    public async Task Pull_refuses_a_branch_that_tracks_another_remote()
    {
        await CommitFileAsync("project.bep", "initial\n", "initial");
        string originRoot = await CreateBareRemoteAsync();
        string upstreamRoot = await CreateBareRemoteAsync();
        using var service = CreateService();
        await PublishAsync(service, originRoot);

        await RunGitAsync("remote", "add", "upstream", upstreamRoot);
        await RunGitAsync("push", "upstream", "main");
        await RunGitAsync("branch", "--set-upstream-to=upstream/main", "main");

        RepositoryInfo originPeer = await CloneRemoteAsync(originRoot);
        await CommitInRepositoryAsync(originPeer, "project.bep", "from origin\n", "origin update");
        CheckedOutBranchTip expected = await service.ExecuteExclusiveAsync(
            transaction => transaction.GetCheckedOutBranchTipAsync(CancellationToken.None),
            CancellationToken.None
        );

        // origin/main is not the history this branch follows, so fast-forwarding to it would be a guess.
        PullPreflightResult preflight = await service.ExecuteExclusiveAsync(
            transaction => transaction.PreflightPullAsync(expected, CancellationToken.None),
            CancellationToken.None
        );
        RemoteOpResult pull = await PullAsync(service);

        var refusal = new RemoteOpResult.Failed(Beutl.Language.Strings.VersionControl_PullUpstreamOnAnotherRemote);
        Assert.Multiple(() =>
        {
            Assert.That(preflight.Result, Is.EqualTo(refusal));
            Assert.That(pull, Is.EqualTo(refusal));
            Assert.That(File.ReadAllText(Path.Combine(Root, "project.bep")), Is.EqualTo("initial\n"));
        });
    }

    [Test]
    public async Task Pull_refuses_another_remote_upstream_even_without_origin()
    {
        await CommitFileAsync("project.bep", "initial\n", "initial");
        string upstreamRoot = await CreateBareRemoteAsync();
        using var service = CreateService();
        await RunGitAsync("remote", "add", "upstream", upstreamRoot);
        await RunGitAsync("push", "upstream", "main");
        await RunGitAsync("branch", "--set-upstream-to=upstream/main", "main");
        RepositoryInfo upstreamPeer = await CloneRemoteAsync(upstreamRoot);
        await CommitInRepositoryAsync(upstreamPeer, "project.bep", "from upstream\n", "upstream update");
        CheckedOutBranchTip expected = await service.ExecuteExclusiveAsync(
            transaction => transaction.GetCheckedOutBranchTipAsync(CancellationToken.None),
            CancellationToken.None
        );

        // Without origin there is still no remote Beutl pulls from, so the branch's upstream on
        // another remote is refused rather than fetched.
        PullPreflightResult preflight = await service.ExecuteExclusiveAsync(
            transaction => transaction.PreflightPullAsync(expected, CancellationToken.None),
            CancellationToken.None
        );
        RemoteOpResult pull = await PullAsync(service);

        var refusal = new RemoteOpResult.Failed(Beutl.Language.Strings.VersionControl_PullUpstreamOnAnotherRemote);
        Assert.Multiple(() =>
        {
            Assert.That(preflight.Result, Is.EqualTo(refusal));
            Assert.That(pull, Is.EqualTo(refusal));
            Assert.That(File.ReadAllText(Path.Combine(Root, "project.bep")), Is.EqualTo("initial\n"));
        });
    }

    [Test]
    public async Task Status_counts_against_the_tracked_origin_branch_when_the_names_differ()
    {
        await CommitFileAsync("project.bep", "initial\n", "initial");
        string originRoot = await CreateBareRemoteAsync();
        using var service = CreateService();
        await PublishAsync(service, originRoot);

        // Local `release` tracking `origin/main`: a ref synthesized from the local name asks about
        // the non-existent origin/release and reports an up-to-date branch.
        await RunGitAsync("switch", "-c", "release");
        await RunGitAsync("branch", "--set-upstream-to=origin/main", "release");
        RepositoryInfo originPeer = await CloneRemoteAsync(originRoot);
        await CommitInRepositoryAsync(originPeer, "project.bep", "from origin\n", "origin update");
        await RunGitAsync("fetch", "origin", "+refs/heads/main:refs/remotes/origin/main");

        WorkspaceStatus status = await service.GetStatusAsync(CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(status.Ahead, Is.Zero);
            Assert.That(status.Behind, Is.EqualTo(1));
        });
    }

    [Test]
    public async Task Pull_fetches_a_differently_named_origin_upstream_for_preflight_and_fast_forward()
    {
        await CommitFileAsync("project.bep", "initial\n", "initial");
        string originRoot = await CreateBareRemoteAsync();
        using var service = CreateService();
        await PublishAsync(service, originRoot);
        await RunGitAsync("switch", "-c", "release");
        await RunGitAsync("branch", "--set-upstream-to=origin/main", "release");

        RepositoryInfo originPeer = await CloneRemoteAsync(originRoot);
        await CommitInRepositoryAsync(originPeer, "project.bep", "from origin\n", "origin update");
        string peerHead = (
            await CreateRunner()
                .RunAsync(originPeer, ["rev-parse", "HEAD"], GitCommandOptions.Local, CancellationToken.None)
        ).Stdout.Trim();
        CheckedOutBranchTip expected = await service.ExecuteExclusiveAsync(
            transaction => transaction.GetCheckedOutBranchTipAsync(CancellationToken.None),
            CancellationToken.None
        );

        PullPreflightResult preflight = await service.ExecuteExclusiveAsync(
            transaction => transaction.PreflightPullAsync(expected, CancellationToken.None),
            CancellationToken.None
        );
        RemoteOpResult pull = await PullAsync(service);
        string originHead = (await RunGitAsync("rev-parse", "refs/remotes/origin/main")).Stdout.Trim();

        Assert.Multiple(() =>
        {
            Assert.That(preflight.Result, Is.TypeOf<RemoteOpResult.Success>());
            Assert.That(preflight.RequiresTransition, Is.True);
            Assert.That(pull, Is.TypeOf<RemoteOpResult.Success>());
            Assert.That(originHead, Is.EqualTo(peerHead));
            Assert.That(File.ReadAllText(Path.Combine(Root, "project.bep")), Is.EqualTo("from origin\n"));
        });
    }

    [Test]
    public async Task Pull_preflight_reports_unrelated_repository_changes_before_the_project_closes()
    {
        string projectRoot = Path.Combine(Root, "project");
        Directory.CreateDirectory(projectRoot);
        await File.WriteAllTextAsync(Path.Combine(projectRoot, "project.bep"), "base\n");
        await RunGitAsync("add", "-A");
        await RunGitAsync("commit", "-m", "initial");
        string originRoot = await CreateBareRemoteAsync();
        using var service = CreateService(new RepositoryInfo(Root, projectRoot));
        await PublishAsync(service, originRoot);
        RepositoryInfo peer = await CloneRemoteAsync(originRoot);
        await CommitInRepositoryAsync(peer, "project/project.bep", "from peer\n", "peer update");
        await File.WriteAllTextAsync(Path.Combine(Root, "notes.txt"), "scratch outside the project\n");
        CheckedOutBranchTip expected = await service.ExecuteExclusiveAsync(
            transaction => transaction.GetCheckedOutBranchTipAsync(CancellationToken.None),
            CancellationToken.None
        );

        PullPreflightResult preflight = await service.ExecuteExclusiveAsync(
            transaction => transaction.PreflightPullAsync(expected, CancellationToken.None),
            CancellationToken.None
        );

        Assert.Multiple(() =>
        {
            // The pull itself refuses this state only after the coordinator has closed the project,
            // so the preflight has to report it while the project is still open.
            Assert.That(preflight.Result, Is.TypeOf<RemoteOpResult.RepositoryDirty>());
            Assert.That(preflight.RequiresTransition, Is.False);
        });
    }

    [Test]
    public async Task Status_uses_origin_counts_when_branch_tracks_another_remote()
    {
        await CommitFileAsync("project.bep", "initial\n", "initial");
        string originRoot = await CreateBareRemoteAsync();
        string upstreamRoot = await CreateBareRemoteAsync();
        using var service = CreateService();
        await PublishAsync(service, originRoot);
        await RunGitAsync("remote", "add", "upstream", upstreamRoot);
        await RunGitAsync("push", "upstream", "main");
        await RunGitAsync("branch", "--set-upstream-to=upstream/main", "main");
        RepositoryInfo originPeer = await CloneRemoteAsync(originRoot);
        await CommitInRepositoryAsync(originPeer, "project.bep", "from origin\n", "origin update");
        await RunGitAsync("fetch", "origin", "+refs/heads/main:refs/remotes/origin/main");

        WorkspaceStatus status = await service.GetStatusAsync(CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(status.Ahead, Is.Zero);
            Assert.That(status.Behind, Is.EqualTo(1));
        });
    }

    [Test]
    public async Task PreflightPull_fetches_the_current_origin_branch_outside_the_configured_refspec()
    {
        await CommitFileAsync("project.bep", "initial\n", "initial");
        string remoteRoot = await CreateBareRemoteAsync();
        using var service = CreateService();
        await PublishAsync(service, remoteRoot);
        await RunGitAsync("push", "origin", "main:other");
        await RunGitAsync(
            "config",
            "--replace-all",
            "remote.origin.fetch",
            "+refs/heads/other:refs/remotes/origin/other"
        );
        RepositoryInfo peer = await CloneRemoteAsync(remoteRoot);
        await CommitInRepositoryAsync(peer, "project.bep", "from peer\n", "peer update");
        string peerHead = (
            await CreateRunner().RunAsync(peer, ["rev-parse", "HEAD"], GitCommandOptions.Local, CancellationToken.None)
        ).Stdout.Trim();
        CheckedOutBranchTip expected = await service.ExecuteExclusiveAsync(
            transaction => transaction.GetCheckedOutBranchTipAsync(CancellationToken.None),
            CancellationToken.None
        );

        PullPreflightResult preflight = await service.ExecuteExclusiveAsync(
            transaction => transaction.PreflightPullAsync(expected, CancellationToken.None),
            CancellationToken.None
        );
        string originHead = (await RunGitAsync("rev-parse", "refs/remotes/origin/main")).Stdout.Trim();

        Assert.Multiple(() =>
        {
            Assert.That(preflight.Result, Is.TypeOf<RemoteOpResult.Success>());
            Assert.That(preflight.RequiresTransition, Is.True);
            Assert.That(originHead, Is.EqualTo(peerHead));
        });
    }

    [Test]
    public async Task PullFastForward_refuses_to_overwrite_an_ignored_path_tracked_upstream()
    {
        await File.WriteAllTextAsync(Path.Combine(Root, ".gitignore"), "ignored.txt\n");
        await File.WriteAllTextAsync(Path.Combine(Root, "project.bep"), "initial\n");
        await RunGitAsync("add", "-A");
        await RunGitAsync("commit", "-m", "initial");
        string remoteRoot = await CreateBareRemoteAsync();
        using var service = CreateService();
        await PublishAsync(service, remoteRoot);
        RepositoryInfo peer = await CloneRemoteAsync(remoteRoot);
        await File.WriteAllTextAsync(Path.Combine(peer.ProjectRoot, "ignored.txt"), "from peer\n");
        GitCliRunner runner = CreateRunner();
        await runner.RunAsync(
            peer,
            ["add", "-f", "--", "ignored.txt"],
            GitCommandOptions.Local,
            CancellationToken.None
        );
        await runner.RunAsync(
            peer,
            ["commit", "-m", "track ignored path"],
            GitCommandOptions.Local,
            CancellationToken.None
        );
        await runner.RunAsync(peer, ["push"], GitCommandOptions.Network, CancellationToken.None);
        await File.WriteAllTextAsync(Path.Combine(Root, "ignored.txt"), "local secret\n");
        CheckedOutBranchTip expected = await service.ExecuteExclusiveAsync(
            transaction => transaction.GetCheckedOutBranchTipAsync(CancellationToken.None),
            CancellationToken.None
        );

        RemoteOpResult pull = await PullAsync(service);
        CheckedOutBranchTip actual = await service.ExecuteExclusiveAsync(
            transaction => transaction.GetCheckedOutBranchTipAsync(CancellationToken.None),
            CancellationToken.None
        );

        Assert.Multiple(() =>
        {
            Assert.That(pull, Is.TypeOf<RemoteOpResult.Failed>());
            Assert.That(actual, Is.EqualTo(expected));
            Assert.That(File.ReadAllText(Path.Combine(Root, "ignored.txt")), Is.EqualTo("local secret\n"));
        });
    }

    [Test]
    public async Task PullFastForward_updates_a_tracked_file_that_matches_an_ignore_pattern()
    {
        await File.WriteAllTextAsync(Path.Combine(Root, ".gitignore"), "*.txt\n");
        await File.WriteAllTextAsync(Path.Combine(Root, "tracked.txt"), "initial\n");
        await RunGitAsync("add", ".gitignore");
        await RunGitAsync("add", "-f", "tracked.txt");
        await RunGitAsync("commit", "-m", "initial");
        string remoteRoot = await CreateBareRemoteAsync();
        using var service = CreateService();
        await PublishAsync(service, remoteRoot);
        RepositoryInfo peer = await CloneRemoteAsync(remoteRoot);
        await CommitInRepositoryAsync(peer, "tracked.txt", "from peer\n", "peer update");

        RemoteOpResult pull = await PullAsync(service);

        Assert.Multiple(() =>
        {
            Assert.That(pull, Is.TypeOf<RemoteOpResult.Success>());
            Assert.That(File.ReadAllText(Path.Combine(Root, "tracked.txt")), Is.EqualTo("from peer\n"));
        });
    }

    [Test]
    public async Task PullFastForward_allows_an_absent_ignored_path_to_become_tracked()
    {
        await File.WriteAllTextAsync(Path.Combine(Root, ".gitignore"), "ignored.txt\n");
        await File.WriteAllTextAsync(Path.Combine(Root, "project.bep"), "initial\n");
        await RunGitAsync("add", "-A");
        await RunGitAsync("commit", "-m", "initial");
        string remoteRoot = await CreateBareRemoteAsync();
        using var service = CreateService();
        await PublishAsync(service, remoteRoot);
        RepositoryInfo peer = await CloneRemoteAsync(remoteRoot);
        await File.WriteAllTextAsync(Path.Combine(peer.ProjectRoot, "ignored.txt"), "from peer\n");
        GitCliRunner runner = CreateRunner();
        await runner.RunAsync(
            peer,
            ["add", "-f", "--", "ignored.txt"],
            GitCommandOptions.Local,
            CancellationToken.None
        );
        await runner.RunAsync(
            peer,
            ["commit", "-m", "track absent ignored path"],
            GitCommandOptions.Local,
            CancellationToken.None
        );
        await runner.RunAsync(peer, ["push"], GitCommandOptions.Network, CancellationToken.None);

        RemoteOpResult pull = await PullAsync(service);

        Assert.Multiple(() =>
        {
            Assert.That(pull, Is.TypeOf<RemoteOpResult.Success>());
            Assert.That(File.ReadAllText(Path.Combine(Root, "ignored.txt")), Is.EqualTo("from peer\n"));
        });
    }

    [Test]
    public async Task Diverged_pull_and_push_preserve_both_sides()
    {
        await CommitFileAsync("project.bep", "initial\n", "initial");
        string remoteRoot = await CreateBareRemoteAsync();
        using var service = CreateService();
        await PublishAsync(service, remoteRoot);
        RepositoryInfo peer = await CloneRemoteAsync(remoteRoot);
        await CommitInRepositoryAsync(peer, "project.bep", "remote\n", "remote update");
        await CommitFileAsync("project.bep", "local\n", "local update");
        string localHeadBefore = (await RunGitAsync("rev-parse", "HEAD")).Stdout.Trim();
        string remoteHeadBefore = await ReadRemoteHeadAsync(remoteRoot);

        RemoteOpResult pull = await PullAsync(service);
        RemoteOpResult push = await service.PushAsync(progress: null, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(pull, Is.TypeOf<RemoteOpResult.Diverged>());
            Assert.That(push, Is.TypeOf<RemoteOpResult.Diverged>());
            Assert.That((push as RemoteOpResult.Diverged)?.Stderr, Does.Contain("[rejected]"));
            Assert.That(
                (RunGitAsync("rev-parse", "HEAD").GetAwaiter().GetResult()).Stdout.Trim(),
                Is.EqualTo(localHeadBefore)
            );
            Assert.That(ReadRemoteHeadAsync(remoteRoot).GetAwaiter().GetResult(), Is.EqualTo(remoteHeadBefore));
            Assert.That(File.ReadAllText(Path.Combine(Root, "project.bep")), Is.EqualTo("local\n"));
        });
    }

    [Test]
    public async Task Pull_stashes_local_project_changes_and_restores_them_after_the_fast_forward()
    {
        await CommitFileAsync("scene.belm", "one\ntwo\nthree\nfour\nfive\nsix\n", "scene");
        await CommitFileAsync("project.bep", "initial\n", "initial");
        string remoteRoot = await CreateBareRemoteAsync();
        using var service = CreateService();
        await PublishAsync(service, remoteRoot);
        RepositoryInfo peer = await CloneRemoteAsync(remoteRoot);
        await CommitInRepositoryAsync(peer, "project.bep", "from peer\n", "peer update");
        await CommitInRepositoryAsync(peer, "scene.belm", "ONE\ntwo\nthree\nfour\nfive\nsix\n", "peer scene update");
        // The pull and the local edit touch the same file, which git merge --ff-only refuses
        // while the edit is in the worktree; set aside in a stash it merges back cleanly.
        await File.WriteAllTextAsync(Path.Combine(Root, "scene.belm"), "one\ntwo\nthree\nfour\nfive\nSIX\n");
        await File.WriteAllTextAsync(Path.Combine(Root, "added.belm"), "new local file\n");
        Directory.CreateDirectory(Path.Combine(Root, ".beutl"));
        await File.WriteAllTextAsync(Path.Combine(Root, ".beutl", "view-state.json"), "{}\n");
        await File.WriteAllTextAsync(Path.Combine(Root, "render.tmp"), "scratch\n");

        RemoteOpResult pull = await PullAsync(service);

        string head = (await RunGitAsync("rev-parse", "HEAD")).Stdout.Trim();
        string remoteHead = await ReadRemoteHeadAsync(remoteRoot);
        GitCommandResult stashes = await RunGitAsync("stash", "list");
        GitCommandResult status = await RunGitAsync("status", "--porcelain", "--untracked-files=all");
        Assert.Multiple(() =>
        {
            Assert.That(pull, Is.TypeOf<RemoteOpResult.Success>());
            // The branch is fast-forwarded to exactly the upstream commit: the local changes come
            // back as local changes, not as a commit on top.
            Assert.That(head, Is.EqualTo(remoteHead));
            Assert.That(File.ReadAllText(Path.Combine(Root, "project.bep")), Is.EqualTo("from peer\n"));
            Assert.That(
                File.ReadAllText(Path.Combine(Root, "scene.belm")),
                Is.EqualTo("ONE\ntwo\nthree\nfour\nfive\nSIX\n")
            );
            Assert.That(File.ReadAllText(Path.Combine(Root, "added.belm")), Is.EqualTo("new local file\n"));
            Assert.That(status.Stdout, Does.Contain(" M scene.belm"));
            Assert.That(status.Stdout, Does.Contain("?? added.belm"));
            Assert.That(stashes.Stdout, Is.Empty);
            // Beutl's own state and scratch files stay out of the stash, as they stay out of
            // every snapshot.
            Assert.That(File.ReadAllText(Path.Combine(Root, ".beutl", "view-state.json")), Is.EqualTo("{}\n"));
            Assert.That(File.ReadAllText(Path.Combine(Root, "render.tmp")), Is.EqualTo("scratch\n"));
        });
    }

    [Test]
    public async Task Failed_fast_forward_restores_the_stashed_project_changes()
    {
        await CommitFileAsync("project.bep", "initial\n", "initial");
        string remoteRoot = await CreateBareRemoteAsync();
        using var service = CreateService();
        await PublishAsync(service, remoteRoot);
        RepositoryInfo peer = await CloneRemoteAsync(remoteRoot);
        await CommitInRepositoryAsync(peer, "remote.belm", "remote\n", "remote update");
        await CommitFileAsync("local.belm", "local\n", "local update");
        await RunGitAsync("fetch", "origin");
        string upstreamCommit = (await RunGitAsync("rev-parse", "refs/remotes/origin/main")).Stdout.Trim();
        string localHead = (await RunGitAsync("rev-parse", "HEAD")).Stdout.Trim();
        await File.WriteAllTextAsync(Path.Combine(Root, "project.bep"), "unsaved local edit\n");

        // The branches diverged after the preflight, so git merge --ff-only refuses.
        RemoteOpResult pull = await service.ExecuteExclusiveAsync(
            transaction => transaction.PullFastForwardAsync(upstreamCommit, CancellationToken.None),
            CancellationToken.None
        );

        string head = (await RunGitAsync("rev-parse", "HEAD")).Stdout.Trim();
        GitCommandResult stashes = await RunGitAsync("stash", "list");
        Assert.Multiple(() =>
        {
            Assert.That(pull, Is.TypeOf<RemoteOpResult.Diverged>());
            Assert.That(head, Is.EqualTo(localHead));
            Assert.That(File.ReadAllText(Path.Combine(Root, "project.bep")), Is.EqualTo("unsaved local edit\n"));
            Assert.That(stashes.Stdout, Is.Empty);
        });
    }

    [Test]
    public async Task Conflicting_local_changes_stay_in_the_stash_and_are_reported()
    {
        await CommitFileAsync("project.bep", "initial\n", "initial");
        string remoteRoot = await CreateBareRemoteAsync();
        using var service = CreateService();
        await PublishAsync(service, remoteRoot);
        RepositoryInfo peer = await CloneRemoteAsync(remoteRoot);
        await CommitInRepositoryAsync(peer, "project.bep", "from peer\n", "peer update");
        await File.WriteAllTextAsync(Path.Combine(Root, "project.bep"), "local edit\n");

        RemoteOpResult pull = await PullAsync(service);

        string head = (await RunGitAsync("rev-parse", "HEAD")).Stdout.Trim();
        string remoteHead = await ReadRemoteHeadAsync(remoteRoot);
        GitCommandResult stashes = await RunGitAsync("stash", "list");
        WorkspaceStatus status = await service.GetStatusAsync(CancellationToken.None);
        string keptInStash = string.Format(
            System.Globalization.CultureInfo.CurrentCulture,
            Beutl.Language.Strings.VersionControl_PullChangesKeptInStashFormat,
            "beutl: local changes before pull"
        );
        Assert.Multiple(() =>
        {
            Assert.That(pull, Is.TypeOf<RemoteOpResult.Failed>());
            Assert.That(((RemoteOpResult.Failed)pull).Stderr, Does.StartWith(keptInStash));
            // The pull itself went through; only reapplying the local changes conflicted.
            Assert.That(head, Is.EqualTo(remoteHead));
            Assert.That(stashes.Stdout, Does.Contain("beutl: local changes before pull"));
            Assert.That(status.HasConflicts, Is.True);
            Assert.That(
                File.ReadAllText(Path.Combine(Root, "project.bep")),
                Does.Contain("<<<<<<<").And.Contain("local edit").And.Contain("from peer")
            );
        });
    }

    [TestCase("fatal: Authentication failed for 'https://example.invalid/repo.git/'")]
    [TestCase("git@example.invalid: Permission denied (publickey).")]
    public void Authentication_failures_are_classified_with_actionable_guidance(string stderr)
    {
        RemoteOpResult result = GitCliVersionControlService.MapRemoteFailure(new GitOperationException(128, stderr));

        Assert.That(result, Is.TypeOf<RemoteOpResult.AuthFailed>());
        Assert.That(((RemoteOpResult.AuthFailed)result).Guidance, Is.Not.Empty);
        Assert.That(((RemoteOpResult.AuthFailed)result).Stderr, Is.EqualTo(stderr));
    }

    [TestCase("fatal: unable to access 'https://example.invalid/': Could not resolve host")]
    [TestCase("ssh: connect to host example.invalid port 22: Network is unreachable")]
    public void Network_failures_are_classified_as_offline(string stderr)
    {
        RemoteOpResult result = GitCliVersionControlService.MapRemoteFailure(new GitOperationException(128, stderr));

        Assert.That(result, Is.EqualTo(new RemoteOpResult.Offline(stderr)));
    }

    // Git ends every SSH failure with this line, so it says nothing about the network.
    [TestCase("Host key verification failed.\r\nfatal: Could not read from remote repository.\n")]
    [TestCase("ERROR: Repository not found.\nfatal: Could not read from remote repository.\n")]
    public void Ssh_failures_after_reaching_the_host_are_not_offline(string stderr)
    {
        RemoteOpResult result = GitCliVersionControlService.MapRemoteFailure(new GitOperationException(128, stderr));

        Assert.That(result, Is.EqualTo(new RemoteOpResult.Failed(stderr)));
    }

    [Test]
    public void Unclassified_failures_preserve_stderr_verbatim()
    {
        const string stderr = "fatal: the remote rejected an unsupported option\r\n";

        RemoteOpResult result = GitCliVersionControlService.MapRemoteFailure(new GitOperationException(128, stderr));

        Assert.That(result, Is.EqualTo(new RemoteOpResult.Failed(stderr)));
    }

    private sealed class CancelHostedReconnectRunner(
        IGitCliRunner inner,
        GitRemoteUrl remote,
        string token,
        CancellationTokenSource cancellation
    ) : DelegatingGitCliRunner(inner)
    {
        public override async Task<GitCommandResult> RunAsync(
            RepositoryInfo repository,
            IReadOnlyList<string> arguments,
            GitCommandOptions options,
            CancellationToken cancellationToken,
            IProgress<string>? stderrProgress = null
        )
        {
            if (GetGitSubcommand(arguments) == "credential")
                return new GitCommandResult(
                    0,
                    arguments[^1] == "fill" ? $"username={remote.Username}\npassword={token}\n" : "",
                    ""
                );

            GitCommandResult result = await base.RunAsync(
                repository,
                arguments,
                options,
                cancellationToken,
                stderrProgress
            );
            if (
                cancellationToken == cancellation.Token
                && arguments.SequenceEqual([
                    "config",
                    "--local",
                    "--add",
                    $"credential.{remote.Url}.helper",
                    "osxkeychain",
                ])
            )
            {
                cancellation.Cancel();
            }
            return result;
        }
    }

    private GitCliVersionControlService CreateService(RepositoryInfo? repository = null, IGitCliRunner? runner = null)
    {
        return new GitCliVersionControlService(CreateInstalledLocator(), repository ?? Repository, watcher: null, _ =>
            runner ?? CreateRunner()
        );
    }

    private static async Task PublishAsync(GitCliVersionControlService service, string remoteRoot)
    {
        await service.SetRemoteAsync(remoteRoot, CancellationToken.None);
        Assert.That(
            await service.PushAsync(progress: null, CancellationToken.None),
            Is.TypeOf<RemoteOpResult.Success>()
        );
    }

    // Pulls the way the coordinator does: the preflight fetches and checks for a fast-forward, and
    // the pull then merges the commit the preflight fetched.
    private static Task<RemoteOpResult> PullAsync(
        GitCliVersionControlService service,
        IProgress<string>? progress = null
    )
    {
        return service.ExecuteExclusiveAsync(
            async transaction =>
            {
                CheckedOutBranchTip tip = await transaction.GetCheckedOutBranchTipAsync(CancellationToken.None);
                PullPreflightResult preflight = await transaction.PreflightPullAsync(
                    tip,
                    CancellationToken.None,
                    progress
                );
                return preflight.UpstreamCommit is { } upstreamCommit
                    ? await transaction.PullFastForwardAsync(upstreamCommit, CancellationToken.None)
                    : preflight.Result;
            },
            CancellationToken.None
        );
    }

    // Leaves the branch only on origin, as a teammate's push that this clone has fetched would.
    private async Task PublishOriginOnlyBranchAsync(string branchName, string projectContents)
    {
        await RunGitAsync("switch", "-c", branchName);
        await CommitFileAsync("project.bep", projectContents, branchName);
        await RunGitAsync("push", "origin", branchName);
        await RunGitAsync("switch", "main");
        await RunGitAsync("branch", "-D", branchName);
    }

    private async Task<string> CreateBareRemoteAsync()
    {
        string remoteRoot = CreateTemporaryDirectory();
        var remote = new RepositoryInfo(remoteRoot, remoteRoot);
        await CreateRunner()
            .RunAsync(remote, ["init", "--bare", "-b", "main"], GitCommandOptions.Local, CancellationToken.None);
        return remoteRoot;
    }

    private async Task<RepositoryInfo> CloneRemoteAsync(string remoteRoot)
    {
        string peerRoot = CreateTemporaryDirectory();
        await CreateRunner()
            .RunAsync(
                Repository,
                ["clone", "--branch", "main", remoteRoot, peerRoot],
                GitCommandOptions.Local,
                CancellationToken.None
            );
        var peer = new RepositoryInfo(peerRoot, peerRoot);
        GitCliRunner runner = CreateRunner();
        await runner.RunAsync(
            peer,
            ["config", "user.name", "Peer Test"],
            GitCommandOptions.Local,
            CancellationToken.None
        );
        await runner.RunAsync(
            peer,
            ["config", "user.email", "peer@example.invalid"],
            GitCommandOptions.Local,
            CancellationToken.None
        );
        await runner.RunAsync(
            peer,
            ["config", "commit.gpgsign", "false"],
            GitCommandOptions.Local,
            CancellationToken.None
        );
        return peer;
    }

    private async Task CommitInRepositoryAsync(
        RepositoryInfo repository,
        string relativePath,
        string contents,
        string message
    )
    {
        string path = Path.Combine(repository.RepoRoot, relativePath);
        await File.WriteAllTextAsync(path, contents);
        GitCliRunner runner = CreateRunner();
        await runner.RunAsync(repository, ["add", "--", relativePath], GitCommandOptions.Local, CancellationToken.None);
        await runner.RunAsync(repository, ["commit", "-m", message], GitCommandOptions.Local, CancellationToken.None);
        await runner.RunAsync(repository, ["push"], GitCommandOptions.Local, CancellationToken.None);
    }

    private async Task<string> ReadRemoteHeadAsync(string remoteRoot)
    {
        return await ReadRemoteRefAsync(remoteRoot, "refs/heads/main");
    }

    private async Task<string> ReadRemoteRefAsync(string remoteRoot, string refName)
    {
        var remote = new RepositoryInfo(remoteRoot, remoteRoot);
        GitCommandResult result = await CreateRunner()
            .RunAsync(remote, ["rev-parse", refName], GitCommandOptions.Local, CancellationToken.None);
        return result.Stdout.Trim();
    }

    private async Task<string> ListRemoteRefAsync(string remoteRoot, string refName)
    {
        var remote = new RepositoryInfo(remoteRoot, remoteRoot);
        GitCommandResult result = await CreateRunner()
            .RunAsync(
                remote,
                ["for-each-ref", "--format=%(refname)", refName],
                GitCommandOptions.Local,
                CancellationToken.None
            );
        return result.Stdout.Trim();
    }

    private sealed class FirstPushRejectedRunner(
        IGitCliRunner inner,
        string stderr,
        string? reportedPushUrl = null,
        bool succeedAfterFirst = false
    ) : DelegatingGitCliRunner(inner)
    {
        private int _pushCount;

        public List<IReadOnlyList<string>> PushArguments { get; } = [];

        public override async Task<GitCommandResult> RunAsync(
            RepositoryInfo repository,
            IReadOnlyList<string> arguments,
            GitCommandOptions options,
            CancellationToken cancellationToken,
            IProgress<string>? stderrProgress = null
        )
        {
            if (
                reportedPushUrl is not null
                && arguments.SequenceEqual(["remote", "get-url", "--push", "--all", "origin"])
            )
            {
                return new GitCommandResult(0, reportedPushUrl.Length == 0 ? "" : reportedPushUrl + "\n", "");
            }

            // The fetch before a push would reach the hosted origin, which tests cannot.
            if (GetGitSubcommand(arguments) == "fetch")
            {
                return new GitCommandResult(0, "", "");
            }

            if (GetGitSubcommand(arguments) != "push")
            {
                return await base.RunAsync(repository, arguments, options, cancellationToken, stderrProgress);
            }

            PushArguments.Add([.. arguments]);
            if (Interlocked.Increment(ref _pushCount) == 1)
            {
                throw new GitOperationException(128, stderr);
            }

            return succeedAfterFirst
                ? new GitCommandResult(0, "", "")
                : await base.RunAsync(repository, arguments, options, cancellationToken, stderrProgress);
        }
    }

    private sealed class FailingUpstreamRunner(IGitCliRunner inner) : DelegatingGitCliRunner(inner)
    {
        public override async Task<GitCommandResult> RunAsync(
            RepositoryInfo repository,
            IReadOnlyList<string> arguments,
            GitCommandOptions options,
            CancellationToken cancellationToken,
            IProgress<string>? stderrProgress = null
        )
        {
            if (
                arguments.Count >= 5
                && arguments[0] == "config"
                && arguments[1] == "--local"
                && arguments[2] == "--replace-all"
                && arguments[3].EndsWith(".merge", StringComparison.Ordinal)
            )
            {
                throw new GitOperationException(1, "config lock");
            }

            return await base.RunAsync(repository, arguments, options, cancellationToken, stderrProgress);
        }
    }

    private sealed class InterceptingRunner(
        IGitCliRunner inner,
        Func<RepositoryInfo, IReadOnlyList<string>, GitCommandOptions, bool> predicate,
        Func<RepositoryInfo, IReadOnlyList<string>, GitCommandOptions, Task>? before,
        int interceptOnMatch = 1
    ) : DelegatingGitCliRunner(inner)
    {
        private int _interceptionCount;
        private int _matchingCount;

        public int InterceptionCount => Volatile.Read(ref _interceptionCount);

        public override async Task<GitCommandResult> RunAsync(
            RepositoryInfo repository,
            IReadOnlyList<string> arguments,
            GitCommandOptions options,
            CancellationToken cancellationToken,
            IProgress<string>? stderrProgress = null
        )
        {
            bool intercept =
                predicate(repository, arguments, options)
                && Interlocked.Increment(ref _matchingCount) == interceptOnMatch;
            if (intercept)
            {
                Interlocked.Increment(ref _interceptionCount);
            }
            if (intercept && before is not null)
            {
                await before(repository, arguments, options);
            }

            return await base.RunAsync(repository, arguments, options, cancellationToken, stderrProgress);
        }
    }
}

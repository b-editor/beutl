using Beutl.Editor.VersionControl;
using Beutl.Language;

namespace Beutl.UnitTests.Editor.VersionControl;

// Another copy combines the history and sends it to the bare remote; this repository (Root) is the
// copy that has to take it over.
[TestFixture]
[Parallelizable(ParallelScope.Self)]
public sealed class CombinedHistoryAdoptionTests : RealGitTestRepository
{
    private string _remote = null!;
    private string[] _shared = null!;

    [SetUp]
    public async Task SetUpSharedHistoryAsync()
    {
        _shared = new string[4];
        for (int index = 0; index < _shared.Length; index++)
        {
            await CommitFileAsync("file.txt", $"version {index}", $"snapshot {index}");
            _shared[index] = await RevParseAsync("HEAD");
        }

        _remote = CreateTemporaryDirectory();
        await RunAsync(new RepositoryInfo(_remote, _remote), "init", "--bare", "-b", "main");
        await GitAsync("remote", "add", "origin", _remote);
        await GitAsync("push", "-u", "origin", "main");
    }

    [Test]
    public async Task A_pull_with_nothing_unsent_moves_the_branch_onto_the_combined_history()
    {
        await CombineOnAnotherCopyAsync(_shared[1]);
        string treeBefore = await RevParseAsync("HEAD^{tree}");
        using GitCliVersionControlService service = CreateService();

        PullPreflightResult preflight = await PreflightAsync(service);
        RemoteOpResult result = await AdoptAsync(service, preflight.Adoption!);

        string remoteMain = await RunAsync(new RepositoryInfo(_remote, _remote), "rev-parse", "main");
        await Assert.MultipleAsync(async () =>
        {
            Assert.That(preflight.Result, Is.TypeOf<RemoteOpResult.Success>());
            Assert.That(preflight.RequiresTransition, Is.True);
            Assert.That(preflight.Adoption!.UnpushedSnapshots, Is.Empty);
            Assert.That(preflight.Adoption.ChangesFiles, Is.False);
            Assert.That(result, Is.TypeOf<RemoteOpResult.Success>());
            Assert.That(await RevParseAsync("main"), Is.EqualTo(remoteMain));
            Assert.That(await RevParseAsync("HEAD^{tree}"), Is.EqualTo(treeBefore));
            Assert.That(await GitAsync("status", "--porcelain"), Is.Empty);
            Assert.That(await File.ReadAllTextAsync(Path.Combine(Root, "file.txt")), Is.EqualTo("version 3"));
            Assert.That(await GitAsync("for-each-ref", "refs/beutl/"), Is.Empty);
            // The reflogs no longer keep the old snapshots either.
            Assert.That(await GitAsync("rev-list", "--all", "--reflog"), Does.Not.Contain(_shared[0]));
        });
    }

    [Test]
    public async Task Unsent_snapshots_are_recreated_on_top_and_the_push_sends_only_the_combined_history()
    {
        await CommitFileAsync("file.txt", "local 1", "local 1");
        string local1 = await RevParseAsync("HEAD");
        await CommitFileAsync("other.txt", "local 2", "local 2");
        string local2 = await RevParseAsync("HEAD");
        await CombineOnAnotherCopyAsync(_shared[1]);
        using GitCliVersionControlService service = CreateService();

        PullPreflightResult preflight = await PreflightAsync(service);
        RemoteOpResult adopted = await AdoptAsync(service, preflight.Adoption!);
        string remoteTipBeforePush = await RunAsync(new RepositoryInfo(_remote, _remote), "rev-parse", "main");
        RemoteOpResult pushed = await service.PushAsync(null, CancellationToken.None);

        var bare = new RepositoryInfo(_remote, _remote);
        string remoteObjects = await RunAsync(bare, "rev-list", "--all");
        await Assert.MultipleAsync(async () =>
        {
            Assert.That(preflight.Adoption!.UnpushedSnapshots, Is.EqualTo(new[] { local1, local2 }));
            Assert.That(adopted, Is.TypeOf<RemoteOpResult.Success>());
            Assert.That(await RevParseAsync("main~2"), Is.EqualTo(remoteTipBeforePush));
            for (int back = 0; back < 2; back++)
            {
                string original = back == 0 ? local2 : local1;
                string recreated = await RevParseAsync($"main~{back}");
                Assert.That(recreated, Is.Not.EqualTo(original));
                Assert.That(
                    await RevParseAsync(recreated + "^{tree}"),
                    Is.EqualTo(await RevParseAsync(original + "^{tree}"))
                );
                Assert.That(
                    await GitAsync("log", "-1", "--format=%B", recreated),
                    Is.EqualTo(await GitAsync("log", "-1", "--format=%B", original))
                );
                Assert.That(await IdentityAsync(recreated), Is.EqualTo(await IdentityAsync(original)));
            }

            Assert.That(pushed, Is.TypeOf<RemoteOpResult.Success>(), () => pushed.ToString());
            Assert.That(await RunAsync(bare, "rev-parse", "main"), Is.EqualTo(await RevParseAsync("main")));
            foreach (string old in _shared.Append(local1).Append(local2))
            {
                Assert.That(remoteObjects, Does.Not.Contain(old));
            }
        });
    }

    [Test]
    public async Task Snapshots_origin_gained_after_the_combine_are_pulled_with_the_local_changes_kept()
    {
        RepositoryInfo peer = await CombineOnAnotherCopyAsync(_shared[1]);
        await CommitInAsync(peer, "peer.txt", "peer", "peer change");
        await RunAsync(peer, "push");
        await File.WriteAllTextAsync(Path.Combine(Root, "file.txt"), "edited here");
        using GitCliVersionControlService service = CreateService();

        PullPreflightResult preflight = await PreflightAsync(service);
        RemoteOpResult result = await AdoptAsync(service, preflight.Adoption!);

        await Assert.MultipleAsync(async () =>
        {
            Assert.That(preflight.Adoption!.ChangesFiles, Is.True);
            Assert.That(result, Is.TypeOf<RemoteOpResult.Success>());
            Assert.That(await RevParseAsync("main"), Is.EqualTo(await RunAsync(peer, "rev-parse", "main")));
            Assert.That(await File.ReadAllTextAsync(Path.Combine(Root, "peer.txt")), Is.EqualTo("peer"));
            Assert.That(await File.ReadAllTextAsync(Path.Combine(Root, "file.txt")), Is.EqualTo("edited here"));
            Assert.That(await GitAsync("stash", "list"), Is.Empty);
        });
    }

    [Test]
    public async Task An_ignored_file_the_combined_history_adds_is_not_overwritten()
    {
        RepositoryInfo peer = await CombineOnAnotherCopyAsync(_shared[1]);
        await CommitInAsync(peer, "ignored.dat", "from peer", "peer adds a file");
        await RunAsync(peer, "push");
        await File.AppendAllTextAsync(Path.Combine(Root, ".git", "info", "exclude"), "ignored.dat\n");
        await File.WriteAllTextAsync(Path.Combine(Root, "ignored.dat"), "local only");
        string head = await RevParseAsync("main");
        using GitCliVersionControlService service = CreateService();

        PullPreflightResult preflight = await PreflightAsync(service);
        RemoteOpResult result = await AdoptAsync(service, preflight.Adoption!);

        await Assert.MultipleAsync(async () =>
        {
            Assert.That(result, Is.Not.TypeOf<RemoteOpResult.Success>());
            Assert.That(await File.ReadAllTextAsync(Path.Combine(Root, "ignored.dat")), Is.EqualTo("local only"));
            Assert.That(await RevParseAsync("main"), Is.EqualTo(head));
            // The old tip stays recorded until a take-over succeeds.
            Assert.That(await RevParseAsync("refs/beutl/adopt-backup/main"), Is.EqualTo(head));
        });
    }

    [Test]
    public async Task Origin_moving_on_while_this_copy_has_unsent_snapshots_is_a_real_divergence()
    {
        RepositoryInfo peer = await CombineOnAnotherCopyAsync(_shared[1]);
        await CommitInAsync(peer, "peer.txt", "peer", "peer change");
        await RunAsync(peer, "push");
        await CommitFileAsync("file.txt", "local", "local");
        using GitCliVersionControlService service = CreateService();

        PullPreflightResult preflight = await PreflightAsync(service);

        Assert.Multiple(() =>
        {
            Assert.That(preflight.Result, Is.EqualTo(new RemoteOpResult.Diverged(string.Empty)));
            Assert.That(preflight.Adoption, Is.Null);
        });
    }

    [Test]
    public async Task A_divergence_without_a_combined_root_is_reported_as_before()
    {
        RepositoryInfo peer = await CloneAsync();
        await CommitInAsync(peer, "peer.txt", "peer", "peer change");
        await RunAsync(peer, "push");
        await CommitFileAsync("file.txt", "local", "local");
        string head = await RevParseAsync("HEAD");
        using GitCliVersionControlService service = CreateService();

        PullPreflightResult preflight = await PreflightAsync(service);
        RemoteOpResult pushed = await service.PushAsync(null, CancellationToken.None);

        await Assert.MultipleAsync(async () =>
        {
            Assert.That(
                preflight,
                Is.EqualTo(new PullPreflightResult(new RemoteOpResult.Diverged(string.Empty), false, null))
            );
            Assert.That(pushed, Is.TypeOf<RemoteOpResult.Diverged>());
            Assert.That(await RevParseAsync("HEAD"), Is.EqualTo(head));
        });
    }

    [Test]
    public async Task A_push_of_the_old_history_is_refused_and_origin_stays_as_it_was()
    {
        await CombineOnAnotherCopyAsync(_shared[1]);
        // A branch origin does not have yet: Git itself would accept it, old snapshots and all.
        await GitAsync("switch", "-c", "side");
        await CommitFileAsync("side.txt", "side", "side");
        var bare = new RepositoryInfo(_remote, _remote);
        string refsBefore = await RunAsync(bare, "for-each-ref");
        using GitCliVersionControlService service = CreateService();

        RemoteOpResult pushed = await service.PushAsync(null, CancellationToken.None);

        await Assert.MultipleAsync(async () =>
        {
            Assert.That(
                pushed,
                Is.EqualTo(new RemoteOpResult.Failed(Strings.VersionControl_PushRefusedCombinedHistory))
            );
            Assert.That(await RunAsync(bare, "for-each-ref"), Is.EqualTo(refsBefore));
            Assert.That(await RunAsync(bare, "rev-list", "--all"), Does.Not.Contain(_shared[0]));
        });
    }

    [Test]
    public async Task A_push_of_the_branch_origin_combined_asks_for_the_take_over_first()
    {
        await CombineOnAnotherCopyAsync(_shared[1]);
        await CommitFileAsync("file.txt", "local", "local");
        var bare = new RepositoryInfo(_remote, _remote);
        string refsBefore = await RunAsync(bare, "for-each-ref");
        using GitCliVersionControlService service = CreateService();

        RemoteOpResult pushed = await service.PushAsync(null, CancellationToken.None);

        await Assert.MultipleAsync(async () =>
        {
            Assert.That(pushed, Is.EqualTo(new RemoteOpResult.Diverged(string.Empty)));
            Assert.That(await RunAsync(bare, "for-each-ref"), Is.EqualTo(refsBefore));
        });
    }

    [Test]
    public async Task A_fresh_clone_of_the_combined_history_pushes_as_usual()
    {
        await CombineOnAnotherCopyAsync(_shared[1]);
        RepositoryInfo fresh = await CloneAsync();
        await CommitInAsync(fresh, "fresh.txt", "fresh", "fresh change");
        using var service = new GitCliVersionControlService(CreateInstalledLocator(), fresh, watcher: null, _ =>
            Runner
        );

        RemoteOpResult pushed = await service.PushAsync(null, CancellationToken.None);

        Assert.That(pushed, Is.TypeOf<RemoteOpResult.Success>(), () => pushed.ToString());
    }

    [Test]
    public void Only_a_full_lowercase_id_counts_as_the_trailer()
    {
        string id = new('a', 40);
        byte[] Commit(string trailer) =>
            System.Text.Encoding.UTF8.GetBytes(
                $"tree {new string('b', 40)}\nauthor A <a@b> 1 +0000\ncommitter A <a@b> 1 +0000\n\nCombined history up to 2026-01-01\n\n{trailer}\n"
            );

        Assert.Multiple(() =>
        {
            Assert.That(
                GitCliVersionControlService.ReadCombinedHistoryTrailer(Commit($"Beutl-History-Combined: {id}")),
                Is.EqualTo(id)
            );
            Assert.That(
                GitCliVersionControlService.ReadCombinedHistoryTrailer(Commit($"Beutl-History-Combined: {id[..10]}")),
                Is.Null
            );
            Assert.That(
                GitCliVersionControlService.ReadCombinedHistoryTrailer(Commit($"Other-Trailer: {id}")),
                Is.Null
            );
        });
    }

    // Clones the remote, combines its history up to sha there with Beutl's own combine and sends it.
    private async Task<RepositoryInfo> CombineOnAnotherCopyAsync(string sha)
    {
        RepositoryInfo peer = await CloneAsync();
        using var service = new GitCliVersionControlService(CreateInstalledLocator(), peer, watcher: null, _ => Runner);
        RemoteOpResult published = await service.ExecuteExclusiveAsync(
            async transaction =>
            {
                await transaction.PreviewCombineHistoryAsync(sha, true, null, CancellationToken.None);
                await transaction.CombineHistoryAsync(sha, CancellationToken.None);
                return await transaction.PublishCombinedHistoryAsync(null, CancellationToken.None);
            },
            CancellationToken.None
        );
        Assert.That(published, Is.TypeOf<RemoteOpResult.Success>(), () => published.ToString());
        return peer;
    }

    private async Task<RepositoryInfo> CloneAsync()
    {
        string peerRoot = CreateTemporaryDirectory();
        await RunAsync(Repository, "clone", "--branch", "main", _remote, peerRoot);
        var peer = new RepositoryInfo(peerRoot, peerRoot);
        await RunAsync(peer, "config", "user.name", "Peer Test");
        await RunAsync(peer, "config", "user.email", "peer@example.invalid");
        await RunAsync(peer, "config", "commit.gpgsign", "false");
        return peer;
    }

    private async Task CommitInAsync(RepositoryInfo repository, string relativePath, string contents, string message)
    {
        await File.WriteAllTextAsync(Path.Combine(repository.RepoRoot, relativePath), contents);
        await RunAsync(repository, "add", "--", relativePath);
        await RunAsync(repository, "commit", "-m", message);
    }

    private GitCliVersionControlService CreateService() =>
        new(CreateInstalledLocator(), Repository, watcher: null, _ => Runner);

    private static Task<PullPreflightResult> PreflightAsync(GitCliVersionControlService service) =>
        service.ExecuteExclusiveAsync(
            async transaction =>
                await transaction.PreflightPullAsync(
                    await transaction.GetCheckedOutBranchTipAsync(CancellationToken.None),
                    CancellationToken.None
                ),
            CancellationToken.None
        );

    private static Task<RemoteOpResult> AdoptAsync(
        GitCliVersionControlService service,
        CombinedHistoryAdoption adoption
    ) =>
        service.ExecuteExclusiveAsync(
            transaction => transaction.AdoptCombinedHistoryAsync(adoption, CancellationToken.None),
            CancellationToken.None
        );

    private async Task<string> RunAsync(RepositoryInfo repository, params string[] arguments) =>
        (await Runner.RunAsync(repository, arguments, GitCommandOptions.Local, CancellationToken.None)).Stdout.Trim();

    private async Task<string> GitAsync(params string[] arguments) => (await RunGitAsync(arguments)).Stdout.Trim();

    private Task<string> RevParseAsync(string revision) => GitAsync("rev-parse", revision);

    private Task<string> IdentityAsync(string commit) =>
        GitAsync("log", "-1", "--format=%an|%ae|%ad|%cn|%ce|%cd", "--date=raw", commit);
}

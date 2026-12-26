using Beutl.Editor.VersionControl;
using Beutl.Language;

namespace Beutl.UnitTests.Editor.VersionControl;

[TestFixture]
[Parallelizable(ParallelScope.Self)]
public sealed class CombineHistoryTests : RealGitTestRepository
{
    private static readonly DateTimeOffset s_start = new(2026, 11, 1, 9, 0, 0, TimeSpan.FromHours(9));

    [Test]
    public async Task Combining_at_a_middle_snapshot_makes_it_a_root_and_recreates_the_later_ones()
    {
        string[] commits = await CommitSeriesAsync(5);
        string oldTipTree = await RevParseAsync("HEAD^{tree}");
        using GitCliVersionControlService service = CreateService();

        CombineHistoryPreview preview = await PreviewAsync(service, commits[2][..10]);
        Assert.That(await CombineAndPublishAsync(service, commits[2]), Is.TypeOf<RemoteOpResult.Success>());

        string root = await RevParseAsync("HEAD~2");
        await Assert.MultipleAsync(async () =>
        {
            Assert.That(preview.CombinedSnapshotCount, Is.EqualTo(3));
            Assert.That(preview.HasChanges, Is.True);
            // An abbreviated id resolves to the full one.
            Assert.That(preview.BaseCommit, Is.EqualTo(commits[2]));
            Assert.That(await GitAsync("rev-list", "--count", "HEAD"), Is.EqualTo("3"));
            Assert.That(await GitAsync("rev-list", "--parents", "-n", "1", root), Is.EqualTo(root));
            Assert.That(await RevParseAsync(root + "^{tree}"), Is.EqualTo(await RevParseAsync(commits[2] + "^{tree}")));
            Assert.That(
                await GitAsync(
                    "log",
                    "-1",
                    $"--format=%(trailers:key={GitCliVersionControlService.CombinedHistoryTrailerKey},valueonly)",
                    root
                ),
                Is.EqualTo(commits[2])
            );
            Assert.That(
                await GitAsync("log", "-1", "--format=%s", root),
                Is.EqualTo("Combined history up to 2026-11-03")
            );
            Assert.That(await IdentityAsync(root), Is.EqualTo(await IdentityAsync(commits[2])));
            for (int back = 0; back < 2; back++)
            {
                string rewritten = await RevParseAsync($"HEAD~{back}");
                string original = commits[4 - back];
                Assert.That(rewritten, Is.Not.EqualTo(original));
                Assert.That(
                    await RevParseAsync(rewritten + "^{tree}"),
                    Is.EqualTo(await RevParseAsync(original + "^{tree}"))
                );
                Assert.That(
                    await GitAsync("log", "-1", "--format=%B", rewritten),
                    Is.EqualTo(await GitAsync("log", "-1", "--format=%B", original))
                );
                Assert.That(await IdentityAsync(rewritten), Is.EqualTo(await IdentityAsync(original)));
            }

            Assert.That(await RevParseAsync("HEAD^{tree}"), Is.EqualTo(oldTipTree));
            Assert.That(await GitAsync("status", "--porcelain"), Is.Empty);
            Assert.That(await GitAsync("for-each-ref", "refs/beutl/"), Is.Empty);
            Assert.That(File.Exists(Path.Combine(Root, ".git", "beutl", "combine-history.json")), Is.False);
            // The reflogs no longer keep the old commits.
            Assert.That(await GitAsync("rev-list", "--all", "--reflog"), Does.Not.Contain(commits[0]));
        });
    }

    [Test]
    public async Task Combining_at_the_newest_snapshot_leaves_exactly_one()
    {
        string[] commits = await CommitSeriesAsync(3);
        using GitCliVersionControlService service = CreateService();

        CombineHistoryPreview preview = await PreviewAsync(service, commits[2]);
        Assert.That(await CombineAndPublishAsync(service, commits[2]), Is.TypeOf<RemoteOpResult.Success>());

        await Assert.MultipleAsync(async () =>
        {
            Assert.That(preview.CombinedSnapshotCount, Is.EqualTo(3));
            Assert.That(await GitAsync("rev-list", "--count", "HEAD"), Is.EqualTo("1"));
            Assert.That(await RevParseAsync("HEAD^{tree}"), Is.EqualTo(await RevParseAsync(commits[2] + "^{tree}")));
        });
    }

    [Test]
    public async Task Nothing_changes_when_the_picked_snapshot_is_already_the_first()
    {
        string[] commits = await CommitSeriesAsync(2);
        using GitCliVersionControlService service = CreateService();

        CombineHistoryPreview preview = await PreviewAsync(service, commits[0]);

        Assert.That(preview.HasChanges, Is.False);
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => CombineAsync(service, commits[0]));
        Assert.That(failure!.Message, Is.EqualTo(Strings.VersionControl_CombineHistoryNothingToCombine));
    }

    [Test]
    public async Task A_project_inside_a_larger_repository_is_refused()
    {
        string[] commits = await CommitSeriesAsync(2);
        Directory.CreateDirectory(Path.Combine(Root, "project"));
        using var service = new GitCliVersionControlService(
            CreateInstalledLocator(),
            new RepositoryInfo(Root, Path.Combine(Root, "project")),
            watcher: null,
            _ => Runner
        );

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => PreviewAsync(service, commits[1]));
        Assert.That(failure!.Message, Is.EqualTo(Strings.VersionControl_CombineHistoryEnclosingRepository));
    }

    [Test]
    public async Task A_branch_sharing_the_history_shares_the_root()
    {
        string[] commits = await CommitSeriesAsync(5);
        await GitAsync("branch", "side", commits[3]);
        await GitAsync("switch", "side");
        string side = await CommitAtAsync("side.txt", "side", "side", s_start.AddDays(10));
        await GitAsync("switch", "main");
        using GitCliVersionControlService service = CreateService();

        Assert.That(await CombineAndPublishAsync(service, commits[2]), Is.TypeOf<RemoteOpResult.Success>());

        await Assert.MultipleAsync(async () =>
        {
            Assert.That(
                await GitAsync("rev-list", "--max-parents=0", "--all"),
                Is.EqualTo(await RevParseAsync("main~2"))
            );
            Assert.That(await RevParseAsync("side~1"), Is.EqualTo(await RevParseAsync("main~1")));
            Assert.That(await RevParseAsync("side^{tree}"), Is.EqualTo(await RevParseAsync(side + "^{tree}")));
        });
    }

    [Test]
    public async Task A_branch_that_left_before_the_picked_snapshot_combines_at_its_newest_older_commit()
    {
        string c1 = await CommitAtAsync("a.txt", "1", "c1", s_start);
        string c2 = await CommitAtAsync("a.txt", "2", "c2", s_start.AddDays(1));
        await GitAsync("branch", "side", c1);
        await GitAsync("switch", "side");
        string s1 = await CommitAtAsync("b.txt", "s1", "s1", s_start.AddDays(2));
        await GitAsync("switch", "main");
        string picked = await CommitAtAsync("a.txt", "3", "c3", s_start.AddDays(3));
        await CommitAtAsync("a.txt", "4", "c4", s_start.AddDays(4));
        await GitAsync("switch", "side");
        string s2 = await CommitAtAsync("b.txt", "s2", "s2", s_start.AddDays(5));
        await GitAsync("switch", "main");
        using GitCliVersionControlService service = CreateService();

        Assert.That(await CombineAndPublishAsync(service, picked), Is.TypeOf<RemoteOpResult.Success>());

        string sideRoot = await RevParseAsync("side~1");
        await Assert.MultipleAsync(async () =>
        {
            Assert.That(await GitAsync("rev-list", "--count", "side"), Is.EqualTo("2"));
            Assert.That(await RevParseAsync(sideRoot + "^{tree}"), Is.EqualTo(await RevParseAsync(s1 + "^{tree}")));
            Assert.That(
                await GitAsync(
                    "log",
                    "-1",
                    $"--format=%(trailers:key={GitCliVersionControlService.CombinedHistoryTrailerKey},valueonly)",
                    sideRoot
                ),
                Is.EqualTo(s1)
            );
            Assert.That(await RevParseAsync("side^{tree}"), Is.EqualTo(await RevParseAsync(s2 + "^{tree}")));
            Assert.That(await GitAsync("rev-list", "--all"), Does.Not.Contain(c1).And.Not.Contain(c2));
        });
    }

    [Test]
    public async Task A_tag_in_the_combined_range_goes_and_a_later_one_moves()
    {
        string[] commits = await CommitSeriesAsync(5);
        await GitAsync("tag", "old", commits[1]);
        await GitAsync("tag", "releases/tags/v1", commits[1]);
        await GitAsync("tag", "-a", "later", "-m", "Later release", commits[3]);
        using GitCliVersionControlService service = CreateService();

        CombineHistoryPreview preview = await PreviewAsync(service, commits[2]);
        Assert.That(await CombineAndPublishAsync(service, commits[2]), Is.TypeOf<RemoteOpResult.Success>());

        await Assert.MultipleAsync(async () =>
        {
            // Only the namespace goes from a tag's name.
            Assert.That(preview.RemovedTags, Is.EqualTo(new[] { "old", "releases/tags/v1" }));
            Assert.That(await GitAsync("tag", "--list"), Is.EqualTo("later"));
            Assert.That(await GitAsync("cat-file", "-t", "refs/tags/later"), Is.EqualTo("tag"));
            Assert.That(await RevParseAsync("later^{commit}"), Is.EqualTo(await RevParseAsync("main~1")));
            Assert.That(await GitAsync("tag", "-l", "--format=%(contents)", "later"), Is.EqualTo("Later release"));
        });
    }

    [Test]
    public async Task The_stash_survives_the_cleanup()
    {
        string[] commits = await CommitSeriesAsync(3);
        await File.WriteAllTextAsync(Path.Combine(Root, "file.txt"), "stashed");
        await GitAsync("stash", "push", "-m", "kept");
        using GitCliVersionControlService service = CreateService();

        Assert.That(await CombineAndPublishAsync(service, commits[1]), Is.TypeOf<RemoteOpResult.Success>());

        Assert.That(await GitAsync("stash", "list", "--format=%s"), Does.Contain("kept"));
    }

    [Test]
    public async Task The_estimate_counts_only_LFS_objects_the_combined_snapshots_alone_use()
    {
        await CommitPointersAsync(s_start, ("a.bin", 'a', 1000), ("b.bin", 'b', 2000));
        await CommitPointersAsync(s_start.AddDays(1), ("b.bin", 'b', 2000), ("c.bin", 'c', 4000));
        string picked = await CommitPointersAsync(s_start.AddDays(2), ("b.bin", 'b', 2000), ("d.bin", 'd', 8000));
        // c.bin comes back after the picked snapshot, so it stays referenced.
        await CommitPointersAsync(s_start.AddDays(3), ("b.bin", 'b', 2000), ("c.bin", 'c', 4000), ("d.bin", 'd', 8000));
        using GitCliVersionControlService service = CreateService();

        CombineHistoryPreview preview = await PreviewAsync(service, picked);

        Assert.Multiple(() =>
        {
            Assert.That(preview.FreedLfsBytes, Is.EqualTo(1000));
            Assert.That(preview.CombinedSnapshotCount, Is.EqualTo(3));
        });
    }

    [Test]
    public async Task Every_ref_of_origin_is_rewritten_and_origin_no_longer_reaches_the_old_commits()
    {
        string[] commits = await CommitSeriesAsync(4);
        string remote = await CreateBareRemoteAsync();
        await GitAsync("remote", "add", "origin", remote);
        await GitAsync("tag", "old", commits[0]);
        await GitAsync("tag", "-a", "later", "-m", "Later", commits[3]);
        await GitAsync("branch", "remote-only", commits[3]);
        await GitAsync("push", "origin", "main", "remote-only", "old", "later");
        await GitAsync("branch", "-D", "remote-only");
        // A tag origin does not have must survive the fetch.
        await GitAsync("tag", "local-only", commits[3]);
        // With push.followTags, a plain push would send this annotated tag along; the combine must not.
        await GitAsync("tag", "-a", "local-annotated", "-m", "Local", commits[3]);
        await GitAsync("config", "push.followTags", "true");
        // Every clone has origin/HEAD, a symbolic ref that must not be pushed as a branch.
        await GitAsync("fetch", "origin");
        await GitAsync("remote", "set-head", "origin", "main");
        using GitCliVersionControlService service = CreateService();

        CombineHistoryPreview preview = await PreviewAsync(service, commits[1]);
        await CombineAsync(service, commits[1]);
        // No local ref reaches the rewritten tips only origin has, so pending refs keep them until pushed.
        string pending = await GitAsync("for-each-ref", "--format=%(refname)", "refs/beutl/combine-pending/");
        Assert.That(await PublishAsync(service), Is.TypeOf<RemoteOpResult.Success>());

        var bare = new RepositoryInfo(remote, remote);
        string remoteObjects = (
            await Runner.RunAsync(bare, ["rev-list", "--all"], GitCommandOptions.Local, CancellationToken.None)
        ).Stdout;
        string remoteRefs = (
            await Runner.RunAsync(
                bare,
                ["for-each-ref", "--format=%(refname) %(objectname)"],
                GitCommandOptions.Local,
                CancellationToken.None
            )
        ).Stdout;
        await Assert.MultipleAsync(async () =>
        {
            Assert.That(preview.RemovedTags, Is.EqualTo(new[] { "old" }));
            Assert.That(remoteObjects, Does.Not.Contain(commits[0]).And.Not.Contain(commits[1]));
            Assert.That(remoteRefs, Does.Contain($"refs/heads/main {await RevParseAsync("main")}"));
            Assert.That(remoteRefs, Does.Contain($"refs/heads/remote-only {await RevParseAsync("main")}"));
            Assert.That(remoteRefs, Does.Contain($"refs/tags/later {await RevParseAsync("refs/tags/later")}"));
            Assert.That(remoteRefs, Does.Not.Contain("refs/tags/old"));
            Assert.That(remoteRefs, Does.Not.Contain("refs/heads/HEAD"));
            Assert.That(remoteRefs, Does.Not.Contain("refs/tags/local-annotated"));
            Assert.That(pending, Does.Contain("refs/beutl/combine-pending/refs/remotes/origin/remote-only"));
            Assert.That(
                await GitAsync("symbolic-ref", "refs/remotes/origin/HEAD"),
                Is.EqualTo("refs/remotes/origin/main")
            );
            Assert.That(await RevParseAsync("origin/main"), Is.EqualTo(await RevParseAsync("main")));
            Assert.That(await RevParseAsync("local-only^{commit}"), Is.EqualTo(await RevParseAsync("main")));
            Assert.That(await GitAsync("for-each-ref", "refs/beutl/"), Is.Empty);
        });
    }

    [Test]
    public async Task A_push_someone_made_meanwhile_keeps_the_backups_and_a_rerun_carries_it_over()
    {
        string[] commits = await CommitSeriesAsync(4);
        string remote = await CreateBareRemoteAsync();
        await GitAsync("remote", "add", "origin", remote);
        await GitAsync("push", "-u", "origin", "main");
        RepositoryInfo peer = await CloneRemoteAsync(remote);
        var runner = new PushInterceptingRunner(Runner, () =>
            CommitInRepositoryAsync(peer, "peer.txt", "peer", "peer change")
        );
        using GitCliVersionControlService service = CreateService(runner);

        await PreviewAsync(service, commits[1]);
        await CombineAsync(service, commits[1]);
        string combinedTip = await RevParseAsync("main");
        RemoteOpResult first = await PublishAsync(service);

        await Assert.MultipleAsync(async () =>
        {
            Assert.That(first, Is.TypeOf<RemoteOpResult.Failed>());
            Assert.That(
                ((RemoteOpResult.Failed)first).Stderr,
                Is.EqualTo(string.Format(Strings.VersionControl_CombineHistoryRemoteChangedFormat, "refs/heads/main"))
            );
            Assert.That(
                await GitAsync("for-each-ref", "--format=%(refname)", "refs/beutl/combine-backup/"),
                Does.Contain("refs/heads/main")
            );
            Assert.That(File.Exists(Path.Combine(Root, ".git", "beutl", "combine-history.json")), Is.True);
        });

        CombineHistoryPreview resumed = await PreviewAsync(service, combinedTip);
        RemoteOpResult second = await PublishAsync(service);

        var bare = new RepositoryInfo(remote, remote);
        string remoteMain = (
            await Runner.RunAsync(bare, ["rev-parse", "main"], GitCommandOptions.Local, CancellationToken.None)
        ).Stdout.Trim();
        string remoteParent = (
            await Runner.RunAsync(bare, ["rev-parse", "main~1"], GitCommandOptions.Local, CancellationToken.None)
        ).Stdout.Trim();
        string remoteObjects = (
            await Runner.RunAsync(bare, ["rev-list", "--all"], GitCommandOptions.Local, CancellationToken.None)
        ).Stdout;
        string peerFile = (
            await Runner.RunAsync(bare, ["show", "main:peer.txt"], GitCommandOptions.Local, CancellationToken.None)
        ).Stdout;
        await Assert.MultipleAsync(async () =>
        {
            Assert.That(resumed.ResumesPendingPush, Is.True);
            Assert.That(second, Is.TypeOf<RemoteOpResult.Success>());
            // The local rewrite was not repeated.
            Assert.That(await RevParseAsync("main"), Is.EqualTo(combinedTip));
            Assert.That(remoteParent, Is.EqualTo(combinedTip));
            Assert.That(peerFile, Is.EqualTo("peer"));
            Assert.That(remoteObjects, Does.Not.Contain(commits[0]));
            Assert.That(await RevParseAsync("origin/main"), Is.EqualTo(remoteMain));
            Assert.That(await GitAsync("for-each-ref", "refs/beutl/"), Is.Empty);
        });
    }

    [Test]
    public async Task A_rewrite_whose_refs_did_not_move_is_not_reported_as_pending()
    {
        string[] commits = await CommitSeriesAsync(3);
        string head = await RevParseAsync("main");
        using GitCliVersionControlService service = CreateService(new FailingUpdateRefRunner(Runner));

        await PreviewAsync(service, commits[1]);
        await Assert.ThrowsAsync<GitOperationException>(() => CombineAsync(service, commits[1]));
        CombineHistoryPreview next = await PreviewAsync(service, commits[1]);

        await Assert.MultipleAsync(async () =>
        {
            Assert.That(await RevParseAsync("main"), Is.EqualTo(head));
            Assert.That(await GitAsync("for-each-ref", "refs/beutl/"), Is.Empty);
            Assert.That(next.ResumesPendingPush, Is.False);
            Assert.That(next.CombinedSnapshotCount, Is.EqualTo(2));
        });
    }

    [Test]
    public async Task Thousands_of_snapshots_are_combined_in_one_pass()
    {
        const int Count = 3000;
        var stream = new System.Text.StringBuilder();
        for (int index = 1; index <= Count; index++)
        {
            long time = s_start.ToUnixTimeSeconds() + (index * 60);
            string message = $"snapshot {index}";
            string contents = $"{index}\n";
            stream.Append(
                System.Globalization.CultureInfo.InvariantCulture,
                $"commit refs/heads/main\nmark :{index}\n"
            );
            stream.Append(
                System.Globalization.CultureInfo.InvariantCulture,
                $"author A <a@example.invalid> {time} +0900\n"
            );
            stream.Append(
                System.Globalization.CultureInfo.InvariantCulture,
                $"committer A <a@example.invalid> {time} +0900\n"
            );
            stream.Append(System.Globalization.CultureInfo.InvariantCulture, $"data {message.Length}\n{message}\n");
            stream.Append(
                System.Globalization.CultureInfo.InvariantCulture,
                $"M 644 inline file.txt\ndata {contents.Length}\n{contents}\n"
            );
        }

        var unbounded = new GitCommandOptions(GitCommandExecutionKind.LocalUnbounded);
        await Runner.RunAsync(
            Repository,
            ["fast-import", "--quiet"],
            unbounded with
            {
                StandardInput = stream.ToString(),
            },
            CancellationToken.None
        );
        await Runner.RunAsync(Repository, ["reset", "--hard", "-q"], unbounded, CancellationToken.None);
        string picked = await RevParseAsync($"main~{Count / 2}");
        using GitCliVersionControlService service = CreateService();

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        CombineHistoryPreview preview = await PreviewAsync(service, picked);
        TimeSpan previewTime = stopwatch.Elapsed;
        RemoteOpResult result = await CombineAndPublishAsync(service, picked);
        TestContext.Out.WriteLine(
            $"Preview {previewTime.TotalMilliseconds:F0} ms, combine and clean-up {(stopwatch.Elapsed - previewTime).TotalMilliseconds:F0} ms for {Count} commits."
        );

        await Assert.MultipleAsync(async () =>
        {
            Assert.That(result, Is.TypeOf<RemoteOpResult.Success>());
            Assert.That(preview.CombinedSnapshotCount, Is.EqualTo(Count / 2));
            Assert.That(
                await GitAsync("rev-list", "--count", "main"),
                Is.EqualTo(((Count / 2) + 1).ToString(System.Globalization.CultureInfo.InvariantCulture))
            );
            Assert.That(
                await GitAsync("show", "main:file.txt"),
                Is.EqualTo(Count.ToString(System.Globalization.CultureInfo.InvariantCulture))
            );
        });
    }

    // A -> B -> C with "old" still at B, combined through C: "old" keeps B's files on a root of its
    // own instead of taking C's.
    [Test]
    public async Task A_branch_inside_the_combined_range_keeps_its_own_files()
    {
        string[] commits = await CommitSeriesAsync(4);
        await GitAsync("branch", "old", commits[1]);
        using GitCliVersionControlService service = CreateService();

        Assert.That(await CombineAndPublishAsync(service, commits[2]), Is.TypeOf<RemoteOpResult.Success>());

        string trailer = $"--format=%(trailers:key={GitCliVersionControlService.CombinedHistoryTrailerKey},valueonly)";
        await Assert.MultipleAsync(async () =>
        {
            Assert.That(await GitAsync("rev-list", "--count", "old"), Is.EqualTo("1"));
            Assert.That(await RevParseAsync("old^{tree}"), Is.EqualTo(await RevParseAsync(commits[1] + "^{tree}")));
            Assert.That(await GitAsync("log", "-1", trailer, "old"), Is.EqualTo(commits[1]));
            Assert.That(await GitAsync("log", "-1", trailer, "main~1"), Is.EqualTo(commits[2]));
            Assert.That(await RevParseAsync("main^{tree}"), Is.EqualTo(await RevParseAsync(commits[3] + "^{tree}")));
            Assert.That(await GitAsync("rev-list", "--all"), Does.Not.Contain(commits[0]));
        });
    }

    [Test]
    public async Task A_rewrite_whose_refs_moved_before_the_failure_stays_pending()
    {
        string[] commits = await CommitSeriesAsync(3);
        using GitCliVersionControlService service = CreateService(new FailingAfterUpdateRefRunner(Runner));

        await Assert.ThrowsAsync<GitOperationException>(() => CombineAsync(service, commits[1]));
        CombineHistoryPreview next = await PreviewAsync(service, commits[1]);

        await Assert.MultipleAsync(async () =>
        {
            Assert.That(await GitAsync("rev-list", "--count", "main"), Is.EqualTo("2"));
            Assert.That(File.Exists(Path.Combine(Root, ".git", "beutl", "combine-history.json")), Is.True);
            Assert.That(next.ResumesPendingPush, Is.True);
        });
    }

    [Test]
    public async Task A_remote_branch_reset_behind_the_recorded_tip_is_reported_not_overwritten()
    {
        string[] commits = await CommitSeriesAsync(4);
        string remote = await CreateBareRemoteAsync();
        await GitAsync("remote", "add", "origin", remote);
        await GitAsync("push", "-u", "origin", "main");
        using GitCliVersionControlService service = CreateService();
        await PreviewAsync(service, commits[2]);
        await CombineAsync(service, commits[2]);
        // Someone rewinds origin's main to an older snapshot.
        await GitAsync("push", "--force", "origin", $"{commits[0]}:refs/heads/main");

        RemoteOpResult result = await PublishAsync(service);

        var bare = new RepositoryInfo(remote, remote);
        string remoteMain = (
            await Runner.RunAsync(bare, ["rev-parse", "main"], GitCommandOptions.Local, CancellationToken.None)
        ).Stdout.Trim();
        Assert.Multiple(() =>
        {
            Assert.That(
                result,
                Is.EqualTo(
                    new RemoteOpResult.Failed(
                        string.Format(Strings.VersionControl_CombineHistoryRemoteChangedFormat, "refs/heads/main")
                    )
                )
            );
            Assert.That(remoteMain, Is.EqualTo(commits[0]));
            Assert.That(File.Exists(Path.Combine(Root, ".git", "beutl", "combine-history.json")), Is.True);
        });
    }

    [Test]
    public async Task A_tag_of_a_tag_is_left_alone()
    {
        string[] commits = await CommitSeriesAsync(4);
        await GitAsync("tag", "-a", "inner", "-m", "Inner", commits[3]);
        await GitAsync("tag", "-a", "outer", "-m", "Outer", "inner");
        await GitAsync("tag", "-d", "inner");
        string outer = await RevParseAsync("refs/tags/outer");
        using GitCliVersionControlService service = CreateService();

        Assert.That(await CombineAndPublishAsync(service, commits[1]), Is.TypeOf<RemoteOpResult.Success>());

        Assert.That(await RevParseAsync("refs/tags/outer"), Is.EqualTo(outer));
    }

    [Test]
    public async Task A_shared_LFS_store_is_not_pruned()
    {
        string[] commits = await CommitSeriesAsync(3);
        await MarkLfsInstalledAsync();
        await GitAsync("config", "lfs.storage", CreateTemporaryDirectory());
        var runner = new CommandRecordingRunner(Runner);
        using GitCliVersionControlService service = CreateService(runner);

        Assert.That(await CombineAndPublishAsync(service, commits[1]), Is.TypeOf<RemoteOpResult.Success>());
        Assert.That(runner.Commands, Does.Not.Contain("lfs prune"));

        // The repository's own store is pruned as before.
        await GitAsync("config", "--unset", "lfs.storage");
        string[] more = await CommitSeriesAsync(2);
        Assert.That(await CombineAndPublishAsync(service, more[0]), Is.TypeOf<RemoteOpResult.Success>());
        Assert.That(runner.Commands, Does.Contain("lfs prune"));
    }

    [Test]
    public async Task A_branch_another_worktree_has_checked_out_is_not_moved()
    {
        string[] commits = await CommitSeriesAsync(3);
        string worktree = Path.Combine(CreateTemporaryDirectory(), "side");
        await GitAsync("worktree", "add", "-b", "side", worktree, commits[0]);
        using GitCliVersionControlService service = CreateService();

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => PreviewAsync(service, commits[1]));

        await Assert.MultipleAsync(async () =>
        {
            Assert.That(
                failure!.Message,
                Is.EqualTo(string.Format(Strings.VersionControl_CombineHistoryOtherWorktreeFormat, "side"))
            );
            Assert.That(await RevParseAsync("side"), Is.EqualTo(commits[0]));
        });
    }

    [Test]
    public void A_tag_signature_is_dropped_and_its_message_kept()
    {
        byte[] tag = System.Text.Encoding.UTF8.GetBytes(
            "object 1111111111111111111111111111111111111111\ntype commit\ntag v1\ntagger A <a@b> 1 +0000\n\nRelease\n-----BEGIN PGP SIGNATURE-----\nabc\n-----END PGP SIGNATURE-----\n"
        );

        byte[] rewritten = GitCliVersionControlService.RewriteTagObject(
            tag,
            "2222222222222222222222222222222222222222"
        );

        Assert.That(
            System.Text.Encoding.UTF8.GetString(rewritten),
            Is.EqualTo(
                "object 2222222222222222222222222222222222222222\ntype commit\ntag v1\ntagger A <a@b> 1 +0000\n\nRelease\n"
            )
        );
    }

    [Test]
    public void A_commit_signature_is_dropped_and_the_rest_kept_byte_for_byte()
    {
        byte[] commit = System.Text.Encoding.Latin1.GetBytes(
            "tree 3333333333333333333333333333333333333333\nparent 1111111111111111111111111111111111111111\nauthor Jö <a@b> 1 +0000\ncommitter Jö <a@b> 1 +0000\nencoding ISO-8859-1\ngpgsig -----BEGIN PGP SIGNATURE-----\n abc\n -----END PGP SIGNATURE-----\n\nMéssage\n"
        );

        byte[] rewritten = GitCliVersionControlService.RewriteCommitObject(
            commit,
            ["2222222222222222222222222222222222222222"]
        );

        Assert.That(
            rewritten,
            Is.EqualTo(
                System.Text.Encoding.Latin1.GetBytes(
                    "tree 3333333333333333333333333333333333333333\nparent 2222222222222222222222222222222222222222\nauthor Jö <a@b> 1 +0000\ncommitter Jö <a@b> 1 +0000\nencoding ISO-8859-1\n\nMéssage\n"
                )
            )
        );
    }

    // What makes Git LFS count as installed for the repository: its three filters and its four hooks.
    // No path is tracked with LFS and the hooks only name the commands, so nothing runs Git LFS.
    private async Task MarkLfsInstalledAsync()
    {
        await GitAsync("config", "filter.lfs.clean", "git-lfs clean -- %f");
        await GitAsync("config", "filter.lfs.smudge", "git-lfs smudge -- %f");
        await GitAsync("config", "filter.lfs.process", "git-lfs filter-process");
        string hooks = Path.Combine(Root, ".git", "hooks");
        Directory.CreateDirectory(hooks);
        foreach (string hook in new[] { "pre-push", "post-checkout", "post-commit", "post-merge" })
        {
            string path = Path.Combine(hooks, hook);
            await File.WriteAllTextAsync(path, $"#!/bin/sh\ntrue || git lfs {hook}\n");
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }
    }

    private GitCliVersionControlService CreateService(IGitCliRunner? runner = null) =>
        new(CreateInstalledLocator(), Repository, watcher: null, _ => runner ?? Runner);

    private static Task<CombineHistoryPreview> PreviewAsync(GitCliVersionControlService service, string sha) =>
        service.ExecuteExclusiveAsync(
            transaction => transaction.PreviewCombineHistoryAsync(sha, true, null, CancellationToken.None),
            CancellationToken.None
        );

    private static Task CombineAsync(GitCliVersionControlService service, string sha) =>
        service.ExecuteExclusiveAsync(
            async transaction =>
            {
                await transaction.CombineHistoryAsync(sha, CancellationToken.None);
                return true;
            },
            CancellationToken.None
        );

    private static Task<RemoteOpResult> PublishAsync(GitCliVersionControlService service) =>
        service.ExecuteExclusiveAsync(
            transaction => transaction.PublishCombinedHistoryAsync(null, CancellationToken.None),
            CancellationToken.None
        );

    private static async Task<RemoteOpResult> CombineAndPublishAsync(GitCliVersionControlService service, string sha)
    {
        await CombineAsync(service, sha);
        return await PublishAsync(service);
    }

    private async Task<string> GitAsync(params string[] arguments) => (await RunGitAsync(arguments)).Stdout.Trim();

    private Task<string> RevParseAsync(string revision) => GitAsync("rev-parse", revision);

    private Task<string> IdentityAsync(string commit) =>
        GitAsync("log", "-1", "--format=%an|%ae|%ad|%cn|%ce|%cd", "--date=raw", commit);

    // Commits file.txt count times, one day apart, and returns the commits oldest first.
    private async Task<string[]> CommitSeriesAsync(int count)
    {
        var commits = new string[count];
        for (int index = 0; index < count; index++)
        {
            commits[index] = await CommitAtAsync(
                "file.txt",
                $"version {index}",
                $"snapshot {index}",
                s_start.AddDays(index)
            );
        }

        return commits;
    }

    private async Task<string> CommitAtAsync(string relativePath, string contents, string message, DateTimeOffset date)
    {
        await File.WriteAllTextAsync(Path.Combine(Root, relativePath), contents);
        await RunGitAsync("add", "--", relativePath);
        await CommitWithDateAsync(message, date);
        return await RevParseAsync("HEAD");
    }

    // Writes the LFS pointer files directly, so no Git LFS is needed, as the only files of a commit.
    private async Task<string> CommitPointersAsync(
        DateTimeOffset date,
        params (string Path, char Oid, long Size)[] pointers
    )
    {
        await RunGitAsync("rm", "-r", "-q", "--cached", "--ignore-unmatch", ".");
        foreach (string file in Directory.EnumerateFiles(Root, "*.bin"))
        {
            File.Delete(file);
        }

        foreach ((string path, char oid, long size) in pointers)
        {
            await File.WriteAllTextAsync(
                Path.Combine(Root, path),
                $"version https://git-lfs.github.com/spec/v1\noid sha256:{new string(oid, 64)}\nsize {size}\n"
            );
            await RunGitAsync("add", "--", path);
        }

        await CommitWithDateAsync($"pointers {date:yyyy-MM-dd}", date);
        return await RevParseAsync("HEAD");
    }

    private Task CommitWithDateAsync(string message, DateTimeOffset date)
    {
        string stamp = date.ToString("yyyy-MM-ddTHH:mm:sszzz", System.Globalization.CultureInfo.InvariantCulture);
        return Runner.RunAsync(
            Repository,
            ["commit", "-m", message],
            GitCommandOptions.Local with
            {
                EnvironmentOverrides = new Dictionary<string, string?>
                {
                    ["GIT_AUTHOR_DATE"] = stamp,
                    ["GIT_COMMITTER_DATE"] = stamp,
                },
            },
            CancellationToken.None
        );
    }

    private async Task<string> CreateBareRemoteAsync()
    {
        string remoteRoot = CreateTemporaryDirectory();
        await Runner.RunAsync(
            new RepositoryInfo(remoteRoot, remoteRoot),
            ["init", "--bare", "-b", "main"],
            GitCommandOptions.Local,
            CancellationToken.None
        );
        return remoteRoot;
    }

    private async Task<RepositoryInfo> CloneRemoteAsync(string remoteRoot)
    {
        string peerRoot = CreateTemporaryDirectory();
        await Runner.RunAsync(
            Repository,
            ["clone", "--branch", "main", remoteRoot, peerRoot],
            GitCommandOptions.Local,
            CancellationToken.None
        );
        var peer = new RepositoryInfo(peerRoot, peerRoot);
        await Runner.RunAsync(
            peer,
            ["config", "user.name", "Peer Test"],
            GitCommandOptions.Local,
            CancellationToken.None
        );
        await Runner.RunAsync(
            peer,
            ["config", "user.email", "peer@example.invalid"],
            GitCommandOptions.Local,
            CancellationToken.None
        );
        await Runner.RunAsync(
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
        await File.WriteAllTextAsync(Path.Combine(repository.RepoRoot, relativePath), contents);
        await Runner.RunAsync(repository, ["add", "--", relativePath], GitCommandOptions.Local, CancellationToken.None);
        await Runner.RunAsync(repository, ["commit", "-m", message], GitCommandOptions.Local, CancellationToken.None);
        await Runner.RunAsync(repository, ["push"], GitCommandOptions.Local, CancellationToken.None);
    }

    // Fails the transaction that moves the refs, as a ref lock held by another process would.
    private sealed class FailingUpdateRefRunner(IGitCliRunner inner) : DelegatingGitCliRunner(inner)
    {
        public override Task<GitCommandResult> RunAsync(
            RepositoryInfo repository,
            IReadOnlyList<string> arguments,
            GitCommandOptions options,
            CancellationToken cancellationToken,
            IProgress<string>? stderrProgress = null
        )
        {
            return arguments is ["update-ref", "--stdin"]
                ? throw new GitOperationException(128, "fatal: cannot lock ref 'refs/heads/main'")
                : base.RunAsync(repository, arguments, options, cancellationToken, stderrProgress);
        }
    }

    // Moves the refs and then fails the first ref transaction, as a deadline that runs out while a
    // reference-transaction hook runs would.
    private sealed class FailingAfterUpdateRefRunner(IGitCliRunner inner) : DelegatingGitCliRunner(inner)
    {
        private bool _failed;

        public override async Task<GitCommandResult> RunAsync(
            RepositoryInfo repository,
            IReadOnlyList<string> arguments,
            GitCommandOptions options,
            CancellationToken cancellationToken,
            IProgress<string>? stderrProgress = null
        )
        {
            GitCommandResult result = await base.RunAsync(
                repository,
                arguments,
                options,
                cancellationToken,
                stderrProgress
            );
            if (!_failed && arguments is ["update-ref", "--stdin"])
            {
                _failed = true;
                throw new GitOperationException(-1, "The Git command timed out.");
            }

            return result;
        }
    }

    // Records the commands, so a test can tell whether one ran.
    private sealed class CommandRecordingRunner(IGitCliRunner inner) : DelegatingGitCliRunner(inner)
    {
        public List<string> Commands { get; } = [];

        public override Task<GitCommandResult> RunAsync(
            RepositoryInfo repository,
            IReadOnlyList<string> arguments,
            GitCommandOptions options,
            CancellationToken cancellationToken,
            IProgress<string>? stderrProgress = null
        )
        {
            Commands.Add(string.Join(' ', arguments));
            return base.RunAsync(repository, arguments, options, cancellationToken, stderrProgress);
        }
    }

    // Lets another clone push just before the first push of the combine, as a teammate could.
    private sealed class PushInterceptingRunner(IGitCliRunner inner, Func<Task> beforeFirstPush)
        : DelegatingGitCliRunner(inner)
    {
        private bool _intercepted;

        public override async Task<GitCommandResult> RunAsync(
            RepositoryInfo repository,
            IReadOnlyList<string> arguments,
            GitCommandOptions options,
            CancellationToken cancellationToken,
            IProgress<string>? stderrProgress = null
        )
        {
            if (!_intercepted && GetGitSubcommand(arguments) == "push")
            {
                _intercepted = true;
                await beforeFirstPush();
            }

            return await base.RunAsync(repository, arguments, options, cancellationToken, stderrProgress);
        }
    }
}

using System.Globalization;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;
using Beutl.Editor.Components.VersionControlTab.ViewModels;
using Beutl.Editor.Components.VersionControlTab.Views;
using Beutl.Editor.VersionControl;
using Beutl.Language;
using Beutl.ProjectSystem;
using Beutl.Services;
using Beutl.Testing.Headless;
using Moq;
using static Beutl.HeadlessUITests.GitTestSupport;

namespace Beutl.HeadlessUITests;

[TestFixture]
public class VersionControlCombineHistoryTests
{
    private static readonly CombineHistoryPreview s_preview = new(
        new string('a', 40),
        new DateTimeOffset(2026, 11, 11, 12, 0, 0, TimeSpan.Zero),
        128,
        1_288_490_189,
        ["v0.9", "beta-2"],
        HasChanges: true,
        ResumesPendingPush: false
    );

    [AvaloniaTest]
    public async Task Combining_closes_and_reopens_the_project()
    {
        await using RealGitScope git = await RealGitScope.StartAsync(
            autoCommitOnSave: false,
            autoCommitOnClose: false,
            useLfsWhenAvailable: false
        );
        Project project = await git.CreateProjectAsync("version-control-combine", "Combine");
        string projectRoot = Path.GetDirectoryName(project.Uri!.LocalPath)!;
        string first = (await RunGitAsync(git.GitPath, projectRoot, "rev-parse", "HEAD")).Trim();
        for (int index = 0; index < 2; index++)
        {
            await File.WriteAllTextAsync(Path.Combine(projectRoot, "notes.txt"), $"note {index}\n");
            await RunGitAsync(git.GitPath, projectRoot, "add", "notes.txt");
            await RunGitAsync(git.GitPath, projectRoot, "commit", "-m", $"note {index}");
        }

        string picked = (await RunGitAsync(git.GitPath, projectRoot, "rev-parse", "HEAD~1")).Trim();
        Project beforeCombine = TestShell.Project.CurrentProject.Value!;

        CombineHistoryPreview preview = await TestShell.VersionControl.PreviewCombineHistoryAsync(picked, fetch: true);
        RemoteOpResult result = await TestShell.VersionControl.CombineHistoryAsync(
            picked,
            progress: null,
            CancellationToken.None
        );
        HeadlessTestHelpers.Settle();

        string root = (await RunGitAsync(git.GitPath, projectRoot, "rev-list", "--max-parents=0", "HEAD")).Trim();
        string history = await RunGitAsync(git.GitPath, projectRoot, "rev-list", "HEAD");
        string trailer = (
            await RunGitAsync(
                git.GitPath,
                projectRoot,
                "log",
                "-1",
                $"--format=%(trailers:key={GitCliVersionControlService.CombinedHistoryTrailerKey},valueonly)",
                root
            )
        ).Trim();
        Assert.Multiple(() =>
        {
            Assert.That(result, Is.TypeOf<RemoteOpResult.Success>(), () =>
                result is RemoteOpResult.Failed failed ? failed.Stderr : result.ToString()
            );
            Assert.That(preview.CombinedSnapshotCount, Is.EqualTo(2));
            // The project closed for the rewrite and opened again on the same files.
            Assert.That(TestShell.Project.CurrentProject.Value, Is.Not.Null.And.Not.SameAs(beforeCombine));
            Assert.That(trailer, Is.EqualTo(picked));
            Assert.That(history, Does.Not.Contain(first));
            Assert.That(File.ReadAllText(Path.Combine(projectRoot, "notes.txt")), Is.EqualTo("note 1\n"));
        });
    }

    // The tab that starts a combine is closed with the project, which cancels its token. The pushes
    // after the reopen still have to run, or the first combine only rewrites the local history.
    [AvaloniaTest]
    public async Task The_first_combine_reaches_the_remote_although_the_close_cancels_the_tab()
    {
        await using RealGitScope git = await RealGitScope.StartAsync(
            autoCommitOnSave: false,
            autoCommitOnClose: false,
            useLfsWhenAvailable: false
        );
        Project project = await git.CreateProjectAsync("version-control-combine-push", "Combine");
        string projectRoot = Path.GetDirectoryName(project.Uri!.LocalPath)!;
        string first = (await RunGitAsync(git.GitPath, projectRoot, "rev-parse", "HEAD")).Trim();
        for (int index = 0; index < 2; index++)
        {
            await File.WriteAllTextAsync(Path.Combine(projectRoot, "notes.txt"), $"note {index}\n");
            await RunGitAsync(git.GitPath, projectRoot, "add", "notes.txt");
            await RunGitAsync(git.GitPath, projectRoot, "commit", "-m", $"note {index}");
        }

        string remoteRoot = Path.Combine(BeutlHomeIsolation.CurrentHome!, "version-control-combine-push-remote.git");
        await RunGitAsync(git.GitPath, projectRoot, "init", "--bare", "-b", "main", remoteRoot);
        await TestShell.VersionControl.SetRemoteAsync(GitRemoteUrl.Parse(remoteRoot), null, CancellationToken.None);
        Assert.That(await TestShell.VersionControl.PushAsync(progress: null), Is.TypeOf<RemoteOpResult.Success>());
        string picked = (await RunGitAsync(git.GitPath, projectRoot, "rev-parse", "HEAD~1")).Trim();
        await TestShell.VersionControl.PreviewCombineHistoryAsync(picked, fetch: true);

        // As the tab's operation token does: the project's close cancels it.
        using var tabCancellation = new CancellationTokenSource();
        using IDisposable closing = TestShell.Project.CurrentProject.Subscribe(current =>
        {
            if (current is null)
            {
                tabCancellation.Cancel();
            }
        });
        using var notifications = new NotificationCapture(TestShell.Notifications);
        RemoteOpResult result = await TestShell.VersionControl.CombineHistoryAsync(
            picked,
            progress: null,
            tabCancellation.Token
        );
        HeadlessTestHelpers.Settle();

        string remoteHistory = await RunGitAsync(git.GitPath, remoteRoot, "rev-list", "--all");
        string remoteMain = (await RunGitAsync(git.GitPath, remoteRoot, "rev-parse", "main")).Trim();
        string localMain = (await RunGitAsync(git.GitPath, projectRoot, "rev-parse", "HEAD")).Trim();
        Assert.Multiple(() =>
        {
            Assert.That(tabCancellation.IsCancellationRequested, Is.True, "The close did not cancel the tab's token.");
            Assert.That(result, Is.TypeOf<RemoteOpResult.Success>(), () =>
                result is RemoteOpResult.Failed failed ? failed.Stderr : result.ToString()
            );
            Assert.That(remoteMain, Is.EqualTo(localMain));
            Assert.That(remoteHistory, Does.Not.Contain(first));
            Assert.That(
                notifications.All.Select(static notification => notification.Message),
                Does.Contain(Strings.VersionControl_CombineHistoryDoneRemote)
            );
        });
    }

    // The tab that started the combine is gone after the reopen, so a push that fails then is reported
    // by the coordinator, once, with how to send the rest.
    [AvaloniaTest]
    public async Task A_push_that_fails_after_the_reopen_is_reported_once()
    {
        await using RealGitScope git = await RealGitScope.StartAsync(
            autoCommitOnSave: false,
            autoCommitOnClose: false,
            useLfsWhenAvailable: false
        );
        Project project = await git.CreateProjectAsync("version-control-combine-push-fails", "Combine");
        string projectRoot = Path.GetDirectoryName(project.Uri!.LocalPath)!;
        for (int index = 0; index < 2; index++)
        {
            await File.WriteAllTextAsync(Path.Combine(projectRoot, "notes.txt"), $"note {index}\n");
            await RunGitAsync(git.GitPath, projectRoot, "add", "notes.txt");
            await RunGitAsync(git.GitPath, projectRoot, "commit", "-m", $"note {index}");
        }

        string remoteRoot = Path.Combine(
            BeutlHomeIsolation.CurrentHome!,
            "version-control-combine-push-fails-remote.git"
        );
        await RunGitAsync(git.GitPath, projectRoot, "init", "--bare", "-b", "main", remoteRoot);
        await TestShell.VersionControl.SetRemoteAsync(GitRemoteUrl.Parse(remoteRoot), null, CancellationToken.None);
        Assert.That(await TestShell.VersionControl.PushAsync(progress: null), Is.TypeOf<RemoteOpResult.Success>());
        string picked = (await RunGitAsync(git.GitPath, projectRoot, "rev-parse", "HEAD~1")).Trim();
        await TestShell.VersionControl.PreviewCombineHistoryAsync(picked, fetch: true);
        // Origin goes away after the preview, so the fetch before the pushes fails.
        Directory.Move(remoteRoot, remoteRoot + ".gone");

        using var tabCancellation = new CancellationTokenSource();
        using IDisposable closing = TestShell.Project.CurrentProject.Subscribe(current =>
        {
            if (current is null)
            {
                tabCancellation.Cancel();
            }
        });
        using var notifications = new NotificationCapture(TestShell.Notifications);
        RemoteOpResult result = await TestShell.VersionControl.CombineHistoryAsync(
            picked,
            progress: null,
            tabCancellation.Token
        );
        HeadlessTestHelpers.Settle();

        Notification[] errors = notifications
            .All.Where(static notification => notification.Title == Strings.VersionControl_ErrorTitle)
            .ToArray();
        Assert.Multiple(() =>
        {
            Assert.That(tabCancellation.IsCancellationRequested, Is.True, "The close did not cancel the tab's token.");
            // The tab would show a failure with text itself; this one it shows nothing for.
            Assert.That(result, Is.EqualTo(new RemoteOpResult.Failed(string.Empty)));
            Assert.That(errors, Has.Length.EqualTo(1));
            Assert.That(errors.Single().Message, Does.EndWith(Strings.VersionControl_CombineHistoryResume));
            Assert.That(CountOf(errors.Single().Message, Strings.VersionControl_CombineHistoryResume), Is.EqualTo(1));
            Assert.That(
                notifications.All.Select(static notification => notification.Message),
                Does.Not.Contain(Strings.VersionControl_CombineHistoryDoneRemote)
            );
        });

        // Running Combine again resumes the pushes without closing the project; the tab that starts it
        // stays open, and the failure still shows once, with the guidance once.
        Project beforeResume = TestShell.Project.CurrentProject.Value!;
        RemoteOpResult resumed = await TestShell.VersionControl.CombineHistoryAsync(
            picked,
            progress: null,
            CancellationToken.None
        );
        HeadlessTestHelpers.Settle();

        Notification[] resumeErrors = notifications
            .All.Where(static notification => notification.Title == Strings.VersionControl_ErrorTitle)
            .Skip(1)
            .ToArray();
        Assert.Multiple(() =>
        {
            Assert.That(TestShell.Project.CurrentProject.Value, Is.SameAs(beforeResume));
            Assert.That(resumed, Is.EqualTo(new RemoteOpResult.Failed(string.Empty)));
            Assert.That(resumeErrors, Has.Length.EqualTo(1));
            Assert.That(
                CountOf(resumeErrors.Single().Message, Strings.VersionControl_CombineHistoryResume),
                Is.EqualTo(1)
            );
        });

        static int CountOf(string text, string part) =>
            (text.Length - text.Replace(part, string.Empty, StringComparison.Ordinal).Length) / part.Length;
    }

    // The rewrite fails after the project closed (a hook refuses the ref update). The tab that started
    // the combine is gone by then, so the coordinator reports it, once, without the resume guidance,
    // since nothing waits to be pushed (#5545).
    [AvaloniaTest]
    public async Task A_rewrite_that_fails_after_the_close_is_reported_once()
    {
        await using RealGitScope git = await RealGitScope.StartAsync(
            autoCommitOnSave: false,
            autoCommitOnClose: false,
            useLfsWhenAvailable: false
        );
        Project project = await git.CreateProjectAsync("version-control-combine-rewrite-fails", "Combine");
        string projectRoot = Path.GetDirectoryName(project.Uri!.LocalPath)!;
        for (int index = 0; index < 2; index++)
        {
            await File.WriteAllTextAsync(Path.Combine(projectRoot, "notes.txt"), $"note {index}\n");
            await RunGitAsync(git.GitPath, projectRoot, "add", "notes.txt");
            await RunGitAsync(git.GitPath, projectRoot, "commit", "-m", $"note {index}");
        }

        string picked = (await RunGitAsync(git.GitPath, projectRoot, "rev-parse", "HEAD~1")).Trim();
        string head = (await RunGitAsync(git.GitPath, projectRoot, "rev-parse", "HEAD")).Trim();
        await TestShell.VersionControl.PreviewCombineHistoryAsync(picked, fetch: false);
        // Every ref transaction is refused from here on; the first one is the combine's own.
        string hooks = (await RunGitAsync(git.GitPath, projectRoot, "rev-parse", "--git-path", "hooks")).Trim();
        hooks = Path.IsPathRooted(hooks) ? hooks : Path.Combine(projectRoot, hooks);
        Directory.CreateDirectory(hooks);
        string refusingHook = Path.Combine(hooks, "reference-transaction");
        await File.WriteAllTextAsync(
            refusingHook,
            "#!/bin/sh\nif [ \"$1\" = prepared ]; then echo refused by the test >&2; exit 1; fi\nexit 0\n"
        );
        if (!OperatingSystem.IsWindows())
        {
            // Git runs only executable hooks outside Windows.
            File.SetUnixFileMode(
                refusingHook,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
            );
        }

        using var tabCancellation = new CancellationTokenSource();
        using IDisposable closing = TestShell.Project.CurrentProject.Subscribe(current =>
        {
            if (current is null)
            {
                tabCancellation.Cancel();
            }
        });
        Project beforeCombine = TestShell.Project.CurrentProject.Value!;
        using var notifications = new NotificationCapture(TestShell.Notifications);
        RemoteOpResult result = await TestShell.VersionControl.CombineHistoryAsync(
            picked,
            progress: null,
            tabCancellation.Token
        );
        HeadlessTestHelpers.Settle();
        File.Delete(refusingHook);

        Notification[] errors = notifications
            .All.Where(static notification => notification.Title == Strings.VersionControl_ErrorTitle)
            .ToArray();
        string localMain = (await RunGitAsync(git.GitPath, projectRoot, "rev-parse", "HEAD")).Trim();
        Assert.Multiple(() =>
        {
            Assert.That(tabCancellation.IsCancellationRequested, Is.True, "The combine did not close the project.");
            Assert.That(result, Is.EqualTo(new RemoteOpResult.Failed(string.Empty)));
            Assert.That(TestShell.Project.CurrentProject.Value, Is.Not.Null.And.Not.SameAs(beforeCombine));
            Assert.That(errors, Has.Length.EqualTo(1));
            Assert.That(notifications.All, Has.Count.EqualTo(1));
            Assert.That(errors.Single().Message, Does.Not.Contain(Strings.VersionControl_CombineHistoryResume));
            Assert.That(localMain, Is.EqualTo(head));
        });
    }

    // Another copy combined the whole history into one snapshot and sent it. Pull takes it over in
    // the pull's own close/reopen cycle, and the coordinator says so once.
    [AvaloniaTest]
    public async Task Pulling_a_history_another_copy_combined_reopens_the_project_and_notifies_once()
    {
        await using RealGitScope git = await RealGitScope.StartAsync(
            autoCommitOnSave: false,
            autoCommitOnClose: false,
            useLfsWhenAvailable: false
        );
        (string projectRoot, string remoteRoot, string first) = await PrepareCombinedRemoteAsync(
            git,
            "version-control-adopt-pull"
        );
        TestShell.VersionControl.ConfirmPullAsync = _ => Task.FromResult(true);
        Project beforePull = TestShell.Project.CurrentProject.Value!;

        using var notifications = new NotificationCapture(TestShell.Notifications);
        RemoteOpResult result = await TestShell.VersionControl.PullAsync(progress: null, CancellationToken.None);
        HeadlessTestHelpers.Settle();

        string localMain = (await RunGitAsync(git.GitPath, projectRoot, "rev-parse", "HEAD")).Trim();
        string remoteMain = (await RunGitAsync(git.GitPath, remoteRoot, "rev-parse", "main")).Trim();
        string[] messages = notifications.All.Select(static notification => notification.Message).ToArray();
        Assert.Multiple(() =>
        {
            Assert.That(result, Is.TypeOf<RemoteOpResult.Success>(), () =>
                result is RemoteOpResult.Failed failed ? failed.Stderr : result.ToString()
            );
            Assert.That(TestShell.Project.CurrentProject.Value, Is.Not.Null.And.Not.SameAs(beforePull));
            Assert.That(localMain, Is.EqualTo(remoteMain));
            Assert.That(messages, Is.EqualTo(new[] { Strings.VersionControl_CombinedHistoryAdopted }));
            Assert.That(File.ReadAllText(Path.Combine(projectRoot, "notes.txt")), Is.EqualTo("note 1\n"));
        });
        string history = await RunGitAsync(git.GitPath, projectRoot, "rev-list", "HEAD");
        Assert.That(history, Does.Not.Contain(first));
    }

    // A push that meets a combined history takes it over first and then sends the snapshot this copy
    // still had, all in the one push.
    [AvaloniaTest]
    public async Task Pushing_onto_a_history_another_copy_combined_takes_it_over_and_sends_the_rest()
    {
        await using RealGitScope git = await RealGitScope.StartAsync(
            autoCommitOnSave: false,
            autoCommitOnClose: false,
            useLfsWhenAvailable: false
        );
        (string projectRoot, string remoteRoot, string first) = await PrepareCombinedRemoteAsync(
            git,
            "version-control-adopt-push"
        );
        await File.WriteAllTextAsync(Path.Combine(projectRoot, "notes.txt"), "note 2\n");
        await RunGitAsync(git.GitPath, projectRoot, "add", "notes.txt");
        await RunGitAsync(git.GitPath, projectRoot, "commit", "-m", "note 2");
        TestShell.VersionControl.ConfirmPullAsync = _ => Task.FromResult(true);

        using var tabCancellation = new CancellationTokenSource();
        using IDisposable closing = TestShell.Project.CurrentProject.Subscribe(current =>
        {
            if (current is null)
            {
                tabCancellation.Cancel();
            }
        });
        using var notifications = new NotificationCapture(TestShell.Notifications);
        RemoteOpResult result = await TestShell.VersionControl.PushAsync(progress: null, tabCancellation.Token);
        HeadlessTestHelpers.Settle();

        string localMain = (await RunGitAsync(git.GitPath, projectRoot, "rev-parse", "HEAD")).Trim();
        string remoteMain = (await RunGitAsync(git.GitPath, remoteRoot, "rev-parse", "main")).Trim();
        string remoteHistory = await RunGitAsync(git.GitPath, remoteRoot, "rev-list", "--all");
        string[] messages = notifications.All.Select(static notification => notification.Message).ToArray();
        Assert.Multiple(() =>
        {
            Assert.That(tabCancellation.IsCancellationRequested, Is.True, "The close did not cancel the tab's token.");
            Assert.That(result, Is.TypeOf<RemoteOpResult.Success>(), () =>
                result is RemoteOpResult.Failed failed ? failed.Stderr : result.ToString()
            );
            Assert.That(remoteMain, Is.EqualTo(localMain));
            Assert.That(remoteHistory, Does.Not.Contain(first));
            Assert.That(
                messages,
                Is.EqualTo(new[] { string.Format(Strings.VersionControl_CombinedHistoryAdoptedWithSnapshotsFormat, 1) })
            );
        });
    }

    // The take-over succeeds but origin then refuses the snapshots. The user sees one error that says
    // the history was switched and the snapshots were not sent, and no success before it.
    [AvaloniaTest]
    public async Task A_push_that_fails_after_the_take_over_reports_one_error_and_no_success()
    {
        await using RealGitScope git = await RealGitScope.StartAsync(
            autoCommitOnSave: false,
            autoCommitOnClose: false,
            useLfsWhenAvailable: false
        );
        (string projectRoot, string remoteRoot, _) = await PrepareCombinedRemoteAsync(
            git,
            "version-control-adopt-push-fails"
        );
        await File.WriteAllTextAsync(Path.Combine(projectRoot, "notes.txt"), "note 2\n");
        await RunGitAsync(git.GitPath, projectRoot, "add", "notes.txt");
        await RunGitAsync(git.GitPath, projectRoot, "commit", "-m", "note 2");
        // Origin refuses every push from here on; the fetches still work.
        string refusingHook = Path.Combine(remoteRoot, "hooks", "pre-receive");
        await File.WriteAllTextAsync(refusingHook, "#!/bin/sh\necho refused by the test >&2\nexit 1\n");
        if (!OperatingSystem.IsWindows())
        {
            // Git runs only executable hooks outside Windows.
            File.SetUnixFileMode(
                refusingHook,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
            );
        }
        TestShell.VersionControl.ConfirmPullAsync = _ => Task.FromResult(true);
        string remoteBefore = (await RunGitAsync(git.GitPath, remoteRoot, "rev-parse", "main")).Trim();

        using var notifications = new NotificationCapture(TestShell.Notifications);
        RemoteOpResult result = await TestShell.VersionControl.PushAsync(progress: null, CancellationToken.None);
        HeadlessTestHelpers.Settle();

        string localParent = (await RunGitAsync(git.GitPath, projectRoot, "rev-parse", "HEAD~1")).Trim();
        string remoteAfter = (await RunGitAsync(git.GitPath, remoteRoot, "rev-parse", "main")).Trim();
        Notification[] all = notifications.All.ToArray();
        Assert.Multiple(() =>
        {
            Assert.That(result, Is.EqualTo(new RemoteOpResult.Failed(string.Empty)));
            // The history was switched locally: the carried-over snapshot sits on origin's tip.
            Assert.That(localParent, Is.EqualTo(remoteBefore));
            Assert.That(remoteAfter, Is.EqualTo(remoteBefore));
            Assert.That(all, Has.Length.EqualTo(1));
            Assert.That(all.Single().Title, Is.EqualTo(Strings.VersionControl_ErrorTitle));
            Assert.That(all.Single().Message, Does.StartWith(Strings.VersionControl_CombinedHistoryAdoptedPushFailed));
            Assert.That(all.Single().Message, Does.Contain("refused by the test"));
        });
    }

    // The take-over fails after the project closed (an ignored file is in the way). The tab that
    // started the pull is gone by then, so the coordinator reports it, once (#5545).
    [AvaloniaTest]
    public async Task A_take_over_that_fails_after_the_close_is_reported_once()
    {
        await using RealGitScope git = await RealGitScope.StartAsync(
            autoCommitOnSave: false,
            autoCommitOnClose: false,
            useLfsWhenAvailable: false
        );
        const string name = "version-control-adopt-fails";
        (string projectRoot, _, _) = await PrepareCombinedRemoteAsync(git, name);
        string peerRoot = Path.Combine(BeutlHomeIsolation.CurrentHome!, name + "-peer");
        await File.WriteAllTextAsync(Path.Combine(peerRoot, "ignored.dat"), "from peer");
        await RunGitAsync(git.GitPath, peerRoot, "add", "--", "ignored.dat");
        await RunGitAsync(
            git.GitPath,
            peerRoot,
            "-c",
            "user.name=Peer",
            "-c",
            "user.email=peer@example.invalid",
            "commit",
            "-m",
            "peer adds a file"
        );
        await RunGitAsync(git.GitPath, peerRoot, "push", "origin", "HEAD:refs/heads/main");
        string exclude = (
            await RunGitAsync(git.GitPath, projectRoot, "rev-parse", "--git-path", "info/exclude")
        ).Trim();
        await File.AppendAllTextAsync(
            Path.IsPathRooted(exclude) ? exclude : Path.Combine(projectRoot, exclude),
            "ignored.dat\n"
        );
        await File.WriteAllTextAsync(Path.Combine(projectRoot, "ignored.dat"), "local only");
        string head = (await RunGitAsync(git.GitPath, projectRoot, "rev-parse", "HEAD")).Trim();
        TestShell.VersionControl.ConfirmPullAsync = _ => Task.FromResult(true);
        Project beforePull = TestShell.Project.CurrentProject.Value!;

        using var notifications = new NotificationCapture(TestShell.Notifications);
        RemoteOpResult result = await TestShell.VersionControl.PullAsync(progress: null, CancellationToken.None);
        HeadlessTestHelpers.Settle();

        Notification[] errors = notifications
            .All.Where(static notification => notification.Title == Strings.VersionControl_ErrorTitle)
            .ToArray();
        string localMain = (await RunGitAsync(git.GitPath, projectRoot, "rev-parse", "HEAD")).Trim();
        Assert.Multiple(() =>
        {
            Assert.That(result, Is.EqualTo(new RemoteOpResult.Failed(string.Empty)));
            Assert.That(TestShell.Project.CurrentProject.Value, Is.Not.Null.And.Not.SameAs(beforePull));
            Assert.That(errors, Has.Length.EqualTo(1));
            Assert.That(notifications.All, Has.Count.EqualTo(1));
            Assert.That(localMain, Is.EqualTo(head));
            Assert.That(File.ReadAllText(Path.Combine(projectRoot, "ignored.dat")), Is.EqualTo("local only"));
        });
    }

    // Pushes the project's two notes to a bare remote, then has another clone combine that whole
    // history into one root and force-push it. Returns the project's first snapshot, which the
    // combined history no longer has.
    private static async Task<(string ProjectRoot, string RemoteRoot, string First)> PrepareCombinedRemoteAsync(
        RealGitScope git,
        string name
    )
    {
        Project project = await git.CreateProjectAsync(name, "Adopt");
        string projectRoot = Path.GetDirectoryName(project.Uri!.LocalPath)!;
        string first = (await RunGitAsync(git.GitPath, projectRoot, "rev-parse", "HEAD")).Trim();
        for (int index = 0; index < 2; index++)
        {
            await File.WriteAllTextAsync(Path.Combine(projectRoot, "notes.txt"), $"note {index}\n");
            await RunGitAsync(git.GitPath, projectRoot, "add", "notes.txt");
            await RunGitAsync(git.GitPath, projectRoot, "commit", "-m", $"note {index}");
        }

        string remoteRoot = Path.Combine(BeutlHomeIsolation.CurrentHome!, name + "-remote.git");
        await RunGitAsync(git.GitPath, projectRoot, "init", "--bare", "-b", "main", remoteRoot);
        await TestShell.VersionControl.SetRemoteAsync(GitRemoteUrl.Parse(remoteRoot), null, CancellationToken.None);
        Assert.That(await TestShell.VersionControl.PushAsync(progress: null), Is.TypeOf<RemoteOpResult.Success>());

        string peerRoot = Path.Combine(BeutlHomeIsolation.CurrentHome!, name + "-peer");
        await RunGitAsync(git.GitPath, projectRoot, "clone", remoteRoot, peerRoot);
        string combinedFrom = (await RunGitAsync(git.GitPath, peerRoot, "rev-parse", "HEAD")).Trim();
        string tree = (await RunGitAsync(git.GitPath, peerRoot, "rev-parse", "HEAD^{tree}")).Trim();
        string root = (
            await RunGitAsync(
                git.GitPath,
                peerRoot,
                "-c",
                "user.name=Peer",
                "-c",
                "user.email=peer@example.invalid",
                "commit-tree",
                tree,
                "-m",
                "Combined history up to 2026-12-11",
                "-m",
                $"{GitCliVersionControlService.CombinedHistoryTrailerKey}: {combinedFrom}"
            )
        ).Trim();
        await RunGitAsync(git.GitPath, peerRoot, "push", "--force", "origin", $"{root}:refs/heads/main");
        await RunGitAsync(git.GitPath, peerRoot, "reset", "--quiet", "--hard", root);
        return (projectRoot, remoteRoot, first);
    }

    [AvaloniaTest]
    public async Task The_history_list_frames_the_combined_rows_and_a_click_moves_the_boundary()
    {
        await TestReset.ResetShellAsync();
        var coordinator = CreateCoordinator(_ => Task.FromResult(s_preview));
        using CombineFixture fixture = await CombineFixture.CreateAsync(coordinator.Object, width: 380);
        VersionControlTabViewModel model = fixture.ViewModel;
        model.HasMoreHistory.Value = true;

        model.Commits[2].CombineHistoryCommand.Execute();
        HeadlessTestHelpers.Render(3);
        ListBox list = fixture.CommitList;
        Assert.Multiple(() =>
        {
            Assert.That(fixture.Bar.IsEffectivelyVisible, Is.True);
            Assert.That(fixture.LoadMore.IsEffectivelyVisible, Is.False);
            Assert.That(Frame(list, 1).IsVisible, Is.False);
            Assert.That(Frame(list, 2).IsVisible, Is.True);
            Assert.That(Frame(list, 5).IsVisible, Is.True);
        });

        HeadlessTestHelpers.Click((ListBoxItem)list.ContainerFromIndex(4)!, ticks: 3);
        Assert.Multiple(() =>
        {
            Assert.That(model.CombineBoundary.Value, Is.SameAs(model.Commits[4]));
            Assert.That(Frame(list, 2).IsVisible, Is.False);
            Assert.That(model.ShowingDetail.Value, Is.False);
        });

        fixture.Window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
        HeadlessTestHelpers.Render(3);
        Assert.Multiple(() =>
        {
            Assert.That(model.IsCombining.Value, Is.False);
            Assert.That(fixture.Bar.IsEffectivelyVisible, Is.False);
            Assert.That(fixture.LoadMore.IsEffectivelyVisible, Is.True);
        });
    }

    [AvaloniaTest]
    [Explicit("Writes artifacts/pr-images for visual review.")]
    public async Task Capture_the_combine_mode()
    {
        string? root = FindRepositoryRoot();
        Assert.That(root, Is.Not.Null, "The repository root was not found.");
        string output = Path.Combine(root!, "artifacts", "pr-images");
        Directory.CreateDirectory(output);
        foreach (string culture in new[] { "en-US", "ja-JP" })
        {
            CultureInfo previousCulture = CultureInfo.CurrentCulture;
            CultureInfo previousUiCulture = CultureInfo.CurrentUICulture;
            CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(culture);
            try
            {
                await TestReset.ResetShellAsync();
                var pending = new TaskCompletionSource<CombineHistoryPreview>();
                var coordinator = CreateCoordinator(_ => pending.Task);
                using CombineFixture fixture = await CombineFixture.CreateAsync(coordinator.Object, width: 380);
                string suffix = culture == "en-US" ? string.Empty : "-" + culture[..2];
                fixture.ViewModel.Commits[2].CombineHistoryCommand.Execute();
                Capture(fixture.Window, Path.Combine(output, $"combine-history-mode-calculating{suffix}.png"));
                pending.SetResult(s_preview);
                Capture(fixture.Window, Path.Combine(output, $"combine-history-mode{suffix}.png"));
            }
            finally
            {
                CultureInfo.CurrentCulture = previousCulture;
                CultureInfo.CurrentUICulture = previousUiCulture;
            }
        }

        static void Capture(Window window, string path)
        {
            HeadlessTestHelpers.Render(3);
            using WriteableBitmap frame = window.CaptureRenderedFrame()
                ?? throw new AssertionException("No headless frame was rendered.");
            frame.Save(path, PngBitmapEncoderOptions.Default);
        }
    }

    private static Mock<IProjectVersionControlCoordinator> CreateCoordinator(
        Func<string, Task<CombineHistoryPreview>> preview
    )
    {
        var coordinator = new Mock<IProjectVersionControlCoordinator>();
        coordinator
            .Setup(x =>
                x.PreviewCombineHistoryAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>())
            )
            .Returns((string sha, bool _, CancellationToken _) => preview(sha));
        return coordinator;
    }

    private static CombineRangeFrame Frame(ListBox list, int index) =>
        ((ListBoxItem)list.ContainerFromIndex(index)!).GetVisualDescendants().OfType<CombineRangeFrame>().Single();

    private static string? FindRepositoryRoot()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory != null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "global.json")))
                return directory.FullName;

            directory = directory.Parent;
        }

        return null;
    }

    // The version control tab in its narrow layout over six realistic snapshots.
    private sealed class CombineFixture : IDisposable
    {
        private readonly MockedVersionControlTab _tab;

        private CombineFixture(MockedVersionControlTab tab, Window window, VersionControlHistoryView history)
        {
            _tab = tab;
            Window = window;
            History = history;
        }

        public Window Window { get; }

        public VersionControlHistoryView History { get; }

        public VersionControlTabViewModel ViewModel => _tab.ViewModel;

        public ListBox CommitList => History.FindControl<ListBox>("CommitList")!;

        public Border Bar => History.FindControl<Border>("CombineBar")!;

        public Button LoadMore =>
            History
                .GetVisualDescendants()
                .OfType<Button>()
                .Single(button => button.Content as string == Strings.VersionControl_LoadMore);

        public static async Task<CombineFixture> CreateAsync(
            IProjectVersionControlCoordinator coordinator,
            double width
        )
        {
            DateTimeOffset now = DateTimeOffset.Now;
            CommitInfo[] commits =
            [
                Commit(6, "Color grade the closing shot", now.AddMinutes(-12), SnapshotKind.Manual),
                Commit(5, "Saved", now.AddHours(-3), SnapshotKind.Save),
                Commit(4, "Replace the interview B-roll", now.AddDays(-1), SnapshotKind.Manual),
                Commit(3, "Saved", now.AddDays(-2), SnapshotKind.Save),
                Commit(2, "Rough cut", now.AddDays(-9), SnapshotKind.Manual),
                Commit(1, "Created the project", now.AddDays(-30), SnapshotKind.Init),
            ];
            string root = Path.Combine(BeutlHomeIsolation.CurrentHome!, $"combine-mode-{Guid.NewGuid():N}");
            MockedVersionControlTab tab = await MockedVersionControlTab.CreateAsync(
                root,
                commits,
                [],
                string.Empty,
                coordinator: coordinator
            );
            var view = new VersionControlTabView { DataContext = tab.ViewModel };
            var window = new Window
            {
                Content = view,
                Width = width,
                Height = 840,
            };
            window.Show();
            tab.ViewModel.IsSelected.Value = true;
            HeadlessTestHelpers.Render(3);
            VersionControlHistoryView history = view.FindControl<VersionControlHistoryView>(
                view.IsNarrowLayout ? "NarrowHistoryRoot" : "WideHistoryView"
            )!;
            return new CombineFixture(tab, window, history);
        }

        public void Dispose()
        {
            Window.Close();
            _tab.Dispose();
        }

        private static CommitInfo Commit(int index, string subject, DateTimeOffset date, SnapshotKind kind)
        {
            string sha = index.ToString("x40", CultureInfo.InvariantCulture);
            return new CommitInfo(sha, sha[..7], subject, "Yuto", date, kind);
        }
    }
}

using Avalonia.Headless.NUnit;
using Beutl.Configuration;
using Beutl.Editor.VersionControl;
using Beutl.Services;
using Microsoft.Extensions.Time.Testing;
using static Beutl.HeadlessUITests.GitTestSupport;

namespace Beutl.HeadlessUITests;

[TestFixture, NonParallelizable]
public sealed class SharedMediaRepositoryServiceTests
{
    private static readonly byte[] s_png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+ip1sAAAAASUVORK5CYII=");

    [AvaloniaTest]
    public async Task PublishAsync_commits_and_pushes_only_the_referenced_new_and_changed_files()
    {
        using var environment = new IsolatedGitEnvironment();
        string gitExe = FindGitOrIgnore();
        string work = Directory.CreateTempSubdirectory("beutl-shared-publish-").FullName;
        try
        {
            string origin = await CreateBareRepositoryAsync(gitExe, Path.Combine(work, "origin.git"));
            string footage = Path.Combine(work, "footage");
            await InitializeRepositoryAsync(gitExe, footage, origin);
            await CommitAndPushAsync(gitExe, footage, "tracked.png", "old\n", "initial media");
            string changed = Path.Combine(footage, "tracked.png");
            string added = Path.Combine(footage, "new.png");
            string unreferenced = Path.Combine(footage, "unreferenced.png");
            await File.WriteAllTextAsync(changed, "changed\n");
            await File.WriteAllTextAsync(added, "new\n");
            await File.WriteAllTextAsync(unreferenced, "not referenced\n");

            using var service = new SharedMediaRepositoryService(CreateLocator(gitExe));
            IReadOnlyList<SharedMediaPushFailure> failures = await service.PublishAsync(
                [new SharedMediaFileGroup("footage", footage, [added, changed])],
                projectRepositoryRoot: null,
                progress: null,
                CancellationToken.None,
                projectName: "Cut");

            string localHead = (await RunGitAsync(gitExe, footage, "rev-parse", "HEAD")).Trim();
            string originHead = (await RunGitAsync(gitExe, origin, "rev-parse", "main")).Trim();
            string originFiles = await RunGitAsync(
                gitExe,
                origin,
                "show",
                "--no-show-signature",
                "--format=",
                "--name-only",
                "--no-renames",
                "HEAD");
            string originMessage = (await RunGitAsync(gitExe, origin, "log", "-1", "--format=%s")).Trim();
            string status = await RunGitAsync(
                gitExe,
                footage,
                "status",
                "--porcelain=v1",
                "-z",
                "--untracked-files=all");
            Assert.Multiple(() =>
            {
                Assert.That(failures, Is.Empty);
                Assert.That(originHead, Is.EqualTo(localHead));
                Assert.That(originFiles, Does.Contain("tracked.png"));
                Assert.That(originFiles, Does.Contain("new.png"));
                Assert.That(originFiles, Does.Not.Contain("unreferenced.png"));
                Assert.That(originMessage, Is.EqualTo("Add media used by Cut"));
                Assert.That(status, Does.Contain("?? unreferenced.png"));
            });
        }
        finally
        {
            Directory.Delete(work, recursive: true);
        }
    }

    [AvaloniaTest]
    public async Task PublishAsync_skips_a_folder_inside_the_projects_repository_one_without_origin_and_a_plain_folder()
    {
        using var environment = new IsolatedGitEnvironment();
        string gitExe = FindGitOrIgnore();
        string work = Directory.CreateTempSubdirectory("beutl-shared-skip-").FullName;
        try
        {
            string projectRoot = Path.Combine(work, "project");
            await InitializeRepositoryAsync(gitExe, projectRoot, origin: null);
            string projectHead = await CommitAsync(gitExe, projectRoot, "project.bep", "project\n", "project");
            string inside = Directory.CreateDirectory(Path.Combine(projectRoot, "inside")).FullName;
            string insideFile = Path.Combine(inside, "new.png");
            await File.WriteAllTextAsync(insideFile, "media\n");

            string noOrigin = Path.Combine(work, "no-origin");
            await InitializeRepositoryAsync(gitExe, noOrigin, origin: null);
            string noOriginHead = await CommitAsync(gitExe, noOrigin, "existing.png", "existing\n", "initial");
            string noOriginFile = Path.Combine(noOrigin, "new.png");
            await File.WriteAllTextAsync(noOriginFile, "media\n");

            string plain = Directory.CreateDirectory(Path.Combine(work, "plain")).FullName;
            string plainFile = Path.Combine(plain, "new.png");
            await File.WriteAllTextAsync(plainFile, "media\n");

            using var service = new SharedMediaRepositoryService(CreateLocator(gitExe));
            IReadOnlyList<SharedMediaPushFailure> failures = await service.PublishAsync(
                [
                    new SharedMediaFileGroup("inside", inside, [insideFile]),
                    new SharedMediaFileGroup("no-origin", noOrigin, [noOriginFile]),
                    new SharedMediaFileGroup("plain", plain, [plainFile]),
                ],
                projectRoot,
                progress: null,
                CancellationToken.None,
                projectName: "Cut");

            string insideHead = (await RunGitAsync(gitExe, projectRoot, "rev-parse", "HEAD")).Trim();
            string noOriginHeadAfter = (await RunGitAsync(gitExe, noOrigin, "rev-parse", "HEAD")).Trim();
            string insideStatus = await RunGitAsync(
                gitExe,
                projectRoot,
                "status",
                "--porcelain=v1",
                "-z",
                "--untracked-files=all");
            string noOriginStatus = await RunGitAsync(
                gitExe,
                noOrigin,
                "status",
                "--porcelain=v1",
                "-z",
                "--untracked-files=all");
            Assert.Multiple(() =>
            {
                Assert.That(failures, Is.Empty);
                Assert.That(insideHead, Is.EqualTo(projectHead));
                Assert.That(noOriginHeadAfter, Is.EqualTo(noOriginHead));
                Assert.That(insideStatus, Does.Contain("?? inside/new.png"));
                Assert.That(noOriginStatus, Does.Contain("?? new.png"));
                Assert.That(Directory.Exists(Path.Combine(plain, ".git")), Is.False);
            });
        }
        finally
        {
            Directory.Delete(work, recursive: true);
        }
    }

    [AvaloniaTest]
    public async Task PublishAsync_reports_a_failed_folder_and_publishes_the_other_folders()
    {
        using var environment = new IsolatedGitEnvironment();
        string gitExe = FindGitOrIgnore();
        string work = Directory.CreateTempSubdirectory("beutl-shared-failure-").FullName;
        try
        {
            string failing = Path.Combine(work, "failing");
            await InitializeRepositoryAsync(gitExe, failing, origin: Path.Combine(work, "missing.git"));
            string failingFile = Path.Combine(failing, "new.png");
            await File.WriteAllTextAsync(failingFile, "media\n");

            string working = Path.Combine(work, "working");
            string workingOrigin = await CreateBareRepositoryAsync(gitExe, Path.Combine(work, "working.git"));
            await InitializeRepositoryAsync(gitExe, working, workingOrigin);
            await CommitAndPushAsync(gitExe, working, "existing.png", "existing\n", "initial media");
            string workingFile = Path.Combine(working, "new.png");
            await File.WriteAllTextAsync(workingFile, "media\n");

            using var service = new SharedMediaRepositoryService(CreateLocator(gitExe));
            IReadOnlyList<SharedMediaPushFailure> failures = await service.PublishAsync(
                [
                    new SharedMediaFileGroup("failing", failing, [failingFile]),
                    new SharedMediaFileGroup("working", working, [workingFile]),
                ],
                projectRepositoryRoot: null,
                progress: null,
                CancellationToken.None,
                projectName: "Cut");

            SharedMediaPushFailure failure = failures.Single();
            string workingLocalHead = (await RunGitAsync(gitExe, working, "rev-parse", "HEAD")).Trim();
            string workingOriginHead = (await RunGitAsync(gitExe, workingOrigin, "rev-parse", "main")).Trim();
            Assert.Multiple(() =>
            {
                Assert.That(failures, Has.Count.EqualTo(1));
                Assert.That(failure.Name, Is.EqualTo("failing"));
                Assert.That(failure.Location, Is.EqualTo(failing));
                Assert.That(failure.Files, Is.EqualTo(new[] { failingFile }));
                Assert.That(failure.Reason, Is.Not.Empty);
                Assert.That(workingOriginHead, Is.EqualTo(workingLocalHead));
            });
        }
        finally
        {
            Directory.Delete(work, recursive: true);
        }
    }

    [AvaloniaTest]
    public async Task PublishAsync_uses_the_project_repository_identity_when_the_media_repository_has_none()
    {
        using var environment = new IsolatedGitEnvironment();
        string gitExe = FindGitOrIgnore();
        string work = Directory.CreateTempSubdirectory("beutl-shared-identity-").FullName;
        try
        {
            string projectRoot = Path.Combine(work, "project");
            await InitializeRepositoryAsync(gitExe, projectRoot, origin: null, identity: false);
            await RunGitAsync(gitExe, projectRoot, "config", "user.name", "Project Identity");
            await RunGitAsync(gitExe, projectRoot, "config", "user.email", "project@example.invalid");
            await CommitAsync(gitExe, projectRoot, "project.bep", "project\n", "project");

            string origin = await CreateBareRepositoryAsync(gitExe, Path.Combine(work, "origin.git"));
            string footage = Path.Combine(work, "footage");
            await InitializeRepositoryAsync(gitExe, footage, origin);
            await CommitAndPushAsync(gitExe, footage, "existing.png", "existing\n", "initial media");
            await RunGitAsync(gitExe, footage, "config", "--local", "--unset", "user.name");
            await RunGitAsync(gitExe, footage, "config", "--local", "--unset", "user.email");
            string file = Path.Combine(footage, "new.png");
            await File.WriteAllTextAsync(file, "media\n");

            using var service = new SharedMediaRepositoryService(CreateLocator(gitExe));
            IReadOnlyList<SharedMediaPushFailure> failures = await service.PublishAsync(
                [new SharedMediaFileGroup("footage", footage, [file])],
                projectRoot,
                progress: null,
                CancellationToken.None,
                projectName: "Cut");

            string mediaName = (await RunGitAsync(gitExe, footage, "config", "--local", "--get", "user.name")).Trim();
            string mediaEmail = (await RunGitAsync(gitExe, footage, "config", "--local", "--get", "user.email")).Trim();
            string localHead = (await RunGitAsync(gitExe, footage, "rev-parse", "HEAD")).Trim();
            string originHead = (await RunGitAsync(gitExe, origin, "rev-parse", "main")).Trim();
            Assert.Multiple(() =>
            {
                Assert.That(failures, Is.Empty);
                Assert.That(mediaName, Is.EqualTo("Project Identity"));
                Assert.That(mediaEmail, Is.EqualTo("project@example.invalid"));
                Assert.That(originHead, Is.EqualTo(localHead));
            });
        }
        finally
        {
            Directory.Delete(work, recursive: true);
        }
    }

    [AvaloniaTest]
    public async Task PullIfStaleAsync_pulls_a_peer_commit_once_and_waits_ten_minutes_before_pulling_again()
    {
        using var environment = new IsolatedGitEnvironment();
        string gitExe = FindGitOrIgnore();
        string work = Directory.CreateTempSubdirectory("beutl-shared-pull-stale-").FullName;
        try
        {
            string origin = await CreateBareRepositoryAsync(gitExe, Path.Combine(work, "origin.git"));
            string footage = Path.Combine(work, "footage");
            await InitializeRepositoryAsync(gitExe, footage, origin);
            await CommitAndPushAsync(gitExe, footage, "existing.png", "old\n", "initial media");
            string peer = Path.Combine(work, "peer");
            await RunGitAsync(gitExe, work, "clone", "--branch", "main", origin, peer);
            await RunGitAsync(gitExe, peer, "config", "user.name", "Peer");
            await RunGitAsync(gitExe, peer, "config", "user.email", "peer@example.invalid");
            await RunGitAsync(gitExe, peer, "config", "commit.gpgsign", "false");
            await CommitAndPushFileAsync(gitExe, peer, "new.png", s_png, "peer media");

            var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 2, 0, 0, 0, TimeSpan.Zero));
            using var service = new SharedMediaRepositoryService(CreateLocator(gitExe), time);
            var attempts = new List<string>();
            service.PullAttemptedForTesting = attempts.Add;

            bool pulled = await service.PullIfStaleAsync(footage, CancellationToken.None);
            byte[] pulledBytes = await File.ReadAllBytesAsync(Path.Combine(footage, "new.png"));
            Assert.Multiple(() =>
            {
                Assert.That(pulled, Is.True);
                Assert.That(pulledBytes, Is.EqualTo(s_png));
                Assert.That(attempts, Has.Count.EqualTo(1));
            });

            await CommitAndPushFileAsync(gitExe, peer, "second.png", s_png, "peer media again");
            time.Advance(TimeSpan.FromMinutes(9));
            bool stale = await service.PullIfStaleAsync(footage, CancellationToken.None);
            Assert.Multiple(() =>
            {
                Assert.That(stale, Is.False);
                Assert.That(File.Exists(Path.Combine(footage, "second.png")), Is.False);
                Assert.That(attempts, Has.Count.EqualTo(1));
            });

            time.Advance(TimeSpan.FromMinutes(1));
            bool pulledAgain = await service.PullIfStaleAsync(footage, CancellationToken.None);
            Assert.Multiple(() =>
            {
                Assert.That(pulledAgain, Is.True);
                Assert.That(
                    File.ReadAllBytes(Path.Combine(footage, "second.png")),
                    Is.EqualTo(s_png));
                Assert.That(attempts, Has.Count.EqualTo(2));
            });
        }
        finally
        {
            Directory.Delete(work, recursive: true);
        }
    }

    [AvaloniaTest]
    public async Task PullIfStaleAsync_checks_a_folder_that_is_no_repository_only_every_ten_minutes()
    {
        using var environment = new IsolatedGitEnvironment();
        string gitExe = FindGitOrIgnore();
        string work = Directory.CreateTempSubdirectory("beutl-shared-pull-plain-").FullName;
        try
        {
            string origin = await CreateBareRepositoryAsync(gitExe, Path.Combine(work, "origin.git"));
            string footage = Directory.CreateDirectory(Path.Combine(work, "footage")).FullName;
            var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 2, 0, 0, 0, TimeSpan.Zero));
            using var service = new SharedMediaRepositoryService(CreateLocator(gitExe), time);
            var attempts = new List<string>();
            service.PullAttemptedForTesting = attempts.Add;

            Assert.That(await service.PullIfStaleAsync(footage, CancellationToken.None), Is.False);
            await InitializeRepositoryAsync(gitExe, footage, origin);
            time.Advance(TimeSpan.FromMinutes(9));
            Assert.That(await service.PullIfStaleAsync(footage, CancellationToken.None), Is.False);
            Assert.That(attempts, Is.Empty);

            time.Advance(TimeSpan.FromMinutes(1));
            await service.PullIfStaleAsync(footage, CancellationToken.None);
            Assert.That(attempts, Is.EqualTo(new[] { footage }));
        }
        finally
        {
            Directory.Delete(work, recursive: true);
        }
    }

    // Two scene tabs wait for the same pull, and the tab that started it closes while it runs.
    [AvaloniaTest]
    public async Task PullIfStaleAsync_finishes_a_shared_pull_for_another_caller_when_the_caller_that_started_it_stops_waiting()
    {
        using var environment = new IsolatedGitEnvironment();
        string gitExe = FindGitOrIgnore();
        string work = Directory.CreateTempSubdirectory("beutl-shared-pull-shared-").FullName;
        try
        {
            string origin = await CreateBareRepositoryAsync(gitExe, Path.Combine(work, "origin.git"));
            string footage = Path.Combine(work, "footage");
            await InitializeRepositoryAsync(gitExe, footage, origin);
            await CommitAndPushAsync(gitExe, footage, "existing.png", "old\n", "initial media");
            string peer = Path.Combine(work, "peer");
            await RunGitAsync(gitExe, work, "clone", "--branch", "main", origin, peer);
            await RunGitAsync(gitExe, peer, "config", "user.name", "Peer");
            await RunGitAsync(gitExe, peer, "config", "user.email", "peer@example.invalid");
            await RunGitAsync(gitExe, peer, "config", "commit.gpgsign", "false");
            await CommitAndPushFileAsync(gitExe, peer, "new.png", s_png, "peer media");

            using var service = new SharedMediaRepositoryService(CreateLocator(gitExe));
            using var first = new CancellationTokenSource();
            service.PullAttemptedForTesting = _ => first.Cancel();

            Task<bool> firstWait = service.PullIfStaleAsync(footage, first.Token);
            Task<bool> secondWait = service.PullIfStaleAsync(footage, CancellationToken.None);

            bool pulled = await secondWait;
            Assert.CatchAsync<OperationCanceledException>(() => firstWait);
            byte[] pulledBytes = await File.ReadAllBytesAsync(Path.Combine(footage, "new.png"));
            Assert.Multiple(() =>
            {
                Assert.That(pulled, Is.True);
                Assert.That(pulledBytes, Is.EqualTo(s_png));
            });
        }
        finally
        {
            Directory.Delete(work, recursive: true);
        }
    }

    internal static GitInstallationLocator CreateLocator(string gitExe)
        => new(new VersionControlConfig { GitExecutablePath = { Value = gitExe } });

    internal static async Task<string> CreateBareRepositoryAsync(string gitExe, string path)
    {
        Directory.CreateDirectory(path);
        await RunGitAsync(gitExe, path, "init", "--bare", "-b", "main");
        return path;
    }

    internal static async Task InitializeRepositoryAsync(
        string gitExe,
        string folder,
        string? origin,
        bool identity = true)
    {
        Directory.CreateDirectory(folder);
        await RunGitAsync(gitExe, folder, "init", "-b", "main");
        await RunGitAsync(gitExe, folder, "config", "commit.gpgsign", "false");
        if (identity)
        {
            await RunGitAsync(gitExe, folder, "config", "user.name", "Shared Media Test");
            await RunGitAsync(gitExe, folder, "config", "user.email", "shared-media@example.invalid");
        }

        if (origin is not null)
        {
            await RunGitAsync(gitExe, folder, "remote", "add", "origin", origin);
        }
    }

    internal static async Task<string> CommitAsync(
        string gitExe,
        string folder,
        string relativePath,
        string contents,
        string message)
    {
        string path = Path.Combine(folder, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, contents);
        await RunGitAsync(gitExe, folder, "add", "--", relativePath.Replace('\\', '/'));
        await RunGitAsync(gitExe, folder, "commit", "-m", message);
        return (await RunGitAsync(gitExe, folder, "rev-parse", "HEAD")).Trim();
    }

    internal static async Task<string> CommitAndPushAsync(
        string gitExe,
        string folder,
        string relativePath,
        string contents,
        string message)
    {
        string head = await CommitAsync(gitExe, folder, relativePath, contents, message);
        await RunGitAsync(gitExe, folder, "push", "-u", "origin", "main");
        return head;
    }

    internal static async Task SetUpstreamAsync(string gitExe, string folder)
    {
        await RunGitAsync(gitExe, folder, "config", "--local", "branch.main.remote", "origin");
        await RunGitAsync(gitExe, folder, "config", "--local", "branch.main.merge", "refs/heads/main");
    }

    internal static async Task CommitAndPushFileAsync(
        string gitExe,
        string folder,
        string relativePath,
        byte[] contents,
        string message)
    {
        string path = Path.Combine(folder, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllBytesAsync(path, contents);
        await RunGitAsync(gitExe, folder, "add", "--", relativePath.Replace('\\', '/'));
        await RunGitAsync(gitExe, folder, "commit", "-m", message);
        await RunGitAsync(gitExe, folder, "push", "-u", "origin", "main");
    }
}

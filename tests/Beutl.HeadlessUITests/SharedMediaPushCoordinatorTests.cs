using Avalonia.Headless.NUnit;
using Beutl.Editor.Services;
using Beutl.Editor.VersionControl;
using Beutl.Graphics;
using Beutl.Language;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.Services;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using static Beutl.HeadlessUITests.GitTestSupport;
using static Beutl.HeadlessUITests.SharedMediaRepositoryServiceTests;

namespace Beutl.HeadlessUITests;

[TestFixture, NonParallelizable]
public sealed class SharedMediaPushCoordinatorTests
{
    private static readonly byte[] s_png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+ip1sAAAAASUVORK5CYII="
    );

    [AvaloniaTest]
    public async Task A_push_commits_and_pushes_the_media_before_pushing_the_project()
    {
        await using RealGitScope git = await RealGitScope.StartAsync(
            autoCommitOnSave: false,
            autoCommitOnClose: false,
            useLfsWhenAvailable: false
        );
        string work = Directory.CreateTempSubdirectory("beutl-shared-push-order-").FullName;
        string footage = Directory.CreateDirectory(Path.Combine(work, "footage")).FullName;
        var configuration = TestShell.Configuration;
        configuration.EditorConfig.SharedMediaFolders["footage"] = footage;
        try
        {
            string mediaOrigin = await CreateBareRepositoryAsync(git.GitPath, Path.Combine(work, "media-origin.git"));
            await InitializeRepositoryAsync(git.GitPath, footage, mediaOrigin);
            string mediaBefore = await CommitAndPushAsync(
                git.GitPath,
                footage,
                "existing.png",
                "old\n",
                "initial media"
            );

            Project project = await git.CreateProjectAsync("shared-media-push-order", "SharedPush");
            string projectRoot = Path.GetDirectoryName(project.Uri!.LocalPath)!;
            Scene scene = project.Items.OfType<Scene>().Single();
            TestShell.Editor.ActivateTabItem(scene);
            var editor = (EditViewModel)TestShell.Editor.SelectedTabItem.Value!.Context.Value;
            string projectOrigin = await CreateBareRepositoryAsync(
                git.GitPath,
                Path.Combine(work, "project-origin.git")
            );
            await TestShell.VersionControl.SetRemoteAsync(
                GitRemoteUrl.Parse(projectOrigin),
                null,
                CancellationToken.None
            );

            string media = Path.Combine(footage, "new.png");
            await File.WriteAllBytesAsync(media, s_png);
            ElementAddResult added = await TestShell.AddElementAsync(
                editor,
                () => new SourceImage { Source = { Value = ImageSource.Open(media) } },
                MediaTime.Zero,
                MediaTime.FromSeconds(1)
            );
            Assert.That(added.IsSuccess, Is.True);
            Assert.That(
                await TestShell.VersionControl.CommitManualAsync("Add media"),
                Is.TypeOf<CommitResult.Committed>()
            );

            using var notifications = new NotificationCapture(TestShell.Notifications);
            RemoteOpResult result = await TestShell.VersionControl.PushAsync(progress: null, CancellationToken.None);
            HeadlessTestHelpers.Settle();

            string mediaLocal = (await RunGitAsync(git.GitPath, footage, "rev-parse", "HEAD")).Trim();
            string mediaRemote = (await RunGitAsync(git.GitPath, mediaOrigin, "rev-parse", "main")).Trim();
            string projectLocal = (await RunGitAsync(git.GitPath, projectRoot, "rev-parse", "HEAD")).Trim();
            string projectRemote = (await RunGitAsync(git.GitPath, projectOrigin, "rev-parse", "main")).Trim();
            string mediaMessage = (await RunGitAsync(git.GitPath, mediaOrigin, "log", "-1", "--format=%s")).Trim();
            Assert.Multiple(() =>
            {
                Assert.That(result, Is.TypeOf<RemoteOpResult.Success>(), () =>
                    result is RemoteOpResult.Failed failed ? failed.Stderr : result.ToString()
                );
                Assert.That(mediaLocal, Is.Not.EqualTo(mediaBefore));
                Assert.That(mediaRemote, Is.EqualTo(mediaLocal));
                Assert.That(projectRemote, Is.EqualTo(projectLocal));
                Assert.That(mediaMessage, Is.EqualTo("Add media used by SharedPush"));
                Assert.That(
                    notifications.All.Any(notification => notification.Title == Strings.SharedMediaFolder),
                    Is.False
                );
            });
        }
        finally
        {
            configuration.EditorConfig.SharedMediaFolders.Remove("footage");
            TestFolders.Delete(work);
        }
    }

    [AvaloniaTest]
    public async Task A_failed_media_push_warns_with_retry_and_still_pushes_the_project()
    {
        await using RealGitScope git = await RealGitScope.StartAsync(
            autoCommitOnSave: false,
            autoCommitOnClose: false,
            useLfsWhenAvailable: false
        );
        string work = Directory.CreateTempSubdirectory("beutl-shared-push-retry-").FullName;
        string footage = Directory.CreateDirectory(Path.Combine(work, "footage")).FullName;
        var configuration = TestShell.Configuration;
        configuration.EditorConfig.SharedMediaFolders["footage"] = footage;
        try
        {
            await InitializeRepositoryAsync(git.GitPath, footage, Path.Combine(work, "missing.git"));
            await CommitAsync(git.GitPath, footage, "existing.png", "old\n", "initial media");

            Project project = await git.CreateProjectAsync("shared-media-push-retry", "SharedRetry");
            string projectRoot = Path.GetDirectoryName(project.Uri!.LocalPath)!;
            Scene scene = project.Items.OfType<Scene>().Single();
            TestShell.Editor.ActivateTabItem(scene);
            var editor = (EditViewModel)TestShell.Editor.SelectedTabItem.Value!.Context.Value;
            string projectOrigin = await CreateBareRepositoryAsync(
                git.GitPath,
                Path.Combine(work, "project-origin.git")
            );
            await TestShell.VersionControl.SetRemoteAsync(
                GitRemoteUrl.Parse(projectOrigin),
                null,
                CancellationToken.None
            );

            string media = Path.Combine(footage, "new.png");
            await File.WriteAllBytesAsync(media, s_png);
            ElementAddResult added = await TestShell.AddElementAsync(
                editor,
                () => new SourceImage { Source = { Value = ImageSource.Open(media) } },
                MediaTime.Zero,
                MediaTime.FromSeconds(1)
            );
            Assert.That(added.IsSuccess, Is.True);
            Assert.That(
                await TestShell.VersionControl.CommitManualAsync("Add media"),
                Is.TypeOf<CommitResult.Committed>()
            );

            using var notifications = new NotificationCapture(TestShell.Notifications);
            RemoteOpResult result = await TestShell.VersionControl.PushAsync(progress: null, CancellationToken.None);
            HeadlessTestHelpers.Settle();

            string projectLocal = (await RunGitAsync(git.GitPath, projectRoot, "rev-parse", "HEAD")).Trim();
            string projectRemote = (await RunGitAsync(git.GitPath, projectOrigin, "rev-parse", "main")).Trim();
            Notification warning = notifications.All.Single(notification =>
                notification.Title == Strings.SharedMediaFolder
            );
            Assert.Multiple(() =>
            {
                Assert.That(result, Is.TypeOf<RemoteOpResult.Success>(), () =>
                    result is RemoteOpResult.Failed failed ? failed.Stderr : result.ToString()
                );
                Assert.That(projectRemote, Is.EqualTo(projectLocal));
                Assert.That(
                    notifications.All.Count(notification => notification.Title == Strings.SharedMediaFolder),
                    Is.EqualTo(1)
                );
                Assert.That(warning.Type, Is.EqualTo(NotificationType.Warning));
                Assert.That(warning.Message, Does.Contain("footage"));
                Assert.That(warning.Message, Does.Contain("new.png"));
                Assert.That(warning.Actions, Has.Count.EqualTo(1));
                Assert.That(warning.Actions![0].Text, Is.EqualTo(Strings.SharedMediaFolder_Retry));
            });

            string workingOrigin = await CreateBareRepositoryAsync(
                git.GitPath,
                Path.Combine(work, "working-origin.git")
            );
            await RunGitAsync(git.GitPath, footage, "remote", "set-url", "origin", workingOrigin);
            warning.Actions![0].Callback();
            string mediaLocal = (await RunGitAsync(git.GitPath, footage, "rev-parse", "HEAD")).Trim();
            await HeadlessTestHelpers.WaitUntilAsync(() =>
                File.Exists(Path.Combine(workingOrigin, "refs", "heads", "main"))
                && File.ReadAllText(Path.Combine(workingOrigin, "refs", "heads", "main")).Trim() == mediaLocal
            );
            // The retry runs on its own and still writes the folder's repository after the origin has the commit. The
            // service lets one operation at a time into a folder, so a pull of it starts only once the retry is done,
            // which keeps the checks and the cleanup below from racing Git.
            var repositories = (SharedMediaRepositoryService)
                TestShell.MainViewModel.AppServices.GetService(typeof(SharedMediaRepositoryService))!;
            await repositories.PullIfStaleAsync(footage, CancellationToken.None);
            HeadlessTestHelpers.Settle();

            string mediaRemote = (await RunGitAsync(git.GitPath, workingOrigin, "rev-parse", "main")).Trim();
            Assert.Multiple(() =>
            {
                Assert.That(mediaRemote, Is.EqualTo(mediaLocal));
                Assert.That(
                    notifications.All.Count(notification => notification.Title == Strings.SharedMediaFolder),
                    Is.EqualTo(1)
                );
            });
        }
        finally
        {
            configuration.EditorConfig.SharedMediaFolders.Remove("footage");
            TestFolders.Delete(work);
        }
    }
}

using Avalonia.Headless.NUnit;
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
public sealed class SharedMediaMissingMediaTests
{
    private static readonly byte[] s_png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+ip1sAAAAASUVORK5CYII=");

    [AvaloniaTest]
    public async Task NotifyMissingMedia_pulls_a_peer_file_from_the_shared_folder_and_reports_nothing_missing()
    {
        await using RealGitScope git = await RealGitScope.StartAsync(
            autoCommitOnSave: false,
            autoCommitOnClose: false,
            useLfsWhenAvailable: false);
        string work = Directory.CreateTempSubdirectory("beutl-shared-missing-pull-").FullName;
        string footage = Directory.CreateDirectory(Path.Combine(work, "footage")).FullName;
        var configuration = TestShell.Configuration;
        configuration.EditorConfig.SharedMediaFolders["footage"] = footage;
        SharedMediaRepositoryService? repositoryService = null;
        try
        {
            string origin = await CreateBareRepositoryAsync(git.GitPath, Path.Combine(work, "footage-origin.git"));
            await InitializeRepositoryAsync(git.GitPath, footage, origin);
            await CommitAndPushAsync(git.GitPath, footage, "existing.png", "old\n", "initial media");
            string peer = await ClonePeerAsync(git.GitPath, work, origin);
            await CommitAndPushFileAsync(git.GitPath, peer, "new.png", s_png, "peer media");

            Project project = await git.CreateProjectAsync("shared-media-missing-pull", "SharedMissing");
            Scene scene = project.Items.OfType<Scene>().Single();
            TestShell.Editor.ActivateTabItem(scene);
            var editor = (EditViewModel)TestShell.Editor.SelectedTabItem.Value!.Context.Value;
            string media = Path.Combine(footage, "new.png");
            Element element = AddImage(scene, media);
            Assert.That(File.Exists(media), Is.False);
            Assert.That(await editor.SaveAsync(), Is.True);
            await TestShell.WaitForAutoSavesAsync(editor);
            Assert.That(File.ReadAllText(element.Uri!.LocalPath), Does.Contain("beutl-media:footage/new.png"));

            repositoryService = (SharedMediaRepositoryService)TestShell.MainViewModel.AppServices
                .GetService(typeof(SharedMediaRepositoryService))!;
            var attempts = new List<string>();
            repositoryService.PullAttemptedForTesting = attempts.Add;
            using var notifications = new NotificationCapture(TestShell.Notifications);
            editor.NotifyMissingMedia();
            await editor.WaitForMissingMediaAsync();
            HeadlessTestHelpers.Settle();
            byte[] bytes = await File.ReadAllBytesAsync(media);
            Assert.Multiple(() =>
            {
                Assert.That(bytes, Is.EqualTo(s_png));
                Assert.That(attempts, Has.Count.EqualTo(1));
                Assert.That(notifications.All.Any(n => n.Title == MissingMediaStrings.Title), Is.False);
                Assert.That(notifications.All.Any(n => n.Title == Strings.SharedMediaFolder), Is.False);
            });
        }
        finally
        {
            if (repositoryService is not null)
                repositoryService.PullAttemptedForTesting = null;
            configuration.EditorConfig.SharedMediaFolders.Remove("footage");
            Directory.Delete(work, recursive: true);
        }
    }

    [AvaloniaTest]
    public async Task A_second_missing_media_scan_within_ten_minutes_does_not_pull_the_folder_again()
    {
        await using RealGitScope git = await RealGitScope.StartAsync(
            autoCommitOnSave: false,
            autoCommitOnClose: false,
            useLfsWhenAvailable: false);
        string work = Directory.CreateTempSubdirectory("beutl-shared-missing-throttle-").FullName;
        string footage = Directory.CreateDirectory(Path.Combine(work, "footage")).FullName;
        var configuration = TestShell.Configuration;
        configuration.EditorConfig.SharedMediaFolders["footage"] = footage;
        SharedMediaRepositoryService? repositoryService = null;
        try
        {
            string origin = await CreateBareRepositoryAsync(git.GitPath, Path.Combine(work, "footage-origin.git"));
            await InitializeRepositoryAsync(git.GitPath, footage, origin);
            await CommitAndPushAsync(git.GitPath, footage, "existing.png", "old\n", "initial media");
            string peer = await ClonePeerAsync(git.GitPath, work, origin);
            await CommitAndPushFileAsync(git.GitPath, peer, "new.png", s_png, "peer media");

            Project project = await git.CreateProjectAsync("shared-media-missing-throttle", "SharedThrottle");
            Scene scene = project.Items.OfType<Scene>().Single();
            TestShell.Editor.ActivateTabItem(scene);
            var editor = (EditViewModel)TestShell.Editor.SelectedTabItem.Value!.Context.Value;
            string first = Path.Combine(footage, "new.png");
            AddImage(scene, first);

            repositoryService = (SharedMediaRepositoryService)TestShell.MainViewModel.AppServices
                .GetService(typeof(SharedMediaRepositoryService))!;
            var attempts = new List<string>();
            repositoryService.PullAttemptedForTesting = attempts.Add;
            editor.NotifyMissingMedia();
            await editor.WaitForMissingMediaAsync();
            HeadlessTestHelpers.Settle();
            Assert.Multiple(() =>
            {
                Assert.That(attempts, Has.Count.EqualTo(1));
                Assert.That(File.Exists(first), Is.True);
            });

            await CommitAndPushFileAsync(git.GitPath, peer, "second.png", s_png, "peer media again");
            string second = Path.Combine(footage, "second.png");
            AddImage(scene, second);
            editor.NotifyMissingMedia();
            await editor.WaitForMissingMediaAsync();
            HeadlessTestHelpers.Settle();
            Assert.Multiple(() =>
            {
                Assert.That(attempts, Has.Count.EqualTo(1));
                Assert.That(File.Exists(second), Is.False);
            });
        }
        finally
        {
            if (repositoryService is not null)
                repositoryService.PullAttemptedForTesting = null;
            configuration.EditorConfig.SharedMediaFolders.Remove("footage");
            Directory.Delete(work, recursive: true);
        }
    }

    [AvaloniaTest]
    public async Task Plain_absent_and_nested_shared_folders_are_not_pulled()
    {
        await using RealGitScope git = await RealGitScope.StartAsync(
            autoCommitOnSave: false,
            autoCommitOnClose: false,
            useLfsWhenAvailable: false);
        string work = Directory.CreateTempSubdirectory("beutl-shared-missing-skip-").FullName;
        string plain = Directory.CreateDirectory(Path.Combine(work, "plain")).FullName;
        string absent = Path.Combine(work, "absent");
        string outer = Path.Combine(work, "outer");
        var configuration = TestShell.Configuration;
        SharedMediaRepositoryService? repositoryService = null;
        try
        {
            string outerOrigin = await CreateBareRepositoryAsync(git.GitPath, Path.Combine(work, "outer-origin.git"));
            await InitializeRepositoryAsync(git.GitPath, outer, outerOrigin);
            await CommitAndPushAsync(git.GitPath, outer, "existing.png", "old\n", "initial media");
            string nested = Directory.CreateDirectory(Path.Combine(outer, "nested")).FullName;
            configuration.EditorConfig.SharedMediaFolders["plain"] = plain;
            configuration.EditorConfig.SharedMediaFolders["absent"] = absent;
            configuration.EditorConfig.SharedMediaFolders["nested"] = nested;

            Project project = await git.CreateProjectAsync("shared-media-missing-skip", "SharedSkip");
            Scene scene = project.Items.OfType<Scene>().Single();
            TestShell.Editor.ActivateTabItem(scene);
            var editor = (EditViewModel)TestShell.Editor.SelectedTabItem.Value!.Context.Value;
            AddImage(scene, Path.Combine(plain, "missing.png"));
            AddImage(scene, Path.Combine(absent, "missing.png"));
            AddImage(scene, Path.Combine(nested, "missing.png"));

            repositoryService = (SharedMediaRepositoryService)TestShell.MainViewModel.AppServices
                .GetService(typeof(SharedMediaRepositoryService))!;
            var attempts = new List<string>();
            repositoryService.PullAttemptedForTesting = attempts.Add;
            editor.NotifyMissingMedia();
            await editor.WaitForMissingMediaAsync();
            HeadlessTestHelpers.Settle();
            Assert.Multiple(() =>
            {
                Assert.That(attempts, Is.Empty);
                Assert.That(Directory.Exists(absent), Is.False);
            });
        }
        finally
        {
            if (repositoryService is not null)
                repositoryService.PullAttemptedForTesting = null;
            configuration.EditorConfig.SharedMediaFolders.Remove("plain");
            configuration.EditorConfig.SharedMediaFolders.Remove("absent");
            configuration.EditorConfig.SharedMediaFolders.Remove("nested");
            Directory.Delete(work, recursive: true);
        }
    }

    private static async Task<string> ClonePeerAsync(string gitExe, string work, string origin)
    {
        string peer = Path.Combine(work, "peer");
        await RunGitAsync(gitExe, work, "clone", "--branch", "main", origin, peer);
        await RunGitAsync(gitExe, peer, "config", "user.name", "Peer");
        await RunGitAsync(gitExe, peer, "config", "user.email", "peer@example.invalid");
        await RunGitAsync(gitExe, peer, "config", "commit.gpgsign", "false");
        return peer;
    }

    private static Element AddImage(Scene scene, string path)
    {
        var element = new Element { Length = { Value = MediaTime.FromSeconds(3) } };
        if (scene.Uri != null)
        {
            element.Uri = new Uri(Path.Combine(
                Path.GetDirectoryName(scene.Uri.LocalPath)!,
                $"{element.Id.Value}.belm"));
        }

        element.Objects.Add(new SourceImage { Source = { Value = ImageSource.Open(path) } });
        scene.Children.Add(element);
        return element;
    }
}

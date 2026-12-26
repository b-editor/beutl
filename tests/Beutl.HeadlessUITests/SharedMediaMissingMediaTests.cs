using System.Text;
using Avalonia.Headless.NUnit;
using Beutl.Graphics;
using Beutl.Graphics3D.Models;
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
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+ip1sAAAAASUVORK5CYII="
    );

    [AvaloniaTest]
    public async Task NotifyMissingMedia_pulls_a_peer_file_from_the_shared_folder_and_reports_nothing_missing()
    {
        await using RealGitScope git = await RealGitScope.StartAsync(
            autoCommitOnSave: false,
            autoCommitOnClose: false,
            useLfsWhenAvailable: false
        );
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

            // Opening the scene and adding the image start scans of their own, which may pull before the one below.
            repositoryService = (SharedMediaRepositoryService)
                TestShell.MainViewModel.AppServices.GetService(typeof(SharedMediaRepositoryService))!;
            var attempts = new List<string>();
            repositoryService.PullAttemptedForTesting = attempts.Add;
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
            TestFolders.Delete(work);
        }
    }

    [AvaloniaTest]
    public async Task A_second_missing_media_scan_within_ten_minutes_does_not_pull_the_folder_again()
    {
        await using RealGitScope git = await RealGitScope.StartAsync(
            autoCommitOnSave: false,
            autoCommitOnClose: false,
            useLfsWhenAvailable: false
        );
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

            // Opening the scene and adding the image start scans of their own, which may pull before the one below.
            repositoryService = (SharedMediaRepositoryService)
                TestShell.MainViewModel.AppServices.GetService(typeof(SharedMediaRepositoryService))!;
            var attempts = new List<string>();
            repositoryService.PullAttemptedForTesting = attempts.Add;
            Project project = await git.CreateProjectAsync("shared-media-missing-throttle", "SharedThrottle");
            Scene scene = project.Items.OfType<Scene>().Single();
            TestShell.Editor.ActivateTabItem(scene);
            var editor = (EditViewModel)TestShell.Editor.SelectedTabItem.Value!.Context.Value;
            string first = Path.Combine(footage, "new.png");
            AddImage(scene, first);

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
            TestFolders.Delete(work);
        }
    }

    [AvaloniaTest]
    public async Task Plain_absent_and_nested_shared_folders_are_not_pulled()
    {
        await using RealGitScope git = await RealGitScope.StartAsync(
            autoCommitOnSave: false,
            autoCommitOnClose: false,
            useLfsWhenAvailable: false
        );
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

            repositoryService = (SharedMediaRepositoryService)
                TestShell.MainViewModel.AppServices.GetService(typeof(SharedMediaRepositoryService))!;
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
            TestFolders.Delete(work);
        }
    }

    // The project opened while this computer's copy of the folder lacked the model, so the model read nothing.
    [AvaloniaTest]
    public async Task A_model_a_pull_brings_is_read_again_by_the_open_project()
    {
        await using RealGitScope git = await RealGitScope.StartAsync(
            autoCommitOnSave: false,
            autoCommitOnClose: false,
            useLfsWhenAvailable: false
        );
        string work = Directory.CreateTempSubdirectory("beutl-shared-missing-reload-").FullName;
        string footage = Path.Combine(work, "footage");
        try
        {
            string origin = await CreateBareRepositoryAsync(git.GitPath, Path.Combine(work, "footage-origin.git"));
            await InitializeRepositoryAsync(git.GitPath, footage, origin);
            await CommitAndPushAsync(git.GitPath, footage, "existing.png", "old\n", "initial media");
            string modelPath = Path.Combine(footage, "model.obj");
            await CommitAndPushFileAsync(
                git.GitPath,
                footage,
                "model.obj",
                Encoding.UTF8.GetBytes(SharedMediaFolderCloneTestSupport.Obj),
                "model"
            );
            TestShell.Configuration.EditorConfig.SharedMediaFolders["footage"] = footage;

            (Project project, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync(
                "SharedPullReload",
                reset: false
            );
            using (editor.HistoryManager.SuppressRecording())
                SharedMediaFolderCloneTestSupport.AddModelElement(scene, modelPath);
            Assert.That(await editor.SaveAsync(), Is.True);
            await TestShell.WaitForAutoSavesAsync(editor);
            await editor.WaitForMediaFingerprintsAsync();
            await TestShell.WaitForProjectWritesAsync();
            string projectPath = project.Uri!.LocalPath;
            await TestReset.ResetShellAsync();

            // This computer's copy is one commit behind the remote, which has the model.
            await RunGitAsync(git.GitPath, footage, "reset", "--hard", "HEAD~1");
            Assert.That(File.Exists(modelPath), Is.False);

            await TestShell.Project.OpenProject(projectPath);
            HeadlessTestHelpers.Settle();
            Scene reopenedScene = TestShell.Project.CurrentProject.Value!.Items.OfType<Scene>().Single();
            TestShell.Editor.ActivateTabItem(reopenedScene);
            HeadlessTestHelpers.Settle();
            var reopenedEditor = (EditViewModel)TestShell.Editor.SelectedTabItem.Value!.Context.Value;
            ModelSource source = ((Model3D)reopenedScene.Children.Single().Objects.Single()).Source.Value!;

            reopenedEditor.NotifyMissingMedia();
            await reopenedEditor.WaitForMissingMediaAsync();
            HeadlessTestHelpers.Settle();

            Assert.Multiple(() =>
            {
                Assert.That(File.Exists(modelPath), Is.True);
                Assert.That(source.MeshCount, Is.EqualTo(1));
            });
        }
        finally
        {
            await SharedMediaFolderCloneTestSupport.CleanupAsync(work);
        }
    }

    // One repository holds a team's media and its projects, and its top is the shared folder.
    [AvaloniaTest]
    public async Task A_shared_folder_that_holds_the_open_project_is_not_pulled()
    {
        await using RealGitScope git = await RealGitScope.StartAsync(
            autoCommitOnSave: false,
            autoCommitOnClose: false,
            useLfsWhenAvailable: false
        );
        string work = Directory.CreateTempSubdirectory("beutl-shared-missing-own-").FullName;
        string team = Path.Combine(work, "team");
        var configuration = TestShell.Configuration;
        SharedMediaRepositoryService? repositoryService = null;
        try
        {
            string origin = await CreateBareRepositoryAsync(git.GitPath, Path.Combine(work, "team-origin.git"));
            await InitializeRepositoryAsync(git.GitPath, team, origin);
            await CommitAndPushAsync(git.GitPath, team, "existing.png", "old\n", "initial media");
            string peer = await ClonePeerAsync(git.GitPath, work, origin);
            await CommitAndPushFileAsync(git.GitPath, peer, "media.png", s_png, "peer media");
            configuration.EditorConfig.SharedMediaFolders["team"] = team;

            repositoryService = (SharedMediaRepositoryService)
                TestShell.MainViewModel.AppServices.GetService(typeof(SharedMediaRepositoryService))!;
            var attempts = new List<string>();
            repositoryService.PullAttemptedForTesting = attempts.Add;
            Project project = await git.CreateProjectAsync(
                Path.Combine(team, "projects"),
                "TeamCut",
                initialize: false
            );
            Assert.That(project.Uri!.LocalPath, Does.StartWith(team + Path.DirectorySeparatorChar));
            Scene scene = project.Items.OfType<Scene>().Single();
            TestShell.Editor.ActivateTabItem(scene);
            var editor = (EditViewModel)TestShell.Editor.SelectedTabItem.Value!.Context.Value;
            string media = Path.Combine(team, "media.png");
            AddImage(scene, media);

            editor.NotifyMissingMedia();
            await editor.WaitForMissingMediaAsync();
            HeadlessTestHelpers.Settle();
            Assert.Multiple(() =>
            {
                Assert.That(attempts, Is.Empty);
                Assert.That(File.Exists(media), Is.False);
            });
        }
        finally
        {
            if (repositoryService is not null)
                repositoryService.PullAttemptedForTesting = null;
            await TestReset.ResetShellAsync();
            configuration.EditorConfig.SharedMediaFolders.Remove("team");
            TestFolders.Delete(work);
        }
    }

    // The team's repository holds the media, and the project inside it has a repository of its own.
    [AvaloniaTest]
    public async Task A_shared_folder_that_holds_a_project_with_its_own_repository_is_still_pulled()
    {
        await using RealGitScope git = await RealGitScope.StartAsync(
            autoCommitOnSave: false,
            autoCommitOnClose: false,
            useLfsWhenAvailable: false
        );
        string work = Directory.CreateTempSubdirectory("beutl-shared-missing-nested-").FullName;
        string team = Path.Combine(work, "team");
        var configuration = TestShell.Configuration;
        SharedMediaRepositoryService? repositoryService = null;
        try
        {
            string origin = await CreateBareRepositoryAsync(git.GitPath, Path.Combine(work, "team-origin.git"));
            await InitializeRepositoryAsync(git.GitPath, team, origin);
            await CommitAndPushAsync(git.GitPath, team, "existing.png", "old\n", "initial media");
            string peer = await ClonePeerAsync(git.GitPath, work, origin);
            await CommitAndPushFileAsync(git.GitPath, peer, "media.png", s_png, "peer media");
            configuration.EditorConfig.SharedMediaFolders["team"] = team;

            repositoryService = (SharedMediaRepositoryService)
                TestShell.MainViewModel.AppServices.GetService(typeof(SharedMediaRepositoryService))!;
            var attempts = new List<string>();
            repositoryService.PullAttemptedForTesting = attempts.Add;
            Project project = await git.CreateProjectAsync(
                Path.Combine(team, "projects"),
                "NestedCut",
                initialize: false
            );
            string projectFile = project.Uri!.LocalPath;
            string projectFolder = Path.GetDirectoryName(projectFile)!;
            await RunGitAsync(git.GitPath, projectFolder, "init", "-q");
            await RunGitAsync(git.GitPath, projectFolder, "config", "user.name", "Project");
            await RunGitAsync(git.GitPath, projectFolder, "config", "user.email", "project@example.invalid");
            await RunGitAsync(git.GitPath, projectFolder, "config", "commit.gpgsign", "false");
            await RunGitAsync(git.GitPath, projectFolder, "add", "-A");
            await RunGitAsync(git.GitPath, projectFolder, "commit", "-q", "-m", "project");
            Scene scene = project.Items.OfType<Scene>().Single();
            TestShell.Editor.ActivateTabItem(scene);
            var editor = (EditViewModel)TestShell.Editor.SelectedTabItem.Value!.Context.Value;
            string media = Path.Combine(team, "media.png");
            AddImage(scene, media);

            editor.NotifyMissingMedia();
            await editor.WaitForMissingMediaAsync();
            HeadlessTestHelpers.Settle();
            Assert.Multiple(() =>
            {
                Assert.That(attempts, Has.Count.EqualTo(1));
                Assert.That(File.Exists(media), Is.True);
                Assert.That(File.Exists(projectFile), Is.True);
            });
        }
        finally
        {
            if (repositoryService is not null)
                repositoryService.PullAttemptedForTesting = null;
            await TestReset.ResetShellAsync();
            configuration.EditorConfig.SharedMediaFolders.Remove("team");
            TestFolders.Delete(work);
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
            element.Uri = new Uri(
                Path.Combine(Path.GetDirectoryName(scene.Uri.LocalPath)!, $"{element.Id.Value}.belm")
            );
        }

        element.Objects.Add(new SourceImage { Source = { Value = ImageSource.Open(path) } });
        scene.Children.Add(element);
        return element;
    }
}

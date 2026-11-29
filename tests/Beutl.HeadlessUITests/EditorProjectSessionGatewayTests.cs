using Avalonia.Headless.NUnit;
using Beutl.AgentHost;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Reconciliation;
using Beutl.AgentToolkit.Sessions;
using Beutl.Editor.VersionControl;
using Beutl.ProjectSystem;
using Beutl.Testing.Headless;
using Beutl.ViewModels;

namespace Beutl.HeadlessUITests;

[TestFixture]
public class EditorProjectSessionGatewayTests
{
    private static EditorProjectSessionGateway CreateGateway()
        => new(TestShell.Project, TestShell.Editor);

    private static string CreateProjectFilesOnDisk(string name, TimeSpan duration)
    {
        string path = Path.Combine(TestShell.NewWorkspace(name), $"{name}.bep");
        Project project = ProjectOperations.CreateProject(new ProjectCreateOptions(
            path, 640, 360, new Rational(30), duration));
        ProjectOperations.Save(project);
        return path;
    }

    [AvaloniaTest]
    public async Task OpenProject_opens_the_project_in_the_editor_and_serves_a_live_session()
    {
        await TestReset.ResetShellAsync();
        string projectFile = CreateProjectFilesOnDisk("gateway-open", TimeSpan.FromSeconds(4));
        EditorProjectSessionGateway gateway = CreateGateway();

        ProjectSessionResult result = await gateway.OpenProjectAsync(projectFile);
        HeadlessTestHelpers.Settle();

        Assert.Multiple(() =>
        {
            Assert.That(TestShell.Project.IsOpened.Value, Is.True);
            Assert.That(BeutlApplication.Current.ActiveProject.Value!.Uri!.LocalPath, Is.EqualTo(projectFile));
            Assert.That(result.Session.Source, Is.EqualTo(EditingSessionSource.LiveEditor));
            Assert.That(TestShell.Editor.TryGetTabItem(result.Session.Root, out var tab), Is.True);
            var editViewModel = (EditViewModel)tab!.Context.Value;
            Assert.That(editViewModel.Scene, Is.SameAs(result.Session.Root));
        });
    }

    [AvaloniaTest]
    public async Task OpenProject_activates_a_second_project_and_keeps_the_first_loaded()
    {
        await TestReset.ResetShellAsync();
        string first = CreateProjectFilesOnDisk("gateway-first", TimeSpan.FromSeconds(4));
        string second = CreateProjectFilesOnDisk("gateway-second", TimeSpan.FromSeconds(4));
        EditorProjectSessionGateway gateway = CreateGateway();
        ProjectSessionResult opened = await gateway.OpenProjectAsync(first);
        HeadlessTestHelpers.Settle();

        ProjectSessionResult switched = await gateway.OpenProjectAsync(second);
        HeadlessTestHelpers.Settle();

        Assert.Multiple(() =>
        {
            Assert.That(BeutlApplication.Current.ActiveProject.Value, Is.SameAs(switched.Project));
            Assert.That(switched.Project.Uri!.LocalPath, Is.EqualTo(second));
            Assert.That(switched.Project.Items, Does.Contain(switched.Session.Root));
            Assert.That(switched.Session.Source, Is.EqualTo(EditingSessionSource.LiveEditor));
            // The first project stays loaded in the background with the same model.
            Assert.That(BeutlApplication.Current.Projects, Is.EqualTo(new[] { opened.Project, switched.Project }));
            Assert.That(TestShell.Editor.HasInactiveTabs(opened.Project), Is.True);
        });

        ProjectSessionResult returned = await gateway.OpenProjectAsync(first);
        HeadlessTestHelpers.Settle();

        Assert.Multiple(() =>
        {
            // Returning activates the loaded session instead of reading the file again.
            Assert.That(returned.Project, Is.SameAs(opened.Project));
            Assert.That(BeutlApplication.Current.ActiveProject.Value, Is.SameAs(opened.Project));
            Assert.That(BeutlApplication.Current.Projects, Has.Count.EqualTo(2));
        });
    }

    [AvaloniaTest]
    public async Task ResolveScene_names_the_background_project_of_a_scene_that_is_not_active()
    {
        await TestReset.ResetShellAsync();
        string first = CreateProjectFilesOnDisk("gateway-resolve-first", TimeSpan.FromSeconds(4));
        string second = CreateProjectFilesOnDisk("gateway-resolve-second", TimeSpan.FromSeconds(4));
        EditorProjectSessionGateway gateway = CreateGateway();
        ProjectSessionResult opened = await gateway.OpenProjectAsync(first);
        Guid backgroundScene = ((Scene)opened.Session.Root).Id.Value;
        await gateway.OpenProjectAsync(second);
        HeadlessTestHelpers.Settle();

        ReconcileException? background = Assert.Throws<ReconcileException>(() => gateway.ResolveScene(backgroundScene));
        ReconcileException? unknown = Assert.Throws<ReconcileException>(() => gateway.ResolveScene(Guid.NewGuid()));

        Assert.Multiple(() =>
        {
            Assert.That(background!.Error.Code, Is.EqualTo(ErrorCode.StaleHandle));
            Assert.That(background.Error.Message, Does.Contain(first));
            Assert.That(background.Error.Hint, Does.Contain("open_project"));
            Assert.That(unknown!.Error.Code, Is.EqualTo(ErrorCode.StaleHandle));
            Assert.That(unknown.Error.Message, Does.Not.Contain(first));
            // Neither request bound the background scene into the editor the user sees.
            Assert.That(TestShell.Editor.TryGetTabItem(opened.Session.Root, out _), Is.False);
            Assert.That(TestShell.Project.CurrentProject.Value!.Uri!.LocalPath, Is.EqualTo(second));
        });
    }

    [AvaloniaTest]
    public async Task OpenProject_with_the_open_projects_path_attaches_without_reopening()
    {
        await TestReset.ResetShellAsync();
        string projectFile = CreateProjectFilesOnDisk("gateway-reattach", TimeSpan.FromSeconds(4));
        EditorProjectSessionGateway gateway = CreateGateway();
        await gateway.OpenProjectAsync(projectFile);
        HeadlessTestHelpers.Settle();
        Project opened = BeutlApplication.Current.ActiveProject.Value!;

        ProjectSessionResult reattached = await gateway.OpenProjectAsync(projectFile);

        Assert.Multiple(() =>
        {
            Assert.That(BeutlApplication.Current.ActiveProject.Value, Is.SameAs(opened));
            Assert.That(reattached.Session.Source, Is.EqualTo(EditingSessionSource.LiveEditor));
            Assert.That(reattached.Project, Is.SameAs(opened));
        });
    }

    [AvaloniaTest]
    public async Task OpenProject_loads_a_distinct_case_variant_project_as_its_own_session()
    {
        await TestReset.ResetShellAsync();
        string root = TestShell.NewWorkspace("gateway-case-" + Guid.NewGuid().ToString("N"));
        string first = Path.Combine(root, "Project.bep");
        string second = Path.Combine(root, "project.bep");
        ProjectOperations.Save(ProjectOperations.CreateProject(new ProjectCreateOptions(
            first, 64, 64, new Rational(30), TimeSpan.FromSeconds(1), Name: "First")));
        if (File.Exists(second))
            Assert.Ignore("Requires a case-sensitive filesystem.");
        ProjectOperations.Save(ProjectOperations.CreateProject(new ProjectCreateOptions(
            second, 64, 64, new Rational(30), TimeSpan.FromSeconds(1), Name: "Second")));
        EditorProjectSessionGateway gateway = CreateGateway();
        ProjectSessionResult opened = await gateway.OpenProjectAsync(first);

        ProjectSessionResult other = await gateway.OpenProjectAsync(second);

        Assert.Multiple(() =>
        {
            Assert.That(other.Project, Is.Not.SameAs(opened.Project));
            Assert.That(other.Project.Uri!.LocalPath, Is.EqualTo(second));
            Assert.That(TestShell.Project.CurrentProject.Value, Is.SameAs(other.Project));
            Assert.That(BeutlApplication.Current.Projects, Is.EqualTo(new[] { opened.Project, other.Project }));
        });
    }

    [AvaloniaTest]
    public async Task OpenProject_accepts_a_directory_alias_of_the_open_project()
    {
        await TestReset.ResetShellAsync();
        string first = CreateProjectFilesOnDisk("gateway-alias-target", TimeSpan.FromSeconds(1));
        string alias = Path.Combine(TestShell.NewWorkspace("gateway-alias"), "link");
        try
        {
            Directory.CreateSymbolicLink(alias, Path.GetDirectoryName(first)!);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or PlatformNotSupportedException)
        {
            Assert.Ignore("Symlink creation is not available in this environment.");
        }
        EditorProjectSessionGateway gateway = CreateGateway();
        ProjectSessionResult opened = await gateway.OpenProjectAsync(first);

        ProjectSessionResult reattached = await gateway.OpenProjectAsync(Path.Combine(alias, Path.GetFileName(first)));

        Assert.That(reattached.Project, Is.SameAs(opened.Project));
        Assert.That(reattached.Session.Root, Is.SameAs(opened.Session.Root));
    }

    [AvaloniaTest]
    public async Task CreateProject_creates_at_the_requested_path_and_opens_in_editor()
    {
        await TestReset.ResetShellAsync();
        string path = Path.Combine(TestShell.NewWorkspace("gateway-create"), "fresh.bep");
        EditorProjectSessionGateway gateway = CreateGateway();

        ProjectSessionResult result = await gateway.CreateProjectAsync(new ProjectCreateOptions(
            path, 800, 450, new Rational(24), TimeSpan.FromSeconds(6)));
        HeadlessTestHelpers.Settle();

        Assert.Multiple(() =>
        {
            Assert.That(File.Exists(path), Is.True);
            Assert.That(BeutlApplication.Current.ActiveProject.Value!.Uri!.LocalPath, Is.EqualTo(path));
            Assert.That(result.Session.Source, Is.EqualTo(EditingSessionSource.LiveEditor));
            Scene scene = result.Project.Items.OfType<Scene>().Single();
            Assert.That(scene.Duration.Value, Is.EqualTo(MediaTime.FromSeconds(6)));
            Assert.That(scene.FrameSize.Value.Width, Is.EqualTo(800));
        });
    }

    [AvaloniaTest]
    public async Task CreateProject_at_another_path_activates_it_and_keeps_the_open_project_loaded()
    {
        await TestReset.ResetShellAsync();
        string first = CreateProjectFilesOnDisk("gateway-create-guard", TimeSpan.FromSeconds(4));
        EditorProjectSessionGateway gateway = CreateGateway();
        ProjectSessionResult opened = await gateway.OpenProjectAsync(first);
        HeadlessTestHelpers.Settle();
        string second = Path.Combine(TestShell.NewWorkspace("gateway-create-second"), "other.bep");

        ProjectSessionResult created = await gateway.CreateProjectAsync(new ProjectCreateOptions(
            second, 640, 360, new Rational(30), TimeSpan.FromSeconds(4)));
        HeadlessTestHelpers.Settle();

        Assert.Multiple(() =>
        {
            Assert.That(File.Exists(second), Is.True);
            Assert.That(created.Project.Uri!.LocalPath, Is.EqualTo(second));
            Assert.That(BeutlApplication.Current.ActiveProject.Value, Is.SameAs(created.Project));
            Assert.That(BeutlApplication.Current.Projects, Is.EqualTo(new[] { opened.Project, created.Project }));
        });
    }

    // The new project's file is reserved in its own workspace, so a save of the unrelated active project does not hold
    // the creation back.
    [AvaloniaTest]
    public async Task CreateProject_does_not_wait_for_a_write_of_the_unrelated_active_project()
    {
        await TestReset.ResetShellAsync();
        string first = CreateProjectFilesOnDisk("gateway-create-unrelated", TimeSpan.FromSeconds(4));
        EditorProjectSessionGateway gateway = CreateGateway();
        ProjectSessionResult opened = await gateway.OpenProjectAsync(first);
        HeadlessTestHelpers.Settle();
        string second = Path.Combine(TestShell.NewWorkspace("gateway-create-unrelated-new"), "other.bep");
        Task<ProjectSessionResult> creating;
        bool writtenWhileTheActiveProjectSaves = false;
        using (IProjectFileWriteLease activeWrite = await TestShell.Editor.BeginProjectFileWriteAsync(CancellationToken.None))
        {
            creating = gateway.CreateProjectAsync(new ProjectCreateOptions(
                second, 640, 360, new Rational(30), TimeSpan.FromSeconds(4))).AsTask();
            for (int i = 0; i < 500 && !writtenWhileTheActiveProjectSaves; i++)
            {
                await Task.Delay(10);
                writtenWhileTheActiveProjectSaves = File.Exists(second);
            }
        }

        ProjectSessionResult created = await creating.WaitAsync(TimeSpan.FromSeconds(10));
        HeadlessTestHelpers.Settle();

        Assert.Multiple(() =>
        {
            Assert.That(writtenWhileTheActiveProjectSaves, Is.True);
            Assert.That(BeutlApplication.Current.ActiveProject.Value, Is.SameAs(created.Project));
            Assert.That(BeutlApplication.Current.Projects, Is.EqualTo(new[] { opened.Project, created.Project }));
        });
    }

    [AvaloniaTest]
    public async Task CreateProject_rejects_the_path_of_a_project_loaded_in_the_background()
    {
        await TestReset.ResetShellAsync();
        string background = CreateProjectFilesOnDisk("gateway-create-background", TimeSpan.FromSeconds(4));
        string active = CreateProjectFilesOnDisk("gateway-create-active", TimeSpan.FromSeconds(4));
        EditorProjectSessionGateway gateway = CreateGateway();
        ProjectSessionResult loaded = await gateway.OpenProjectAsync(background);
        await gateway.OpenProjectAsync(active);
        HeadlessTestHelpers.Settle();
        string contents = File.ReadAllText(background);

        ReconcileException? rejection = await Assert.CatchAsync<ReconcileException>(async () =>
            await gateway.CreateProjectAsync(new ProjectCreateOptions(
                background, 320, 180, new Rational(24), TimeSpan.FromSeconds(2))));

        Assert.Multiple(() =>
        {
            Assert.That(rejection!.Error.Code, Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(File.ReadAllText(background), Is.EqualTo(contents));
            Assert.That(TestShell.Project.Sessions.Find(background)?.Project, Is.SameAs(loaded.Project));
            Assert.That(TestShell.Project.CurrentProject.Value!.Uri!.LocalPath, Is.EqualTo(active));
        });
    }

    [AvaloniaTest]
    public async Task CreateProject_rejects_recreating_the_already_open_project()
    {
        await TestReset.ResetShellAsync();
        string openPath = CreateProjectFilesOnDisk("gateway-create-samepath", TimeSpan.FromSeconds(4));
        EditorProjectSessionGateway gateway = CreateGateway();
        await gateway.OpenProjectAsync(openPath);
        HeadlessTestHelpers.Settle();
        Project openedProject = BeutlApplication.Current.ActiveProject.Value!;

        ReconcileException? rejection = await Assert.CatchAsync<ReconcileException>(async () =>
            await gateway.CreateProjectAsync(new ProjectCreateOptions(
                openPath, 640, 360, new Rational(30), TimeSpan.FromSeconds(4))));

        Assert.Multiple(() =>
        {
            Assert.That(rejection!.Error.Code, Is.EqualTo(ErrorCode.ValidationRejected));
            // The open project must not have been replaced on disk or in memory by the create.
            Assert.That(BeutlApplication.Current.ActiveProject.Value, Is.SameAs(openedProject));
        });
    }

    [AvaloniaTest]
    public async Task AddScene_adds_saves_without_selecting_the_scene()
    {
        await TestReset.ResetShellAsync();
        string projectFile = CreateProjectFilesOnDisk("gateway-addscene", TimeSpan.FromSeconds(4));
        EditorProjectSessionGateway gateway = CreateGateway();
        ProjectSessionResult opened = await gateway.OpenProjectAsync(projectFile);
        HeadlessTestHelpers.Settle();
        var selectedTab = TestShell.Editor.SelectedTabItem.Value;

        ProjectSceneResult added = await gateway.AddSceneAsync(opened.Session, new SceneCreateOptions(
            320, 180, TimeSpan.Zero, TimeSpan.FromSeconds(2), "second-scene"));
        HeadlessTestHelpers.Settle();

        Assert.Multiple(() =>
        {
            Assert.That(added.Project.Items.OfType<Scene>().Count(), Is.EqualTo(2));
            Assert.That(File.Exists(added.Scene.Uri!.LocalPath), Is.True);
            Assert.That(TestShell.Editor.SelectedTabItem.Value, Is.SameAs(selectedTab));
            Assert.That(added.Session.Root, Is.SameAs(added.Scene));
        });
    }

    [AvaloniaTest]
    public async Task AddScene_rejects_a_session_whose_scene_left_the_open_project()
    {
        await TestReset.ResetShellAsync();
        string firstProject = CreateProjectFilesOnDisk("gateway-stale-first", TimeSpan.FromSeconds(4));
        string secondProject = CreateProjectFilesOnDisk("gateway-stale-second", TimeSpan.FromSeconds(4));
        EditorProjectSessionGateway gateway = CreateGateway();
        ProjectSessionResult opened = await gateway.OpenProjectAsync(firstProject);
        HeadlessTestHelpers.Settle();

        // Swap the open project out from under the captured session: its Root scene is no longer in
        // the live project, so add_scene must refuse rather than mutate a document the client is not
        // editing.
        TestShell.Project.CloseAllProjectsOrThrow();
        await TestShell.Project.OpenProject(secondProject);
        HeadlessTestHelpers.Settle();

        SessionUnavailableException? rejection = await Assert.CatchAsync<SessionUnavailableException>(async () =>
            await gateway.AddSceneAsync(opened.Session, new SceneCreateOptions(
                320, 180, TimeSpan.Zero, TimeSpan.FromSeconds(2), "orphan-scene")));

        Assert.Multiple(() =>
        {
            Assert.That(rejection, Is.Not.Null);
            Assert.That(BeutlApplication.Current.ActiveProject.Value!.Uri!.LocalPath, Is.EqualTo(secondProject));
            // The swapped-in project keeps its single original scene; the rejected add left nothing behind.
            Assert.That(BeutlApplication.Current.ActiveProject.Value!.Items.OfType<Scene>().Count(), Is.EqualTo(1));
        });
    }

    [AvaloniaTest]
    public async Task AddScene_rolls_back_the_live_scene_when_the_save_fails()
    {
        await TestReset.ResetShellAsync();
        string projectPath = CreateProjectFilesOnDisk("addscene-rollback", TimeSpan.FromSeconds(4));
        EditorProjectSessionGateway gateway = CreateGateway();
        ProjectSessionResult opened = await gateway.OpenProjectAsync(projectPath);
        HeadlessTestHelpers.Settle();
        string[] originalSceneUris = BeutlApplication.Current.ActiveProject.Value!.Items.OfType<Scene>()
            .Select(s => s.Uri!.LocalPath)
            .ToArray();

        // A directory occupying the project file path makes ProjectOperations.Save throw after the
        // scene was added to the live project.
        File.Delete(projectPath);
        Directory.CreateDirectory(projectPath);

        Exception? failure = await Assert.CatchAsync<Exception>(async () =>
            await gateway.AddSceneAsync(opened.Session, new SceneCreateOptions(
                320, 180, TimeSpan.Zero, TimeSpan.FromSeconds(2), "second-scene")));

        Assert.Multiple(() =>
        {
            Assert.That(failure, Is.Not.Null);
            Assert.That(BeutlApplication.Current.ActiveProject.Value!.Items.OfType<Scene>().Count(), Is.EqualTo(1));
            Assert.That(
                BeutlApplication.Current.ActiveProject.Value!.Items.OfType<Scene>().Select(s => s.Uri!.LocalPath),
                Is.EqualTo(originalSceneUris));
        });
    }

    [AvaloniaTest]
    public async Task AddScene_saves_a_project_opened_from_any_folder()
    {
        await TestReset.ResetShellAsync();
        string outsideDir = Path.Combine(Path.GetTempPath(), "beutl-outside-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(outsideDir);
        try
        {
            string outsideProject = Path.Combine(outsideDir, "outside.bep");
            Project project = ProjectOperations.CreateProject(new ProjectCreateOptions(
                outsideProject, 640, 360, new Rational(30), TimeSpan.FromSeconds(4)));
            ProjectOperations.Save(project);
            EditorProjectSessionGateway gateway = CreateGateway();
            ProjectSessionResult opened = await gateway.OpenProjectAsync(outsideProject);
            HeadlessTestHelpers.Settle();

            ProjectSceneResult added = await gateway.AddSceneAsync(opened.Session, new SceneCreateOptions(
                320, 180, TimeSpan.Zero, TimeSpan.FromSeconds(2), "second-scene"));

            Assert.Multiple(() =>
            {
                Assert.That(BeutlApplication.Current.ActiveProject.Value!.Items.OfType<Scene>().Count(), Is.EqualTo(2));
                Assert.That(FilePathComparison.IsSameOrDescendant(outsideDir, added.Scene.Uri!.LocalPath), Is.True);
                Assert.That(File.Exists(added.Scene.Uri.LocalPath), Is.True);
            });
        }
        finally
        {
            Directory.Delete(outsideDir, true);
        }
    }
}

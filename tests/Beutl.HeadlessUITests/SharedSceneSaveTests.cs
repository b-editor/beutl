using Avalonia.Headless.NUnit;
using Beutl.AgentHost;
using Beutl.AgentToolkit.Sessions;
using Beutl.Configuration;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.Services;
using Beutl.Testing.Headless;
using Beutl.ViewModels;

namespace Beutl.HeadlessUITests;

// Two loaded projects that contain one scene file each hold a copy of it. A write of a whole project must not put its
// copy of a scene it did not edit over the other project's save (#4885).
[TestFixture]
public class SharedSceneSaveTests
{
    private bool _oldAutoCommitOnClose;
    private bool _oldAutoSaveSuppressed;

    [SetUp]
    public void SuppressBackgroundSaves()
    {
        VersionControlConfig config = TestShell.Configuration.VersionControlConfig;
        _oldAutoCommitOnClose = config.AutoCommitOnClose.Value;
        _oldAutoSaveSuppressed = EditViewModel.IsAutoSaveSuppressedForTesting;
        config.AutoCommitOnClose.Value = false;
        EditViewModel.IsAutoSaveSuppressedForTesting = true;
    }

    [TearDown]
    public void RestoreBackgroundSaves()
    {
        TestShell.Configuration.VersionControlConfig.AutoCommitOnClose.Value = _oldAutoCommitOnClose;
        EditViewModel.IsAutoSaveSuppressedForTesting = _oldAutoSaveSuppressed;
    }

    // What a version-control snapshot saves, such as the one on close.
    [AvaloniaTest]
    public async Task Saving_the_project_files_leaves_a_shared_scene_it_did_not_edit_alone()
    {
        await TestReset.ResetShellAsync();
        try
        {
            (Project sharer, Uri sceneUri, MediaTime saved) = await LoadSharedSceneAsync("project-files");
            using (await TestShell.Editor.WorkspaceFor(sharer).BeginProjectFileWriteAsync(CancellationToken.None))
                Assert.That(await TestShell.Editor.SaveProjectFilesAsync(sharer, CancellationToken.None), Is.True);

            Assert.That(CoreSerializer.RestoreFromUri<Scene>(sceneUri).Duration.Value, Is.EqualTo(saved));
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    // As New Scene and File > Open of a scene add one.
    [AvaloniaTest]
    public async Task Adding_a_scene_to_the_project_leaves_a_shared_scene_alone()
    {
        await TestReset.ResetShellAsync();
        try
        {
            (Project sharer, Uri sceneUri, MediaTime saved) = await LoadSharedSceneAsync("add-scene");
            string addedFile = Path.Combine(Path.GetDirectoryName(sharer.Uri!.LocalPath)!, "added", "added.scene");
            var added = new Scene(320, 180, "added") { Uri = new Uri(addedFile) };
            CoreSerializer.StoreToUri(added, added.Uri);
            ProjectPersistence.AddItemAndPersist(sharer, added);

            Assert.Multiple(() =>
            {
                Assert.That(File.ReadAllText(sharer.Uri!.LocalPath), Does.Contain("added.scene"));
                Assert.That(CoreSerializer.RestoreFromUri<Scene>(sceneUri).Duration.Value, Is.EqualTo(saved));
            });
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    // As an agent's add_scene adds one, here to the project the editor keeps in the background (#5488).
    [AvaloniaTest]
    public async Task An_agent_adding_a_scene_leaves_a_shared_scene_alone()
    {
        await TestReset.ResetShellAsync();
        try
        {
            (Project sharer, Uri sceneUri, MediaTime saved) = await LoadSharedSceneAsync("agent-add-scene");
            var gateway = new EditorProjectSessionGateway(TestShell.Project, TestShell.Editor);
            ProjectSessionResult opened = await gateway.OpenProjectAsync(sharer.Uri!.LocalPath);
            ProjectSceneResult added = await gateway.AddSceneAsync(
                opened.Session,
                new SceneCreateOptions(320, 180, TimeSpan.Zero, TimeSpan.FromSeconds(2), "added")
            );
            HeadlessTestHelpers.Settle();

            Assert.Multiple(() =>
            {
                Assert.That(added.Project, Is.SameAs(sharer));
                // Still the owner's file, not a copy moved into the sharer's folder.
                Assert.That(sharer.Items.OfType<Scene>().Select(scene => scene.Uri), Does.Contain(sceneUri));
                Assert.That(File.ReadAllText(sharer.Uri!.LocalPath), Does.Contain("added.scene"));
                Assert.That(File.Exists(added.Scene.Uri!.LocalPath), Is.True);
                Assert.That(CoreSerializer.RestoreFromUri<Scene>(sceneUri).Duration.Value, Is.EqualTo(saved));
            });
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    // Loads two projects that both hold the owner's scene, and edits and saves it in the owner, which is left active.
    // Returns the other project, the scene's file and the duration the owner saved.
    private static async Task<(Project Sharer, Uri SceneUri, MediaTime Saved)> LoadSharedSceneAsync(string name)
    {
        string owner = await CreateClosedProjectAsync($"{name}-owner");
        string sharer = await CreateClosedProjectAsync($"{name}-sharer");
        await TestShell.Project.OpenProject(owner);
        HeadlessTestHelpers.Settle();
        Project ownerProject = TestShell.Project.CurrentProject.Value!;
        Uri sceneUri = ownerProject.Items.OfType<Scene>().Single().Uri!;
        Assert.That(
            await TestShell.Project.TryCloseProjectAsync(ownerProject, ProjectService.ProjectCloseIntent.SaveChanges),
            Is.True
        );
        await TestShell.Project.OpenProject(sharer);
        HeadlessTestHelpers.Settle();
        Project sharerProject = TestShell.Project.CurrentProject.Value!;
        // File > Open of a scene no loaded project has adds it to the active project, which reads a copy of its own.
        TestShell.MainViewModel.MenuBar.OpenFileCore(sceneUri.LocalPath);
        HeadlessTestHelpers.Settle();
        Assert.That(sharerProject.Items.OfType<Scene>().Count(), Is.EqualTo(2));

        await TestShell.Project.OpenProject(owner);
        HeadlessTestHelpers.Settle();
        Scene shared = TestShell.Project.CurrentProject.Value!.Items.OfType<Scene>().Single();
        Assert.That(TestShell.Editor.TryGetTabItem(shared, out EditorTabItem? tab), Is.True);
        var editor = (EditViewModel)tab!.Context.Value;
        MediaTime saved = shared.Duration.Value + MediaTime.FromSeconds(17);
        shared.Duration.Value = saved;
        editor.HistoryManager.Commit();
        Assert.That(await editor.SaveAsync(), Is.True);
        return (sharerProject, sceneUri, saved);
    }

    // Writes a project to disk and leaves no session loaded for it.
    private static async Task<string> CreateClosedProjectAsync(string name)
    {
        Project project = (
            await TestShell.Project.CreateProject(
                320,
                180,
                new Rational(30),
                44100,
                name,
                TestShell.NewWorkspace($"shared-scene-{name}")
            )
        )!;
        HeadlessTestHelpers.Settle();
        string file = project.Uri!.LocalPath;
        Assert.That(
            await TestShell.Project.TryCloseProjectAsync(project, ProjectService.ProjectCloseIntent.SaveChanges),
            Is.True
        );
        HeadlessTestHelpers.Settle();
        return file;
    }
}

using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.Services;
using Beutl.Testing.Headless;

namespace Beutl.HeadlessUITests;

// The scene a project opens on: the one it showed when it last closed.
[TestFixture, NonParallelizable]
public class ProjectViewStateTests
{
    // A project of two scenes in a new workspace, showing the first. Without a view state a project opens on its
    // last scene, which here is the second.
    private static async Task<(string ProjectFile, string First, string Second)> CreateTwoSceneProjectAsync(string name)
    {
        await TestReset.ResetShellAsync();
        name = $"{name}-{Guid.NewGuid():N}";
        Project project = (
            await TestShell.Project.CreateProject(320, 180, new Rational(30), 44100, name, TestShell.NewWorkspace(name))
        )!;
        Scene first = project.Items.OfType<Scene>().Single();
        var second = new Scene(320, 180, "second")
        {
            Uri = new Uri(Path.Combine(Path.GetDirectoryName(first.Uri!.LocalPath)!, "second.scene")),
        };
        CoreSerializer.StoreToUri(second, second.Uri);
        project.Items.Add(second);
        CoreSerializer.StoreToUri(project, project.Uri!);
        HeadlessTestHelpers.Settle();
        TestShell.Editor.ActivateTabItem(first);
        HeadlessTestHelpers.Settle();
        return (project.Uri!.LocalPath, first.Uri.LocalPath, second.Uri.LocalPath);
    }

    private static string? SelectedScene() =>
        (TestShell.Editor.SelectedTabItem.Value?.Context.Value?.Object as Scene)?.Uri?.LocalPath;

    private static async Task ReopenAsync(string projectFile)
    {
        await TestShell.Project.CloseProjectAsync();
        HeadlessTestHelpers.Settle();
        await TestShell.Project.OpenProject(projectFile);
        HeadlessTestHelpers.Settle();
    }

    [AvaloniaTest]
    public async Task A_project_opens_on_the_scene_it_showed_when_it_closed()
    {
        (string projectFile, string first, string second) = await CreateTwoSceneProjectAsync("view-state-scene");
        try
        {
            await ReopenAsync(projectFile);
            Assert.Multiple(() =>
            {
                Assert.That(SelectedScene(), Is.EqualTo(first));
                Assert.That(TestShell.Editor.TabItems, Has.Count.EqualTo(2), "Every scene still opens.");
                Assert.That(
                    ProjectViewState.GetPath(projectFile),
                    Is.EqualTo(
                        Path.Combine(
                            Path.GetDirectoryName(projectFile)!,
                            ".beutl",
                            "view-state",
                            Path.GetFileName(projectFile) + ".config"
                        )
                    )
                );
            });

            TestShell.Editor.ActivateTabItem(
                TestShell.Project.CurrentProject.Value!.Items.Single(item => item.Uri!.LocalPath == second)
            );
            HeadlessTestHelpers.Settle();
            await ReopenAsync(projectFile);

            Assert.That(SelectedScene(), Is.EqualTo(second));
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task A_moved_project_still_opens_on_its_scene()
    {
        (string projectFile, string first, _) = await CreateTwoSceneProjectAsync("view-state-moved");
        try
        {
            await TestShell.Project.CloseProjectAsync();
            HeadlessTestHelpers.Settle();
            string folder = Path.GetDirectoryName(projectFile)!;
            string moved = folder + "-moved";
            Directory.Move(folder, moved);

            await TestShell.Project.OpenProject(Path.Combine(moved, Path.GetFileName(projectFile)));
            HeadlessTestHelpers.Settle();

            Assert.That(SelectedScene(), Is.EqualTo(Path.Combine(moved, Path.GetRelativePath(folder, first))));
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    // null deletes the view state, which is how every project opened before Beutl kept one.
    [AvaloniaTest]
    [TestCase(null)]
    [TestCase("{ not json")]
    [TestCase("[]")]
    [TestCase("""{ "selected-scene": 1 }""")]
    [TestCase("""{ "selected-scene": "removed/removed.scene" }""")]
    public async Task A_view_state_without_a_scene_of_the_project_opens_it_on_its_last_scene(string? state)
    {
        (string projectFile, _, string second) = await CreateTwoSceneProjectAsync("view-state-unusable");
        try
        {
            await TestShell.Project.CloseProjectAsync();
            HeadlessTestHelpers.Settle();
            string file = ProjectViewState.GetPath(projectFile);
            Assert.That(File.Exists(file), Is.True, "The close keeps the scene on screen.");
            if (state is null)
                File.Delete(file);
            else
                File.WriteAllText(file, state);

            await TestShell.Project.OpenProject(projectFile);
            HeadlessTestHelpers.Settle();

            Assert.Multiple(() =>
            {
                Assert.That(TestShell.Project.CurrentProject.Value?.Uri?.LocalPath, Is.EqualTo(projectFile));
                Assert.That(SelectedScene(), Is.EqualTo(second));
            });
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public void A_project_file_deleted_on_its_own_takes_its_view_state_along()
    {
        string file = Path.Combine(TestShell.NewWorkspace("view-state-delete"), "shared.bep");
        File.WriteAllText(file, "{}");
        string state = ProjectViewState.GetPath(file);
        Directory.CreateDirectory(Path.GetDirectoryName(state)!);
        File.WriteAllText(state, """{ "selected-scene": "shared/shared.scene" }""");

        ProjectDiskDeletion.Delete(new ProjectDiskDeletionTarget(file, file, IsFolder: false));

        Assert.That(File.Exists(state), Is.False);
    }

    // A renamed scene keeps its entries: as the scene the project opens on, and as one with a window of its own (#5306).
    [AvaloniaTest]
    public void Renaming_a_scene_moves_its_entries_in_the_view_state()
    {
        string folder = TestShell.NewWorkspace($"view-state-rename-{Guid.NewGuid():N}");
        string projectFile = Path.Combine(folder, "project.bep");
        string file = ProjectViewState.GetPath(projectFile);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(
            file,
            """
            {
              "selected-scene": "a/a.scene",
              "scene-windows": [
                { "scene": "a/a.scene", "x": 1, "y": 2, "width": 800, "height": 600, "state": "maximized" },
                { "scene": "b/b.scene" }
              ]
            }
            """
        );

        ProjectViewState.UpdateRenamedScenePath(
            projectFile,
            Path.Combine(folder, "a", "a.scene"),
            Path.Combine(folder, "renamed", "renamed.scene")
        );

        var state = (JsonObject)JsonNode.Parse(File.ReadAllText(file))!;
        Assert.Multiple(() =>
        {
            Assert.That(state["selected-scene"]?.GetValue<string>(), Is.EqualTo("renamed/renamed.scene"));
            Assert.That(
                ProjectViewState.FindSceneWindows(projectFile),
                Is.EqualTo(
                    new[]
                    {
                        new SavedSceneWindow(
                            Path.GetFullPath(Path.Combine(folder, "renamed", "renamed.scene")),
                            new SavedWindowBounds(1, 2, 800, 600, WindowState.Maximized)
                        ),
                        new SavedSceneWindow(Path.GetFullPath(Path.Combine(folder, "b", "b.scene")), null),
                    }
                )
            );
        });
    }

    // What cannot be read of an entry is left out, and the rest is used: a window without its bounds opens beside the main
    // window, and one with a state this Beutl does not know opens as a normal one.
    [AvaloniaTest]
    [TestCase("""{ "scene-windows": "second/second.scene" }""", 0)]
    [TestCase(
        """{ "scene-windows": [ 1, { "x": 1 }, { "scene": "" }, { "scene": "a/a.scene", "x": "left", "y": 2, "width": 800, "height": 600 }, { "scene": "b/b.scene", "x": 5, "y": 6, "width": 700, "height": 500, "state": "minimized" } ] }""",
        2
    )]
    public void Scene_windows_that_cannot_be_read_are_left_out(string state, int count)
    {
        string folder = TestShell.NewWorkspace($"view-state-windows-{Guid.NewGuid():N}");
        string projectFile = Path.Combine(folder, "project.bep");
        string file = ProjectViewState.GetPath(projectFile);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, state);

        IReadOnlyList<SavedSceneWindow> windows = ProjectViewState.FindSceneWindows(projectFile);

        Assert.That(windows, Has.Count.EqualTo(count));
        if (count == 2)
        {
            Assert.Multiple(() =>
            {
                Assert.That(
                    windows[0],
                    Is.EqualTo(new SavedSceneWindow(Path.GetFullPath(Path.Combine(folder, "a", "a.scene")), null))
                );
                Assert.That(windows[1].Bounds, Is.EqualTo(new SavedWindowBounds(5, 6, 700, 500, WindowState.Normal)));
            });
        }
    }
}

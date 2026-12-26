using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Beutl.Configuration;
using Beutl.Editor;
using Beutl.Engine.Expressions;
using Beutl.Language;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.Services;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using FluentAvalonia.UI.Controls;

namespace Beutl.HeadlessUITests;

[TestFixture, NonParallelizable]
public class SceneDiskRenameTests
{
    private string[] _savedRecentProjects = [];
    private string[] _savedRecentFiles = [];
    private bool _oldAutoCommitOnClose;

    private static ViewConfig ViewConfig => TestShell.Configuration.ViewConfig;

    [SetUp]
    public async Task SetUp()
    {
        await TestReset.ResetShellAsync();
        _savedRecentProjects = [.. ViewConfig.RecentProjects];
        _savedRecentFiles = [.. ViewConfig.RecentFiles];
        _oldAutoCommitOnClose = TestShell.Configuration.VersionControlConfig.AutoCommitOnClose.Value;
        TestShell.Configuration.VersionControlConfig.AutoCommitOnClose.Value = false;
        ViewConfig.RecentProjects.Clear();
        ViewConfig.RecentFiles.Clear();
        HeadlessTestHelpers.Settle();
    }

    [TearDown]
    public async Task TearDown()
    {
        await TestReset.ResetShellAsync();
        ViewConfig.RecentProjects.Replace(_savedRecentProjects);
        ViewConfig.RecentFiles.Replace(_savedRecentFiles);
        TestShell.Configuration.VersionControlConfig.AutoCommitOnClose.Value = _oldAutoCommitOnClose;
        HeadlessTestHelpers.Settle();
    }

    private static string NewWorkspace(string name) => TestShell.NewWorkspace(Path.Combine("scene-rename", name));

    private static SceneDiskRename CreateRename(
        string? newName,
        List<FAContentDialog>? shown = null,
        FAContentDialogResult answer = FAContentDialogResult.Primary
    )
    {
        return new SceneDiskRename(TestShell.Project, TestShell.Editor)
        {
            ConfirmAsync = dialog =>
            {
                shown?.Add(dialog);
                if (newName is not null && dialog.Content is Panel panel)
                {
                    TextBox box = panel.Children.OfType<TextBox>().Single();
                    box.Text = newName;
                }

                return Task.FromResult(answer);
            },
        };
    }

    private static string DialogText(FAContentDialog dialog)
    {
        return dialog.Content is Panel panel
            ? string.Join("\n", panel.Children.OfType<TextBlock>().Select(text => text.Text))
            : dialog.Content?.ToString() ?? string.Empty;
    }

    [AvaloniaTest]
    public async Task Renames_a_scenes_own_folder_file_name_view_state_and_project_reference()
    {
        string workspace = NewWorkspace("own-folder");
        Project project = (
            await TestShell.Project.CreateProject(320, 180, new Rational(30), 44100, "proj", workspace)
        )!;
        HeadlessTestHelpers.Settle();
        string projectFile = project.Uri!.LocalPath;
        string projectDir = Path.GetDirectoryName(projectFile)!;
        Scene scene = project.Items.OfType<Scene>().Single();
        string oldSceneFile = scene.Uri!.LocalPath;
        string oldSceneDir = Path.GetDirectoryName(oldSceneFile)!;

        // Add an element to the scene and save view state so both move along with the scene folder.
        var element = new Element
        {
            Start = { Value = MediaTime.Zero },
            Length = { Value = MediaTime.FromSeconds(5) },
            Name = { Value = "Clip1" },
            Uri = UriHelper.CreateFromPath(Path.Combine(oldSceneDir, "elements", $"{Guid.NewGuid()}.belm")),
        };
        CoreSerializer.StoreToUri(element, element.Uri);
        scene.AddChild(element, ElementOverlapHandling.Allow, autoAdjustDuration: false);
        EditViewModel editor = (EditViewModel)TestShell.Editor.SelectedTabItem.Value!.Context.Value!;
        editor.SaveViewState();
        HeadlessTestHelpers.Settle();

        var shown = new List<FAContentDialog>();
        string? renamed = await CreateRename("Intro", shown).RenameAsync(project, scene);
        HeadlessTestHelpers.Settle();

        string expectedDir = Path.Combine(projectDir, "Intro");
        string expectedSceneFile = Path.Combine(expectedDir, "Intro.scene");
        string expectedViewState = Path.Combine(
            expectedDir,
            EditorConstants.BeutlFolder,
            EditorConstants.ViewStateFolder,
            "Intro.config"
        );

        JsonObject sceneJson = (JsonObject)JsonHelper.JsonRestore(expectedSceneFile)!;
        JsonObject projectJson = (JsonObject)JsonHelper.JsonRestore(projectFile)!;

        Assert.Multiple(() =>
        {
            Assert.That(renamed, Is.EqualTo(expectedSceneFile));
            Assert.That(shown, Has.Count.EqualTo(1));
            Assert.That(DialogText(shown[0]), Does.Contain(MessageStrings.RenameSceneFolderDescription));
            Assert.That(Directory.Exists(oldSceneDir), Is.False);
            Assert.That(Directory.Exists(expectedDir), Is.True);
            Assert.That(File.Exists(expectedSceneFile), Is.True);
            Assert.That(File.Exists(expectedViewState), Is.True);
            Assert.That(sceneJson["Name"]?.GetValue<string>(), Is.EqualTo("Intro"));
            Assert.That(projectJson["items"]!.AsArray()[0]!.GetValue<string>(), Is.EqualTo("Intro/Intro.scene"));

            // Project reopened cleanly on the renamed scene with its element intact.
            Project reopened = TestShell.Project.CurrentProject.Value!;
            Scene reopenedScene = reopened.Items.OfType<Scene>().Single();
            Assert.That(reopenedScene.Uri?.LocalPath, Is.EqualTo(expectedSceneFile));
            Assert.That(reopenedScene.Name.Value, Is.EqualTo("Intro"));
            Assert.That(reopenedScene.Children.Select(c => c.Name.Value), Does.Contain("Clip1"));
            Assert.That(TestShell.Editor.SelectedTabItem.Value?.FileName.Value, Is.EqualTo("Intro.scene"));
            Assert.That(ViewConfig.RecentFiles, Does.Contain(expectedSceneFile));
            Assert.That(ViewConfig.RecentFiles, Does.Not.Contain(oldSceneFile));
        });
    }

    [AvaloniaTest]
    public async Task Renames_only_the_scene_file_when_scene_is_not_in_its_own_folder()
    {
        string workspace = NewWorkspace("flat-scene");
        Project project = (
            await TestShell.Project.CreateProject(320, 180, new Rational(30), 44100, "flat-proj", workspace)
        )!;
        HeadlessTestHelpers.Settle();
        string projectDir = Path.GetDirectoryName(project.Uri!.LocalPath)!;

        // Place a scene directly inside the project directory (shared with the .bep file).
        var flatScene = new Scene(320, 180, "FlatOld");
        string oldFlatFile = Path.Combine(projectDir, "FlatOld.scene");
        CoreSerializer.StoreToUri(flatScene, UriHelper.CreateFromPath(oldFlatFile));
        ProjectPersistence.AddItemAndPersist(project, flatScene);
        HeadlessTestHelpers.Settle();

        var shown = new List<FAContentDialog>();
        string? renamed = await CreateRename("FlatNew", shown).RenameAsync(project, flatScene);
        HeadlessTestHelpers.Settle();

        string expectedFlatFile = Path.Combine(projectDir, "FlatNew.scene");
        Assert.Multiple(() =>
        {
            Assert.That(renamed, Is.EqualTo(expectedFlatFile));
            Assert.That(shown, Has.Count.EqualTo(1));
            Assert.That(DialogText(shown[0]), Does.Contain(MessageStrings.RenameSceneFileDescription));
            Assert.That(Directory.Exists(projectDir), Is.True);
            Assert.That(File.Exists(expectedFlatFile), Is.True);
            Assert.That(File.Exists(oldFlatFile), Is.False);
            Scene reopenedFlat = TestShell
                .Project.CurrentProject.Value!.Items.OfType<Scene>()
                .Single(s => s.Uri?.LocalPath == expectedFlatFile);
            Assert.That(reopenedFlat.Name.Value, Is.EqualTo("FlatNew"));
        });
    }

    [AvaloniaTest]
    public async Task Preserves_selected_scene_and_nested_SceneDrawable_reference_when_renaming_another_scene()
    {
        string workspace = NewWorkspace("nested-ref");
        Project project = (
            await TestShell.Project.CreateProject(320, 180, new Rational(30), 44100, "Main", workspace)
        )!;
        HeadlessTestHelpers.Settle();
        string projectDir = Path.GetDirectoryName(project.Uri!.LocalPath)!;
        Scene mainScene = project.Items.OfType<Scene>().Single();

        // Add a second scene "Sub" and reference it from "Main" via SceneDrawable.
        var subScene = new Scene(320, 180, "Sub");
        Guid subId = subScene.Id.Value;
        string subFile = Path.Combine(projectDir, "Sub", "Sub.scene");
        CoreSerializer.StoreToUri(subScene, UriHelper.CreateFromPath(subFile));
        ProjectPersistence.AddItemAndPersist(project, subScene);
        HeadlessTestHelpers.Settle();

        var nestedDrawable = new SceneDrawable();
        nestedDrawable.ReferencedScene.Expression = Expression.CreateReference<Scene>(subId);
        var hostElement = new Element
        {
            Start = { Value = MediaTime.Zero },
            Length = { Value = MediaTime.FromSeconds(5) },
            Uri = UriHelper.CreateFromPath(
                Path.Combine(Path.GetDirectoryName(mainScene.Uri!.LocalPath)!, "elements", $"{Guid.NewGuid()}.belm")
            ),
        };
        hostElement.AddObject(nestedDrawable);
        CoreSerializer.StoreToUri(hostElement, hostElement.Uri);
        mainScene.AddChild(hostElement, ElementOverlapHandling.Allow, autoAdjustDuration: false);

        // Keep Main selected while renaming Sub.
        TestShell.Editor.ActivateTabItem(mainScene);
        HeadlessTestHelpers.Settle();

        string? renamed = await CreateRename("SubRenamed").RenameAsync(project, subScene);
        HeadlessTestHelpers.Settle();

        string expectedSubFile = Path.Combine(projectDir, "SubRenamed", "SubRenamed.scene");
        Project reopened = TestShell.Project.CurrentProject.Value!;
        Scene reopenedSub = reopened.Items.OfType<Scene>().Single(s => s.Id.Value == subId);
        Scene reopenedMain = reopened.Items.OfType<Scene>().Single(s => s.Id.Value != subId);
        SceneDrawable reopenedDrawable = reopenedMain
            .Children.SelectMany(e => e.Objects)
            .OfType<SceneDrawable>()
            .Single();

        Assert.Multiple(() =>
        {
            Assert.That(renamed, Is.EqualTo(expectedSubFile));
            Assert.That(reopenedSub.Uri?.LocalPath, Is.EqualTo(expectedSubFile));
            Assert.That(reopenedSub.Name.Value, Is.EqualTo("SubRenamed"));
            Assert.That(
                TestShell.Editor.SelectedTabItem.Value?.FileName.Value,
                Is.EqualTo("Main.scene"),
                "Selected scene is preserved."
            );
            Assert.That(
                (reopenedDrawable.ReferencedScene.Expression as IReferenceExpression)?.ObjectId,
                Is.EqualTo(subId)
            );
        });
    }

    [AvaloniaTest]
    public async Task Supports_case_only_scene_rename()
    {
        string workspace = NewWorkspace("case-only");
        Project project = (
            await TestShell.Project.CreateProject(320, 180, new Rational(30), 44100, "caseproj", workspace)
        )!;
        HeadlessTestHelpers.Settle();
        string projectDir = Path.GetDirectoryName(project.Uri!.LocalPath)!;
        Scene scene = project.Items.OfType<Scene>().Single();

        string? renamed = await CreateRename("CaseProj").RenameAsync(project, scene);
        HeadlessTestHelpers.Settle();

        string expectedDir = Path.Combine(projectDir, "CaseProj");
        string expectedSceneFile = Path.Combine(expectedDir, "CaseProj.scene");
        string actualDirName = Path.GetFileName(
            Directory.GetDirectories(projectDir).Single(d => Path.GetFileName(d) != EditorConstants.BeutlFolder)
        );
        string actualFileName = Path.GetFileName(Directory.GetFiles(expectedDir, "*.scene").Single());

        Assert.Multiple(() =>
        {
            Assert.That(renamed, Is.EqualTo(expectedSceneFile));
            Assert.That(actualDirName, Is.EqualTo("CaseProj"));
            Assert.That(actualFileName, Is.EqualTo("CaseProj.scene"));
            Scene reopened = TestShell.Project.CurrentProject.Value!.Items.OfType<Scene>().Single();
            Assert.That(reopened.Name.Value, Is.EqualTo("CaseProj"));
        });
    }

    [AvaloniaTest]
    public async Task Renames_a_standalone_scene_without_an_open_project()
    {
        string workspace = NewWorkspace("standalone");
        string sceneDir = Path.Combine(workspace, "SoloOld");
        string sceneFile = Path.Combine(sceneDir, "SoloOld.scene");
        var scene = new Scene(320, 180, "SoloOld");
        CoreSerializer.StoreToUri(scene, UriHelper.CreateFromPath(sceneFile));

        TestShell.MainViewModel.MenuBar.OpenFileCore(sceneFile);
        HeadlessTestHelpers.Settle();
        Assert.That(TestShell.Editor.SelectedTabItem.Value?.FileName.Value, Is.EqualTo("SoloOld.scene"));

        Func<SceneDiskRenameTarget, Task<string?>>? originalPrompt = TestShell
            .MainViewModel
            .SceneDiskRename
            .PromptNewNameAsync;
        try
        {
            TestShell.MainViewModel.SceneDiskRename.PromptNewNameAsync = _ => Task.FromResult<string?>("SoloNew");
            await TestShell.MainViewModel.MenuBar.RenameScene.ExecuteAsync(null);
            HeadlessTestHelpers.Settle();

            string expectedDir = Path.Combine(workspace, "SoloNew");
            string expectedFile = Path.Combine(expectedDir, "SoloNew.scene");
            Assert.Multiple(() =>
            {
                Assert.That(Directory.Exists(sceneDir), Is.False);
                Assert.That(File.Exists(expectedFile), Is.True);
                Assert.That(TestShell.Editor.SelectedTabItem.Value?.FileName.Value, Is.EqualTo("SoloNew.scene"));
                Assert.That(
                    (TestShell.Editor.SelectedTabItem.Value?.Context.Value as EditViewModel)?.Scene.Name.Value,
                    Is.EqualTo("SoloNew")
                );
            });
        }
        finally
        {
            TestShell.MainViewModel.SceneDiskRename.PromptNewNameAsync = originalPrompt;
        }
    }

    [AvaloniaTest]
    public async Task Rejects_conflicting_scene_name()
    {
        string workspace = NewWorkspace("conflict");
        Project project = (
            await TestShell.Project.CreateProject(320, 180, new Rational(30), 44100, "conflict-proj", workspace)
        )!;
        HeadlessTestHelpers.Settle();
        string projectFile = project.Uri!.LocalPath;
        string projectDir = Path.GetDirectoryName(projectFile)!;
        Scene first = project.Items.OfType<Scene>().Single();
        string firstFile = first.Uri!.LocalPath;

        var second = new Scene(320, 180, "Taken");
        string secondFile = Path.Combine(projectDir, "Taken", "Taken.scene");
        CoreSerializer.StoreToUri(second, UriHelper.CreateFromPath(secondFile));
        ProjectPersistence.AddItemAndPersist(project, second);
        HeadlessTestHelpers.Settle();

        await TestShell.Project.CloseProjectAsync();
        HeadlessTestHelpers.Settle();

        IReadOnlyList<string> protectedFolders = ProjectDiskDeletion.GetProtectedFolders();
        SceneDiskRenameTarget target = SceneDiskRename.Resolve(firstFile, projectFile, protectedFolders)!;
        DocumentRenameOutcome outcome = SceneDiskRename.RenameIfUnchanged(
            firstFile,
            projectFile,
            target,
            "Taken",
            protectedFolders
        );

        Assert.Multiple(() =>
        {
            Assert.That(outcome, Is.EqualTo(DocumentRenameOutcome.Conflict));
            Assert.That(File.Exists(firstFile), Is.True);
            Assert.That(File.Exists(secondFile), Is.True);
        });
    }

    [AvaloniaTest]
    public async Task Renames_only_the_scene_file_when_another_scene_references_media_inside_the_scenes_folder()
    {
        string workspace = NewWorkspace("shared-media");
        Project project = (
            await TestShell.Project.CreateProject(320, 180, new Rational(30), 44100, "Main", workspace)
        )!;
        HeadlessTestHelpers.Settle();
        string projectDir = Path.GetDirectoryName(project.Uri!.LocalPath)!;
        Scene mainScene = project.Items.OfType<Scene>().Single();

        // Add a second scene "Sub" with a media file inside Sub/media/image.png.
        var subScene = new Scene(320, 180, "Sub");
        string subDir = Path.Combine(projectDir, "Sub");
        string subFile = Path.Combine(subDir, "Sub.scene");
        CoreSerializer.StoreToUri(subScene, UriHelper.CreateFromPath(subFile));
        ProjectPersistence.AddItemAndPersist(project, subScene);
        HeadlessTestHelpers.Settle();

        string mediaDir = Path.Combine(subDir, "media");
        Directory.CreateDirectory(mediaDir);
        string mediaFile = Path.Combine(mediaDir, "image.png");
        File.WriteAllBytes(mediaFile, [0x89, 0x50, 0x4E, 0x47]);

        // Add an element in Main/elements/ referencing ../../Sub/media/image.png.
        string mainElementsDir = Path.Combine(Path.GetDirectoryName(mainScene.Uri!.LocalPath)!, "elements");
        Directory.CreateDirectory(mainElementsDir);
        string hostElementFile = Path.Combine(mainElementsDir, $"{Guid.NewGuid()}.belm");
        File.WriteAllText(hostElementFile, """{"Source":"../../Sub/media/image.png"}""");

        var shown = new List<FAContentDialog>();
        string? renamed = await CreateRename("SubRenamed", shown).RenameAsync(project, subScene);
        HeadlessTestHelpers.Settle();

        string expectedFile = Path.Combine(subDir, "SubRenamed.scene");
        Assert.Multiple(() =>
        {
            Assert.That(renamed, Is.EqualTo(expectedFile));
            Assert.That(shown, Has.Count.EqualTo(1));
            Assert.That(DialogText(shown[0]), Does.Contain(MessageStrings.RenameSceneFileDescription));
            Assert.That(Directory.Exists(subDir), Is.True);
            Assert.That(File.Exists(mediaFile), Is.True);
            Assert.That(File.Exists(expectedFile), Is.True);
            Assert.That(File.Exists(subFile), Is.False);
            Scene reopenedSub = TestShell
                .Project.CurrentProject.Value!.Items.OfType<Scene>()
                .Single(s => s.Uri?.LocalPath == expectedFile);
            Assert.That(reopenedSub.Name.Value, Is.EqualTo("SubRenamed"));
        });
    }

    [AvaloniaTest]
    public void WriteBytesAtomically_replaces_file_contents_without_leaving_temp_files()
    {
        string workspace = NewWorkspace("atomic-write");
        Directory.CreateDirectory(workspace);
        string target = Path.Combine(workspace, "sample.scene");
        File.WriteAllText(target, "original");

        byte[] replacement = System.Text.Encoding.UTF8.GetBytes("restored");
        DocumentRenameHelpers.WriteBytesAtomically(target, replacement);

        Assert.Multiple(() =>
        {
            Assert.That(File.ReadAllBytes(target), Is.EqualTo(replacement));
            Assert.That(Directory.GetFiles(workspace), Is.EqualTo(new[] { target }));
        });
    }
}

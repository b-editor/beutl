using System.Text.Json.Nodes;
using Avalonia.Headless.NUnit;
using Beutl.Editor.Services;
using Beutl.Extensibility;
using Beutl.Graphics.Shapes;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.Services;
using Beutl.Testing.Headless;
using Beutl.ViewModels;

namespace Beutl.HeadlessUITests;

[TestFixture]
public class SaveRoundTripTests
{
    public enum SaveStep
    {
        Project,
        Element,
        Scene,
    }

    [AvaloniaTest]
    public async Task Mutation_made_through_the_editor_survives_save_and_reopen()
    {
        await TestReset.ResetShellAsync();

        Project project = (
            await TestShell.Project.CreateProject(
                640,
                480,
                new Rational(30),
                44100,
                "saveroundtrip",
                TestShell.NewWorkspace("saveroundtrip")
            )
        )!;
        HeadlessTestHelpers.Settle();
        string projectFile = project.Uri!.LocalPath;
        Scene scene = project.Items.OfType<Scene>().First();

        TestShell.Editor.ActivateTabItem(scene);
        HeadlessTestHelpers.Settle();
        var editor = (EditViewModel)TestShell.Editor.SelectedTabItem.Value!.Context.Value;

        var adder = (IElementAdder)editor.GetService(typeof(IElementAdder))!;
        await adder.AddAsync(
            [
                new ElementDescription(
                    Start: MediaTime.FromSeconds(1),
                    Length: MediaTime.FromSeconds(3),
                    Layer: 2,
                    Source: new ElementSource.EngineObject(() => new RectShape { Width = { Value = 321 } }),
                    Name: "RoundTripRect"
                ),
            ],
            CancellationToken.None
        );
        HeadlessTestHelpers.Settle();

        Element element = editor.Scene.Children.Single();
        Guid elementId = element.Id.Value;
        element.ZIndex.Value = 4;
        editor.HistoryManager.Commit("EditZIndex");
        HeadlessTestHelpers.Settle();

        bool saved = await editor.SaveAsync();
        HeadlessTestHelpers.Settle();
        Assert.That(saved, Is.True);
        Assert.That(File.Exists(element.Uri!.LocalPath), Is.True);

        await TestReset.ResetShellAsync();

        await TestShell.Project.OpenProject(projectFile);
        HeadlessTestHelpers.Settle();

        Scene reopenedScene = BeutlApplication.Current.ActiveProject.Value!.Items.OfType<Scene>().Single();
        Element reopenedElement = reopenedScene.Children.Single(e => e.Id.Value == elementId);
        Assert.That(reopenedElement.Name.Value, Is.EqualTo("RoundTripRect"));
        Assert.That(reopenedElement.ZIndex.Value, Is.EqualTo(4));
        Assert.That(reopenedElement.Start.Value, Is.EqualTo(MediaTime.FromSeconds(1)));

        RectShape reopenedRect = reopenedElement.Objects.OfType<RectShape>().Single();
        Assert.That(reopenedRect.Width.Value, Is.EqualTo(321));
    }

    [AvaloniaTest]
    public async Task Saving_a_migrated_scene_persists_project_version_metadata()
    {
        MigratedProject migrated = await OpenMigratedProjectAsync("migrated-save");

        Assert.That(await migrated.Editor.SaveAsync(), Is.True);
        JsonObject savedProject = ReadJson(migrated.ProjectFile);

        Assert.Multiple(() =>
        {
            Assert.That((string?)savedProject["appVersion"], Is.EqualTo(BeutlApplication.Version));
            Assert.That((string?)savedProject["minAppVersion"], Is.EqualTo(FileFormat.Floor));
            Assert.That(ReadJson(migrated.ElementFile)["$type"], Is.Not.Null);
            Assert.That(migrated.ReadPersistedUnrelatedSceneName(), Is.EqualTo("unrelated-original"));
        });
    }

    [AvaloniaTest]
    [TestCase(SaveStep.Project)]
    [TestCase(SaveStep.Element)]
    [TestCase(SaveStep.Scene)]
    public async Task A_failed_migrated_scene_save_restores_every_file_it_replaced(SaveStep failingStep)
    {
        MigratedProject migrated = await OpenMigratedProjectAsync($"migrated-save-failure-{failingStep}");
        SavedFiles before = migrated.ReadFiles();
        string failingFile = migrated.PathOf(failingStep);
        TouchScene(migrated.Editor);

        Exception? failure;
        using (
            StorageWriteTransaction.InjectFaultsForTesting(
                (step, path) =>
                {
                    if (step == StorageWriteStep.Replace && path == failingFile)
                        throw new IOException("Injected save failure.");
                }
            )
        )
        {
            failure = await CatchSaveFailureAsync(migrated.Editor);
        }

        Assert.Multiple(() =>
        {
            Assert.That(failure, Is.Not.Null);
            AssertFilesEqual(migrated.ReadFiles(), before);
            Assert.That(migrated.ReadPersistedUnrelatedSceneName(), Is.EqualTo("unrelated-original"));
            Assert.That(migrated.FindTemporaryFiles(), Is.Empty);
        });

        Assert.That(await migrated.Editor.SaveAsync(), Is.True);
        Assert.That((string?)ReadJson(migrated.ProjectFile)["minAppVersion"], Is.EqualTo(FileFormat.Floor));
    }

    [AvaloniaTest]
    [TestCase(SaveStep.Project)]
    [TestCase(SaveStep.Scene)]
    public async Task A_save_the_file_system_rejects_restores_every_file_it_replaced(SaveStep blockedStep)
    {
        MigratedProject migrated = await OpenMigratedProjectAsync($"migrated-save-blocked-{blockedStep}");
        SavedFiles before = migrated.ReadFiles();
        Scene scene = migrated.Editor.Scene;
        Uri sceneUri = scene.Uri!;
        // The project file has to be raised before anything else is written, and one held open
        // without sharing cannot be. An existing file cannot serve as the scene's parent directory.
        FileStream? lockedProject = null;
        if (blockedStep == SaveStep.Project)
            lockedProject = new FileStream(migrated.ProjectFile, FileMode.Open, FileAccess.Read, FileShare.None);
        else
            scene.Uri = new Uri(Path.Combine(migrated.ProjectFile, "blocked.scene"));

        Exception? failure;
        try
        {
            failure = await CatchSaveFailureAsync(migrated.Editor);
        }
        finally
        {
            lockedProject?.Dispose();
            scene.Uri = sceneUri;
        }

        Assert.Multiple(() =>
        {
            Assert.That(failure, Is.Not.Null);
            AssertFilesEqual(migrated.ReadFiles(), before);
        });
    }

    [AvaloniaTest]
    [TestCase(SaveStep.Element)]
    [TestCase(SaveStep.Project)]
    public async Task A_file_the_rollback_cannot_restore_keeps_the_raised_compatibility_gate(SaveStep unrestorableStep)
    {
        MigratedProject migrated = await OpenMigratedProjectAsync($"migrated-save-unrestorable-{unrestorableStep}");
        SavedFiles before = migrated.ReadFiles();
        string unrestorableFile = migrated.PathOf(unrestorableStep);
        TouchScene(migrated.Editor);

        Exception? failure;
        using (
            StorageWriteTransaction.InjectFaultsForTesting(
                (step, path) =>
                {
                    if (
                        (step == StorageWriteStep.Replace && path == migrated.SceneFile)
                        || (step == StorageWriteStep.Restore && path == unrestorableFile)
                    )
                    {
                        throw new IOException("Injected storage failure.");
                    }
                }
            )
        )
        {
            failure = await CatchSaveFailureAsync(migrated.Editor);
        }

        Assert.Multiple(() =>
        {
            Assert.That(failure, Is.Not.Null);
            // Migrated bytes may still be on disk, so older applications must keep refusing the project.
            Assert.That((string?)ReadJson(migrated.ProjectFile)["minAppVersion"], Is.EqualTo(FileFormat.Floor));
            Assert.That(File.ReadAllBytes(migrated.SceneFile), Is.EqualTo(before.Scene));
            if (unrestorableStep == SaveStep.Element)
                Assert.That(ReadJson(migrated.ElementFile)["$type"], Is.Not.Null);
            else
                Assert.That(File.ReadAllBytes(migrated.ElementFile), Is.EqualTo(before.Element));
            Assert.That(migrated.ReadPersistedUnrelatedSceneName(), Is.EqualTo("unrelated-original"));
        });

        Assert.That(await migrated.Editor.SaveAsync(), Is.True);
        Assert.That(ReadJson(migrated.ElementFile)["$type"], Is.Not.Null);
    }

    // Migrating leaves the scene file's bytes as they were, and saving skips an unchanged file. Change the
    // scene, without an auto-save, so the save rewrites it and a fault injected into that write runs.
    private static void TouchScene(EditViewModel editor)
    {
        using (editor.HistoryManager.SuppressRecording())
            editor.Scene.Duration.Value += MediaTime.FromSeconds(1);
    }

    // Opens a project as a 1.x build saved it (the project file records 1.0.0 and the element has no $type), so
    // saving its scene raises minAppVersion to the floor.
    // A second scene has an unsaved rename that a save of the first must not write.
    private static async Task<MigratedProject> OpenMigratedProjectAsync(string name)
    {
        await TestReset.ResetShellAsync();

        Project project = (
            await TestShell.Project.CreateProject(640, 480, new Rational(30), 44100, name, TestShell.NewWorkspace(name))
        )!;
        string projectFile = project.Uri!.LocalPath;
        Scene sourceScene = project.Items.OfType<Scene>().Single();
        TestShell.Editor.ActivateTabItem(sourceScene);
        HeadlessTestHelpers.Settle();
        var sourceEditor = (EditViewModel)TestShell.Editor.SelectedTabItem.Value!.Context.Value;
        var adder = (IElementAdder)sourceEditor.GetService(typeof(IElementAdder))!;
        await adder.AddAsync(
            [
                new ElementDescription(
                    Start: MediaTime.Zero,
                    Length: MediaTime.FromSeconds(1),
                    Layer: 0,
                    Source: new ElementSource.EngineObject(() => new RectShape())
                ),
            ],
            CancellationToken.None
        );
        HeadlessTestHelpers.Settle();
        Assert.That(await sourceEditor.SaveAsync(), Is.True);
        string elementFile = sourceScene.Children.Single().Uri!.LocalPath;
        var unrelatedScene = new Scene
        {
            Name = { Value = "unrelated-original" },
            Uri = new Uri(Path.Combine(Path.GetDirectoryName(projectFile)!, "unrelated.scene")),
        };
        Guid unrelatedSceneId = unrelatedScene.Id.Value;
        project.Items.Add(unrelatedScene);
        CoreSerializer.StoreToUri(unrelatedScene, unrelatedScene.Uri);
        CoreSerializer.StoreToUri(project, project.Uri, CoreSerializationMode.Write);
        await TestReset.ResetShellAsync();

        JsonObject projectJson = ReadJson(projectFile);
        projectJson["appVersion"] = "1.0.0";
        projectJson["minAppVersion"] = "1.0.0";
        projectJson.JsonSave(projectFile);
        JsonObject elementJson = ReadJson(elementFile);
        elementJson.Remove("$type");
        elementJson.JsonSave(elementFile);

        await TestShell.Project.OpenProject(projectFile);
        Project reopened = TestShell.Project.CurrentProject.Value!;
        Scene migratedScene = reopened.Items.OfType<Scene>().Single(scene => scene.Id.Value == sourceScene.Id.Value);
        Scene unrelated = reopened.Items.OfType<Scene>().Single(scene => scene.Id.Value == unrelatedSceneId);
        unrelated.Name.Value = "unrelated-unsaved";
        TestShell.Editor.ActivateTabItem(migratedScene);
        HeadlessTestHelpers.Settle();
        var editor = (EditViewModel)TestShell.Editor.SelectedTabItem.Value!.Context.Value;

        return new MigratedProject(
            Path.GetFullPath(projectFile),
            Path.GetFullPath(migratedScene.Uri!.LocalPath),
            Path.GetFullPath(elementFile),
            unrelated.Uri!,
            editor
        );
    }

    private static async Task<Exception?> CatchSaveFailureAsync(EditViewModel editor)
    {
        try
        {
            await editor.SaveAsync();
            return null;
        }
        catch (Exception ex)
        {
            return ex;
        }
    }

    private static JsonObject ReadJson(string path) => JsonNode.Parse(File.ReadAllText(path))!.AsObject();

    private static void AssertFilesEqual(SavedFiles actual, SavedFiles expected)
    {
        Assert.That(actual.Project, Is.EqualTo(expected.Project), "project file");
        Assert.That(actual.Scene, Is.EqualTo(expected.Scene), "scene file");
        Assert.That(actual.Element, Is.EqualTo(expected.Element), "element file");
    }

    private sealed record SavedFiles(byte[] Project, byte[] Scene, byte[] Element);

    private sealed record MigratedProject(
        string ProjectFile,
        string SceneFile,
        string ElementFile,
        Uri UnrelatedSceneUri,
        EditViewModel Editor
    )
    {
        public string PathOf(SaveStep step) =>
            step switch
            {
                SaveStep.Project => ProjectFile,
                SaveStep.Element => ElementFile,
                _ => SceneFile,
            };

        public SavedFiles ReadFiles() =>
            new(File.ReadAllBytes(ProjectFile), File.ReadAllBytes(SceneFile), File.ReadAllBytes(ElementFile));

        public string ReadPersistedUnrelatedSceneName() =>
            CoreSerializer.RestoreFromUri<Scene>(UnrelatedSceneUri).Name.Value;

        public string[] FindTemporaryFiles() =>
            Directory.GetFiles(Path.GetDirectoryName(ProjectFile)!, "*.tmp", SearchOption.AllDirectories);
    }
}

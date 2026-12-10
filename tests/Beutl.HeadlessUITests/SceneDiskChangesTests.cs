using System.Text.Json.Nodes;
using Avalonia.Headless.NUnit;
using Beutl.Configuration;
using Beutl.Language;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.Services;
using Beutl.Testing.Headless;
using Beutl.ViewModels;

namespace Beutl.HeadlessUITests;

// A loaded project keeps its copy while another writer saves its files, such as an agent's own tools, git or a sync tool. The
// editor finds the change when the project is shown again and before it saves over the files (#5491).
[TestFixture, NonParallelizable]
public sealed class SceneDiskChangesTests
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
    public async Task RestoreBackgroundSaves()
    {
        await TestReset.ResetShellAsync();
        TestShell.Configuration.VersionControlConfig.AutoCommitOnClose.Value = _oldAutoCommitOnClose;
        EditViewModel.IsAutoSaveSuppressedForTesting = _oldAutoSaveSuppressed;
    }

    // A copy without unsaved edits reads the files again, as one edit that undo takes back.
    [AvaloniaTest]
    public async Task A_project_shown_again_reads_again_the_files_another_writer_saved()
    {
        (string file, Scene scene, EditViewModel editor) = await OpenProjectAsync("disk-clean");
        await ShowAnotherProjectAsync("disk-clean-other");
        WriteOutside(scene, "written outside");

        await TestShell.Project.OpenProject(file);
        HeadlessTestHelpers.Settle();

        Assert.Multiple(() =>
        {
            Assert.That(scene.Name.Value, Is.EqualTo("written outside"));
            Assert.That(editor.HistoryManager.CanUndo, Is.True);
        });
    }

    // A copy with unsaved edits keeps them, and the user is asked; reading the files again brings in the other writer's change,
    // after which a save writes without asking.
    [AvaloniaTest]
    public async Task A_project_shown_again_with_unsaved_edits_asks_before_reading_again()
    {
        (string file, Scene scene, EditViewModel editor) = await OpenProjectAsync("disk-dirty");
        MediaTime edited = scene.Duration.Value + MediaTime.FromSeconds(7);
        editor.HistoryManager.ExecuteInTransaction(() => scene.Duration.Value = edited, "Edit");
        await ShowAnotherProjectAsync("disk-dirty-other");
        string before = scene.Name.Value;
        WriteOutside(scene, "written outside");
        using var notifications = new NotificationCapture(TestShell.Notifications);

        await TestShell.Project.OpenProject(file);
        HeadlessTestHelpers.Settle();
        Notification asked = notifications.All.Single(notification => notification.Title == Strings.ChangedOnDisk);

        Assert.Multiple(() =>
        {
            Assert.That(scene.Name.Value, Is.EqualTo(before));
            Assert.That(scene.Duration.Value, Is.EqualTo(edited));
            Assert.That(asked.Type, Is.EqualTo(NotificationType.Warning));
            Assert.That(asked.Actions?.Select(action => action.Text),
                Is.EqualTo(new[] { Strings.ReadAgainFromDisk, Strings.OverwriteOnDisk }));
        });

        asked.Actions![0].Callback();
        HeadlessTestHelpers.Settle();

        Assert.That(scene.Name.Value, Is.EqualTo("written outside"));
        Assert.That(await editor.SaveAsync(), Is.True);
    }

    // No save writes over a change another writer made, until the user chooses to overwrite it.
    [AvaloniaTest]
    public async Task A_save_does_not_write_over_files_another_writer_saved()
    {
        (_, Scene scene, EditViewModel editor) = await OpenProjectAsync("disk-save");
        MediaTime edited = scene.Duration.Value + MediaTime.FromSeconds(9);
        editor.HistoryManager.ExecuteInTransaction(() => scene.Duration.Value = edited, "Edit");
        WriteOutside(scene, "written outside");
        using var notifications = new NotificationCapture(TestShell.Notifications);

        bool saved = await editor.SaveAsync();
        HeadlessTestHelpers.Settle();
        Notification asked = notifications.All.Single(notification => notification.Title == Strings.ChangedOnDisk);

        Assert.Multiple(() =>
        {
            Assert.That(saved, Is.False);
            Assert.That(CoreSerializer.RestoreFromUri<Scene>(scene.Uri!).Name.Value, Is.EqualTo("written outside"));
        });

        asked.Actions![1].Callback();
        await HeadlessTestHelpers.WaitUntilAsync(
            () => CoreSerializer.RestoreFromUri<Scene>(scene.Uri!).Duration.Value == edited, TimeSpan.FromSeconds(10));

        Assert.That(CoreSerializer.RestoreFromUri<Scene>(scene.Uri!).Name.Value, Is.Not.EqualTo("written outside"));
    }

    // Beutl's own saves are no other writer's: a copy saved while its project was not shown, and edited since, is shown again
    // without a question.
    [AvaloniaTest]
    public async Task A_project_shown_again_after_its_own_save_asks_nothing()
    {
        (string file, Scene scene, EditViewModel editor) = await OpenProjectAsync("disk-own");
        await ShowAnotherProjectAsync("disk-own-other");
        editor.HistoryManager.ExecuteInTransaction(() => scene.Name.Value = "saved by Beutl", "Edit");
        Assert.That(await editor.SaveAsync(), Is.True);
        MediaTime edited = scene.Duration.Value + MediaTime.FromSeconds(3);
        editor.HistoryManager.ExecuteInTransaction(() => scene.Duration.Value = edited, "Edit");
        using var notifications = new NotificationCapture(TestShell.Notifications);

        await TestShell.Project.OpenProject(file);
        HeadlessTestHelpers.Settle();

        Assert.Multiple(() =>
        {
            Assert.That(notifications.All.Select(notification => notification.Title), Has.No.Member(Strings.ChangedOnDisk));
            Assert.That(scene.Duration.Value, Is.EqualTo(edited));
        });
        Assert.That(await editor.SaveAsync(), Is.True);
    }

    // Files that another writer has yet to finish can fail to read. The copy stays as it is, and the user is asked as for a copy
    // with unsaved edits.
    [AvaloniaTest]
    public async Task A_project_shown_again_keeps_its_copy_when_the_files_cannot_be_read()
    {
        (string file, Scene scene, _) = await OpenProjectAsync("disk-torn");
        await ShowAnotherProjectAsync("disk-torn-other");
        string before = scene.Name.Value;
        Thread.Sleep(20);
        File.WriteAllText(scene.Uri!.LocalPath, "{ \"Name\": ");
        using var notifications = new NotificationCapture(TestShell.Notifications);

        await TestShell.Project.OpenProject(file);
        HeadlessTestHelpers.Settle();

        Assert.Multiple(() =>
        {
            Assert.That(scene.Name.Value, Is.EqualTo(before));
            Assert.That(
                notifications.All.Where(notification => notification.Title == Strings.ChangedOnDisk)
                    .Select(notification => notification.Type),
                Is.EqualTo(new[] { NotificationType.Warning }));
        });
    }

    // Save All writes every scene of the project, but none over another writer's change.
    [AvaloniaTest]
    public async Task Save_all_leaves_the_files_another_writer_changed_as_they_are()
    {
        (_, Scene scene, _) = await OpenProjectAsync("disk-save-all");
        WriteOutside(scene, "written outside");

        await TestShell.MainViewModel.MenuBar.SaveAll.ExecuteAsync();
        HeadlessTestHelpers.Settle();

        Assert.That(CoreSerializer.RestoreFromUri<Scene>(scene.Uri!).Name.Value, Is.EqualTo("written outside"));
    }

    // Overwrite writes every file of the copy, also that of an element the copy has not edited since its last save.
    [AvaloniaTest]
    public async Task Overwrite_writes_the_element_files_another_writer_changed()
    {
        (string file, Scene scene, EditViewModel editor) = await OpenProjectAsync("disk-overwrite");
        Element element = AddElement(scene);
        Assert.That(await editor.SaveAsync(), Is.True);
        MediaTime edited = scene.Duration.Value + MediaTime.FromSeconds(4);
        editor.HistoryManager.ExecuteInTransaction(() => scene.Duration.Value = edited, "Edit");
        await ShowAnotherProjectAsync("disk-overwrite-other");
        WriteOutside(element.Uri!.LocalPath, "written outside");
        using var notifications = new NotificationCapture(TestShell.Notifications);

        await TestShell.Project.OpenProject(file);
        HeadlessTestHelpers.Settle();
        notifications.All.Single(notification => notification.Title == Strings.ChangedOnDisk).Actions![1].Callback();
        await HeadlessTestHelpers.WaitUntilAsync(
            () => CoreSerializer.RestoreFromUri<Scene>(scene.Uri!).Duration.Value == edited, TimeSpan.FromSeconds(10));

        Assert.That(NameIn(element.Uri!.LocalPath), Is.Not.EqualTo("written outside"));
    }

    // An element file another writer deleted stays deleted until the user chooses, also when this copy wrote the file only
    // after it read the scene.
    [AvaloniaTest]
    public async Task A_save_asks_before_writing_again_an_element_file_another_writer_deleted()
    {
        (_, Scene scene, EditViewModel editor) = await OpenProjectAsync("disk-deleted");
        Element element = AddElement(scene);
        Assert.That(await editor.SaveAsync(), Is.True);
        File.Delete(element.Uri!.LocalPath);
        editor.HistoryManager.ExecuteInTransaction(() => scene.Duration.Value += MediaTime.FromSeconds(2), "Edit");
        using var notifications = new NotificationCapture(TestShell.Notifications);

        bool saved = await editor.SaveAsync();
        HeadlessTestHelpers.Settle();

        Assert.Multiple(() =>
        {
            Assert.That(saved, Is.False);
            Assert.That(File.Exists(element.Uri!.LocalPath), Is.False);
            Assert.That(notifications.All.Select(notification => notification.Title), Has.Member(Strings.ChangedOnDisk));
        });
    }

    // A folder the scene excludes is never read, even one that cannot be, so the project opens as the scene's own load allows.
    [AvaloniaTest]
    public async Task A_project_opens_when_its_scene_excludes_a_folder_that_cannot_be_read()
    {
        Assume.That(OperatingSystem.IsWindows(), Is.False, "Unix file modes make the folder unreadable.");
        await TestReset.ResetShellAsync();
        string file = TwoMainWindows.WriteProject("disk-excluded");
        string sceneFile = Path.Combine(Path.GetDirectoryName(file)!, "disk-excluded", "disk-excluded.scene");
        JsonObject json = JsonNode.Parse(File.ReadAllText(sceneFile))!.AsObject();
        json["Elements"] = new JsonObject { ["Include"] = "**/*.belm", ["Exclude"] = "private" };
        File.WriteAllText(sceneFile, json.ToJsonString());
        string excluded = Path.Combine(Path.GetDirectoryName(sceneFile)!, "private");
        Directory.CreateDirectory(excluded);
        File.SetUnixFileMode(excluded, UnixFileMode.None);
        try
        {
            await TestShell.Project.OpenProject(file);
            HeadlessTestHelpers.Settle();

            Assert.That(TestShell.Project.CurrentProject.Value?.Uri?.LocalPath, Is.EqualTo(file));
        }
        finally
        {
            File.SetUnixFileMode(excluded, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    private static async Task<(string File, Scene Scene, EditViewModel Editor)> OpenProjectAsync(string name)
    {
        await TestReset.ResetShellAsync();
        Project project = (await TestShell.Project.CreateProject(
            320, 180, new Rational(30), 44100, name, TestShell.NewWorkspace($"scene-disk-{name}")))!;
        Scene scene = project.Items.OfType<Scene>().Single();
        TestShell.Editor.ActivateTabItem(scene);
        HeadlessTestHelpers.Settle();
        var editor = (EditViewModel)TestShell.Editor.SelectedTabItem.Value!.Context.Value;
        return (project.Uri!.LocalPath, scene, editor);
    }

    private static async Task ShowAnotherProjectAsync(string name)
    {
        await TestShell.Project.CreateProject(320, 180, new Rational(30), 44100, name, TestShell.NewWorkspace($"scene-disk-{name}"));
        HeadlessTestHelpers.Settle();
    }

    private static Element AddElement(Scene scene)
    {
        var element = new Element
        {
            Start = { Value = MediaTime.Zero },
            Length = { Value = MediaTime.FromSeconds(5) },
            Uri = new Uri(Path.Combine(Path.GetDirectoryName(scene.Uri!.LocalPath)!, $"{Guid.NewGuid():N}.belm")),
        };
        scene.Children.Add(element);
        HeadlessTestHelpers.Settle();
        return element;
    }

    private static void WriteOutside(Scene scene, string name) => WriteOutside(scene.Uri!.LocalPath, name);

    // As another program does: the file read, changed and written back, without Beutl's own writer.
    private static void WriteOutside(string file, string name)
    {
        JsonObject json = JsonNode.Parse(File.ReadAllText(file))!.AsObject();
        json["Name"] = name;
        // Past the file system's time resolution, so the write is seen even right after Beutl's own.
        Thread.Sleep(20);
        File.WriteAllText(file, json.ToJsonString());
    }

    private static string? NameIn(string file) => JsonNode.Parse(File.ReadAllText(file))!["Name"]?.GetValue<string>();
}

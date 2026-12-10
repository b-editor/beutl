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

    // As another program does: the scene file read, changed and written back, without Beutl's own writer.
    private static void WriteOutside(Scene scene, string name)
    {
        string file = scene.Uri!.LocalPath;
        JsonObject json = JsonNode.Parse(File.ReadAllText(file))!.AsObject();
        json["Name"] = name;
        // Past the file system's time resolution, so the write is seen even right after Beutl's own.
        Thread.Sleep(20);
        File.WriteAllText(file, json.ToJsonString());
    }
}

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

    // Each test resets the shell when it starts, on the UI thread, as tests/README.md asks.
    [TearDown]
    public void RestoreBackgroundSaves()
    {
        EditViewModel.IsAutoSaveSuppressedForTesting = _oldAutoSaveSuppressed;
        TestShell.Configuration.VersionControlConfig.AutoCommitOnClose.Value = _oldAutoCommitOnClose;
    }

    [AvaloniaTest]
    public async Task Save_all_and_project_saves_preserve_an_external_project_change_until_confirmed()
    {
        (string file, _, _) = await OpenProjectAsync("project-conflict");
        Project project = TestShell.Project.CurrentProject.Value!;
        using var notices = new NotificationCapture(TestShell.Notifications);
        WriteOutside(file, "outside");

        await TestShell.MainViewModel.MenuBar.SaveAll.ExecuteAsync();
        HeadlessTestHelpers.Settle();
        Assert.That(NameIn(file), Is.EqualTo("outside"));
        Assert.That(await TestShell.Editor.SaveProjectFilesAsync(project, CancellationToken.None), Is.False);
        Notification ask = notices.All.Single(note => note.Title == Strings.ChangedOnDisk);

        if (HeadlessCapture.IsRequested)
        {
            var bar = new NotificationServiceHandler().BuildInfoBar(ask, new TaskCompletionSource(), () => { });
            var window = new Avalonia.Controls.Window
            {
                Content = bar,
                Width = 380,
                Height = 200,
            };
            try
            {
                window.Show();
                await HeadlessTestHelpers.WaitUntilAsync(() =>
                {
                    HeadlessTestHelpers.Render();
                    return bar.Opacity == 1;
                });
                HeadlessCapture.SaveIfRequested(window, nameof(SceneDiskChangesTests), "project-conflict");
            }
            finally
            {
                window.Close();
            }
        }

        // The answer must not overwrite a subsequent edit that was never shown.
        WriteOutside(file, "a second outside change");
        ask.Actions!.Single(action => action.Text == Strings.OverwriteOnDisk).Callback();
        HeadlessTestHelpers.Settle();
        Assert.That(NameIn(file), Is.EqualTo("a second outside change"));
        Notification next = notices.All.Last(note => note.Title == Strings.ChangedOnDisk);
        Assert.That(next, Is.Not.SameAs(ask));
        next.Actions!.Single(action => action.Text == Strings.OverwriteOnDisk).Callback();
        await HeadlessTestHelpers.WaitUntilAsync(() => NameIn(file) == project.Name.Value);
        Assert.That(await TestShell.Editor.SaveProjectFilesAsync(project, CancellationToken.None), Is.True);
        Assert.That(await TestShell.Editor.SaveProjectFilesAsync(project, CancellationToken.None), Is.True);
    }

    [AvaloniaTest]
    public async Task Reopening_a_changed_project_replaces_the_scene_list_and_tabs()
    {
        (string file, Scene scene, _) = await OpenProjectAsync("project-reload");
        await ShowAnotherProjectAsync("project-reload-other");
        // A separate file session in the same process can also be the other writer.
        var other = CoreSerializer.RestoreFromUri<Project>(new Uri(file));
        var added = new Scene(320, 180, "added outside");
        CoreSerializer.StoreToUri(added, new Uri(Path.Combine(Path.GetDirectoryName(file)!, "added.scene")));
        other.Items.Clear();
        other.Items.Add(added);
        CoreSerializer.StoreToUri(other, other.Uri!, CoreSerializationMode.Write);
        using var notices = new NotificationCapture(TestShell.Notifications);

        await TestShell.Project.OpenProject(file);
        HeadlessTestHelpers.Settle();
        var original = TestShell.Project.CurrentProject.Value!;
        Assert.That(original.Items.Single(), Is.SameAs(scene));
        Notification ask = notices.All.Single(note => note.Title == Strings.ChangedOnDisk);
        ask.Actions!.Single(action => action.Text == Strings.ReadAgainFromDisk).Callback();
        await HeadlessTestHelpers.WaitUntilAsync(() =>
            TestShell.Project.CurrentProject.Value is { } current
            && current != original
            && TestShell.Project.CurrentTransition is null
        );

        Project reopened = TestShell.Project.CurrentProject.Value!;
        Assert.That(reopened.Items.Single().Uri, Is.EqualTo(added.Uri));
        Assert.That(TestShell.Editor.TabItems.Select(tab => tab.Context.Value.Object), Is.EqualTo(reopened.Items));
        Assert.That(await TestShell.Editor.SaveProjectFilesAsync(reopened, CancellationToken.None), Is.True);
    }

    [AvaloniaTest]
    public async Task Reading_the_project_again_cannot_discard_edits_made_after_the_notice()
    {
        (string file, Scene scene, EditViewModel editor) = await OpenProjectAsync("project-dirty");
        Project project = TestShell.Project.CurrentProject.Value!;
        using var notices = new NotificationCapture(TestShell.Notifications);
        WriteOutside(file, "new on disk");
        await TestShell.MainViewModel.MenuBar.SaveAll.ExecuteAsync();
        HeadlessTestHelpers.Settle();
        Notification ask = notices.All.Single(note => note.Title == Strings.ChangedOnDisk);
        scene.Duration.Value = MediaTime.FromSeconds(91);
        editor.HistoryManager.Commit();
        ask.Actions!.Single(action => action.Text == Strings.ReadAgainFromDisk).Callback();
        HeadlessTestHelpers.Settle();

        Assert.That(TestShell.Project.CurrentProject.Value, Is.SameAs(project));
        Assert.That(editor.HasUnsavedSceneChanges, Is.True);
        Assert.That(NameIn(file), Is.EqualTo("new on disk"));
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
            Assert.That(
                asked.Actions?.Select(action => action.Text),
                Is.EqualTo(new[] { Strings.ReadAgainFromDisk, Strings.OverwriteOnDisk })
            );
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
            () => CoreSerializer.RestoreFromUri<Scene>(scene.Uri!).Duration.Value == edited,
            TimeSpan.FromSeconds(10)
        );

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
            Assert.That(
                notifications.All.Select(notification => notification.Title),
                Has.No.Member(Strings.ChangedOnDisk)
            );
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
                notifications
                    .All.Where(notification => notification.Title == Strings.ChangedOnDisk)
                    .Select(notification => notification.Type),
                Is.EqualTo(new[] { NotificationType.Warning })
            );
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
            () => CoreSerializer.RestoreFromUri<Scene>(scene.Uri!).Duration.Value == edited,
            TimeSpan.FromSeconds(10)
        );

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
            Assert.That(
                notifications.All.Select(notification => notification.Title),
                Has.Member(Strings.ChangedOnDisk)
            );
        });
    }

    // A folder the scene excludes is never read, even one that cannot be, so the project opens as the scene's own load allows.
    [AvaloniaTest]
    [Platform(Exclude = "Win", Reason = "Unix file modes make the folder unreadable.")]
    public async Task A_project_opens_when_its_scene_excludes_a_folder_that_cannot_be_read()
    {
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

    // A change to a locked element waits for the user: an automatic read keeps locks as agents must, the user's Read again
    // does not.
    [AvaloniaTest]
    public async Task Read_again_brings_in_a_change_to_a_locked_element()
    {
        (string file, Scene scene, EditViewModel editor) = await OpenProjectAsync("disk-locked");
        Element element = AddElement(scene);
        element.IsLocked.Value = true;
        Assert.That(await editor.SaveAsync(), Is.True);
        await ShowAnotherProjectAsync("disk-locked-other");
        WriteOutside(element.Uri!.LocalPath, "written outside");
        using var notifications = new NotificationCapture(TestShell.Notifications);

        await TestShell.Project.OpenProject(file);
        HeadlessTestHelpers.Settle();
        Notification asked = notifications.All.Single(notification => notification.Title == Strings.ChangedOnDisk);
        string? shown = element.Name.Value;
        asked.Actions![0].Callback();
        HeadlessTestHelpers.Settle();

        Assert.Multiple(() =>
        {
            Assert.That(shown, Is.Not.EqualTo("written outside"));
            Assert.That(element.Name.Value, Is.EqualTo("written outside"));
        });
    }

    // A file another writer saves while the copy reads the scene may hold something else than what the read got, so it
    // counts as changed afterwards.
    [AvaloniaTest]
    public async Task A_file_written_while_the_copy_was_read_counts_as_changed()
    {
        (_, Scene scene, _) = await OpenProjectAsync("disk-during-read");
        DateTime readSince = DateTime.UtcNow;
        WriteOutside(scene, "written during the read");
        SceneDiskChanges.Remember(scene, readSince);

        Assert.That(SceneDiskChanges.HasChanged(scene), Is.True);
    }

    // A last write later than now comes from another clock, as a file copied from another machine keeps; it is no sign of a
    // write during the read, and the copy that read it may save without asking.
    [AvaloniaTest]
    public async Task A_file_with_a_last_write_in_the_future_counts_as_read()
    {
        (_, Scene scene, _) = await OpenProjectAsync("disk-future");
        File.SetLastWriteTimeUtc(scene.Uri!.LocalPath, DateTime.UtcNow.AddDays(1));
        SceneDiskChanges.Remember(scene, DateTime.UtcNow);

        Assert.That(SceneDiskChanges.HasChanged(scene), Is.False);
    }

    // A read can bring in an element whose file the copy's own patterns do not match, such as one another writer added to the
    // scene's list. That file is the copy's own afterwards, and a save writes it without asking.
    [AvaloniaTest]
    public async Task A_save_after_a_read_writes_the_file_of_an_element_the_read_brought_in()
    {
        await TestReset.ResetShellAsync();
        string file = TwoMainWindows.WriteProject("disk-include");
        string sceneFile = Path.Combine(Path.GetDirectoryName(file)!, "disk-include", "disk-include.scene");
        string folder = Path.GetDirectoryName(sceneFile)!;
        WriteElementOutside(Path.Combine(folder, "a.belm"), start: 0);
        SetIncludes(sceneFile, "a.belm");
        await TestShell.Project.OpenProject(file);
        Scene scene = TestShell.Project.CurrentProject.Value!.Items.OfType<Scene>().Single();
        TestShell.Editor.ActivateTabItem(scene);
        HeadlessTestHelpers.Settle();
        var editor = (EditViewModel)TestShell.Editor.SelectedTabItem.Value!.Context.Value;
        await ShowAnotherProjectAsync("disk-include-other");
        WriteElementOutside(Path.Combine(folder, "b.belm"), start: 10);
        SetIncludes(sceneFile, "a.belm", "b.belm");

        await TestShell.Project.OpenProject(file);
        HeadlessTestHelpers.Settle();
        int children = scene.Children.Count;
        editor.HistoryManager.ExecuteInTransaction(() => scene.Duration.Value += MediaTime.FromSeconds(1), "Edit");
        bool saved = await editor.SaveAsync();

        Assert.Multiple(() =>
        {
            Assert.That(children, Is.EqualTo(2));
            Assert.That(saved, Is.True);
        });
    }

    // An element file the scene loads through its own patterns counts whatever its extension, so no save writes over another
    // writer's change to it.
    [AvaloniaTest]
    public async Task A_save_checks_an_element_file_that_does_not_end_in_belm()
    {
        await TestReset.ResetShellAsync();
        string file = TwoMainWindows.WriteProject("disk-json");
        string sceneFile = Path.Combine(Path.GetDirectoryName(file)!, "disk-json", "disk-json.scene");
        string clip = Path.Combine(Path.GetDirectoryName(sceneFile)!, "clip.json");
        WriteElementOutside(clip, start: 0);
        SetIncludes(sceneFile, "clip.json");
        await TestShell.Project.OpenProject(file);
        Scene scene = TestShell.Project.CurrentProject.Value!.Items.OfType<Scene>().Single();
        TestShell.Editor.ActivateTabItem(scene);
        HeadlessTestHelpers.Settle();
        var editor = (EditViewModel)TestShell.Editor.SelectedTabItem.Value!.Context.Value;
        WriteOutside(clip, "written outside");

        bool saved = await editor.SaveAsync();

        Assert.Multiple(() =>
        {
            Assert.That(scene.Children, Has.Count.EqualTo(1));
            Assert.That(saved, Is.False);
            Assert.That(NameIn(clip), Is.EqualTo("written outside"));
        });
    }

    // A scene whose files cannot be listed counts as changed, so no save writes over what nothing could check.
    [AvaloniaTest]
    [Platform(Exclude = "Win", Reason = "Unix file modes make the folder unreadable.")]
    public async Task A_scene_whose_files_cannot_be_listed_counts_as_changed()
    {
        (_, Scene scene, _) = await OpenProjectAsync("disk-unlisted");
        string folder = Path.Combine(Path.GetDirectoryName(scene.Uri!.LocalPath)!, "unreadable");
        Directory.CreateDirectory(folder);
        File.SetUnixFileMode(folder, UnixFileMode.None);
        try
        {
            Assert.That(SceneDiskChanges.HasChanged(scene), Is.True);
        }
        finally
        {
            File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    private static async Task<(string File, Scene Scene, EditViewModel Editor)> OpenProjectAsync(string name)
    {
        await TestReset.ResetShellAsync();
        Project project = (
            await TestShell.Project.CreateProject(
                320,
                180,
                new Rational(30),
                44100,
                name,
                TestShell.NewWorkspace($"scene-disk-{name}")
            )
        )!;
        Scene scene = project.Items.OfType<Scene>().Single();
        TestShell.Editor.ActivateTabItem(scene);
        HeadlessTestHelpers.Settle();
        var editor = (EditViewModel)TestShell.Editor.SelectedTabItem.Value!.Context.Value;
        return (project.Uri!.LocalPath, scene, editor);
    }

    private static async Task ShowAnotherProjectAsync(string name)
    {
        await TestShell.Project.CreateProject(
            320,
            180,
            new Rational(30),
            44100,
            name,
            TestShell.NewWorkspace($"scene-disk-{name}")
        );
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

    // An element file as another program writes it: copied into place, without Beutl's own writer.
    private static void WriteElementOutside(string path, int start)
    {
        string written = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.belm");
        var element = new Element
        {
            Start = { Value = MediaTime.FromSeconds(start) },
            Length = { Value = MediaTime.FromSeconds(5) },
        };
        CoreSerializer.StoreToUri(element, new Uri(written));
        File.Copy(written, path, overwrite: true);
        File.Delete(written);
    }

    private static void SetIncludes(string sceneFile, params string[] includes)
    {
        var patterns = new JsonArray();
        foreach (string include in includes)
            patterns.Add(include);
        JsonObject json = JsonNode.Parse(File.ReadAllText(sceneFile))!.AsObject();
        json["Elements"] = new JsonObject { ["Include"] = patterns };
        Thread.Sleep(20);
        File.WriteAllText(sceneFile, json.ToJsonString());
    }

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

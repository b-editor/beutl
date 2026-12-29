using Avalonia.Headless.NUnit;
using Beutl.Composition;
using Beutl.Graphics;
using Beutl.Graphics3D;
using Beutl.Graphics3D.Models;
using Beutl.Media;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.RemoteControl;
using Beutl.Services;
using Beutl.Services.ComputerExports;
using Beutl.Services.ProjectSync;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using SkiaSharp;

namespace Beutl.HeadlessUITests.ProjectSync;

// The windows of Beutl on one computer, and another one that shares its projects.
[TestFixture, NonParallelizable]
public sealed class AppProjectSyncTests
{
    private SyncedComputers _all = null!;
    private string _folder = null!;

    private SyncedComputer Laptop => _all.Laptop;

    private SyncedComputer Studio => _all.Studio;

    [SetUp]
    public async Task SetUp()
    {
        await TestReset.ResetShellAsync();
        _folder = Directory.CreateTempSubdirectory("beutl-app-project-sync-").FullName;
        TestShell.Configuration.EditorConfig.DefaultProjectDirectory.Value = _folder;
        _all = await SyncedComputers.StartAsync(new AppProjectSyncServices(
            LoadedProjects.Of(BeutlApplication.Current), TestShell.Configuration, sharedMediaFolders: null, TestShell.FontManager, new ContentHashes(null)));
        TestShell.Project.Synchronizer = Laptop.Sync;
    }

    [TearDown]
    public async Task TearDown()
    {
        TestShell.Project.Synchronizer = null;
        await TestReset.ResetShellAsync();
        await _all.DisposeAsync();
        TestShell.Configuration.EditorConfig.DefaultProjectDirectory.Value = null;
        Directory.Delete(_folder, recursive: true);
    }

    private static Task UntilAsync(Func<bool> condition, string message) => HeadlessTestHelpers.WaitUntilAsync(condition, TestLimits.Hang, message);

    private static string FileOf(Project project) => project.Uri!.LocalPath;

    private static EditViewModel ShownEditor => (EditViewModel)TestShell.Editor.SelectedTabItem.Value!.Context.Value;

    // The windows save by themselves what is changed.
    private static async Task SetTextAsync(EditViewModel editor, string text)
    {
        SyncedFolder.GetText(editor.Scene).Text.Value = text;
        editor.HistoryManager.Commit();
        await TestShell.WaitForAutoSavesAsync(editor);
    }

    private static PixelSize Measure(ImageSource.Resource shown, ImageSource image)
    {
        bool isChanged = false;
        shown.Reconcile(image, new CompositionContext(MediaTime.Zero), ref isChanged);
        return shown.FrameSize;
    }

    // A project that the user has made in the window, and that the studio has too. The window shows it.
    private async Task<(string Here, string There)> ShareAsync()
    {
        (Project project, _, EditViewModel editor) = await TestShell.OpenNewSceneAsync("trip", 96, 54, reset: false);
        await TestShell.AddElementAsync(editor, () => SyncedFolder.CreateText("One"), MediaTime.Zero, MediaTime.FromSeconds(1));
        await TestShell.WaitForAutoSavesAsync(editor);
        string here = FileOf(project);
        await Laptop.Sync.SendAsync(here, Studio.Key, CancellationToken.None);
        await UntilAsync(() => Studio.HasProjects(1), "The project did not arrive.");
        string there = Studio.Drive.Services.Projects[0];
        await UntilAsync(() => Laptop.GetStatus(here) is { State: SyncedState.Same }, "The two are not the same.");
        return (here, there);
    }

    [AvaloniaTest]
    public async Task Closing_a_project_sends_what_was_changed_in_it()
    {
        (_, string there) = await ShareAsync();
        await SetTextAsync(ShownEditor, "Two");
        Assert.That(SyncedFolder.ReadText(there), Is.EqualTo("One"));

        await TestShell.Project.CloseProjectAsync();

        await UntilAsync(() => SyncedFolder.ReadText(there) == "Two", "The change did not arrive.");
    }

    // The window keeps the one before loaded.
    [AvaloniaTest]
    public async Task Going_to_another_project_sends_it_too_and_what_comes_back_is_there_on_the_return()
    {
        (string here, string there) = await ShareAsync();
        await SetTextAsync(ShownEditor, "Two");
        await TestShell.CreateProjectAsync($"other-{Guid.NewGuid():N}");
        Assert.That(TestShell.Sessions.Find(here), Is.Not.Null);
        await UntilAsync(() => SyncedFolder.ReadText(there) == "Two", "The change did not arrive.");

        await Studio.EditAsync(there, "Three");
        // Nobody looks at it, so it goes from memory and is taken in at once.
        await UntilAsync(() => SyncedFolder.ReadText(here) == "Three", "The change did not come back.");
        Assert.That(TestShell.Sessions.Find(here), Is.Null);
        await TestShell.Project.OpenProject(here);

        Assert.That(SyncedFolder.GetText((Scene)TestShell.Project.CurrentProject.Value!.Items[0]).Text.Value, Is.EqualTo("Three"));
    }

    [AvaloniaTest]
    public async Task Opening_a_project_takes_in_what_the_other_computer_has_open()
    {
        (string here, string there) = await ShareAsync();
        await TestShell.Project.CloseProjectAsync();
        await UntilAsync(() => Laptop.GetStatus(here) is { State: SyncedState.Same }, "The two are not the same.");
        await Studio.OpenAsync(there);
        SyncedFolder.SetText(there, "Two");

        await TestShell.Project.OpenProject(here);

        Assert.That(SyncedFolder.GetText((Scene)TestShell.Project.CurrentProject.Value!.Items[0]).Text.Value, Is.EqualTo("Two"));
        Assert.That(Laptop.GetStatus(here)!.IsOpenThere, Is.True);
    }

    [AvaloniaTest]
    public async Task A_project_that_is_open_is_opened_again_when_the_user_takes_the_other_version()
    {
        (string here, string there) = await ShareAsync();
        await Studio.OpenAsync(there);
        await SetTextAsync(ShownEditor, "Laptop");
        SyncedFolder.SetText(there, "Studio");
        Studio.Close(there);
        await UntilAsync(() => Laptop.GetStatus(here) is { State: SyncedState.Both } && Laptop.Sync.Find(here)!.Partners.Values.Single().Arrived is not null, "The version did not come.");
        Project before = TestShell.Project.CurrentProject.Value!;
        Assert.That(SyncedFolder.GetText((Scene)before.Items[0]).Text.Value, Is.EqualTo("Laptop"));

        await Laptop.Sync.ChooseAsync(before.Id.Value, Studio.Key, isOther: true);

        Project after = TestShell.Project.CurrentProject.Value!;
        Assert.That(after, Is.Not.SameAs(before));
        Assert.That(SyncedFolder.GetText((Scene)after.Items[0]).Text.Value, Is.EqualTo("Studio"));
        await UntilAsync(() => Laptop.GetStatus(here) is { State: SyncedState.Same }, "The two are not the same.");
        string kept = TestShell.Configuration.ViewConfig.RecentProjects.Single(file => file != here && Path.GetFileName(file).StartsWith("trip", StringComparison.Ordinal));
        Assert.That(SyncedFolder.ReadText(kept), Is.EqualTo("Laptop"));
        await Laptop.Sync.UndoAsync(before.Id.Value);
        Assert.That(SyncedFolder.GetText((Scene)TestShell.Project.CurrentProject.Value!.Items[0]).Text.Value, Is.EqualTo("Laptop"));
    }

    [AvaloniaTest]
    public async Task A_picture_that_comes_later_shows_in_the_open_project()
    {
        string photo = Studio.Drive.WriteImage("pictures/photo.png", SKColors.Red);
        string there = await Studio.CreateProjectAsync("holiday", SyncedFolder.CreateText("One"), SyncedFolder.CreateImage(photo));
        // Until the window is there, nothing but the documents comes.
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string picture = Path.Combine(_folder, "holiday", "resources", "photo.png");
        int asked = 0;
        Studio.Hold = method => method == RemoteComputerProjectMethods.Get && Interlocked.Increment(ref asked) > 1 ? held.Task : Task.CompletedTask;
        string here = await Laptop.Sync.CopyHereAsync(Studio.Key, ProjectReader.ReadId(there)!.Value.ToString(), CancellationToken.None);
        await TestShell.Project.OpenProject(here);
        TestShell.Editor.ActivateTabItem((Scene)TestShell.Project.CurrentProject.Value!.Items[0]);
        ImageSource image = ShownEditor.Scene.Children.SelectMany(element => element.Objects).OfType<SourceImage>().Single().Source.Value!;
        // As the preview has it for as long as the project is open.
        using ImageSource.Resource shown = image.ToResource(new CompositionContext(MediaTime.Zero));
        Assert.That(here, Is.EqualTo(Path.Combine(_folder, "holiday", "holiday.bep")));
        Assert.That(TestShell.Configuration.ViewConfig.RecentProjects, Does.Contain(here));
        Assert.That(picture, Does.Not.Exist);
        Assert.That(shown.IsOffline, Is.True);
        await UntilAsync(() => Laptop.GetStatus(here) is { State: SyncedState.Receiving, Done: 0, Total: > 0 }, "The user does not hear that something is to come.");

        held.SetResult();

        await UntilAsync(() => Measure(shown, image) == new PixelSize(4, 4), "The picture does not show.");
        Assert.That(ShownEditor.HistoryManager.CanUndo, Is.False);
        await UntilAsync(() => Laptop.GetStatus(here) is { State: SyncedState.Same }, "The two are not the same.");
        Assert.That(TestShell.Project.CurrentProject.Value!.Items[0], Is.SameAs(ShownEditor.Scene));
    }

    [AvaloniaTest]
    public async Task A_renamed_project_goes_on()
    {
        (string here, string there) = await ShareAsync();
        TestShell.MainViewModel.ProjectDiskRename.PromptNewNameAsync = _ => Task.FromResult<string?>("holiday");
        string? moved;
        try
        {
            moved = await TestShell.MainViewModel.ProjectDiskRename.RenameAsync(here);
        }
        finally
        {
            TestShell.MainViewModel.ProjectDiskRename.PromptNewNameAsync = null;
        }

        Assert.That(moved, Is.Not.Null.And.Not.EqualTo(here));
        TestShell.Editor.ActivateTabItem((Scene)TestShell.Project.CurrentProject.Value!.Items[0]);
        await SetTextAsync(ShownEditor, "Two");
        await TestShell.Project.CloseProjectAsync();
        await UntilAsync(() => SyncedFolder.ReadText(there) == "Two", "The change did not arrive.");
        Assert.That(Laptop.Sync.Find(moved!), Is.Not.Null);
    }

    // This computer hears of it only when the window asks for something newer.
    [AvaloniaTest]
    public async Task A_project_that_was_called_back_can_still_be_opened()
    {
        string there = await Studio.CreateProjectAsync(
            "holiday", SyncedFolder.CreateText("One"), SyncedFolder.CreateImage(Studio.Drive.WriteImage("pictures/photo.png", SKColors.Red)));
        TaskCompletionSource held = new(TaskCreationOptions.RunContinuationsAsynchronously), opens = new(TaskCreationOptions.RunContinuationsAsynchronously);
        opens.SetResult();
        int asked = 0;
        Studio.Hold = method => method == RemoteComputerProjectMethods.Exchange ? opens.Task
            : method == RemoteComputerProjectMethods.Get && Interlocked.Increment(ref asked) > 1 ? held.Task : Task.CompletedTask;
        await Studio.Sync.SendAsync(there, Laptop.Key, CancellationToken.None);
        await UntilAsync(() => Studio.GetStatus(there) is { State: SyncedState.Sending, Version.Length: > 0 }, "The project did not arrive.");
        string here = Laptop.Sync.Projects.Single().File!;
        // Otherwise the copy could be gone before anybody opens it.
        opens = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Laptop.Hold = method => method == RemoteComputerProjectMethods.Leave ? throw new RemoteRpcException(RemoteErrorCodes.InternalError, "Not now.") : Task.CompletedTask;
        await Studio.Sync.LeaveAsync(Studio.Sync.Projects.Single().Id, Laptop.Key);

        Task opening = TestShell.Project.OpenProject(here);
        opens.SetResult();
        await opening.WaitAsync(TestLimits.Hang);

        Assert.That(FileOf(TestShell.Project.CurrentProject.Value!), Is.EqualTo(here));
        await UntilAsync(() => Laptop.Sync.Projects.Single().Partners.Count == 0, "The laptop did not hear that it is over.");
        Assert.That(here, Does.Exist);
        held.SetResult();
    }

    [AvaloniaTest]
    public async Task A_model_that_was_there_before_its_other_files_is_read_again()
    {
        string file = Laptop.Drive.Write("models/triangle.gltf", """
            {
              "asset": { "version": "2.0" }, "scene": 0, "scenes": [{ "nodes": [0] }], "nodes": [{ "mesh": 0 }],
              "meshes": [{ "primitives": [{ "attributes": { "POSITION": 1 }, "indices": 0 }] }],
              "buffers": [{ "uri": "triangle.bin", "byteLength": 44 }],
              "bufferViews": [{ "buffer": 0, "byteOffset": 0, "byteLength": 6 }, { "buffer": 0, "byteOffset": 8, "byteLength": 36 }],
              "accessors": [
                { "bufferView": 0, "componentType": 5123, "count": 3, "type": "SCALAR", "max": [2], "min": [0] },
                { "bufferView": 1, "componentType": 5126, "count": 3, "type": "VEC3", "max": [1, 1, 0], "min": [0, 0, 0] }
              ]
            }
            """);
        string part = Path.ChangeExtension(file, ".bin");
        File.WriteAllBytes(part, [0, 0, 1, 0, 2, 0, 0, 0, .. new float[] { 0, 0, 0, 1, 0, 0, 0, 1, 0 }.SelectMany(BitConverter.GetBytes)]);
        var model = new ModelSource();
        model.ReadFrom(new Uri(file));
        var objects = new Scene3D();
        objects.Objects.Add(new Model3D { Source = { Value = model } });
        string project = Laptop.Drive.CreateProject("model", objects);
        byte[] content = File.ReadAllBytes(part);
        File.Delete(part);
        await TestShell.Project.OpenProject(project);
        ModelSource Shown() => ((Scene)TestShell.Project.CurrentProject.Value!.Items[0]).Children.SelectMany(element => element.Objects).OfType<Scene3D>()
            .SelectMany(scene => scene.Objects).OfType<Model3D>().Single().Source.Value!;
        Assert.That(Shown().MeshCount, Is.Zero);
        File.WriteAllBytes(part, content);

        TestShell.Project.ReadAgain(TestShell.Sessions.Find(project)!, [part]);

        Assert.That(Shown().MeshCount, Is.EqualTo(1));
    }

    // Of a project that is in the history, no version is kept as another project.
    [AvaloniaTest]
    public async Task Only_a_project_that_is_committed_as_it_is_is_in_the_history()
    {
        await using RealGitScope git = await RealGitScope.StartAsync();
        string project = Laptop.Drive.CreateProject("trip", SyncedFolder.CreateText("One")), folder = Path.GetDirectoryName(project)!;
        async Task CommitAsync(string repository)
        {
            await GitTestSupport.RunGitAsync(git.GitPath, repository, "init");
            await GitTestSupport.RunGitAsync(git.GitPath, repository, "add", "-A");
            await GitTestSupport.RunGitAsync(
                git.GitPath, repository, "-c", "user.name=Test", "-c", "user.email=test@example.invalid", "commit", "-m", "A version");
        }

        Assert.That(await Laptop.Services!.IsInHistoryAsync(project, CancellationToken.None), Is.False);
        // This one says that nothing has changed.
        Laptop.Drive.Write(".gitignore", "projects/");
        await CommitAsync(Laptop.Drive.Path);
        Assert.That(await Laptop.Services!.IsInHistoryAsync(project, CancellationToken.None), Is.False);
        await CommitAsync(folder);
        Assert.That(await Laptop.Services!.IsInHistoryAsync(project, CancellationToken.None), Is.True);
        SyncedFolder.SetText(project, "Two");
        Assert.That(await Laptop.Services!.IsInHistoryAsync(project, CancellationToken.None), Is.False);
    }

    // The next start could be on the other computer.
    [AvaloniaTest]
    public async Task Beutl_waits_with_its_end_until_the_other_computer_has_the_change()
    {
        (string here, string there) = await ShareAsync();
        await SetTextAsync(ShownEditor, "Two");
        Studio.Drive.Services.Loaded.Add(there);
        await TestShell.Project.CloseProjectAsync();

        await Laptop.Sync.FinishAsync(TestLimits.Hang);
        await Laptop.StopAsync();

        Studio.Close(there);
        await UntilAsync(() => SyncedFolder.ReadText(there) == "Two", "The change did not arrive.");
        Assert.That(here, Does.Exist);
    }
}

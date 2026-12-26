using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.Services;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.Views;

namespace Beutl.HeadlessUITests;

// The windows of scenes come back when their project opens again (#5306, step 3), with the main windows made as App makes
// them. The headless platform has one 1920x1280 screen at the origin.
[TestFixture, NonParallelizable]
public sealed class SceneWindowsRestoreTests
{
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(30);

    [AvaloniaTest]
    public async Task Opening_the_project_again_brings_back_its_scene_windows_where_they_were()
    {
        await using Setup setup = await Setup.StartAsync(4);
        setup.Editors.ActivateTabItem(setup.Scene("first"));
        Place(setup.Detach("second"), 300, 200, 900, 600);
        Place(setup.Detach("third"), 700, 400, 800, 500);
        setup.Editors.ActivateTabItem(setup.Scene("fourth"));
        HeadlessTestHelpers.Settle();

        await setup.CloseProjectAsync();
        Assert.That(setup.Editors.DetachedScenes, Is.Empty, "They close with their project.");

        await setup.OpenProjectAsync();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(setup.DetachedNames(), Is.EqualTo(new[] { "second", "third" }));
            Assert.That(BoundsOf(setup.WindowOf("second")), Is.EqualTo((300, 200, 900d, 600d)));
            Assert.That(BoundsOf(setup.WindowOf("third")), Is.EqualTo((700, 400, 800d, 500d)));
            Assert.That(setup.WindowOf("second").View.EditorArea.DataContext, Is.SameAs(setup.EditorOf("second")));
            Assert.That(setup.WindowOf("second").MainWindow, Is.SameAs(setup.MainWindow));
            Assert.That(setup.SelectedName(), Is.EqualTo("fourth"), "The main window shows the scene it showed.");
            Assert.That(setup.MainView.EditorHost.DataContext, Is.SameAs(setup.EditorOf("fourth")));
        }
    }

    [AvaloniaTest]
    public async Task Closing_the_main_window_or_exiting_keeps_the_scene_windows_for_next_time([Values] bool exit)
    {
        string projectFile;
        await using (Setup setup = await Setup.StartAsync(3, windows: 2))
        {
            projectFile = setup.ProjectFile;
            MainViewModel main = setup.Main;
            setup.Editors.ActivateTabItem(setup.Scene("first"));
            SceneWindow window = setup.Detach("third");
            Place(window, 400, 250, 1000, 700);

            if (exit)
            {
                setup.Windows.Runtime.RequestExit(setup.Windows.Lifetime);
                await setup.Windows.WaitForAsync("exit");
            }
            else
            {
                await setup.Windows.CloseAsync(main);
                setup.Windows.Forget(main);
            }

            Assert.That(window.PlatformImpl, Is.Null, "It went with its main window.");
        }

        // The next time Beutl runs, in a window of its own.
        await using ShownMainWindows next = await ShownMainWindows.StartAsync(1, withViews: true, withKeys: true);
        await TwoMainWindows.OpenProjectAsync(next[0], projectFile);
        SceneInItsOwnWindow restored = next[0].EditorService.DetachedScenes.Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Path.GetFileNameWithoutExtension(restored.SceneFile), Is.EqualTo("third"));
            Assert.That(BoundsOf((SceneWindow)restored.Window!), Is.EqualTo((400, 250, 1000d, 700d)));
            Assert.That(((SceneWindow)restored.Window!).MainWindow, Is.SameAs(next.WindowOf(next[0])));
        }
    }

    [AvaloniaTest]
    public async Task Open_in_New_Window_brings_the_scene_window_to_the_new_main_window()
    {
        await using Setup setup = await Setup.StartAsync(2);
        setup.Editors.ActivateTabItem(setup.Scene("first"));
        SceneWindow old = setup.Detach("second");
        Place(old, 500, 300, 900, 600);

        MainViewModel? opened = await setup.Main.ProjectList.OpenInNewWindowAsync(
            await EntryAsync(setup.Main, setup.ProjectFile)
        );

        Assert.That(opened, Is.Not.Null);
        setup.Windows.Adopt(opened!);
        HeadlessTestHelpers.Settle();
        SceneInItsOwnWindow restored = opened!.EditorService.DetachedScenes.Single();
        var window = (SceneWindow)restored.Window!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(old.PlatformImpl, Is.Null, "The old one closed with the project.");
            Assert.That(setup.Editors.DetachedScenes, Is.Empty);
            Assert.That(Path.GetFileNameWithoutExtension(restored.SceneFile), Is.EqualTo("second"));
            Assert.That(window.MainWindow, Is.SameAs(setup.Windows.WindowOf(opened)));
            Assert.That(window.IsVisible, Is.True);
            Assert.That(BoundsOf(window), Is.EqualTo((500, 300, 900d, 600d)));
        }
    }

    [AvaloniaTest]
    public async Task A_saved_scene_that_is_gone_or_not_in_the_project_is_left_out()
    {
        await using Setup setup = await Setup.StartAsync(3);
        await setup.CloseProjectAsync();
        string folder = Path.GetDirectoryName(setup.ProjectFile)!;
        // A scene beside the project that the project does not list.
        var outside = new Scene(64, 64, "outside")
        {
            Uri = UriHelper.CreateFromPath(Path.Combine(folder, "outside", "outside.scene")),
        };
        CoreSerializer.StoreToUri(outside, outside.Uri);
        WriteState(
            setup.ProjectFile,
            "first",
            Entry("gone/gone.scene"),
            Entry("outside/outside.scene"),
            Entry("second/second.scene", 200, 150, 900, 600)
        );
        string?[] notices = setup.Windows.NotificationsIn(setup.Main);

        await setup.OpenProjectAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(setup.DetachedNames(), Is.EqualTo(new[] { "second" }));
            Assert.That(BoundsOf(setup.WindowOf("second")), Is.EqualTo((200, 150, 900d, 600d)));
            Assert.That(setup.SelectedName(), Is.EqualTo("first"));
            Assert.That(setup.Windows.NotificationsIn(setup.Main), Is.EqualTo(notices), "Nothing is reported.");
        }
    }

    // The main window keeps a scene of its own: the scene it opens on, which never leaves it, and without one the first scene.
    [AvaloniaTest]
    public async Task When_every_scene_was_saved_the_main_window_keeps_one([Values] bool withSelected)
    {
        await using Setup setup = await Setup.StartAsync(3);
        await setup.CloseProjectAsync();
        WriteState(
            setup.ProjectFile,
            withSelected ? "second" : null,
            Entry("first/first.scene", 100, 100, 800, 500),
            Entry("second/second.scene", 200, 200, 800, 500),
            Entry("third/third.scene", 300, 300, 800, 500)
        );

        await setup.OpenProjectAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(setup.SelectedName(), Is.EqualTo(withSelected ? "second" : "first"));
            Assert.That(
                setup.DetachedNames(),
                Is.EqualTo(withSelected ? new[] { "first", "third" } : new[] { "second", "third" })
            );
            Assert.That(setup.MainView.EditorHost.DataContext, Is.SameAs(setup.EditorOf(setup.SelectedName()!)));
        }
    }

    // A state written by a Beutl before #5306, or by a project that never had a scene window, opens as before, and closing the
    // project again adds nothing for the windows.
    [AvaloniaTest]
    public async Task A_state_without_scene_windows_opens_as_before_and_stays_without()
    {
        await using Setup setup = await Setup.StartAsync(2);
        await setup.CloseProjectAsync();
        WriteState(setup.ProjectFile, "second");

        await setup.OpenProjectAsync();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(setup.Editors.DetachedScenes, Is.Empty);
            Assert.That(setup.SelectedName(), Is.EqualTo("second"));
        }

        await setup.CloseProjectAsync();
        JsonObject state = ReadState(setup.ProjectFile);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(state.ContainsKey("scene-windows"), Is.False);
            Assert.That(state["selected-scene"]?.GetValue<string>(), Is.EqualTo("second/second.scene"));
        }
    }

    [AvaloniaTest]
    public async Task A_place_that_no_screen_shows_is_brought_onto_one()
    {
        await using Setup setup = await Setup.StartAsync(2);
        await setup.CloseProjectAsync();
        // Saved on a display that has since been unplugged.
        WriteState(setup.ProjectFile, "first", Entry("second/second.scene", 5000, -3000, 800, 600));

        await setup.OpenProjectAsync();

        Assert.That(BoundsOf(setup.WindowOf("second")), Is.EqualTo((560, 340, 800d, 600d)));
    }

    [AvaloniaTest]
    public async Task A_maximized_or_full_screen_window_comes_back_so(
        [Values(WindowState.Maximized, WindowState.FullScreen)] WindowState state
    )
    {
        await using Setup setup = await Setup.StartAsync(2);
        setup.Editors.ActivateTabItem(setup.Scene("first"));
        SceneWindow window = setup.Detach("second");
        window.WindowState = state;
        HeadlessTestHelpers.Settle();

        await setup.CloseProjectAsync();
        await setup.OpenProjectAsync();

        window = setup.WindowOf("second");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(window.WindowState, Is.EqualTo(state));
            // What it goes back to lies on the screen.
            Assert.That(
                new PixelRect(0, 0, 1920, 1280).Contains(
                    new PixelRect(window.Position, PixelSize.FromSize(window.ClientSize, 1))
                ),
                Is.True
            );
        }
    }

    [AvaloniaTest]
    public async Task A_scene_window_the_user_closed_does_not_come_back()
    {
        await using Setup setup = await Setup.StartAsync(3);
        setup.Editors.ActivateTabItem(setup.Scene("first"));
        setup.Detach("second");
        setup.Detach("third");
        await setup.CloseProjectAsync();
        await setup.OpenProjectAsync();
        Assert.That(
            setup.DetachedNames(),
            Is.EqualTo(new[] { "second", "third" }),
            "precondition: both came back once"
        );

        setup.WindowOf("third").Close();
        HeadlessTestHelpers.Settle();
        await setup.CloseProjectAsync();
        await setup.OpenProjectAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(setup.DetachedNames(), Is.EqualTo(new[] { "second" }));
            Assert.That(
                setup.Editors.TabItems.Select(tab => tab.Context.Value.Object),
                Does.Contain(setup.Scene("third"))
            );
        }
    }

    // Renaming a project that the main window does not show closes and renames it with its view state, and its scene windows
    // come back with it under its new name.
    [AvaloniaTest]
    public async Task Renaming_a_project_in_the_background_keeps_its_scene_windows_for_when_it_opens()
    {
        await using Setup setup = await Setup.StartAsync(2);
        setup.Editors.ActivateTabItem(setup.Scene("first"));
        Place(setup.Detach("second"), 350, 220, 900, 600);
        await TwoMainWindows.OpenProjectAsync(setup.Main, TwoMainWindows.WriteProject("other"));

        setup.Main.ProjectDiskRename.PromptNewNameAsync = _ => Task.FromResult<string?>("renamed");
        string? renamed = await setup.Main.ProjectDiskRename.RenameAsync(setup.ProjectFile).WaitAsync(s_timeout);
        HeadlessTestHelpers.Settle();
        Assert.That(renamed, Is.Not.Null);

        await TwoMainWindows.OpenProjectAsync(setup.Main, renamed!);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(setup.DetachedNames(), Is.EqualTo(new[] { "second" }));
            Assert.That(setup.WindowOf("second").IsVisible, Is.True);
            Assert.That(BoundsOf(setup.WindowOf("second")), Is.EqualTo((350, 220, 900d, 600d)));
            Assert.That(setup.SelectedName(), Is.EqualTo("first"));
        }
    }

    [AvaloniaTest]
    public async Task Opening_them_again_leaves_the_keyboard_to_the_main_window()
    {
        await using Setup setup = await Setup.StartAsync(3);
        setup.Editors.ActivateTabItem(setup.Scene("first"));
        setup.Detach("second");
        setup.Detach("third");
        await setup.CloseProjectAsync();
        setup.Windows.GoTo(setup.Main);
        setup.MainView.Focus();
        // The headless platform does not activate these windows when they are shown, whatever they ask for, so what they ask for
        // is read as they open.
        var shownActivated = new List<bool>();
        setup.Windows.SceneWindowCreated = window =>
            window.Opened += (_, _) => shownActivated.Add(window.ShowActivated);

        await setup.OpenProjectAsync();
        // The platform activates a window that is shown activated a moment later.
        await Task.Delay(300);
        HeadlessTestHelpers.Settle();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(shownActivated, Is.EqualTo(new[] { false, false }), "They are shown without being activated.");
            Assert.That(setup.WindowOf("second").IsActive, Is.False);
            Assert.That(setup.WindowOf("third").IsActive, Is.False);
            Assert.That(setup.MainWindow.IsActive, Is.True);
            IInputElement? focused = setup.MainWindow.FocusManager?.GetFocusedElement();
            Assert.That(
                TopLevel.GetTopLevel(focused as Visual),
                Is.SameAs(setup.MainWindow),
                "The focus stays in the main window."
            );
            Assert.That(setup.Windows.Runtime.LastUsedWindow, Is.SameAs(setup.Main));
        }
    }

    private static void Place(Window window, int x, int y, double width, double height)
    {
        window.Position = new PixelPoint(x, y);
        (window.Width, window.Height) = (width, height);
        HeadlessTestHelpers.Settle();
    }

    private static (int X, int Y, double Width, double Height) BoundsOf(Window window) =>
        (window.Position.X, window.Position.Y, window.ClientSize.Width, window.ClientSize.Height);

    private static async Task<RecentProjectItem> EntryAsync(MainViewModel window, string file)
    {
        await HeadlessTestHelpers.WaitUntilAsync(
            () => window.ProjectList.Items.Any(item => IsAt(item, file)),
            s_timeout,
            "The project list does not list it."
        );
        return window.ProjectList.Items.First(item => IsAt(item, file));
    }

    private static bool IsAt(RecentProjectItem item, string file) =>
        string.Equals(Path.GetFullPath(item.FullName), Path.GetFullPath(file), StringComparison.OrdinalIgnoreCase);

    private static JsonObject Entry(string scene) => new() { ["scene"] = scene };

    private static JsonObject Entry(string scene, int x, int y, int width, int height) =>
        new()
        {
            ["scene"] = scene,
            ["x"] = x,
            ["y"] = y,
            ["width"] = width,
            ["height"] = height,
            ["state"] = "normal",
        };

    // The view state as Beutl writes it, with selected the scene the main window showed.
    private static void WriteState(string projectFile, string? selected, params JsonObject[] windows)
    {
        var state = new JsonObject();
        if (selected is not null)
            state["selected-scene"] = $"{selected}/{selected}.scene";
        if (windows.Length > 0)
            state["scene-windows"] = new JsonArray([.. windows]);

        string file = ProjectViewState.GetPath(projectFile);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, state.ToJsonString());
    }

    private static JsonObject ReadState(string projectFile) =>
        (JsonObject)JsonNode.Parse(File.ReadAllText(ProjectViewState.GetPath(projectFile)))!;

    // A main window as App makes it, with a project of several scenes open in it.
    private sealed class Setup : IAsyncDisposable
    {
        private Setup(ShownMainWindows windows, string projectFile)
        {
            Windows = windows;
            ProjectFile = projectFile;
        }

        public ShownMainWindows Windows { get; }

        public MainViewModel Main => Windows[0];

        public Window MainWindow => Windows.WindowOf(Main);

        public MainView MainView => MainWindows.FindMainView(MainWindow)!;

        public EditorService Editors => Main.EditorService;

        public string ProjectFile { get; }

        public Project Project => Main.ProjectService.CurrentProject.Value!;

        public static async Task<Setup> StartAsync(int scenes, int windows = 1)
        {
            ShownMainWindows shown = await ShownMainWindows.StartAsync(windows, withViews: true, withKeys: true);
            string file = WriteProject(scenes);
            await TwoMainWindows.OpenProjectAsync(shown[0], file);
            return new Setup(shown, file);
        }

        // Scenes named first, second, third and so on, each in a folder of its own beside the project.
        private static string WriteProject(int count)
        {
            string folder = Path.Combine(
                TestShell.NewWorkspace($"scene-windows-restore-{Guid.NewGuid():N}"),
                "scene-windows"
            );
            string[] names = ["first", "second", "third", "fourth"];
            var project = new Project { Uri = UriHelper.CreateFromPath(Path.Combine(folder, "scene-windows.bep")) };
            foreach (string name in names[..count])
            {
                var scene = new Scene(64, 64, name)
                {
                    Uri = UriHelper.CreateFromPath(Path.Combine(folder, name, $"{name}.scene")),
                    Duration = { Value = MediaTime.FromSeconds(30) },
                };
                CoreSerializer.StoreToUri(scene, scene.Uri);
                project.Items.Add(scene);
            }

            CoreSerializer.StoreToUri(project, project.Uri);
            return project.Uri.LocalPath;
        }

        public async Task CloseProjectAsync()
        {
            await Main.ProjectService.CloseProjectAsync().WaitAsync(s_timeout);
            HeadlessTestHelpers.Settle();
        }

        public Task OpenProjectAsync() => TwoMainWindows.OpenProjectAsync(Main, ProjectFile);

        public Scene Scene(string name) => Project.Items.OfType<Scene>().Single(scene => NameOf(scene) == name);

        public EditViewModel EditorOf(string name) =>
            (EditViewModel)Editors.TabItems.Single(tab => tab.Context.Value?.Object == Scene(name)).Context.Value;

        public SceneWindow Detach(string name)
        {
            SceneInItsOwnWindow? detached = Editors.Detach(
                Editors.TabItems.Single(tab => tab.Context.Value?.Object == Scene(name))
            );
            Assert.That(detached, Is.Not.Null);
            HeadlessTestHelpers.Settle();
            return (SceneWindow)detached!.Window!;
        }

        public SceneWindow WindowOf(string name) =>
            (SceneWindow)
                Editors
                    .DetachedScenes.Single(detached => detached.Tab.Value?.Context.Value?.Object == Scene(name))
                    .Window!;

        // The names of the scenes in windows of their own, in the order they opened.
        public string[] DetachedNames() =>
            [.. Editors.DetachedScenes.Select(static scene => Path.GetFileNameWithoutExtension(scene.SceneFile))];

        public string? SelectedName() =>
            Editors.SelectedTabItem.Value?.Context.Value?.Object is Scene scene ? NameOf(scene) : null;

        private static string NameOf(Scene scene) => Path.GetFileNameWithoutExtension(scene.Uri!.LocalPath);

        public ValueTask DisposeAsync() => Windows.DisposeAsync();
    }
}

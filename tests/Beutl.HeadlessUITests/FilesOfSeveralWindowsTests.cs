using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Beutl.Language;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.Services;
using Beutl.Testing.Headless;
using Beutl.ViewModels;

namespace Beutl.HeadlessUITests;

// A window that is asked for a scene file that another one has opens nothing, and the other one shows it. Two models of one
// file would be edited side by side, and the last save would win (#5305).
[TestFixture, NonParallelizable]
public sealed class FilesOfSeveralWindowsTests
{
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(30);

    public enum Place
    {
        Shown,
        BehindAnotherScene,
        InABackgroundProject,
        InAProjectOnItsWay,
        InAProjectThatOpensAgain,
        WithoutAProject,
    }

    [AvaloniaTest]
    public async Task A_scene_that_another_window_has_is_shown_over_there([Values] Place place)
    {
        await using ShownMainWindows windows = await ShownMainWindows.StartAsync(2);
        (MainViewModel holder, MainViewModel asking) = (windows[0], windows[1]);
        await TwoMainWindows.OpenProjectAsync(asking, TwoMainWindows.WriteProject("own"));
        string project = TwoMainWindows.WriteProject("theirs"),
            scene = SceneOf(project);
        await using Arrival arrival = await HaveAsync(holder, project, scene, place);
        State before = State.Of(asking);
        windows.Use(asking);
        windows.WindowOf(holder).WindowState = WindowState.Minimized;

        asking.MenuBar.OpenRecentFile.Execute(scene);

        Assert.That(
            windows.WindowOf(holder).WindowState,
            Is.EqualTo(WindowState.Normal),
            "It comes to the front at once."
        );
        await arrival.CompleteAsync();
        await WaitUntilInFrontAsync(windows, holder, scene);
        Assert.Multiple(() =>
        {
            Assert.That(
                holder.ProjectService.CurrentProject.Value?.Uri?.LocalPath,
                place == Place.WithoutAProject ? Is.Null : Is.EqualTo(project)
            );
            Assert.That(CountModels(windows, scene), Is.EqualTo(1));
            AssertUnchanged(asking, before);
        });
    }

    // The question, the answer and the read of the file are one turn, so the window that is asked first gets it.
    [AvaloniaTest]
    public async Task Of_two_windows_asked_for_a_file_at_once_the_first_one_opens_it(
        [Values] bool oldestFirst,
        [Values] bool haveProjects
    )
    {
        await using ShownMainWindows windows = await ShownMainWindows.StartAsync(2);
        (MainViewModel first, MainViewModel second) = oldestFirst ? (windows[0], windows[1]) : (windows[1], windows[0]);
        if (haveProjects)
        {
            await TwoMainWindows.OpenProjectAsync(first, TwoMainWindows.WriteProject("first"));
            await TwoMainWindows.OpenProjectAsync(second, TwoMainWindows.WriteProject("second"));
        }

        string scene = SceneOf(TwoMainWindows.WriteProject("wanted"));
        State before = State.Of(second);
        windows.Use(second);

        first.MenuBar.OpenRecentFile.Execute(scene);
        second.MenuBar.OpenRecentFile.Execute(scene);

        await WaitUntilInFrontAsync(windows, first, scene);
        Assert.Multiple(() =>
        {
            Assert.That(
                first.ProjectService.CurrentProject.Value?.Items.Count(item => IsAt(item, scene)),
                haveProjects ? Is.EqualTo(1) : Is.Null
            );
            Assert.That(CountModels(windows, scene), Is.EqualTo(1));
            AssertUnchanged(second, before);
        });
    }

    // Another window that has other files changes nothing about those of one's own.
    [AvaloniaTest]
    public async Task A_scene_of_the_own_window_opens_there()
    {
        await using TwoMainWindows windows = await TwoMainWindows.OpenAsync();
        await TwoMainWindows.OpenProjectAsync(windows.First, TwoMainWindows.WriteProject("other"));
        string background = TwoMainWindows.WriteProject("background"),
            shown = TwoMainWindows.WriteProject("shown");
        await TwoMainWindows.OpenProjectAsync(windows.Second, background);
        ProjectSession active = await TwoMainWindows.OpenProjectAsync(windows.Second, shown);
        string free = SceneOf(TwoMainWindows.WriteProject("free"));
        var requests = new List<string>();
        windows.App.LoadedProjects.ItemRequestedElsewhere += (_, _, file) => requests.Add(file);

        Open(SceneOf(shown));
        Assert.That(active.Project.Items, Has.Count.EqualTo(1), "The project has it already.");
        Open(free);
        Assert.That(active.Project.Items, Has.Count.EqualTo(2));
        // One of a project in the background is shown in that project, as in a single window.
        windows.Second.MenuBar.OpenFileCore(SceneOf(background));
        await HeadlessTestHelpers.WaitUntilAsync(
            () =>
                windows.Second.ProjectService.CurrentTransition is null
                && ShownFile(windows.Second) == SceneOf(background),
            message: "The project of the scene was not shown."
        );
        Assert.That(active.Project.Items, Has.Count.EqualTo(2), "Nothing was added to the project shown before.");

        Assert.That(requests, Is.Empty);

        void Open(string scene)
        {
            windows.Second.MenuBar.OpenFileCore(scene);
            HeadlessTestHelpers.Settle();
            Assert.That(ShownFile(windows.Second), Is.EqualTo(scene));
        }
    }

    // As while its own window restores a version. A project waits for that to end, and a file is refused.
    [AvaloniaTest]
    public async Task A_file_that_another_window_is_replacing_is_not_read()
    {
        await using TwoMainWindows windows = await TwoMainWindows.OpenAsync();
        string project = TwoMainWindows.WriteProject("restored");
        await TwoMainWindows.OpenProjectAsync(windows.First, project);
        // In the folder of the project, which does not have it.
        string scene = Path.Combine(Path.GetDirectoryName(project)!, "beside", "beside.scene");
        CoreSerializer.StoreToUri(
            new Scene(64, 64, "beside") { Uri = UriHelper.CreateFromPath(scene) },
            UriHelper.CreateFromPath(scene)
        );
        using var notifications = new NotificationCapture(TestShell.Notifications);

        using (IDisposable? mutation = windows.First.EditorService.ActiveWorkspace.Value.TryBeginWorktreeMutation())
        {
            Assert.That(mutation, Is.Not.Null);
            windows.Second.MenuBar.OpenFileCore(scene);
            HeadlessTestHelpers.Settle();
            Assert.That(windows.Second.EditorService.TabItems, Is.Empty);
            Assert.That(notifications.Single().Message, Is.EqualTo(MessageStrings.ProjectFilesBeingChanged));
        }

        windows.Second.MenuBar.OpenFileCore(scene);
        HeadlessTestHelpers.Settle();
        Assert.That(ShownFile(windows.Second), Is.EqualTo(scene));
        Assert.That(notifications.All, Has.Count.EqualTo(1));
    }

    private static async Task<Arrival> HaveAsync(MainViewModel window, string project, string scene, Place place)
    {
        switch (place)
        {
            case Place.Shown:
                await TwoMainWindows.OpenProjectAsync(window, project);
                return new Arrival();

            case Place.BehindAnotherScene:
                await TwoMainWindows.OpenProjectAsync(window, project);
                string other = SceneOf(TwoMainWindows.WriteProject("another"));
                window.MenuBar.OpenFileCore(other);
                HeadlessTestHelpers.Settle();
                Assert.That(ShownFile(window), Is.EqualTo(other));
                return new Arrival();

            case Place.InABackgroundProject:
                await TwoMainWindows.OpenProjectAsync(window, project);
                await TwoMainWindows.OpenProjectAsync(window, TwoMainWindows.WriteProject("in-front"));
                return new Arrival();

            case Place.InAProjectOnItsWay:
                var opening = new TwoMainWindows.HeldOpening(window.ProjectService, project);
                await opening.Begun.WaitAsync(s_timeout);
                return new Arrival(async () => Assert.That(await opening.ReleaseAsync(), Is.Not.Null));

            case Place.InAProjectThatOpensAgain:
                await TwoMainWindows.OpenProjectAsync(window, project);
                ProjectService.ProjectTransitionScope transition =
                    await window.ProjectService.BeginVersionControlTransitionAsync(window, CancellationToken.None);
                await transition.CloseProjectAsync();
                Assert.That(window.ProjectService.Sessions.Sessions, Is.Empty);
                return new Arrival(async () =>
                {
                    await using (transition)
                        await transition.OpenProjectAsync(project);
                });

            default:
                window.MenuBar.OpenFileCore(scene);
                HeadlessTestHelpers.Settle();
                Assert.That(ShownFile(window), Is.EqualTo(scene));
                return new Arrival();
        }
    }

    // WriteProject puts the scene of a project in a folder of its own.
    private static string SceneOf(string project)
    {
        string name = Path.GetFileNameWithoutExtension(project);
        return Path.Combine(Path.GetDirectoryName(project)!, name, $"{name}.scene");
    }

    private static bool IsAt(CoreObject? item, string file) =>
        item?.Uri is { IsFile: true } uri && uri.LocalPath == file;

    private static string? ShownFile(MainViewModel window) =>
        window.EditorService.SelectedTabItem.Value?.Context.Value?.Object.Uri?.LocalPath;

    private static Task WaitUntilInFrontAsync(ShownMainWindows windows, MainViewModel window, string scene) =>
        HeadlessTestHelpers.WaitUntilAsync(
            () => ReferenceEquals(windows.Runtime.LastUsedWindow, window) && ShownFile(window) == scene,
            s_timeout,
            $"The window does not show {scene} in front."
        );

    // In the projects and in the tabs of all windows, also in those put aside.
    private static int CountModels(ShownMainWindows windows, string scene) =>
        new[] { windows[0], windows[1] }
            .SelectMany(window =>
                window
                    .ProjectService.Sessions.Sessions.SelectMany(session => session.Project.Items)
                    .Concat(
                        window.EditorService.AllTabItems.Select(tab => tab.Context.Value?.Object).OfType<CoreObject>()
                    )
            )
            .Distinct(ReferenceEqualityComparer.Instance)
            .Count(item => IsAt((CoreObject?)item, scene));

    private static void AssertUnchanged(MainViewModel window, State before)
    {
        State now = State.Of(window);
        Assert.That(now.Sessions, Is.EqualTo(before.Sessions));
        Assert.That(now.Items, Is.EqualTo(before.Items));
        Assert.That(now.Tabs, Is.EqualTo(before.Tabs));
        Assert.That(now.Shown, Is.SameAs(before.Shown));
        Assert.That(now.File, Is.EqualTo(before.File), "Its project file is as it was.");
    }

    // Lets a project that is on its way arrive, at the latest when the test ends: its window could not close before that.
    private sealed class Arrival(Func<Task>? arrive = null) : IAsyncDisposable
    {
        private Func<Task>? _arrive = arrive;

        public Task CompleteAsync() => Interlocked.Exchange(ref _arrive, null)?.Invoke() ?? Task.CompletedTask;

        public ValueTask DisposeAsync() => new(CompleteAsync());
    }

    private sealed record State(
        ProjectSession[] Sessions,
        ProjectItem[] Items,
        EditorTabItem[] Tabs,
        EditorTabItem? Shown,
        byte[]? File
    )
    {
        public static State Of(MainViewModel window)
        {
            Project? project = window.ProjectService.CurrentProject.Value;
            return new State(
                [.. window.ProjectService.Sessions.Sessions],
                project is null ? [] : [.. project.Items],
                [.. window.EditorService.TabItems],
                window.EditorService.SelectedTabItem.Value,
                project is null ? null : System.IO.File.ReadAllBytes(project.Uri!.LocalPath)
            );
        }
    }
}

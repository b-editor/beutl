using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Headless.NUnit;
using Avalonia.VisualTree;
using Beutl.Editor.Components.OutputTab;
using Beutl.ProjectSystem;
using Beutl.Services;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using FluentAvalonia.UI.Controls;
using Moq;

namespace Beutl.HeadlessUITests;

// An exit, a restart and an update with several windows open (#5303). They ask and save first, and only then close a window.
[TestFixture, NonParallelizable]
public sealed class ExitOfSeveralWindowsTests
{
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(30);

    public enum WayOut
    {
        Exit,
        Restart,
        Update,
        SystemShutdown,
    }

    // It belongs to the window used last, which closes last: asked in its turn, the other one would have gone by then.
    [AvaloniaTest]
    [TestCase(WayOut.Exit, false)]
    [TestCase(WayOut.Restart, true)]
    [TestCase(WayOut.Update, false)]
    [TestCase(WayOut.SystemShutdown, true)]
    public async Task A_project_that_the_user_keeps_open_keeps_every_window_open(WayOut wayOut, bool inBackground)
    {
        await using ShownMainWindows windows = await ShownMainWindows.StartAsync(2);
        (Scene other, Scene own, string file) = await EditInBothAsync(windows, inBackground);
        ProjectSession[] loaded =
        [
            .. windows[0].ProjectService.Sessions.Sessions,
            .. windows[1].ProjectService.Sessions.Sessions,
        ];
        EditorTabItem[] tabs = [.. windows[0].EditorService.AllTabItems, .. windows[1].EditorService.AllTabItems];
        var closing = new List<Project>();
        var asked = new List<(MainViewModel Window, string Project)>();
        foreach (MainViewModel window in new[] { windows[0], windows[1] })
        {
            window.ProjectService.ClosingPreparing += (context, _) =>
            {
                closing.Add(context.Session.Project);
                return Task.CompletedTask;
            };
            window.EditorHost.ConfirmCloseWithoutSavingAsync = (project, _) =>
            {
                asked.Add((window, project));
                return Task.FromResult(false);
            };
        }

        using (ShownMainWindows.FailToSave(own))
            await LeaveAsync(windows, wayOut);

        Assert.Multiple(() =>
        {
            Assert.That(asked, Is.EqualTo(new[] { (windows[1], file) }));
            Assert.That(closing, Is.Empty, "Nothing was closed on the way.");
            AssertOpen(windows, windows[0], windows[1]);
            Assert.That(
                windows[0].ProjectService.Sessions.Sessions.Concat(windows[1].ProjectService.Sessions.Sessions),
                Is.EqualTo(loaded)
            );
            Assert.That(
                windows[0].EditorService.AllTabItems.Concat(windows[1].EditorService.AllTabItems),
                Is.EqualTo(tabs)
            );
            Assert.That(
                ((EditViewModel)tabs.Single(tab => tab.Context.Value.Object == own).Context.Value)
                    .HistoryManager
                    .CanUndo,
                Is.True
            );
            Assert.That(
                TwoMainWindows.ReadDuration(other),
                Is.EqualTo(MediaTime.FromSeconds(41)),
                "The other project is saved."
            );
        });

        await LeaveAsync(windows, wayOut);
        await windows.WaitForAsync("exit");

        Assert.That(asked, Has.Count.EqualTo(1));
        Assert.That(TwoMainWindows.ReadDuration(own), Is.EqualTo(MediaTime.FromSeconds(42)));
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task A_project_that_the_user_lets_go_is_asked_about_once(bool inBackground)
    {
        await using ShownMainWindows windows = await ShownMainWindows.StartAsync(2);
        (Scene other, Scene own, string file) = await EditInBothAsync(windows, inBackground);
        List<string> asked = AnswerAboutProjects(windows, static _ => true);

        using (ShownMainWindows.FailToSave(own))
        {
            await LeaveAsync(windows, WayOut.Exit);
            await windows.WaitForAsync("exit");
        }

        Assert.Multiple(() =>
        {
            Assert.That(asked, Is.EqualTo(new[] { file }), "The close of the project does not ask again.");
            Assert.That(windows.Log, Is.EqualTo(new[] { "hand-off", "exit" }));
            Assert.That(TwoMainWindows.ReadDuration(other), Is.EqualTo(MediaTime.FromSeconds(41)));
            Assert.That(TwoMainWindows.ReadDuration(own), Is.EqualTo(MediaTime.FromSeconds(30)));
        });
    }

    // The user agrees to lose what is in the first window, and then stays because of the second one. Closing the first window
    // later must not lose it without a word.
    [AvaloniaTest]
    [TestCase(WayOut.Exit)]
    [TestCase(WayOut.Restart)]
    public async Task What_the_user_agreed_to_is_asked_again_after_the_exit_was_given_up(WayOut wayOut)
    {
        await using ShownMainWindows windows = await ShownMainWindows.StartAsync(2);
        (Scene other, Scene own, string file) = await EditInBothAsync(windows);
        string first = windows[0].ProjectService.CurrentProject.Value!.Uri!.LocalPath;
        List<string> asked = AnswerAboutProjects(windows, project => project == first);
        windows.StartExport(windows[0], "intro");
        int questions = 0;
        windows[0].ExitPrompt.ConfirmAsync = (_, _) =>
        {
            questions++;
            return Task.FromResult(FAContentDialogResult.Primary);
        };

        using (ShownMainWindows.FailToSave(other, own))
        {
            await LeaveAsync(windows, wayOut);
            AssertOpen(windows, windows[0], windows[1]);
            Assert.That(asked, Is.EqualTo(new[] { first, file }));
            Assert.That(questions, Is.EqualTo(1));

            windows.StartExport(windows[0], "outro");
            await windows.CloseAsync(windows[0]);
        }

        Assert.That(asked, Is.EqualTo(new[] { first, file, first }));
        Assert.That(questions, Is.EqualTo(2));
    }

    [AvaloniaTest]
    public async Task The_question_about_a_project_shows_in_the_window_that_has_it()
    {
        await using ShownMainWindows windows = await ShownMainWindows.StartAsync(2);
        (Scene other, _, _) = await EditInBothAsync(windows);
        Window first = windows.WindowOf(windows[0]),
            second = windows.WindowOf(windows[1]);
        first.WindowState = WindowState.Minimized;
        bool isAskedInBoth;
        WindowState state;
        MainViewModel? used;
        using (ShownMainWindows.FailToSave(other))
        {
            windows[1].RequestExit(windows.Lifetime);
            await HeadlessTestHelpers.WaitUntilAsync(
                () =>
                {
                    HeadlessTestHelpers.Render();
                    return FindAcceptButton(first) is not null;
                },
                s_timeout,
                "Nothing was asked."
            );
            (isAskedInBoth, state, used) = (
                FindAcceptButton(second) is not null,
                first.WindowState,
                windows.Runtime.LastUsedWindow
            );

            // The windows could not close before it is answered.
            HeadlessTestHelpers.Click(FindAcceptButton(first)!);
            await windows.WaitForAsync("exit");
        }

        Assert.Multiple(() =>
        {
            Assert.That(isAskedInBoth, Is.False);
            Assert.That(state, Is.EqualTo(WindowState.Normal));
            Assert.That(used, Is.SameAs(windows[0]), "That is where the user was brought.");
        });

        static Button? FindAcceptButton(Window window) =>
            window
                .GetVisualDescendants()
                .OfType<Button>()
                .FirstOrDefault(static button => button.Name == "AcceptButton");
    }

    // The close of a project with version control saves the project file as well, for the snapshot it records.
    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task A_project_that_cannot_be_saved_for_its_snapshot_is_asked_about_once_and_first(bool agree)
    {
        await using RealGitScope git = await RealGitScope.StartAsync();
        string file = (await git.CreateProjectAsync("exit-of-several-windows", "tracked")).Uri!.LocalPath;
        await TestShell.Project.CloseProjectAsync();
        await using ShownMainWindows windows = await ShownMainWindows.StartAsync(2);
        TestShell.Configuration.VersionControlConfig.AutoCommitOnClose.Value = true;
        await TwoMainWindows.OpenProjectAsync(windows[0], TwoMainWindows.WriteProject("other"));
        ProjectSession tracked = await TwoMainWindows.OpenProjectAsync(windows[1], file);
        var coordinator = (VersionControlCoordinator)windows[1].EditorService.WorkspaceFor(tracked).VersionControl!;
        await HeadlessTestHelpers.WaitUntilAsync(() => coordinator.IsTracked.Value, s_timeout);
        var asked = new List<string>();
        coordinator.ConfirmCloseWithoutSnapshotAsync = (project, _) =>
        {
            asked.Add(project);
            return Task.FromResult(agree);
        };

        using (ShownMainWindows.FailToSave(tracked.Project))
        {
            await LeaveAsync(windows, WayOut.Exit);
            if (agree)
                await windows.WaitForAsync("exit");
        }

        Assert.That(asked, Is.EqualTo(new[] { file }));
        if (!agree)
            AssertOpen(windows, windows[0], windows[1]);
    }

    [AvaloniaTest]
    [TestCase(WayOut.Exit)]
    [TestCase(WayOut.Restart)]
    [TestCase(WayOut.Update)]
    public async Task The_exports_of_every_window_are_asked_about_once_and_first(WayOut wayOut)
    {
        await using ShownMainWindows windows = await ShownMainWindows.StartAsync(2);
        (Scene other, Scene own, _) = await EditInBothAsync(windows);
        OutputProfileItem[] exports =
        [
            windows.StartExport(windows[0], "intro"),
            windows.StartExport(windows[1], "outro"),
        ];
        var answer = FAContentDialogResult.None;
        var asked = new List<(string? Outputs, bool AnythingSaved)>();
        foreach (MainViewModel window in new[] { windows[0], windows[1] })
        {
            window.ExitPrompt.ConfirmAsync = (dialog, _) =>
            {
                string? outputs = dialog.Content is Panel { Children: [_, TextBlock list] } ? list.Text : null;
                asked.Add((outputs, IsSaved(other) || IsSaved(own)));
                return Task.FromResult(answer);
            };
        }

        await LeaveAsync(windows, wayOut);

        Assert.Multiple(() =>
        {
            Assert.That(asked, Is.EqualTo(new[] { ("intro.scene - Default\noutro.scene - Default", false) }));
            Assert.That(exports.Select(export => export.IsRunning.Value), Is.All.True);
            Assert.That(IsSaved(other) || IsSaved(own), Is.False);
            Assert.That(new[] { windows[0].WasExitDeclined, windows[1].WasExitDeclined }, Is.All.True);
            AssertOpen(windows, windows[0], windows[1]);
        });

        answer = FAContentDialogResult.Primary;
        await LeaveAsync(windows, wayOut);
        await windows.WaitForAsync("exit");

        Assert.Multiple(() =>
        {
            Assert.That(asked, Has.Count.EqualTo(2));
            Assert.That(exports.Select(export => export.IsRunning.Value), Is.All.False);
            Assert.That(IsSaved(other) && IsSaved(own), Is.True);
            Assert.That(windows.Log.Last(), Is.EqualTo("exit"));
        });

        static bool IsSaved(Scene scene) => TwoMainWindows.ReadDuration(scene) != MediaTime.FromSeconds(30);
    }

    // The update dialog tells the two apart.
    [AvaloniaTest]
    public async Task An_exit_was_declined_only_if_the_user_kept_the_exports()
    {
        await using ShownMainWindows windows = await ShownMainWindows.StartAsync(2);
        (_, Scene own, _) = await EditInBothAsync(windows);
        OutputProfileItem export = windows.StartExport(windows[0], "intro");
        windows[0].ExitPrompt.ConfirmAsync = static (_, _) => Task.FromResult(FAContentDialogResult.None);
        await LeaveAsync(windows, WayOut.Update);
        Assert.That(windows[1].WasExitDeclined, Is.True);

        export.Cancel();
        await HeadlessTestHelpers.WaitUntilAsync(
            () => windows[0].EditorService.RunningOutputs.Value.IsEmpty,
            s_timeout
        );
        AnswerAboutProjects(windows, static _ => false);
        using (ShownMainWindows.FailToSave(own))
            await LeaveAsync(windows, WayOut.Update);

        AssertOpen(windows, windows[0], windows[1]);
        Assert.That(windows[1].WasExitDeclined, Is.False);
    }

    [AvaloniaTest]
    public async Task The_question_about_exports_shows_in_the_window_used_last()
    {
        await using ShownMainWindows windows = await ShownMainWindows.StartAsync(2);
        OutputProfileItem[] exports =
        [
            windows.StartExport(windows[0], "intro"),
            windows.StartExport(windows[1], "outro"),
        ];
        windows.Use(windows[0]);
        Window used = windows.WindowOf(windows[0]),
            other = windows.WindowOf(windows[1]);
        used.WindowState = WindowState.Minimized;

        windows[1].RequestExit(windows.Lifetime);
        await HeadlessTestHelpers.WaitUntilAsync(
            () =>
            {
                HeadlessTestHelpers.Render();
                return FindDialog(used) is not null;
            },
            s_timeout,
            "Nothing was asked."
        );
        Assert.That(FindDialog(other), Is.Null);
        Assert.That(used.WindowState, Is.EqualTo(WindowState.Normal));

        FindDialog(used)!.Hide(FAContentDialogResult.None);
        await windows[0].WaitForShutdownRequestAsync().WaitAsync(s_timeout);
        Assert.That(exports.Select(export => export.IsRunning.Value), Is.All.True);

        static FAContentDialog? FindDialog(Window window) =>
            window.GetVisualDescendants().OfType<FAContentDialog>().FirstOrDefault();
    }

    [AvaloniaTest]
    public async Task An_export_that_starts_while_the_projects_are_saved_is_stopped_without_a_question()
    {
        await using ShownMainWindows windows = await ShownMainWindows.StartAsync(2);
        await EditInBothAsync(windows);
        windows.StartExport(windows[0], "intro");
        int questions = 0;
        foreach (MainViewModel window in new[] { windows[0], windows[1] })
        {
            window.ExitPrompt.ConfirmAsync = (_, _) =>
            {
                questions++;
                return Task.FromResult(FAContentDialogResult.Primary);
            };
        }

        OutputProfileItem late;
        using (await windows[0].EditorService.BeginProjectFileWriteAsync(CancellationToken.None))
        {
            windows[0].RequestExit(windows.Lifetime);
            await HeadlessTestHelpers.WaitUntilAsync(() => questions > 0, s_timeout);
            HeadlessTestHelpers.Settle();
            late = windows.StartExport(windows[1], "outro");
        }

        await windows.WaitForAsync("exit");

        Assert.That(questions, Is.EqualTo(1));
        Assert.That(late.IsRunning.Value, Is.False);
    }

    [AvaloniaTest]
    [Platform(Exclude = "MacOSX", Reason = "There the request says itself whether it is the system's.")]
    public async Task A_shutdown_of_the_system_asks_only_about_a_project_that_cannot_be_saved()
    {
        await using ShownMainWindows windows = await ShownMainWindows.StartAsync(2);
        (Scene other, Scene own, string file) = await EditInBothAsync(windows);
        OutputProfileItem[] exports =
        [
            windows.StartExport(windows[0], "intro"),
            windows.StartExport(windows[1], "outro"),
        ];
        foreach (MainViewModel window in new[] { windows[0], windows[1] })
            window.ExitPrompt.ConfirmAsync = static (_, _) =>
                throw new InvalidOperationException("The system does not wait.");
        List<string> asked = AnswerAboutProjects(windows, static _ => false);

        using (ShownMainWindows.FailToSave(own))
            await LeaveAsync(windows, WayOut.SystemShutdown);

        Assert.Multiple(() =>
        {
            Assert.That(asked, Is.EqualTo(new[] { file }));
            Assert.That(
                exports.Select(export => export.IsRunning.Value),
                Is.All.True,
                "The user stays, and they go on."
            );
            AssertOpen(windows, windows[0], windows[1]);
        });

        await LeaveAsync(windows, WayOut.SystemShutdown);
        await windows.WaitForAsync("exit");

        Assert.Multiple(() =>
        {
            Assert.That(asked, Has.Count.EqualTo(1));
            Assert.That(exports.Select(export => export.IsRunning.Value), Is.All.False);
            Assert.That(TwoMainWindows.ReadDuration(other), Is.EqualTo(MediaTime.FromSeconds(41)));
            Assert.That(TwoMainWindows.ReadDuration(own), Is.EqualTo(MediaTime.FromSeconds(42)));
        });
    }

    // Exit came without a request that could have been refused, so there is no time to wait for an answer.
    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task A_forced_exit_asks_nothing_and_closes_every_window(bool whileAnExitAsks)
    {
        await using ShownMainWindows windows = await ShownMainWindows.StartAsync(2);
        (Scene other, Scene own, _) = await EditInBothAsync(windows);
        int questions = 0;
        foreach (MainViewModel window in new[] { windows[0], windows[1] })
        {
            windows.StartExport(window, "intro");
            window.ExitPrompt.ConfirmAsync = (_, _) =>
            {
                questions++;
                return new TaskCompletionSource<FAContentDialogResult>().Task;
            };
        }

        var lifetime = new Mock<IControlledApplicationLifetime>();
        windows.Runtime.RegisterExitHandler(lifetime.Object);
        if (whileAnExitAsks)
        {
            windows[0].RequestExit(windows.Lifetime);
            await HeadlessTestHelpers.WaitUntilAsync(() => questions > 0, s_timeout);
        }

        lifetime.Raise(x => x.Exit += null, lifetime.Object, new ControlledApplicationLifetimeExitEventArgs(0));

        Assert.Multiple(() =>
        {
            Assert.That(windows[0].WaitForDisposalAsync().IsCompletedSuccessfully, Is.True);
            Assert.That(windows[1].WaitForDisposalAsync().IsCompletedSuccessfully, Is.True);
            Assert.That(windows.Log, Is.EqualTo(new[] { "hand-off" }));
            Assert.That(questions, Is.EqualTo(whileAnExitAsks ? 1 : 0));
            Assert.That(TwoMainWindows.ReadDuration(other), Is.EqualTo(MediaTime.FromSeconds(41)));
            Assert.That(TwoMainWindows.ReadDuration(own), Is.EqualTo(MediaTime.FromSeconds(42)));
        });
    }

    [AvaloniaTest]
    public async Task A_window_that_refuses_leaves_none_on_the_screen_whose_view_model_has_gone()
    {
        await using ShownMainWindows windows = await ShownMainWindows.StartAsync(3);
        (MainViewModel closed, MainViewModel refusing, MainViewModel last) = (windows[0], windows[1], windows[2]);
        await TwoMainWindows.OpenProjectAsync(refusing, TwoMainWindows.WriteProject("refusing"));
        bool refuses = true;
        refusing.ProjectService.ClosingPreparing += (_, _) =>
            refuses ? throw new ProjectCloseAbortedException("Not now.") : Task.CompletedTask;
        TaskCompletionSource drain = windows.HoldDrain(closed);

        await LeaveAsync(windows, WayOut.Exit);

        Assert.That(windows.Runtime.IsOpen(closed), Is.False);
        Assert.That(windows.WindowOf(closed).IsVisible, Is.True, "It still drains.");
        drain.SetResult();
        await HeadlessTestHelpers.WaitUntilAsync(
            () => !windows.WindowOf(closed).IsVisible,
            s_timeout,
            "It stays on the screen."
        );
        AssertOpen(windows, refusing, last);
        Assert.That(windows.Lifetime.MainWindow, Is.SameAs(windows.WindowOf(last)));

        refuses = false;
        await LeaveAsync(windows, WayOut.Exit);
        await windows.WaitForAsync("exit");

        Assert.That(windows.Log, Is.EqualTo(new[] { "hand-off", "exit" }));
        Assert.That(windows.Made.Select(window => window.IsVisible), Is.All.False);
    }

    [AvaloniaTest]
    [TestCase(WayOut.Exit)]
    [TestCase(WayOut.Restart)]
    [TestCase(WayOut.Update)]
    public async Task The_window_used_last_closes_last_and_leaves_its_bounds(WayOut wayOut)
    {
        await using ShownMainWindows windows = await ShownMainWindows.StartAsync(3);
        var accepted = new List<MainViewModel>();
        windows.Runtime.WindowClosed += (window, _) => accepted.Add(window);
        Window? gone = null;
        for (int i = 0; i < 3; i++)
        {
            Window window = windows.WindowOf(windows[i]);
            window.Position = new PixelPoint(10 + i, 20 + i);
            (window.Width, window.Height) = (800 + i, 600 + i);
            window.Closed += (_, _) => gone = window;
        }

        HeadlessTestHelpers.Render(2);
        windows.Use(windows[2]);
        windows.Use(windows[0]);
        windows.Use(windows[1]);

        await LeaveAsync(windows, wayOut);
        await windows.WaitForAsync("exit");

        Assert.Multiple(() =>
        {
            Assert.That(accepted, Is.EqualTo(new[] { windows[2], windows[0] }), "The last one is not among them.");
            Assert.That(gone, Is.SameAs(windows.WindowOf(windows[1])));
            Assert.That(TwoMainWindows.ViewConfig.WindowPosition.Value, Is.EqualTo((11, 21)));
            Assert.That(TwoMainWindows.ViewConfig.WindowSize.Value, Is.EqualTo((801, 601)));
        });
    }

    // A project with an edit in each of the first two windows, of which the user was in the second one last. Its project is the
    // one on screen there unless it is inBackground.
    private static async Task<(Scene Other, Scene Own, string OwnProject)> EditInBothAsync(
        ShownMainWindows windows,
        bool inBackground = false
    )
    {
        await TwoMainWindows.OpenProjectAsync(windows[0], TwoMainWindows.WriteProject("other"));
        Scene other = TwoMainWindows.Edit(windows[0], 41);
        string file = TwoMainWindows.WriteProject("own");
        await TwoMainWindows.OpenProjectAsync(windows[1], file);
        Scene own = TwoMainWindows.Edit(windows[1], 42);
        if (inBackground)
            await TwoMainWindows.OpenProjectAsync(windows[1], TwoMainWindows.WriteProject("shown"));

        windows.Use(windows[1]);
        return (other, own, file);
    }

    // Answers, in the first two windows, whether a project may close without its changes, and gives the projects asked about.
    private static List<string> AnswerAboutProjects(ShownMainWindows windows, Func<string, bool> mayClose)
    {
        var asked = new List<string>();
        foreach (MainViewModel window in new[] { windows[0], windows[1] })
        {
            window.EditorHost.ConfirmCloseWithoutSavingAsync = (project, _) =>
            {
                asked.Add(project);
                return Task.FromResult(mayClose(project));
            };
        }

        return asked;
    }

    // Asked for in the first window. Completes once the exit is refused, or has closed the view models of the windows.
    private static async Task LeaveAsync(ShownMainWindows windows, WayOut wayOut)
    {
        MainViewModel window = windows[0];
        switch (wayOut)
        {
            case WayOut.Restart:
                await window.RestartAsync().WaitAsync(s_timeout);
                break;
            case WayOut.Update:
                // As the update dialog does it.
                if (await window.TryDisposeForUpdateAsync(static () => true).WaitAsync(s_timeout))
                {
                    await window.WaitForDisposalAsync().WaitAsync(s_timeout);
                    windows.Lifetime.TryShutdown();
                }

                break;
            case WayOut.SystemShutdown:
                // Not through RequestExit, as the platform raises it.
                windows.Lifetime.TryShutdown();
                await window.WaitForShutdownRequestAsync().WaitAsync(s_timeout);
                break;
            default:
                window.RequestExit(windows.Lifetime);
                await window.WaitForShutdownRequestAsync().WaitAsync(s_timeout);
                break;
        }

        HeadlessTestHelpers.Settle();
    }

    // The windows on the screen are those of open, each with a living view model, and Beutl goes on.
    private static void AssertOpen(ShownMainWindows windows, params MainViewModel[] open) =>
        Assert.Multiple(() =>
        {
            Assert.That(windows.Lifetime.Windows, Is.EquivalentTo(open.Select(windows.WindowOf)));
            Assert.That(open.Select(windows.Runtime.IsOpen), Is.All.True);
            Assert.That(open.Select(window => windows.WindowOf(window).DataContext), Is.EqualTo(open));
            Assert.That(windows.Log, Is.Empty);
        });
}

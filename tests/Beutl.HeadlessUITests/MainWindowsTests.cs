using System.Net;
using System.Reactive.Disposables;
using System.Runtime.CompilerServices;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.VisualTree;
using Beutl.AgentToolkit.Live;
using Beutl.Api;
using Beutl.Api.Services;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.OutputTab;
using Beutl.Pages;
using Beutl.ProjectSystem;
using Beutl.Services;
using Beutl.Services.PrimitiveImpls;
using Beutl.Services.SleepPrevention;
using Beutl.Services.Tutorials;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.ViewModels.Dock;
using Beutl.ViewModels.Tools;
using Beutl.Views;
using Beutl.Views.Dialogs;
using Dock.Model.Core;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.HeadlessUITests;

// Several main windows of one process (#5303). Each has projects of its own, works beside the others and can be closed alone,
// and what belongs to no window follows the user from one to another.
[TestFixture, NonParallelizable]
public sealed class MainWindowsTests
{
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(30);

    public enum WayOut
    {
        Exit,
        Restart,
        Update,
    }

    [AvaloniaTest]
    [TestCase(true)]
    [TestCase(false)]
    public async Task A_window_goes_on_working_once_the_other_one_has_closed(bool closesFirst)
    {
        TestGpu.RequireAnyDevice();
        await using ShownMainWindows windows = await ShownMainWindows.StartAsync(2);
        (MainViewModel closed, MainViewModel left) = closesFirst ? (windows[0], windows[1]) : (windows[1], windows[0]);
        ProjectSession own = await TwoMainWindows.OpenProjectAsync(left, TwoMainWindows.WriteProject("left"));
        await TwoMainWindows.OpenProjectAsync(closed, TwoMainWindows.WriteProject("closed"));
        Scene unsaved = TwoMainWindows.Edit(closed, 41);
        windows.Use(closed);
        Assert.That(windows.Lifetime.MainWindow, Is.SameAs(windows.WindowOf(closed)));

        await windows.CloseAsync(closed);

        Assert.Multiple(() =>
        {
            Assert.That(windows.Lifetime.MainWindow, Is.SameAs(windows.WindowOf(left)));
            Assert.That(windows.Lifetime.Windows, Is.EqualTo(new[] { windows.WindowOf(left) }));
            Assert.That(BeutlApplication.Current.ActiveProject.Value, Is.SameAs(own.Project));
            Assert.That(TwoMainWindows.ReadDuration(unsaved), Is.EqualTo(MediaTime.FromSeconds(41)));
            Assert.That(windows.Runtime.ApiApplication.IsDisposed, Is.False);
            Assert.That(windows.Log, Is.Empty, "Beutl goes on.");
        });

        Scene edited = TwoMainWindows.Edit(left, 42);
        await left.MenuBar.SaveAll.ExecuteAsync();
        Assert.That(TwoMainWindows.ReadDuration(edited), Is.EqualTo(MediaTime.FromSeconds(42)));
        await ExportAsync(TwoMainWindows.EditorOf(left));

        await windows.CloseAsync(left);
        await windows.WaitForAsync("exit");
        Assert.That(windows.Log, Is.EqualTo(new[] { "hand-off", "exit" }), "The last one takes Beutl with it.");
    }

    [AvaloniaTest]
    public async Task What_belongs_to_no_window_is_that_of_the_window_used_last()
    {
        await using ShownMainWindows windows = await ShownMainWindows.StartAsync(3, withViews: true);
        (MainViewModel first, MainViewModel second, MainViewModel third) = (windows[0], windows[1], windows[2]);
        var palettes = windows.Runtime.AppServices.GetRequiredService<ColorPaletteService>();
        AssertIn(third, null, "The window opened last shows no project.");

        // A project that opens by itself, as an agent opens one, does not move the user.
        await OpenWithPaletteAsync(first, "one");
        await OpenWithPaletteAsync(second, "two");
        AssertIn(third, null, "Projects opened in the other windows.");

        windows.Use(first);
        AssertIn(first, "one", "The user went to the first window.");
        windows.Use(second);
        AssertIn(second, "two", "The user went to the second window.");

        // A window that belongs to a main window stands for it.
        Window floating = FloatTool(TwoMainWindows.EditorOf(first));
        AssertIn(first, "one", "A tool of the first window opened in one of its own.");
        windows.Use(second);
        ShownMainWindows.Activate(floating);
        AssertIn(first, "one", "The user went to the tool of the first window.");
        var settings = new Window();
        settings.Show(windows.WindowOf(second));
        HeadlessTestHelpers.Settle();
        AssertIn(second, "two", "A dialog of the second window opened.");
        var presentation = new PresentationWindow(TwoMainWindows.EditorOf(first).Player);
        presentation.ShowOnScreen(floating, null, fullscreen: false);
        HeadlessTestHelpers.Settle();
        Assert.That(presentation.Owner, Is.Null);
        AssertIn(first, "one", "The presentation of a scene of the first window opened.");
        ShownMainWindows.Activate(settings);
        ShownMainWindows.Activate(presentation);
        AssertIn(first, "one", "The user went to the presentation.");
        var stranger = new Window();
        stranger.Show();
        HeadlessTestHelpers.Settle();
        stranger.Close();
        AssertIn(first, "one", "A window that belongs to none opened.");

        // The close of the first window is accepted, and the window is still there until it has drained.
        windows.Use(third);
        windows.Use(second);
        windows.Use(first);
        TaskCompletionSource drain = windows.HoldDrain(first);
        windows.WindowOf(first).Close();
        await HeadlessTestHelpers.WaitUntilAsync(() => !windows.Runtime.IsOpen(first), s_timeout);
        Assert.That(windows.WindowOf(first).IsVisible, Is.True);
        AssertIn(second, "two", "The first window is closing.");
        windows.Use(first);
        AssertIn(second, "two", "The user clicked on the window that is closing.");

        drain.SetResult();
        await windows.CloseAsync(first);
        await windows.CloseAsync(second);
        AssertIn(third, null, "The second window has closed too.");

        async Task OpenWithPaletteAsync(MainViewModel window, string name)
        {
            string file = TwoMainWindows.WriteProject(name);
            ProjectColorPaletteFile.Write(
                ProjectColorPaletteFile.GetPath(file),
                [new ColorPalette(name, [new PaletteColor(0xFF3366FF)])]
            );
            await TwoMainWindows.OpenProjectAsync(window, file);
            HeadlessTestHelpers.Render(2);
        }

        void AssertIn(MainViewModel window, string? project, string when) =>
            Assert.Multiple(() =>
            {
                Assert.That(windows.Runtime.LastUsedWindow, Is.SameAs(window), when);
                Assert.That(windows.Lifetime.MainWindow, Is.SameAs(windows.WindowOf(window)), when);
                Assert.That(
                    BeutlApplication.Current.ActiveProject.Value,
                    Is.SameAs(window.ProjectService.CurrentProject.Value),
                    when
                );
                Assert.That(
                    palettes.ProjectPalettes?.Select(palette => palette.Name).ToArray(),
                    project is null ? Is.Null : Is.EqualTo(new[] { project }),
                    when
                );
            });
    }

    // Whoever hears of another active project can bring up the window that shows it, before that window is done.
    [AvaloniaTest]
    public void A_window_used_while_it_switches_projects_stays_with_the_new_one()
    {
        var app = new BeutlApplication();
        var sessions = new ProjectSessionRegistry(app);
        ProjectSession before = sessions.Add(NewProject(), TestShell.FontManager.Fork());
        ProjectSession after = sessions.Add(NewProject(), TestShell.FontManager.Fork());
        sessions.Activate(before);
        app.ActiveProject.ValueChanged += (_, _) => sessions.Ledger.MakeCurrent(sessions);

        sessions.Activate(after);

        Assert.That(app.ActiveProject.Value, Is.SameAs(after.Project));
    }

    // With a single window nobody sees that the ledger was told.
    [AvaloniaTest]
    public async Task The_first_use_of_the_only_window_changes_nothing()
    {
        await using ShownMainWindows windows = await ShownMainWindows.StartAsync(1, usesFirst: false);
        MainViewModel only = windows[0];
        await TwoMainWindows.OpenProjectAsync(only, TwoMainWindows.WriteProject("only"));
        var palettes = windows.Runtime.AppServices.GetRequiredService<ColorPaletteService>();
        int uses = 0;
        windows.WindowOf(only).Activated += (_, _) => uses++;
        int changes = 0;
        void OnChanged(object? sender, EventArgs e) => changes++;
        windows.Runtime.LastUsedWindowChanged += _ => changes++;
        palettes.Changed += OnChanged;
        BeutlApplication.Current.ActiveProject.ValueChanged += OnChanged;
        try
        {
            windows.Use(only);
            Assert.That(uses, Is.EqualTo(1), "It was not used before.");
            windows.Use(only);

            Assert.That(changes, Is.Zero);
            Assert.That(windows.Lifetime.MainWindow, Is.SameAs(windows.WindowOf(only)));
        }
        finally
        {
            palettes.Changed -= OnChanged;
            BeutlApplication.Current.ActiveProject.ValueChanged -= OnChanged;
        }
    }

    // As for a version of Beutl that can no longer be used.
    [AvaloniaTest]
    [TestCase(1)]
    [TestCase(2)]
    public async Task Beutl_can_be_closed_whatever_windows_are_open(int count)
    {
        await using ShownMainWindows windows = await ShownMainWindows.StartAsync(count);

        windows.Windows.CloseAll();
        await windows.WaitForAsync("exit");

        Assert.That(windows.Log, Is.EqualTo(new[] { "hand-off", "exit" }));
        Assert.That(windows.Made.Select(window => window.IsVisible), Is.All.False);
    }

    [AvaloniaTest]
    [TestCase(WayOut.Exit)]
    [TestCase(WayOut.Restart)]
    [TestCase(WayOut.Update)]
    public async Task No_window_opens_while_an_exit_is_under_way(WayOut wayOut)
    {
        await using ShownMainWindows windows = await ShownMainWindows.StartAsync(2);
        windows.StartExport(windows[0], "intro");
        Question question = AskAboutExports(windows);

        Task leaving = wayOut switch
        {
            WayOut.Restart => windows[0].RestartAsync(),
            WayOut.Update => windows[0].TryDisposeForUpdateAsync(static () => true),
            _ => RequestExit(),
        };
        AssertRefusesToOpen(windows);
        await question.Asked.WaitAsync(s_timeout);
        AssertRefusesToOpen(windows);

        // The user stays, and goes on.
        question.Answer(FAContentDialogResult.None);
        await leaving.WaitAsync(s_timeout);
        windows.Open();

        Task RequestExit()
        {
            windows[0].RequestExit(windows.Lifetime);
            return windows[0].WaitForShutdownRequestAsync();
        }
    }

    [AvaloniaTest]
    public async Task No_window_opens_beside_the_only_one_while_it_closes_or_once_it_has_gone()
    {
        await using ShownMainWindows windows = await ShownMainWindows.StartAsync(1);
        MainViewModel only = windows[0];
        windows.StartExport(only, "intro");
        Question question = AskAboutExports(windows);

        windows.WindowOf(only).Close();
        await question.Asked.WaitAsync(s_timeout);
        AssertRefusesToOpen(windows);

        question.Answer(FAContentDialogResult.None);
        await HeadlessTestHelpers.WaitUntilAsync(() => !only.IsClosing, s_timeout);
        MainViewModel other = windows.Open();

        // Beside another one, it is not the last to close.
        question = AskAboutExports(windows);
        windows.WindowOf(only).Close();
        await question.Asked.WaitAsync(s_timeout);
        MainViewModel third = windows.Open();
        question.Answer(FAContentDialogResult.Primary);
        await windows.CloseAsync(only);
        await windows.CloseAsync(other);
        await windows.CloseAsync(third);

        await windows.WaitForAsync("exit");
        AssertRefusesToOpen(windows);
    }

    [AvaloniaTest]
    public async Task Each_window_has_a_live_MCP_endpoint_that_goes_with_it()
    {
        await using ShownMainWindows windows = await ShownMainWindows.StartAsync(2);
        MainViewModel closed = windows[0],
            left = windows[1];
        await HeadlessTestHelpers.WaitUntilAsync(
            () => closed.AgentHostEndpoint.IsRunning && left.AgentHostEndpoint.IsRunning,
            s_timeout,
            "One has no endpoint."
        );

        Uri gone = closed.AgentHostEndpoint.EndpointUri!,
            stays = left.AgentHostEndpoint.EndpointUri!;
        Assert.That(stays, Is.Not.EqualTo(gone));
        Assert.That(
            ReadInstances(),
            Is.SupersetOf(
                new[] { (closed.AgentHostEndpoint.InstanceId, gone), (left.AgentHostEndpoint.InstanceId, stays) }
            )
        );

        await windows.CloseAsync(closed);

        using var client = new HttpClient();
        using HttpResponseMessage answer = await client.GetAsync(stays).WaitAsync(s_timeout);
        Assert.Multiple(() =>
        {
            Assert.That(
                ReadInstances().Select(instance => instance.Id),
                Does.Contain(left.AgentHostEndpoint.InstanceId).And.Not.Contain(closed.AgentHostEndpoint.InstanceId)
            );
            Assert.That(closed.AgentHostEndpoint.IsRunning, Is.False);
            Assert.That(answer.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized), "It runs, and wants the token.");
        });

        static (string Id, Uri Endpoint)[] ReadInstances() =>
            [
                .. new AgentHostInstanceRegistry(
                    AgentHostInstanceRegistry.GetDefaultDirectory(BeutlEnvironment.GetHomeDirectoryPath())
                )
                    .Read()
                    .Select(registration => (registration.InstanceId, registration.EndpointUri)),
            ];
    }

    // The startup tasks run once, with the first window.
    [AvaloniaTest]
    public async Task A_window_opened_later_knows_in_which_mode_the_extensions_were_started()
    {
        await using ShownMainWindows windows = await ShownMainWindows.StartAsync(1);
        Task<bool> restricted = Task.FromResult(true);
        SetRestrictedMode(windows.Runtime, restricted);

        MainViewModel later = windows.Open();

        Assert.That(later.EditorService.ExtensionStartupRestrictedMode, Is.SameAs(restricted));
    }

    [AvaloniaTest]
    public async Task Each_window_keeps_the_system_awake_while_it_exports()
    {
        int requests = 0;
        var done = new List<EditorService>();
        await using ShownMainWindows windows = await ShownMainWindows.StartAsync(2, keepAwake: editors =>
        {
            var blocker = new OutputSleepBlocker(
                editors.RunningOutputs,
                () =>
                {
                    Interlocked.Increment(ref requests);
                    return Task.FromResult(Disposable.Create(() => Interlocked.Decrement(ref requests)));
                },
                releaseDelay: TimeSpan.Zero
            );
            return Disposable.Create(() =>
            {
                done.Add(editors);
                blocker.Dispose();
            });
        });
        OutputProfileItem first = windows.StartExport(windows[0], "intro"),
            second = windows.StartExport(windows[1], "outro");
        await WaitForRequestsAsync(2);

        first.Cancel();
        await WaitForRequestsAsync(1);
        Assert.That(second.IsRunning.Value, Is.True);

        // One that closes while it exports lets go as well, and no longer follows its exports.
        Assert.That(done, Is.Empty);
        AskAboutExports(windows).Answer(FAContentDialogResult.Primary);
        await windows.CloseAsync(windows[1]);
        await WaitForRequestsAsync(0);
        Assert.That(done, Is.EqualTo(new[] { windows[1].EditorService }));

        Task WaitForRequestsAsync(int count) =>
            HeadlessTestHelpers.WaitUntilAsync(
                () => Volatile.Read(ref requests) == count,
                s_timeout,
                $"There are {requests} requests and not {count}."
            );
    }

    [AvaloniaTest]
    public async Task A_package_link_opens_in_the_window_used_last()
    {
        await using ShownMainWindows windows = await ShownMainWindows.StartAsync(2);
        using var handler = new StoreHandler(
            TestStore.CreatePackageResponse("Beutl.Sample"),
            TestStore.CreateReleaseResponse("1.2.3")
        );
        using var http = new HttpClient(handler);
        await using var store = new BeutlApiApplication(
            http,
            new ExtensionProvider(TestShell.Configuration.ExtensionConfig),
            TestShell.Configuration.ViewConfig,
            TestShell.Configuration.UpdateConfig
        );
        var link = new PackageInstallRequest("Beutl.Sample", "1.2.3");
        Window first = windows.WindowOf(windows[0]),
            second = windows.WindowOf(windows[1]);

        windows.Use(windows[0]);
        first.WindowState = WindowState.Minimized;
        await OpenAsync();
        ExtensionsPage page = first.OwnedWindows.OfType<ExtensionsPage>().Single();
        Assert.That(first.WindowState, Is.EqualTo(WindowState.Normal));
        Assert.That(second.OwnedWindows, Is.Empty);

        // The page that the user is in belongs to the first window, so the link stays there.
        await OpenAsync();
        Assert.That(first.OwnedWindows, Is.EqualTo(new[] { page }));

        windows.Use(windows[1]);
        await OpenAsync();
        Assert.That(second.OwnedWindows.OfType<ExtensionsPage>().ToArray(), Has.Length.EqualTo(1));
        Assert.That(first.OwnedWindows, Is.EqualTo(new[] { page }));

        async Task OpenAsync()
        {
            await windows.Windows.OpenLinkAsync(link, store, CancellationToken.None).WaitAsync(s_timeout);
            HeadlessTestHelpers.Render(2);
        }
    }

    [AvaloniaTest]
    public async Task A_repository_link_opens_in_the_window_used_last_and_ends_with_it()
    {
        await using ShownMainWindows windows = await ShownMainWindows.StartAsync(2);
        windows.Use(windows[0]);

        // Nobody has the repository yet, so it asks where to clone it.
        Task link = windows.Windows.OpenLinkAsync(
            new RepositoryOpenRequest(Guid.NewGuid(), null),
            windows.Runtime.ApiApplication,
            CancellationToken.None
        );
        await HeadlessTestHelpers.WaitUntilAsync(
            () =>
            {
                HeadlessTestHelpers.Render();
                return ShowsCloneDialog(windows[0]);
            },
            s_timeout
        );

        Assert.That(ShowsCloneDialog(windows[1]), Is.False);
        Assert.That(link.IsCompleted, Is.False);

        // The links after it wait for it, and nobody can answer it in a window that has closed.
        await windows.CloseAsync(windows[0]);
        await link.WaitAsync(s_timeout);

        bool ShowsCloneDialog(MainViewModel window) =>
            windows.WindowOf(window).GetVisualDescendants().OfType<CloneRepositoryDialog>().Any();
    }

    [AvaloniaTest]
    public async Task A_project_that_another_window_has_is_shown_over_there()
    {
        await using ShownMainWindows windows = await ShownMainWindows.StartAsync(2);
        (MainViewModel holder, MainViewModel asking) = (windows[0], windows[1]);
        string background = TwoMainWindows.WriteProject("background"),
            shown = TwoMainWindows.WriteProject("shown"),
            opening = TwoMainWindows.WriteProject("opening"),
            own = TwoMainWindows.WriteProject("own");
        await TwoMainWindows.OpenProjectAsync(holder, background);
        await TwoMainWindows.OpenProjectAsync(holder, shown);
        await TwoMainWindows.OpenProjectAsync(asking, own);
        windows.Use(asking);
        windows.WindowOf(holder).WindowState = WindowState.Minimized;

        await AskAsync(background);
        await AssertShownAsync(background);
        Assert.That(windows.WindowOf(holder).WindowState, Is.EqualTo(WindowState.Normal));

        // One that the other window is about to open.
        windows.Use(asking);
        var held = new TwoMainWindows.HeldOpening(holder.ProjectService, opening);
        await held.Begun.WaitAsync(s_timeout);
        await AskAsync(opening);
        Assert.That(windows.Runtime.LastUsedWindow, Is.SameAs(holder));
        await held.ReleaseAsync();
        await AssertShownAsync(opening);

        async Task AskAsync(string file)
        {
            Assert.That(await asking.ProjectService.EnsureSessionAsync(file).WaitAsync(s_timeout), Is.Null);
            await HeadlessTestHelpers.WaitUntilAsync(
                () => ReferenceEquals(windows.Runtime.LastUsedWindow, holder),
                s_timeout
            );
        }

        async Task AssertShownAsync(string file)
        {
            await HeadlessTestHelpers.WaitUntilAsync(
                () => holder.ProjectService.Sessions.ActiveSession.Value?.IsAt(file) == true,
                s_timeout,
                $"{file} is not shown."
            );
            Assert.Multiple(() =>
            {
                Assert.That(windows.Lifetime.MainWindow, Is.SameAs(windows.WindowOf(holder)), file);
                Assert.That(asking.ProjectService.Sessions.ActiveSession.Value?.IsAt(own), Is.True, file);
                Assert.That(asking.ProjectService.Sessions.Sessions, Has.Count.EqualTo(1), file);
            });
        }
    }

    // Beutl can run for days with other windows open, so nothing that they share may keep one that has closed.
    [AvaloniaTest]
    [TestCase(true)]
    [TestCase(false)]
    public async Task A_window_that_has_closed_can_be_collected(bool closesFirst)
    {
        await using ShownMainWindows windows = await ShownMainWindows.StartAsync(2, withViews: true, asInApp: true);
        foreach (TutorialDefinition tutorial in new DefaultTutorialExtension(windows.Tutorials).GetTutorials())
            windows.Tutorials.Register(tutorial);
        (int closed, int left) = closesFirst ? (0, 1) : (1, 0);
        await TwoMainWindows.OpenProjectAsync(windows[left], TwoMainWindows.WriteProject("left"));

        WeakReference[] gone = await UseAndCloseAsync(windows, closed);

        await HeadlessTestHelpers.WaitUntilAsync(
            () =>
            {
                HeadlessTestHelpers.Render();
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
                return gone.All(static reference => !reference.IsAlive);
            },
            s_timeout,
            "Something still holds the window."
        );

        // In a method of its own, which keeps nothing of the window in a local of the test.
        [MethodImpl(MethodImplOptions.NoInlining)]
        static async Task<WeakReference[]> UseAndCloseAsync(ShownMainWindows windows, int index)
        {
            MainViewModel viewModel = windows[index];
            windows.Use(viewModel);
            await TwoMainWindows.OpenProjectAsync(viewModel, TwoMainWindows.WriteProject("background"));
            await TwoMainWindows.OpenProjectAsync(viewModel, TwoMainWindows.WriteProject("closed"));
            HeadlessTestHelpers.Render(2);
            TwoMainWindows.Edit(viewModel, 41);
            FloatTool(TwoMainWindows.EditorOf(viewModel));
            await viewModel.AgentHostEndpoint.StartAsync().WaitAsync(s_timeout);
            Task asking = await ShowWhatLastsAsync(windows, viewModel);
            WeakReference[] references =
            [
                new(viewModel),
                new(windows.WindowOf(viewModel)),
                new(viewModel.EditorService),
                new(TwoMainWindows.EditorOf(viewModel)),
            ];

            await windows.CloseAsync(viewModel);
            await asking.WaitAsync(s_timeout);
            windows.Forget(viewModel);
            return references;
        }

        // Notifications that stay, a question that nobody answers, and a tutorial.
        static async Task<Task> ShowWhatLastsAsync(ShownMainWindows windows, MainViewModel viewModel)
        {
            EditViewModel editor = TwoMainWindows.EditorOf(viewModel);
            (string Title, IServiceProvider Services)[] notifications =
            [
                ("application", windows.Runtime.AppServices),
                ("window", viewModel.Services),
                ("editor", editor),
            ];
            foreach ((string title, IServiceProvider services) in notifications)
            {
                services
                    .GetRequiredService<INotificationService>()
                    .ShowInformation(
                        title,
                        "",
                        expiration: Timeout.InfiniteTimeSpan,
                        actions: [new("Open", () => _ = viewModel)]
                    );
            }

            await windows.Tutorials.StartTutorial(TimelineBasicsTutorial.TutorialId).WaitAsync(s_timeout);
            Task asking = new SceneDiskRename(viewModel.ProjectService, viewModel.EditorService).RenameAsync(
                viewModel.ProjectService.CurrentProject.Value,
                editor.Scene
            );
            await HeadlessTestHelpers.WaitUntilAsync(
                () =>
                {
                    HeadlessTestHelpers.Render();
                    return notifications.All(notification =>
                            windows.NotificationsIn(viewModel).Contains(notification.Title)
                        ) && windows.WindowOf(viewModel).GetVisualDescendants().OfType<FAContentDialog>().Any();
                },
                s_timeout,
                "Not everything shows in the window."
            );
            Assert.That(windows.Tutorials.GetCurrentState(), Is.Not.Null);
            return asking;
        }
    }

    private static async Task ExportAsync(EditViewModel editor)
    {
        string destination = Path.Combine(Path.GetDirectoryName(editor.Scene.Uri!.LocalPath)!, "movie.mp4");
        using var output = new OutputViewModel(editor);
        output.DestinationFile.Value = destination;
        output.SelectedEncoder.Value = new TestEncoder(
            encode: static (controller, _) =>
            {
                File.WriteAllText(controller.OutputFile, "exported");
                return Task.CompletedTask;
            }
        );
        HeadlessTestHelpers.Settle();
        await output.RunAsync(CancellationToken.None).WaitAsync(s_timeout);
        Assert.That(File.ReadAllText(destination), Is.EqualTo("exported"));
    }

    // The first tool of the editor, in a window of its own.
    private static Window FloatTool(EditViewModel editor)
    {
        BeutlDockFactory factory = editor.DockHost.Factory;
        BeutlToolDockable tool = factory.EnumerateTools().First();
        factory.SplitToWindow((IDock)tool.Owner!, tool, 20, 20, 500, 400, null);
        HeadlessTestHelpers.Render(2);
        return (Window)factory.FindRoot(tool, _ => true)!.Window!.Host!;
    }

    private static void AssertRefusesToOpen(ShownMainWindows windows)
    {
        int made = windows.Made.Count,
            shown = windows.Lifetime.Windows.Count,
            inLedger = CountInLedger();
        Assert.Multiple(() =>
        {
            Assert.That(windows.Windows.TryOpen(out MainViewModel? opened), Is.False);
            Assert.That(opened, Is.Null);
            Assert.That(windows.Made, Has.Count.EqualTo(made));
            Assert.That(windows.Lifetime.Windows, Has.Count.EqualTo(shown));
            Assert.That(CountInLedger(), Is.EqualTo(inLedger), "No view model either.");
        });

        int CountInLedger() => windows.Runtime.LoadedProjects.GetServicesOfOthers(TestShell.Project.Sessions).Count();
    }

    // Answers, in every window, the question whether to go on although exports run.
    private static Question AskAboutExports(ShownMainWindows windows)
    {
        var question = new Question();
        foreach (Window window in windows.Lifetime.Windows)
        {
            if (window.DataContext is MainViewModel viewModel)
                viewModel.ExitPrompt.ConfirmAsync = (_, _) => question.AskAsync();
        }

        return question;
    }

    private sealed class Question
    {
        private readonly TaskCompletionSource _asked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<FAContentDialogResult> _answer = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        public Task Asked => _asked.Task;

        public Task<FAContentDialogResult> AskAsync()
        {
            _asked.TrySetResult();
            return _answer.Task;
        }

        public void Answer(FAContentDialogResult answer) => _answer.SetResult(answer);
    }

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_ExtensionStartupRestrictedMode")]
    private static extern void SetRestrictedMode(AppRuntime runtime, Task<bool> restricted);

    // A session holds a project that is in a file; nothing has to be there.
    private static Project NewProject() =>
        new()
        {
            Uri = Beutl.Serialization.UriHelper.CreateFromPath(
                Path.Combine(Path.GetTempPath(), $"beutl-session-{Guid.NewGuid():N}.bep")
            ),
        };
}

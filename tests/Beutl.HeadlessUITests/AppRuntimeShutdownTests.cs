using System.Reactive.Disposables;
using System.Runtime.CompilerServices;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Headless.NUnit;
using Beutl.Agents;
using Beutl.Api.Services;
using Beutl.Editor.Components.OutputTab;
using Beutl.Extensibility;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.Services;
using Beutl.Services.PrimitiveImpls;
using Beutl.Services.StartupTasks;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.Views;
using FluentAvalonia.UI.Controls;
using Moq;
using Reactive.Bindings;

namespace Beutl.HeadlessUITests;

// Several main windows on one AppRuntime. One that closes takes only what is its own, and the last one the rest of Beutl.
[TestFixture, NonParallelizable]
public sealed class AppRuntimeShutdownTests
{
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(30);

    public enum WayOut
    {
        Exit,
        Restart,
        Update,
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task A_window_that_is_not_the_last_leaves_what_the_windows_share(bool newest)
    {
        await using Harness harness = await Harness.StartAsync();
        MainViewModel first = harness.OpenWindow("first"),
            second = harness.OpenWindow("second");
        (MainViewModel closed, MainViewModel left) = newest ? (second, first) : (first, second);

        await CloseAsync(closed);
        closed.Dispose();

        Scene scene = Harness.OpenEditedScene(left);
        harness.App.ContextCommandManager.Register(SceneEditorExtension.Instance);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(harness.Log, Is.EqualTo(new[] { newest ? "second drained" : "first drained" }), "No hand-off.");
            Assert.That(
                left.EditorService.SelectedTabItem.Value?.Context.Value.Object,
                Is.SameAs(scene),
                "Its extensions open a scene."
            );
            Assert.That(harness.App.ContextCommandManager.GetDefinitions<SceneEditorExtension>(), Is.Not.Empty);
            Assert.That(harness.App.ApiApplication.IsDisposed, Is.False);
            Assert.That(() => harness.App.ApiApplication.GetResource<PackageChangesQueue>(), Throws.Nothing);
            Assert.That(IsSettingsSyncRunning(harness.App), Is.True);
            Assert.That(await IsAgentRuntimeRunningAsync(harness.App), Is.True);
        }

        await CloseAsync(left);
        left.Dispose();
        closed.Dispose();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                harness.Log,
                Is.EqualTo(
                    newest
                        ? new[] { "second drained", "first drained", "hand-off" }
                        : ["first drained", "second drained", "hand-off"]
                )
            );
            Assert.That(harness.App.ApiApplication.IsDisposed, Is.True);
            Assert.That(IsSettingsSyncRunning(harness.App), Is.False);
            Assert.That(await IsAgentRuntimeRunningAsync(harness.App), Is.False);
        }
    }

    [AvaloniaTest]
    public async Task The_last_of_two_windows_that_close_together_waits_until_the_other_has_drained()
    {
        await using Harness harness = await Harness.StartAsync();
        TaskCompletionSource drain = harness.Hold();
        MainViewModel first = harness.OpenWindow("first", () => drain.Task),
            second = harness.OpenWindow("second");
        // Both closes are under way before either window has gone.
        Harness.OpenEditedScene(first);
        Harness.OpenEditedScene(second);
        using IDisposable firstSave = await first.EditorService.BeginProjectFileWriteAsync(CancellationToken.None);
        using IDisposable secondSave = await second.EditorService.BeginProjectFileWriteAsync(CancellationToken.None);
        Task<bool> firstClose = first.TryDisposeForWindowCloseAsync();
        Task<bool> secondClose = second.TryDisposeForWindowCloseAsync();
        Assert.That(firstClose.IsCompleted || secondClose.IsCompleted, Is.False);

        firstSave.Dispose();
        Assert.That(await firstClose.WaitAsync(s_timeout), Is.True);
        secondSave.Dispose();
        Assert.That(await secondClose.WaitAsync(s_timeout), Is.True);

        // The second window is the last one. The first one still needs what they share.
        Assert.That(await IsAgentRuntimeRunningAsync(harness.App), Is.True);
        Assert.That(harness.Log, Is.Empty);
        Assert.That(second.WaitForDisposalAsync().IsCompleted, Is.False);

        drain.SetResult();
        await second.WaitForDisposalAsync().WaitAsync(s_timeout);

        Assert.That(harness.Log, Is.EqualTo(new[] { "first drained", "second drained", "hand-off" }));
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task The_last_window_shuts_down_the_rest_although_another_one_failed(bool whileTheLastWaits)
    {
        await using Harness harness = await Harness.StartAsync();
        MainViewModel first = harness.OpenWindow("first"),
            second = harness.OpenWindow("second");
        TaskCompletionSource disposal = harness.Hold();
        var failure = new IOException("cleanup failed");
        if (!whileTheLastWaits)
            disposal.SetException(failure);

        _ = harness.App.BeginWindowDisposal(first, _ => disposal.Task);
        Assert.That(await second.TryDisposeForWindowCloseAsync().WaitAsync(s_timeout), Is.True);
        disposal.TrySetException(failure);
        await second.WaitForDisposalAsync().WaitAsync(s_timeout);

        Assert.That(harness.Log, Is.EqualTo(new[] { "second drained", "hand-off" }));
    }

    [AvaloniaTest]
    public async Task A_step_that_fails_does_not_keep_the_handoff_from_running()
    {
        await using Harness harness = await Harness.StartAsync();
        MainViewModel window = harness.OpenWindow("first");
        FailToReleaseProjectPalettes(harness.App);

        await CloseAsync(window);

        Assert.That(harness.Log, Is.EqualTo(new[] { "first drained", "hand-off" }));
        Assert.That(harness.App.ApiApplication.IsDisposed, Is.True);
    }

    [AvaloniaTest]
    public async Task An_exit_closes_every_window_and_goes_through_once()
    {
        await using Harness harness = await Harness.StartAsync();
        TaskCompletionSource drain = harness.Hold();
        MainViewModel first = harness.OpenWindow("first"),
            second = harness.OpenWindow("second", () => drain.Task);

        first.RequestExit(harness.Lifetime);
        // The last window has gone, and waits for the one before it.
        await HeadlessTestHelpers.WaitUntilAsync(
            () => !first.WaitForDisposalAsync().IsCompleted,
            s_timeout,
            pump: false
        );
        second.RequestExit(harness.Lifetime);
        HeadlessTestHelpers.Settle();
        Assert.That(harness.Log, Is.Empty);

        drain.SetResult();
        await harness.WaitForAsync("exit");
        HeadlessTestHelpers.Settle();
        // What Exit does then.
        first.CompleteShutdown();

        Assert.That(harness.Log, Is.EqualTo(new[] { "second drained", "first drained", "hand-off", "exit" }));
    }

    [AvaloniaTest]
    [TestCase(WayOut.Exit)]
    [TestCase(WayOut.Restart)]
    [TestCase(WayOut.Update)]
    public async Task A_window_that_refuses_ends_the_exit_and_the_next_one_closes_those_left(WayOut wayOut)
    {
        await using Harness harness = await Harness.StartAsync();
        MainViewModel first = harness.OpenWindow("first"),
            second = harness.OpenWindow("second"),
            third = harness.OpenWindow("third");
        Scene scene = Harness.OpenEditedScene(second);
        EditorTabItem tab = second.EditorService.SelectedTabItem.Value!;

        using (FailToSave(scene))
        {
            Assert.That(await harness.LeaveAsync(wayOut, first), Is.False);
        }

        await third.WaitForDisposalAsync().WaitAsync(s_timeout);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                harness.Log,
                Is.EqualTo(new[] { "third drained" }),
                "The newest closed, and the oldest was not asked."
            );
            Assert.That(harness.App.IsRestartRequested, Is.False);
            Assert.That(harness.App.ApiApplication.IsDisposed, Is.False);
            Assert.That(second.EditorService.TabItems, Does.Contain(tab));
            Assert.That(((EditViewModel)tab.Context.Value).IsDisposingOrDisposed, Is.False);
        }

        Assert.That(await harness.LeaveAsync(wayOut, first), Is.True);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                harness.Log.Where(entry => entry != "installer"),
                Is.EqualTo(
                    new[]
                    {
                        "third drained",
                        "second drained",
                        "first drained",
                        wayOut == WayOut.Restart ? "hand-off of a restart" : "hand-off",
                        "exit",
                    }
                )
            );
            Assert.That(harness.Log.Count(entry => entry == "installer"), Is.EqualTo(wayOut == WayOut.Update ? 1 : 0));
            Assert.That(
                CoreSerializer.RestoreFromUri<Scene>(scene.Uri!).Duration.Value,
                Is.EqualTo(MediaTime.FromSeconds(73))
            );
        }
    }

    [AvaloniaTest]
    [TestCase(true)]
    [TestCase(false)]
    public async Task A_window_closed_while_an_exit_runs_waits_for_its_turn(bool agree)
    {
        await using Harness harness = await Harness.StartAsync();
        MainViewModel first = harness.OpenWindow("first"),
            second = harness.OpenWindow("second");
        harness.StartExport(first);
        harness.StartExport(second);
        var answer = new TaskCompletionSource<FAContentDialogResult>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        harness.Answer = () => answer.Task;
        first.RequestExit(harness.Lifetime);
        await harness.WaitForAsync("second asks");

        Task<bool> close = first.TryDisposeForWindowCloseAsync();
        first.RequestExit(harness.Lifetime);
        Task<bool> update = first.TryDisposeForUpdateAsync(() =>
            throw new InvalidOperationException("The exit is no update.")
        );
        HeadlessTestHelpers.Settle();

        Assert.That(update.IsCompletedSuccessfully && !update.Result, Is.True);
        Assert.That(harness.Log, Is.EqualTo(new[] { "second asks" }));

        answer.SetResult(agree ? FAContentDialogResult.Primary : FAContentDialogResult.None);

        Assert.That(await close.WaitAsync(s_timeout), Is.EqualTo(agree));
        await first.WaitForShutdownRequestAsync().WaitAsync(s_timeout);
        HeadlessTestHelpers.Settle();
        Assert.That(
            harness.Log,
            Is.EquivalentTo(
                agree ? new[] { "second asks", "second drained", "first drained", "hand-off", "exit" } : ["second asks"]
            )
        );
    }

    [AvaloniaTest]
    public async Task An_exit_joins_a_window_that_is_closing_and_an_update_does_not()
    {
        await using Harness harness = await Harness.StartAsync();
        MainViewModel first = harness.OpenWindow("first"),
            second = harness.OpenWindow("second");
        harness.StartExport(first);
        var answer = new TaskCompletionSource<FAContentDialogResult>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        harness.Answer = () => answer.Task;
        Task<bool> close = first.TryDisposeForWindowCloseAsync();

        Task<bool> update = second.TryDisposeForUpdateAsync(() =>
            throw new InvalidOperationException("A window is closing.")
        );
        Assert.That(update.IsCompletedSuccessfully && !update.Result, Is.True);
        second.RequestExit(harness.Lifetime);
        await harness.WaitForAsync("second drained");
        Assert.That(close.IsCompleted, Is.False);

        answer.SetResult(FAContentDialogResult.Primary);

        Assert.That(await close.WaitAsync(s_timeout), Is.True);
        await harness.WaitForAsync("exit");
        Assert.That(
            harness.Log,
            Is.EqualTo(new[] { "first asks", "second drained", "first drained", "hand-off", "exit" })
        );
    }

    [AvaloniaTest]
    public async Task An_update_that_the_installer_of_another_one_asks_for_is_refused()
    {
        await using Harness harness = await Harness.StartAsync();
        // Nothing is open in it, so its close gets to the installer before it returns.
        MainViewModel window = harness.OpenWindow("first");
        Task<bool>? reentrant = null;

        Task<bool> update = window.TryDisposeForUpdateAsync(() =>
        {
            reentrant = window.TryDisposeForUpdateAsync(() =>
                throw new InvalidOperationException("The first one has started.")
            );
            return reentrant.IsCompletedSuccessfully && !reentrant.Result;
        });

        Assert.That(await update.WaitAsync(s_timeout), Is.True);
        Assert.That(reentrant, Is.Not.Null);
    }

    [AvaloniaTest]
    public async Task An_update_on_quit_starts_with_the_last_window()
    {
        await using Harness harness = await Harness.StartAsync();
        MainViewModel first = harness.OpenWindow("first"),
            second = harness.OpenWindow("second");
        first.SetUpdateOnQuit(() => harness.Log.Add("update"));

        await CloseAsync(first);
        Assert.That(harness.Log, Is.EqualTo(new[] { "first drained" }));

        await CloseAsync(second);
        Assert.That(harness.Log, Is.EqualTo(new[] { "first drained", "update", "second drained", "hand-off" }));
    }

    [AvaloniaTest]
    public async Task An_update_on_quit_starts_once_when_each_window_finds_the_other_open()
    {
        await using Harness harness = await Harness.StartAsync();
        MainViewModel first = harness.OpenWindow("first"),
            second = harness.OpenWindow("second");
        first.SetUpdateOnQuit(() => harness.Log.Add("update"));
        string location = TestShell.NewWorkspace("update-on-quit-" + Guid.NewGuid().ToString("N"));
        await first.ProjectService.CreateProject(640, 480, new Rational(30), 44100, "update-on-quit", location);
        // The close of the first window is past the step that could have started the update, and has yet to be accepted.
        TaskCompletionSource unload = harness.Hold();
        var unloading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        first.ProjectService.ClosingPreparing += (context, _) =>
        {
            context.RegisterCompletion(_ =>
            {
                unloading.SetResult();
                return unload.Task;
            });
            return Task.CompletedTask;
        };
        Task<bool> close = first.TryDisposeForWindowCloseAsync();
        await unloading.Task.WaitAsync(s_timeout);

        await CloseAsync(second);
        Assert.That(harness.Log, Does.Not.Contain("update"));

        unload.SetResult();
        Assert.That(await close.WaitAsync(s_timeout), Is.True);
        await first.WaitForDisposalAsync().WaitAsync(s_timeout);

        Assert.That(
            harness.Log.Where(entry => entry is "update" or "hand-off"),
            Is.EqualTo(new[] { "update", "hand-off" })
        );
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task A_forced_exit_drains_every_window_before_it_returns(bool whileAnExitRuns)
    {
        await using Harness harness = await Harness.StartAsync();
        // Only a dispatcher that goes on running gets through these.
        static async Task YieldAsync() => await Task.Yield();
        MainViewModel first = harness.OpenWindow("first", YieldAsync),
            second = harness.OpenWindow("second", YieldAsync);
        Scene scene = Harness.OpenEditedScene(first);
        var lifetime = new Mock<IControlledApplicationLifetime>();
        harness.App.RegisterExitHandler(lifetime.Object);
        if (whileAnExitRuns)
        {
            harness.StartExport(first);
            harness.StartExport(second);
            harness.Answer = () => new TaskCompletionSource<FAContentDialogResult>().Task;
            first.RequestExit(harness.Lifetime);
            await harness.WaitForAsync("second asks");
            harness.Log.Clear();
        }

        lifetime.Raise(x => x.Exit += null, lifetime.Object, new ControlledApplicationLifetimeExitEventArgs(0));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(harness.Log, Is.EqualTo(new[] { "second drained", "first drained", "hand-off" }));
            Assert.That(first.WaitForDisposalAsync().IsCompletedSuccessfully, Is.True);
            Assert.That(second.WaitForDisposalAsync().IsCompletedSuccessfully, Is.True);
            Assert.That(
                CoreSerializer.RestoreFromUri<Scene>(scene.Uri!).Duration.Value,
                Is.EqualTo(MediaTime.FromSeconds(73))
            );
        }

        await first.WaitForShutdownRequestAsync().WaitAsync(s_timeout);
        Assert.That(harness.Log, Does.Not.Contain("exit"), "The exit that was under way does not ask for another one.");
    }

    [AvaloniaTest]
    [Platform(Exclude = "MacOSX", Reason = "There the request says itself whether it is the system's.")]
    public async Task A_shutdown_of_the_system_asks_in_no_window()
    {
        await using Harness harness = await Harness.StartAsync();
        MainViewModel first = harness.OpenWindow("first"),
            second = harness.OpenWindow("second");
        OutputProfileItem[] exports = [harness.StartExport(first), harness.StartExport(second)];

        // Not through RequestExit, as the platform raises it.
        harness.Lifetime.TryShutdown();
        await harness.WaitForAsync("exit");

        Assert.That(harness.Log, Is.EqualTo(new[] { "second drained", "first drained", "hand-off", "exit" }));
        Assert.That(exports.Select(export => export.IsRunning.Value), Is.All.False);
    }

    [AvaloniaTest]
    [Platform(Exclude = "MacOSX", Reason = "There the request says itself whether it is the system's.")]
    public async Task Every_window_asks_again_after_a_shutdown_of_the_system_that_was_refused()
    {
        await using Harness harness = await Harness.StartAsync();
        MainViewModel first = harness.OpenWindow("first"),
            second = harness.OpenWindow("second"),
            third = harness.OpenWindow("third");
        harness.StartExport(first);
        harness.StartExport(second);
        Scene scene = Harness.OpenEditedScene(third);
        using (FailToSave(scene))
        {
            harness.Lifetime.TryShutdown();
            await first.WaitForShutdownRequestAsync().WaitAsync(s_timeout);
        }

        Assert.That(harness.Log, Is.Empty, "The third window refused, so the exit did not get to the others.");

        Assert.That(await harness.LeaveAsync(WayOut.Exit, first), Is.True);

        Assert.That(
            harness.Log,
            Is.EquivalentTo(
                new[] { "third drained", "second asks", "second drained", "first drained", "hand-off", "exit" }
            )
        );
    }

    [AvaloniaTest]
    public async Task Two_main_windows_closed_together_end_Beutl_once()
    {
        await using Harness harness = await Harness.StartAsync();
        TrackWindows(harness.Lifetime);
        MainWindow[] windows = [CreateWindow(harness.OpenWindow("first")), CreateWindow(harness.OpenWindow("second"))];
        try
        {
            foreach (MainWindow window in windows)
                window.Show();
            foreach (MainWindow window in windows)
                window.Close();

            // The lifetime asks for the shutdown itself once its last window has closed.
            await harness.WaitForAsync("exit");
            HeadlessTestHelpers.Settle();

            Assert.That(windows.Select(window => window.IsVisible), Is.All.False);
            Assert.That(harness.Log, Is.EqualTo(new[] { "first drained", "second drained", "hand-off", "exit" }));
        }
        finally
        {
            foreach (MainWindow window in windows)
            {
                window.DataContext = null;
                window.Close();
            }
        }

        static MainWindow CreateWindow(MainViewModel viewModel)
        {
            MainWindow window = HeadlessAppWindow.Create(() => new MainWindow());
            window.DataContext = viewModel;
            // The minimal headless TestApp does not install the app-only chrome services of MainView.
            window.Content = null;
            return window;
        }
    }

    private static async Task CloseAsync(MainViewModel window)
    {
        Assert.That(await window.TryDisposeForWindowCloseAsync().WaitAsync(s_timeout), Is.True);
        await window.WaitForDisposalAsync().WaitAsync(s_timeout);
    }

    private static IDisposable FailToSave(Scene scene) =>
        StorageWriteTransaction.InjectFaultsForTesting(
            (step, path) =>
            {
                if (step == StorageWriteStep.Replace && path == scene.Uri!.LocalPath)
                    throw new IOException("save failed");
            }
        );

    // Once disposed, it answers a request with a cycle that is already over.
    private static bool IsSettingsSyncRunning(AppRuntime app) =>
        !ReferenceEquals(app.SettingsSync!.SyncNowAsync(), Task.CompletedTask);

    private static async Task<bool> IsAgentRuntimeRunningAsync(AppRuntime app)
    {
        string project = Path.Combine(
            TestShell.NewWorkspace("agent-runtime-" + Guid.NewGuid().ToString("N")),
            "project.bep"
        );
        AgentThreadMetadata thread = await app.AgentRuntimeManager.CreateThreadAsync(
            project,
            AgentProviderDescriptor.Codex,
            "Thread"
        );
        try
        {
            await app.AgentRuntimeManager.SetModelAsync(project, thread.Id, "model", effort: null);
            return true;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
    }

    // The last window releases the project palettes among the steps that shut down what the windows share.
    private static void FailToReleaseProjectPalettes(AppRuntime app) =>
        GetProjectPalettes(app).Disposable = Disposable.Create(() => throw new IOException("cleanup failed"));

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_projectPalettes")]
    private static extern ref SerialDisposable GetProjectPalettes(AppRuntime app);

    // What starting Beutl does, so that the lifetime knows the windows opened from here on.
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "BeforeInit")]
    private static extern void TrackWindows(ClassicDesktopStyleApplicationLifetime lifetime);

    // A runtime with the windows a test opens. It logs what happens on the way out, in the order it happens.
    private sealed class Harness : IAsyncDisposable
    {
        private readonly List<MainViewModel> _windows = [];
        private readonly List<TaskCompletionSource> _holds = [];
        private readonly List<(OutputProfileItem Output, Task Execution)> _exports = [];

        private Harness()
        {
            App = new AppRuntime(TestShell.MainViewModel.AppServices, TestShell.MainViewModel.SessionId, _ =>
                Log.Add(App!.IsRestartRequested ? "hand-off of a restart" : "hand-off")
            );
            App.ExtensionProvider.AddExtensions(0, LoadPrimitiveExtensionTask.PrimitiveExtensions);
            App.RegisterExitHandler(Lifetime);
            // The lifetime raises Exit for a request that gets this far. Refused here, as that would end the dispatcher all
            // tests share.
            Lifetime.ShutdownRequested += (_, e) =>
            {
                if (!e.Cancel)
                    Log.Add("exit");

                e.Cancel = true;
            };
        }

        public AppRuntime App { get; }

        public ClassicDesktopStyleApplicationLifetime Lifetime { get; } = new();

        public List<string> Log { get; } = [];

        // To the question of a window whose exports run.
        public Func<Task<FAContentDialogResult>> Answer { get; set; } =
            () => Task.FromResult(FAContentDialogResult.Primary);

        public static async Task<Harness> StartAsync()
        {
            await TestReset.ResetShellAsync();
            return new Harness();
        }

        // The window logs that it asks about its exports, and that its editor has drained, which drain holds back.
        public MainViewModel OpenWindow(string name, Func<Task>? drain = null)
        {
            var window = new MainViewModel(App);
            window.ExitPrompt.ConfirmAsync = (_, _) =>
            {
                Log.Add($"{name} asks");
                return Answer();
            };
            window.EditorService.TabItems.Add(
                new EditorTabItem(
                    new DrainingEditor(async () =>
                    {
                        if (drain is not null)
                            await drain();

                        Log.Add($"{name} drained");
                    })
                )
            );
            _windows.Add(window);
            return window;
        }

        // The scene has an edit that the close of the window saves.
        public static Scene OpenEditedScene(MainViewModel window)
        {
            var scene = new Scene
            {
                Uri = new Uri(
                    Path.Combine(
                        TestShell.NewWorkspace("app-runtime-shutdown-" + Guid.NewGuid().ToString("N")),
                        "main.scene"
                    )
                ),
                Duration = { Value = MediaTime.FromSeconds(30) },
            };
            CoreSerializer.StoreToUri(scene, scene.Uri);
            window.EditorService.ActivateTabItem(scene);
            HeadlessTestHelpers.Settle();
            scene.Duration.Value = MediaTime.FromSeconds(73);
            return scene;
        }

        public OutputProfileItem StartExport(MainViewModel window)
        {
            var context = new Mock<IOutputContext>();
            context.Setup(c => c.Object).Returns(new Scene { Uri = new Uri("file:///intro.scene") });
            context.Setup(c => c.Name).Returns(new ReactivePropertySlim<string>("Default"));
            context
                .Setup(c => c.RunAsync(It.IsAny<CancellationToken>()))
                .Returns<CancellationToken>(token => Task.Delay(Timeout.Infinite, token));
            var output = new OutputProfileItem(
                context.Object,
                Mock.Of<IEditorContext>(),
                window.EditorService.ActiveWorkspace.Value
            );
            Assert.That(output.TryStart(out Task? execution), Is.True);
            _exports.Add((output, execution!));
            return output;
        }

        // Released at the end of the test at the latest.
        public TaskCompletionSource Hold()
        {
            var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _holds.Add(hold);
            return hold;
        }

        public Task WaitForAsync(string entry) =>
            HeadlessTestHelpers.WaitUntilAsync(
                () => Log.Contains(entry),
                s_timeout,
                $"'{entry}' is missing.",
                pump: false
            );

        // Asked for in window. False when a window refused.
        public async Task<bool> LeaveAsync(WayOut wayOut, MainViewModel window)
        {
            switch (wayOut)
            {
                case WayOut.Exit:
                    window.RequestExit(Lifetime);
                    await window.WaitForShutdownRequestAsync().WaitAsync(s_timeout);
                    return Log.Contains("exit");
                case WayOut.Restart:
                    return await window.RestartAsync().WaitAsync(s_timeout);
                default:
                    // As the update dialog does it.
                    if (
                        !await window
                            .TryDisposeForUpdateAsync(() =>
                            {
                                Log.Add("installer");
                                return true;
                            })
                            .WaitAsync(s_timeout)
                    )
                        return false;

                    await window.WaitForDisposalAsync().WaitAsync(s_timeout);
                    Lifetime.TryShutdown();
                    return true;
            }
        }

        public async ValueTask DisposeAsync()
        {
            foreach (TaskCompletionSource hold in _holds)
                hold.TrySetResult();

            foreach ((OutputProfileItem output, Task execution) in _exports)
            {
                output.Cancel();
                await execution
                    .WaitAsync(s_timeout)
                    .ConfigureAwait(
                        ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext
                    );
            }

            foreach (MainViewModel window in _windows)
            {
                window.Dispose();
                await window.WaitForDisposalAsync().WaitAsync(s_timeout);
            }

            Lifetime.Dispose();
        }
    }

    // An editor whose disposal takes as long as drain, as one does that cancels its background work and waits for it.
    private sealed class DrainingEditor(Func<Task> drain) : IEditorContext
    {
        public CoreObject Object { get; } = new Scene();

        public EditorExtension Extension => SceneEditorExtension.Instance;

        public IReactiveProperty<bool> IsEnabled { get; } = new ReactivePropertySlim<bool>(true);

        public object? GetService(Type serviceType) => TestShell.MainViewModel.AppServices.GetService(serviceType);

        public T? FindToolTab<T>(Func<T, bool> condition)
            where T : IToolContext => default;

        public T? FindToolTab<T>()
            where T : IToolContext => default;

        public bool OpenToolTab(IToolContext item) => false;

        public void CloseToolTab(IToolContext item) { }

        public async ValueTask DisposeAsync() => await drain();
    }
}

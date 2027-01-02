using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipes;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Beutl.Language;
using Beutl.Services;
using Beutl.Services.StartupTasks;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.Views;
using FluentAvalonia.UI.Controls;

namespace Beutl.HeadlessUITests;

// A start of Beutl while it runs, on Windows and Linux (#5307): it asks the running process for a window over the pipe of the
// links, and that process opens one. The start and the running process talk over a real pipe here, in one process. The
// projects such a start is given, and those of the first start, are shown in a window (#5308).
[TestFixture, NonParallelizable]
public sealed class SecondLaunchTests
{
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(30);

    private static string UniqueName() => "btl-second-" + Guid.NewGuid().ToString("N")[..20];

    [AvaloniaTest]
    public async Task A_second_start_opens_one_more_window_in_the_running_process()
    {
        await using ShownMainWindows windows = await ShownMainWindows.StartAsync(1);
        string name = UniqueName();
        using PackageLinkBroker broker = Running(windows, name);
        int made = windows.Made.Count;

        PackageLinkLaunchResult result = await StartAsync([], name);

        MainViewModel opened = Adopt(windows, made);
        Assert.Multiple(() =>
        {
            Assert.That(result.Action, Is.EqualTo(PackageLinkLaunchAction.Forwarded), "The start ends.");
            Assert.That(result.Broker, Is.Null);
            Assert.That(windows.Made, Has.Count.EqualTo(made + 1), "One more window.");
            Assert.That(windows.WindowOf(opened).IsVisible, Is.True);
            Assert.That(windows.Runtime.IsOpen(opened), Is.True);
            Assert.That(windows.Runtime.IsOpen(windows[0]), Is.True, "The first one stays.");
            Assert.That(opened.ProjectList.ShowsStartScreen.Value, Is.True, "It shows the start screen, as New Window does.");
        });
    }

    [Test]
    public async Task A_start_with_another_executable_or_home_has_a_pipe_of_its_own()
    {
        string home = Path.Combine(Path.GetTempPath(), "home-" + Guid.NewGuid().ToString("N")[..8]);
        string application = Path.Combine(Path.GetTempPath(), "app-" + Guid.NewGuid().ToString("N")[..8]);
        string running = PackageLinkBroker.CreatePipeName("user", home, application);
        Assert.Multiple(() =>
        {
            Assert.That(PackageLinkBroker.CreatePipeName("user", home + Path.DirectorySeparatorChar, application + Path.DirectorySeparatorChar),
                Is.EqualTo(running), "The same folders, written another way.");
            if (OperatingSystem.IsWindows())
                Assert.That(PackageLinkBroker.CreatePipeName("user", home.ToUpperInvariant(), application), Is.EqualTo(running));
            Assert.That(PackageLinkBroker.CreatePipeName("other", home, application), Is.Not.EqualTo(running));
        });

        using PackageLinkBroker owner = PackageLinkBroker.TryCreate(running)!;
        Assert.That(owner, Is.Not.Null);
        var asked = new ConcurrentQueue<WindowRequest>();
        owner.SetWindowHandler(request =>
        {
            asked.Enqueue(request);
            return Task.FromResult(LaunchAnswer.Accepted);
        });

        foreach (string other in new[]
                 {
                     PackageLinkBroker.CreatePipeName("user", home, application + "-dev"),
                     PackageLinkBroker.CreatePipeName("user", home + "-other", application),
                 })
        {
            PackageLinkLaunchResult result = await PackageLinkLauncher.PrepareAsync([], other).WaitAsync(s_timeout);
            using PackageLinkBroker? own = result.Broker;
            Assert.Multiple(() =>
            {
                Assert.That(result.Action, Is.EqualTo(PackageLinkLaunchAction.StartApplication));
                Assert.That(own, Is.Not.Null, "It owns a pipe of its own, for its own later starts and links.");
            });
        }

        Assert.That(asked, Is.Empty, "The running process was not asked.");
    }

    [Test]
    public async Task A_running_process_that_does_not_answer_in_time_leaves_the_start_to_itself_and_opens_nothing_later()
    {
        string name = UniqueName();
        using PackageLinkBroker owner = PackageLinkBroker.TryCreate(name)!;
        owner.WindowAnswerTimeout = TimeSpan.FromMilliseconds(200);
        var asked = new TaskCompletionSource<WindowRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        // As a UI thread that is busy: the answer never comes.
        owner.SetWindowHandler(request =>
        {
            asked.TrySetResult(request);
            return new TaskCompletionSource<LaunchAnswer>().Task;
        });

        PackageLinkLaunchResult result = await PackageLinkLauncher.PrepareAsync([], name).WaitAsync(s_timeout);

        WindowRequest request = await asked.Task.WaitAsync(s_timeout);
        Assert.Multiple(() =>
        {
            Assert.That(result.Action, Is.EqualTo(PackageLinkLaunchAction.StartApplication));
            Assert.That(result.Broker, Is.Null, "The running process keeps the pipe.");
            Assert.That(request.TryTake(), Is.False, "The UI thread, once free, finds the request given up.");
        });
    }

    // A Beutl from before window requests reads a message that is no link, and closes the connection without an answer.
    [Test]
    public async Task A_running_Beutl_that_does_not_know_window_requests_leaves_the_start_to_itself()
    {
        string name = UniqueName();
        using var owner = new Mutex(false, name, out bool createdNew);
        Assert.That(createdNew, Is.True);
        await using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        Task dropping = Task.Run(async () =>
        {
            await server.WaitForConnectionAsync();
            byte[] header = new byte[4];
            await server.ReadExactlyAsync(header);
            await server.ReadExactlyAsync(new byte[BinaryPrimitives.ReadInt32LittleEndian(header)]);
            server.Disconnect();
        });

        var watch = Stopwatch.StartNew();
        PackageLinkLaunchResult result = await PackageLinkLauncher.PrepareAsync([], name, startupWait: s_timeout).WaitAsync(s_timeout);

        await dropping.WaitAsync(s_timeout);
        Assert.Multiple(() =>
        {
            Assert.That(result.Action, Is.EqualTo(PackageLinkLaunchAction.StartApplication));
            Assert.That(result.Broker, Is.Null);
            Assert.That(watch.Elapsed, Is.LessThan(TimeSpan.FromSeconds(10)), "It does not wait as for a process that is starting.");
        });
    }

    [AvaloniaTest]
    public async Task A_running_process_that_is_quitting_leaves_the_start_to_itself_at_once()
    {
        await using ShownMainWindows windows = await ShownMainWindows.StartAsync(1);
        MainViewModel only = windows[0];
        string name = UniqueName();
        using PackageLinkBroker broker = Running(windows, name);
        windows.StartExport(only, "intro");
        var question = new Question();
        only.ExitPrompt.ConfirmAsync = (_, _) => question.AskAsync();
        only.RequestExit(windows.Lifetime);
        Task leaving = only.WaitForShutdownRequestAsync();
        await question.Asked.WaitAsync(s_timeout);
        int made = windows.Made.Count;

        var watch = Stopwatch.StartNew();
        PackageLinkLaunchResult result = await StartAsync([], name, startupWait: s_timeout);

        Assert.Multiple(() =>
        {
            Assert.That(result.Action, Is.EqualTo(PackageLinkLaunchAction.StartApplication));
            Assert.That(result.Broker, Is.Null, "The quitting process has the pipe until it ends.");
            Assert.That(watch.Elapsed, Is.LessThan(TimeSpan.FromSeconds(10)), "It does not wait as for a process that is starting.");
            Assert.That(windows.Made, Has.Count.EqualTo(made), "No window opened.");
        });

        // The user stays.
        question.Answer(FAContentDialogResult.None);
        await leaving.WaitAsync(s_timeout);
    }

    [Test]
    [TestCase(typeof(AuthenticationTask), false)]
    [TestCase(typeof(SettingsSyncTask), false)]
    [TestCase(typeof(CheckForUpdatesTask), false)]
    [TestCase(typeof(CheckForPackageUpdatesTask), false)]
    [TestCase(typeof(ResolvePackageDependenciesTask), true)]
    [TestCase(typeof(LoadInstalledExtensionTask), true)]
    [TestCase(typeof(LoadPrimitiveExtensionTask), true)]
    [TestCase(typeof(LoadSideloadExtensionTask), true)]
    [TestCase(typeof(LoadDevelopmentExtensionTask), true)]
    [TestCase(typeof(InstallComponentsTask), true)]
    [TestCase(typeof(CrashRecoveryPromptTask), true)]
    [TestCase(typeof(RestoreLastProjectTask), true)]
    public async Task Projects_of_a_start_wait_only_for_the_startup_tasks_that_they_need(Type running, bool waits)
    {
        var pending = new TaskCompletionSource();
        Task ready = Startup.WaitForOpeningProjects([(running, pending.Task), (typeof(AfterLoadingExtensionsTask), Task.CompletedTask)]);

        Assert.That(ready.IsCompleted, Is.EqualTo(!waits));
        pending.SetResult();
        await ready.WaitAsync(s_timeout);
    }

    // From the exit of the application on, the UI thread may have stopped. The answer does not need it.
    [AvaloniaTest]
    public async Task A_process_that_has_exited_refuses_without_its_UI_thread()
    {
        await using ShownMainWindows windows = await ShownMainWindows.StartAsync(1);
        var launches = new LaunchRequests(windows.Windows, Task.CompletedTask, static _ => { });
        launches.Stop();
        int made = windows.Made.Count;

        Task<LaunchAnswer> answer = launches.AnswerAsync(new WindowRequest([]));

        Assert.That(answer.IsCompleted, Is.True);
        Assert.That(await answer, Is.EqualTo(LaunchAnswer.Refused));
        Assert.That(windows.Made, Has.Count.EqualTo(made));
    }

    // The running process sets its handler when its application has started, and answers once its first window is there.
    // Until then the start asks again.
    [AvaloniaTest]
    public async Task A_start_while_the_running_process_is_still_starting_waits_for_it()
    {
        await using ShownMainWindows windows = await ShownMainWindows.StartAsync(1);
        string name = UniqueName();
        using PackageLinkBroker broker = PackageLinkBroker.TryCreate(name)!;
        int made = windows.Made.Count;

        Task<PackageLinkLaunchResult> start = Task.Run(() => PackageLinkLauncher.PrepareAsync([], name));
        await Task.Delay(TimeSpan.FromMilliseconds(800));
        Assert.That(start.IsCompleted, Is.False, "It waits for the running process to start.");
        broker.SetWindowHandler(new LaunchRequests(windows.Windows, Task.CompletedTask, static _ => { }).AnswerAsync);
        PackageLinkLaunchResult result = await start.WaitAsync(s_timeout);
        HeadlessTestHelpers.Settle();

        Adopt(windows, made);
        Assert.Multiple(() =>
        {
            Assert.That(result.Action, Is.EqualTo(PackageLinkLaunchAction.Forwarded));
            Assert.That(windows.Made, Has.Count.EqualTo(made + 1));
        });
    }

    // App sets the handler before it makes the first window, while the UI thread is busy with the start.
    [AvaloniaTest]
    public async Task Before_the_first_window_a_start_is_told_to_ask_again_without_the_UI_thread()
    {
        await using ShownMainWindows windows = await ShownMainWindows.StartAsync(1);
        Func<MainViewModel, MainViewModel?>? opener = windows.Runtime.WindowOpener;
        var unopened = new MainWindows(windows.Runtime, null);
        try
        {
            var launches = new LaunchRequests(unopened, new TaskCompletionSource().Task, static _ => { });

            Task<LaunchAnswer> answer = launches.AnswerAsync(new WindowRequest([]));

            Assert.That(answer.IsCompleted, Is.True, "Answered without the UI thread.");
            Assert.That(await answer, Is.EqualTo(LaunchAnswer.Starting));
        }
        finally
        {
            unopened.Dispose();
            windows.Runtime.WindowOpener = opener;
        }
    }

    // While Beutl starts, its UI thread can be busy for longer than the broker waits. The start asks again then, and the requests
    // that were given up open nothing.
    [AvaloniaTest]
    public async Task A_start_while_the_UI_thread_of_a_starting_process_is_busy_asks_again()
    {
        await using ShownMainWindows windows = await ShownMainWindows.StartAsync(1);
        string name = UniqueName();
        var startup = new TaskCompletionSource();
        using PackageLinkBroker broker = Running(windows, name, startup.Task);
        broker.WindowAnswerTimeout = TimeSpan.FromMilliseconds(300);
        int made = windows.Made.Count;

        Task<PackageLinkLaunchResult> start = Task.Run(() => PackageLinkLauncher.PrepareAsync([], name));
        // The UI thread does something else meanwhile.
        Thread.Sleep(TimeSpan.FromSeconds(1.5));
        PackageLinkLaunchResult result = await start.WaitAsync(s_timeout);
        HeadlessTestHelpers.Settle();
        startup.SetResult();

        Assert.Multiple(() =>
        {
            Assert.That(result.Action, Is.EqualTo(PackageLinkLaunchAction.Forwarded));
            Assert.That(windows.Made, Has.Count.EqualTo(made + 1), "One window, for the request that was answered.");
        });
        Adopt(windows, made);
    }

    [Test]
    public async Task A_start_that_waits_too_long_goes_on_by_itself_and_takes_over_a_pipe_left_meanwhile()
    {
        string name = UniqueName();
        PackageLinkBroker? starting = PackageLinkBroker.TryCreate(name)!;
        try
        {
            var watch = Stopwatch.StartNew();
            PackageLinkLaunchResult late = await PackageLinkLauncher.PrepareAsync([], name, startupWait: TimeSpan.FromSeconds(1))
                .WaitAsync(s_timeout);
            Assert.Multiple(() =>
            {
                Assert.That(late.Action, Is.EqualTo(PackageLinkLaunchAction.StartApplication));
                Assert.That(late.Broker, Is.Null);
                Assert.That(watch.Elapsed, Is.GreaterThanOrEqualTo(TimeSpan.FromMilliseconds(950)), "It waited (allow 50 ms for timer resolution).");
            });

            // The running process ends while it starts, as when it fails.
            Task<PackageLinkLaunchResult> waiting = PackageLinkLauncher.PrepareAsync([], name);
            await Task.Delay(TimeSpan.FromMilliseconds(600));
            starting.Dispose();
            starting = null;
            PackageLinkLaunchResult takeover = await waiting.WaitAsync(s_timeout);
            using PackageLinkBroker? own = takeover.Broker;
            Assert.Multiple(() =>
            {
                Assert.That(takeover.Action, Is.EqualTo(PackageLinkLaunchAction.StartApplication));
                Assert.That(own, Is.Not.Null, "It owns the pipe that was left.");
            });
        }
        finally
        {
            starting?.Dispose();
        }
    }

    // Only a start without the pipe waits, and only for the owner, which never waits for a start.
    [Test]
    public async Task Two_starts_at_once_never_wait_for_each_other()
    {
        string name = UniqueName();
        PackageLinkLaunchResult[] results = await Task.WhenAll(
                Task.Run(() => PackageLinkLauncher.PrepareAsync([], name, startupWait: TimeSpan.FromSeconds(1))),
                Task.Run(() => PackageLinkLauncher.PrepareAsync([], name, startupWait: TimeSpan.FromSeconds(1))))
            .WaitAsync(s_timeout);
        try
        {
            Assert.Multiple(() =>
            {
                Assert.That(results.Select(static result => result.Action), Is.All.EqualTo(PackageLinkLaunchAction.StartApplication));
                Assert.That(results.Count(static result => result.Broker is not null), Is.EqualTo(1), "One of them owns the pipe.");
            });
        }
        finally
        {
            foreach (PackageLinkLaunchResult result in results)
                result.Broker?.Dispose();
        }
    }

    [Test]
    public async Task Links_still_reach_a_broker_that_takes_window_requests()
    {
        string name = UniqueName();
        using PackageLinkBroker owner = PackageLinkBroker.TryCreate(name)!;
        var links = new ConcurrentQueue<string>();
        var asked = new ConcurrentQueue<WindowRequest>();
        owner.SetHandler(links.Enqueue);
        owner.SetWindowHandler(request =>
        {
            asked.Enqueue(request);
            return Task.FromResult(LaunchAnswer.Accepted);
        });

        string[] uris = ["beutl://install?package=First", "beutl://install?package=Second"];
        PackageLinkLaunchResult result = await PackageLinkLauncher.PrepareAsync(uris, name).WaitAsync(s_timeout);

        Assert.Multiple(() =>
        {
            Assert.That(result.Action, Is.EqualTo(PackageLinkLaunchAction.Forwarded));
            Assert.That(links, Is.EqualTo(uris));
            Assert.That(asked, Is.Empty, "A start with links only sends them as links.");
        });
    }

    [AvaloniaTest]
    public async Task A_project_given_to_the_first_start_opens_in_its_window()
    {
        await using ShownMainWindows windows = await ShownMainWindows.StartAsync(1);
        MainViewModel first = windows[0];
        string file = TwoMainWindows.WriteProject("first-start");
        var launches = new LaunchRequests(windows.Windows, Task.CompletedTask, static _ => { });
        int made = windows.Made.Count;

        launches.OpenArguments([file]);

        await WaitForProjectAsync(first, file);
        Assert.That(windows.Made, Has.Count.EqualTo(made), "No other window.");
    }

    [AvaloniaTest]
    public async Task A_project_given_to_a_second_start_opens_in_a_window_that_shows_the_start_screen()
    {
        await using ShownMainWindows windows = await ShownMainWindows.StartAsync(2);
        MainViewModel withProject = windows[0], onStartScreen = windows[1];
        await TwoMainWindows.OpenProjectAsync(withProject, TwoMainWindows.WriteProject("kept"));
        windows.Use(withProject);
        string file = TwoMainWindows.WriteProject("second-start");
        string name = UniqueName();
        using PackageLinkBroker broker = Running(windows, name);
        int made = windows.Made.Count;

        PackageLinkLaunchResult result = await StartAsync([Path.GetRelativePath(Environment.CurrentDirectory, file)], name);

        Assert.That(result.Action, Is.EqualTo(PackageLinkLaunchAction.Forwarded));
        await WaitForProjectAsync(onStartScreen, file);
        Assert.Multiple(() =>
        {
            Assert.That(windows.Made, Has.Count.EqualTo(made), "No other window.");
            Assert.That(windows.Runtime.LastUsedWindow, Is.SameAs(onStartScreen), "It came to the front.");
            Assert.That(withProject.ProjectService.Sessions.Find(file), Is.Null);
        });
    }

    [AvaloniaTest]
    public async Task A_project_given_to_a_second_start_opens_in_a_new_window_when_every_window_has_one()
    {
        await using ShownMainWindows windows = await ShownMainWindows.StartAsync(1);
        MainViewModel first = windows[0];
        string kept = TwoMainWindows.WriteProject("kept");
        await TwoMainWindows.OpenProjectAsync(first, kept);
        string file = TwoMainWindows.WriteProject("second-start");
        string name = UniqueName();
        using PackageLinkBroker broker = Running(windows, name);
        int made = windows.Made.Count;

        PackageLinkLaunchResult result = await StartAsync([file], name);

        Assert.That(result.Action, Is.EqualTo(PackageLinkLaunchAction.Forwarded));
        await HeadlessTestHelpers.WaitUntilAsync(() => windows.Made.Count == made + 1, s_timeout, "No window opened.");
        MainViewModel opened = Adopt(windows, made);
        await WaitForProjectAsync(opened, file);
        Assert.That(first.ProjectService.Sessions.ActiveSession.Value?.IsAt(kept), Is.True, "The first one keeps its project.");
    }

    // No window shows the start screen, so a window that did not look for the one that has the project would open another one.
    [AvaloniaTest]
    public async Task A_project_that_a_window_has_brings_that_window_to_the_front()
    {
        await using ShownMainWindows windows = await ShownMainWindows.StartAsync(2);
        MainViewModel holder = windows[0], other = windows[1];
        string file = TwoMainWindows.WriteProject("held");
        await TwoMainWindows.OpenProjectAsync(holder, file);
        await TwoMainWindows.OpenProjectAsync(holder, TwoMainWindows.WriteProject("shown"));
        string otherFile = TwoMainWindows.WriteProject("other");
        await TwoMainWindows.OpenProjectAsync(other, otherFile);
        windows.GoTo(other);
        string name = UniqueName();
        using PackageLinkBroker broker = Running(windows, name);
        int made = windows.Made.Count;

        PackageLinkLaunchResult result = await StartAsync([file], name);

        Assert.That(result.Action, Is.EqualTo(PackageLinkLaunchAction.Forwarded));
        await WaitForProjectAsync(holder, file);
        Assert.Multiple(() =>
        {
            Assert.That(windows.Runtime.LastUsedWindow, Is.SameAs(holder), "It came to the front.");
            Assert.That(windows.Made, Has.Count.EqualTo(made), "No other window.");
            Assert.That(other.ProjectService.Sessions.ActiveSession.Value?.IsAt(otherFile), Is.True, "The other one keeps its project.");
        });
    }

    // As when several project files are opened at once while Beutl starts, each with a start of its own. Both wait for the
    // startup tasks, and go on together.
    [AvaloniaTest]
    public async Task Projects_of_starts_that_come_together_each_find_their_window()
    {
        await using ShownMainWindows windows = await ShownMainWindows.StartAsync(1);
        MainViewModel first = windows[0];
        string one = TwoMainWindows.WriteProject("one"), two = TwoMainWindows.WriteProject("two");
        string name = UniqueName();
        var startup = new TaskCompletionSource();
        using PackageLinkBroker broker = Running(windows, name, startup.Task);
        int made = windows.Made.Count;

        PackageLinkLaunchResult[] results = await Task.WhenAll(
                Task.Run(() => PackageLinkLauncher.PrepareAsync([one], name)),
                Task.Run(() => PackageLinkLauncher.PrepareAsync([two], name)))
            .WaitAsync(s_timeout);
        startup.SetResult();

        Assert.That(results.Select(static result => result.Action), Is.All.EqualTo(PackageLinkLaunchAction.Forwarded));
        await HeadlessTestHelpers.WaitUntilAsync(() => windows.Made.Count == made + 1, s_timeout, "No window opened.");
        MainViewModel opened = Adopt(windows, made);
        await HeadlessTestHelpers.WaitUntilAsync(
            () => opened.ProjectService.Sessions.ActiveSession.Value is not null, s_timeout, "The new window shows nothing.");
        string? inFirst = first.ProjectService.Sessions.ActiveSession.Value?.FilePath;
        string? inOpened = opened.ProjectService.Sessions.ActiveSession.Value?.FilePath;
        Assert.Multiple(() =>
        {
            Assert.That(new[] { inFirst, inOpened }, Is.EquivalentTo(new[] { one, two }), "Each in a window of its own.");
            Assert.That(windows.Made, Has.Count.EqualTo(made + 1));
        });
    }

    [AvaloniaTest]
    public async Task A_project_file_that_is_missing_is_reported_as_Open_Project_reports_it()
    {
        await using ShownMainWindows windows = await ShownMainWindows.StartAsync(1, withViews: true);
        MainViewModel first = windows[0];
        string file = Path.Combine(TestShell.NewWorkspace($"second-start-{Guid.NewGuid():N}"), "missing.bep");
        string name = UniqueName();
        using PackageLinkBroker broker = Running(windows, name);
        int made = windows.Made.Count;

        PackageLinkLaunchResult result = await StartAsync([file], name);

        Assert.That(result.Action, Is.EqualTo(PackageLinkLaunchAction.Forwarded));
        await HeadlessTestHelpers.WaitUntilAsync(
            () => windows.NotificationsIn(first).Contains(Strings.File), s_timeout, "Nothing was reported.");
        Assert.Multiple(() =>
        {
            Assert.That(windows.Made, Has.Count.EqualTo(made));
            Assert.That(first.ProjectList.ShowsStartScreen.Value, Is.True);
        });
    }

    // The broker of the running process, answered by its windows as App answers it.
    private static PackageLinkBroker Running(ShownMainWindows windows, string name, Task? startup = null)
    {
        PackageLinkBroker broker = PackageLinkBroker.TryCreate(name)!;
        Assert.That(broker, Is.Not.Null);
        var launches = new LaunchRequests(windows.Windows, startup ?? Task.CompletedTask, static _ => { });
        broker.SetWindowHandler(launches.AnswerAsync, launches.AnswerLate);
        return broker;
    }

    // Another start of Beutl, which asks from another thread while this one goes on as the UI thread of the running process.
    private static async Task<PackageLinkLaunchResult> StartAsync(string[] arguments, string name, TimeSpan? startupWait = null)
    {
        PackageLinkLaunchResult result = await Task.Run(() => PackageLinkLauncher.PrepareAsync(arguments, name, startupWait: startupWait))
            .WaitAsync(s_timeout);
        HeadlessTestHelpers.Settle();
        return result;
    }

    // The window that Beutl opened after the first made ones, from here on one of those of the test.
    private static MainViewModel Adopt(ShownMainWindows windows, int made)
    {
        Assert.That(windows.Made, Has.Count.GreaterThan(made), "No window opened.");
        Window window = windows.Made[made];
        return windows.Adopt((MainViewModel)window.DataContext!);
    }

    private static Task WaitForProjectAsync(MainViewModel window, string file)
        => HeadlessTestHelpers.WaitUntilAsync(
            () => window.ProjectService.Sessions.ActiveSession.Value?.IsAt(file) == true, s_timeout, "The project did not open there.");

    private sealed class Question
    {
        private readonly TaskCompletionSource _asked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<FAContentDialogResult> _answer = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Asked => _asked.Task;

        public Task<FAContentDialogResult> AskAsync()
        {
            _asked.TrySetResult();
            return _answer.Task;
        }

        public void Answer(FAContentDialogResult answer) => _answer.TrySetResult(answer);
    }
}

using System.Reactive.Disposables;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Headless.NUnit;
using Avalonia.VisualTree;
using Beutl.Api;
using Beutl.Api.Objects;
using Beutl.Api.Services;
using Beutl.Language;
using Beutl.Media;
using Beutl.Services;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.ViewModels.ExtensionsPages;
using Beutl.ViewModels.ExtensionsPages.DiscoverPages;
using FluentAvalonia.UI.Controls;
using NuGet.Packaging.Core;
using NuGet.Versioning;
using Reactive.Bindings;

namespace Beutl.HeadlessUITests;

// A change of a package closes the projects of every window, and none opens one until it is done. The question before it names
// the projects of the other windows (#5305).
[TestFixture, NonParallelizable]
public sealed class PackageChangesOfSeveralWindowsTests
{
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(30);

    private readonly List<string> _cleanup = [];
    private AppRootFileBackup _registration = null!;
    private AppRootFileBackup _queue = null!;

    public enum Change
    {
        UpdateOnItsPage,
        UninstallOnItsPage,
        UpdateInTheLibrary,
        UninstallInTheLibrary,
        UpdateOfALocalOne,
        UninstallOfALocalOne,
    }

    [SetUp]
    public void SetUp()
    {
        _registration = new AppRootFileBackup("installedPackages.json");
        _queue = new AppRootFileBackup("packageChanges.json");
    }

    [TearDown]
    public void TearDown()
    {
        TestPackages.Delete(_cleanup);
        _registration.Dispose();
        _queue.Dispose();
    }

    // The updates fail, as there is nothing to download, and are scheduled.
    [AvaloniaTest]
    public async Task A_project_asked_for_while_a_package_changes_opens_once_that_is_done([Values] Change change)
    {
        await using TwoMainWindows windows = await TwoMainWindows.OpenAsync();
        await using var package = new InstalledPackage(_cleanup);
        using PackageView view = await package.ShowAsync(change, windows.First);
        await TwoMainWindows.OpenProjectAsync(windows.Second, TwoMainWindows.WriteProject("open"));
        var openedAfterTheChange = new List<bool>();
        Task<ProjectSession?>[] openings;
        Task running;
        // Another operation is not done yet, so the change has closed the projects and waits.
        using (await package.App.Lock.LockAsync())
        {
            running = await view.StartAsync();
            Assert.That(BeutlApplication.Current.Projects, Is.Empty);

            openings = [Ask(windows.First), Ask(windows.Second)];
            await AssertWaitAsync(openings);
            Assert.That(openedAfterTheChange, Is.Empty);
            Assert.That(
                new[] { windows.First, windows.Second }.Select(window => window.ProjectService.CurrentTransition),
                Is.All.Null,
                "The windows can do everything else meanwhile."
            );
        }

        await running.WaitAsync(s_timeout);
        ProjectSession?[] sessions = await Task.WhenAll(openings).WaitAsync(s_timeout);

        Assert.That(sessions, Is.All.Not.Null);
        Assert.That(openedAfterTheChange, Is.EqualTo(new[] { true, true }));

        Task<ProjectSession?> Ask(MainViewModel window)
        {
            window.ProjectService.Opening += _ =>
            {
                openedAfterTheChange.Add(package.HasChanged);
                return Task.CompletedTask;
            };
            return window.ProjectService.EnsureSessionAsync(TwoMainWindows.WriteProject("asked-for"));
        }
    }

    // The user closes the page of the package while the change waits for another one.
    [AvaloniaTest]
    [TestCase(Change.UpdateOnItsPage)]
    [TestCase(Change.UninstallOnItsPage)]
    public async Task A_change_that_is_canceled_holds_nothing_back(Change change)
    {
        await using TwoMainWindows windows = await TwoMainWindows.OpenAsync();
        await using var package = new InstalledPackage(_cleanup);
        using PackageView view = await package.ShowAsync(change, windows.First);
        using (await package.App.Lock.LockAsync())
        {
            Task running = await view.StartAsync();
            Task<ProjectSession?> opening = windows.Second.ProjectService.EnsureSessionAsync(
                TwoMainWindows.WriteProject("asked-for")
            );
            await AssertWaitAsync(opening);

            view.Dispose();

            await running.WaitAsync(s_timeout);
            Assert.That(await opening.WaitAsync(s_timeout), Is.Not.Null);
        }

        Assert.That(package.HasChanged, Is.False);
    }

    [AvaloniaTest]
    public async Task Two_windows_that_change_a_package_at_once_take_turns()
    {
        await using TwoMainWindows windows = await TwoMainWindows.OpenAsync();
        await using var first = new InstalledPackage(_cleanup);
        await using var second = new InstalledPackage(_cleanup, first.App);
        using PackageView firstView = await first.ShowAsync(Change.UninstallOfALocalOne, windows.First);
        using PackageView secondView = await second.ShowAsync(Change.UninstallOfALocalOne, windows.Second);
        bool? opensAfterBoth = null;
        windows.First.ProjectService.Opening += _ =>
        {
            opensAfterBoth = first.HasChanged && second.HasChanged;
            return Task.CompletedTask;
        };

        Task[] changes = [firstView.Button.ExecuteAsync(), secondView.Button.ExecuteAsync()];
        Task<ProjectSession?> opening = windows.First.ProjectService.EnsureSessionAsync(
            TwoMainWindows.WriteProject("asked-for")
        );
        await Task.WhenAll(changes).WaitAsync(s_timeout);

        Assert.That(await opening.WaitAsync(s_timeout), Is.Not.Null);
        Assert.That(opensAfterBoth, Is.True);
    }

    // Each of them closes the projects of both, and the user is asked in both.
    [AvaloniaTest]
    public async Task Two_windows_with_projects_that_change_a_package_at_once_both_come_to_an_end()
    {
        await using ShownMainWindows windows = await ShownMainWindows.StartAsync(2);
        using IDisposable lifetime = UseLifetime(windows);
        await using var clients = new StoreClients();
        foreach (MainViewModel window in new[] { windows[0], windows[1] })
        {
            await TwoMainWindows.OpenProjectAsync(window, TwoMainWindows.WriteProject("background"));
            await TwoMainWindows.OpenProjectAsync(window, TwoMainWindows.WriteProject("shown"));
        }

        Task[] changes = [ChangeAsync(windows[0]), ChangeAsync(windows[1])];
        FAContentDialog one = await FindQuestionAsync(windows),
            other = await FindQuestionAsync(windows, except: one);
        one.Hide(FAContentDialogResult.Secondary);
        other.Hide(FAContentDialogResult.Secondary);

        await Task.WhenAll(changes).WaitAsync(s_timeout);
        await TwoMainWindows.OpenProjectAsync(windows[0], TwoMainWindows.WriteProject("after"));
        await TwoMainWindows.OpenProjectAsync(windows[1], TwoMainWindows.WriteProject("after"));

        async Task ChangeAsync(MainViewModel window)
        {
            using IDisposable? held = await CreateHandler(clients, window).CloseProjectsAsync(CancellationToken.None);
        }
    }

    // The projects of the other windows have closed by the time the one of the window itself does, which can take long.
    [AvaloniaTest]
    public async Task A_project_that_another_window_opens_while_they_close_is_closed_as_well()
    {
        await using ShownMainWindows windows = await ShownMainWindows.StartAsync(2);
        using IDisposable lifetime = UseLifetime(windows);
        await using var clients = new StoreClients();
        await TwoMainWindows.OpenProjectAsync(windows[0], TwoMainWindows.WriteProject("own"));
        var begun = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var goesOn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        windows[0].ProjectService.Closing += (_, _) =>
        {
            begun.TrySetResult();
            return goesOn.Task;
        };
        Task<IDisposable?> change = CreateHandler(clients, windows[0]).CloseProjectsAsync(CancellationToken.None);
        (await FindQuestionAsync(windows)).Hide(FAContentDialogResult.Secondary);
        await begun.Task.WaitAsync(s_timeout);

        var opening = new TwoMainWindows.HeldOpening(windows[1].ProjectService, TwoMainWindows.WriteProject("late"));
        try
        {
            await opening.Begun.WaitAsync(s_timeout);
            goesOn.SetResult();
            await AssertWaitAsync(change);
            Assert.That(await opening.ReleaseAsync(), Is.Not.Null);

            using IDisposable? held = await change.WaitAsync(s_timeout);
            Assert.That(held, Is.Not.Null);
            Assert.That(BeutlApplication.Current.Projects, Is.Empty);
        }
        finally
        {
            // The windows could not close before that.
            goesOn.TrySetResult();
            opening.Release();
        }
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task A_new_project_waits_for_a_package_too_and_its_window_can_close_meanwhile(bool closes)
    {
        await using ShownMainWindows windows = await ShownMainWindows.StartAsync(2);
        await using var clients = new StoreClients();
        string location = TestShell.NewWorkspace($"new-{Guid.NewGuid():N}");
        using IDisposable? held = await CreateHandler(clients, windows[0])
            .CloseProjectsAsync(CancellationToken.None)
            .WaitAsync(s_timeout);
        Assert.That(held, Is.Not.Null);

        Task<Project?> creating = windows[1]
            .ProjectService.CreateProject(64, 64, new Rational(30), 44100, "new", location);
        await AssertWaitAsync(creating);
        Assert.That(Directory.EnumerateFileSystemEntries(location), Is.Empty);
        if (closes)
            await windows.CloseAsync(windows[1]);

        held!.Dispose();

        Assert.That(await creating.WaitAsync(s_timeout), closes ? Is.Null : Is.Not.Null);
        Assert.That(Directory.Exists(Path.Combine(location, "new")), Is.EqualTo(!closes));
    }

    [AvaloniaTest]
    public async Task The_question_names_the_projects_of_the_other_windows()
    {
        await using ShownMainWindows windows = await ShownMainWindows.StartAsync(
            3,
            withViews: HeadlessCapture.IsRequested
        );
        using IDisposable lifetime = UseLifetime(windows);
        await using var clients = new StoreClients();
        PackageOperationHandler handler = CreateHandler(clients, windows[0]);
        await TwoMainWindows.OpenProjectAsync(windows[0], TwoMainWindows.WriteProject("Own in the background"));
        await TwoMainWindows.OpenProjectAsync(windows[0], TwoMainWindows.WriteProject("Own"));
        Assert.That(
            await AskAsync("question"),
            Is.EqualTo(ExtensionsStrings.PackageInstaller_CloseProjectConfirmation)
        );

        await TwoMainWindows.OpenProjectAsync(windows[1], TwoMainWindows.WriteProject("Opening"));
        await TwoMainWindows.OpenProjectAsync(windows[1], TwoMainWindows.WriteProject("Interview"));
        await TwoMainWindows.OpenProjectAsync(windows[2], TwoMainWindows.WriteProject("Credits"));
        string[] lines = (await AskAsync("question-with-other-windows")).Split('\n');

        Assert.Multiple(() =>
        {
            Assert.That(
                lines[..3],
                Is.EqualTo(
                    new[]
                    {
                        ExtensionsStrings.PackageInstaller_CloseProjectConfirmation,
                        "",
                        ExtensionsStrings.PackageInstaller_ProjectsOfOtherWindows,
                    }
                )
            );
            Assert.That(lines[3..], Is.EquivalentTo(new[] { "Opening", "Interview", "Credits" }));
        });

        // The user does not want the projects closed, and nothing is held back either.
        async Task<string> AskAsync(string name)
        {
            int projects = BeutlApplication.Current.Projects.Count;
            Task<IDisposable?> change = handler.CloseProjectsAsync(CancellationToken.None);
            FAContentDialog question = await FindQuestionAsync(windows);
            if (HeadlessCapture.IsRequested)
            {
                // It fades in.
                await Task.Delay(1000);
                HeadlessTestHelpers.Render(3);
                HeadlessCapture.SaveIfRequested(question, nameof(PackageChangesOfSeveralWindowsTests), name);
            }

            question.Hide(FAContentDialogResult.None);
            Assert.That(await change.WaitAsync(s_timeout), Is.Null);
            Assert.That(BeutlApplication.Current.Projects, Has.Count.EqualTo(projects));
            return (string)question.Content!;
        }
    }

    // The only window is left free to open a project while a change waits, so the change asks again. The shell shows no
    // window, so the question ends unanswered, which keeps the project open.
    [AvaloniaTest]
    public async Task A_project_opened_while_an_update_waits_is_asked_about_before_the_package_is_unloaded(
        [Values(Change.UpdateOnItsPage, Change.UpdateInTheLibrary, Change.UpdateOfALocalOne)] Change change
    )
    {
        await TestReset.ResetShellAsync();
        try
        {
            MainViewModel shell = TestShell.MainViewModel;
            await using var package = new InstalledPackage(_cleanup);
            using PackageView view = await package.ShowAsync(change, shell);
            Task running;
            using (await package.App.Lock.LockAsync())
            {
                running = await view.StartAsync();
                await TwoMainWindows.OpenProjectAsync(shell, TwoMainWindows.WriteProject("opened-meanwhile"));
            }

            await running.WaitAsync(s_timeout);

            Assert.That(package.HasChanged, Is.False);
            Assert.That(shell.ProjectService.CurrentProject.Value, Is.Not.Null);
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    // The extensions page is modal to the only window, as it always was.
    [AvaloniaTest]
    public async Task A_window_is_left_alone_as_long_as_it_is_the_only_one()
    {
        var app = new BeutlApplication();
        var only = new ProjectSessionRegistry(app);
        LoadedProjects ledger = only.Ledger;
        using IDisposable change = await ledger
            .HoldEveryOpeningAsync(CancellationToken.None)
            .AsTask()
            .WaitAsync(s_timeout);
        Assert.That(CanOpen(only), Is.True);

        var other = new ProjectSessionRegistry(app);
        Assert.That(CanOpen(only), Is.False);
        Assert.That(CanOpen(other), Is.False);

        other.Dispose();
        Assert.That(CanOpen(only), Is.True);

        bool CanOpen(ProjectSessionRegistry window)
        {
            using IDisposable? opening = ledger.TryBeginOpening(window);
            return opening is not null;
        }
    }

    // It goes on without its window, and the one that is left was not there alone when it began.
    [AvaloniaTest]
    public async Task A_change_holds_projects_back_after_its_window_has_closed()
    {
        var app = new BeutlApplication();
        ProjectSessionRegistry changing = new(app),
            left = new(app);
        LoadedProjects ledger = left.Ledger;
        IDisposable change = await ledger.HoldEveryOpeningAsync(CancellationToken.None).AsTask().WaitAsync(s_timeout);
        using ProjectFileReservation? reservation = left.TryReserve(TwoMainWindows.WriteProject("asked-for"));
        Task opening = ledger.BeginOpeningAsync(left, CancellationToken.None).AsTask();
        Task waiting = ledger.WaitForOthersAsync(reservation!, readsFiles: true, CancellationToken.None);

        changing.Dispose();
        await AssertWaitAsync(opening, waiting);

        change.Dispose();
        await Task.WhenAll(opening, waiting).WaitAsync(s_timeout);
    }

    private static PackageOperationHandler CreateHandler(StoreClients clients, MainViewModel window) =>
        new(clients.App, window.EditorService, window.ProjectService);

    // Long enough for what is not held back.
    private static async Task AssertWaitAsync(params Task[] tasks)
    {
        await Task.Delay(300);
        HeadlessTestHelpers.Settle();
        Assert.That(tasks.Select(task => task.IsCompleted), Is.All.False);
    }

    private static async Task<FAContentDialog> FindQuestionAsync(
        ShownMainWindows windows,
        FAContentDialog? except = null
    )
    {
        FAContentDialog? question = null;
        await HeadlessTestHelpers.WaitUntilAsync(
            () =>
            {
                HeadlessTestHelpers.Render();
                question = windows
                    .Made.SelectMany(window => window.GetVisualDescendants())
                    .OfType<FAContentDialog>()
                    .FirstOrDefault(dialog => dialog != except);
                return question is not null;
            },
            s_timeout,
            "The user is not asked."
        );
        return question!;
    }

    // A dialog looks there for the window it shows in. The application of the tests has no lifetime.
    private static IDisposable UseLifetime(ShownMainWindows windows)
    {
        Application app = Application.Current!;
        IApplicationLifetime? before = app.ApplicationLifetime;
        LifetimeOf(app) = windows.Lifetime;
        return Disposable.Create(() => LifetimeOf(app) = before);
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_applicationLifetime")]
    private static extern ref IApplicationLifetime? LifetimeOf(Application app);

    // A package of the store of which version 1 is installed. Version 2 has no file.
    private sealed class InstalledPackage : IAsyncDisposable
    {
        private readonly PackageIdentity _installed;
        private readonly PackageIdentity _update;
        private readonly LocalPackage _local;
        private readonly HttpClient? _http;

        // With clients given, which are for the packages of every window, it is none of the store.
        public InstalledPackage(ICollection<string> cleanup, BeutlApiApplication? clients = null)
        {
            string name = $"SeveralWindows.{Guid.NewGuid():N}";
            _installed = new PackageIdentity(name, NuGetVersion.Parse("1.0.0"));
            _update = new PackageIdentity(name, NuGetVersion.Parse("2.0.0"));
            _local = TestPackages.CreateExtracted(_installed, data: false, cleanup: cleanup);
            if (clients is null)
            {
                _http = new HttpClient(
                    new StoreHandler(
                        TestStore.CreatePackageResponse(name),
                        TestStore.CreateReleaseResponse("2.0.0"),
                        TestStore.CreateReleaseResponse("1.0.0")
                    )
                );
                clients = new BeutlApiApplication(
                    _http,
                    new ExtensionProvider(TestShell.Configuration.ExtensionConfig),
                    TestShell.Configuration.ViewConfig,
                    TestShell.Configuration.UpdateConfig
                );
            }

            App = clients;
            App.GetResource<InstalledPackageRepository>().UpgradePackagesAndDeferNotifications(_installed)();
        }

        public BeutlApiApplication App { get; }

        // It is gone, or its update is scheduled.
        public bool HasChanged =>
            !App.GetResource<InstalledPackageRepository>().ExistsPackage(_installed)
            || App.GetResource<PackageChangesQueue>().GetInstalls().Contains(_update);

        // What window shows of the package, with the button that changes it.
        public async Task<PackageView> ShowAsync(Change change, MainViewModel window)
        {
            PackageView view;
            switch (change)
            {
                case Change.UpdateOnItsPage or Change.UninstallOnItsPage:
                    var page = new PackageDetailsPageViewModel(
                        await GetPackageAsync(),
                        App,
                        window.EditorService,
                        window.ProjectService
                    );
                    view = new PackageView(
                        page,
                        change == Change.UpdateOnItsPage ? page.Update : page.Uninstall,
                        page.StatusText
                    );
                    await HeadlessTestHelpers.WaitUntilAsync(
                        () => page.IsUpdateButtonVisible.Value,
                        s_timeout,
                        "The page did not load."
                    );
                    break;

                case Change.UpdateInTheLibrary
                or Change.UninstallInTheLibrary:
                    Package package = await GetPackageAsync();
                    var row = new RemoteUserPackageViewModel(package, App, window.EditorService, window.ProjectService);
                    row.LatestRelease.Value = await package.GetReleaseAsync("2.0.0", CancellationToken.None);
                    view = new PackageView(
                        row,
                        change == Change.UpdateInTheLibrary ? row.Update : row.Uninstall,
                        row.StatusText
                    );
                    break;

                default:
                    var local = new LocalUserPackageViewModel(_local, App, window.EditorService, window.ProjectService);
                    if (change == Change.UpdateOfALocalOne)
                        local.LatestRelease.Value = await (await GetPackageAsync()).GetReleaseAsync(
                            "2.0.0",
                            CancellationToken.None
                        );
                    view = new PackageView(
                        local,
                        change == Change.UpdateOfALocalOne ? local.Update : local.Uninstall,
                        local.StatusText
                    );
                    break;
            }

            Assert.That(view.Button.CanExecute(), Is.True);
            return view;

            Task<Package> GetPackageAsync() =>
                App.GetResource<DiscoverService>().GetPackage(_installed.Id, CancellationToken.None);
        }

        public async ValueTask DisposeAsync()
        {
            if (_http is null)
                return;

            await App.DisposeAsync();
            _http.Dispose();
        }
    }

    private sealed record PackageView(
        IDisposable ViewModel,
        AsyncReactiveCommand Button,
        IReadOnlyReactiveProperty<string?> Status
    ) : IDisposable
    {
        // Returns once the change says that it is under way, for which it has closed the projects.
        public async Task<Task> StartAsync()
        {
            Task running = Button.ExecuteAsync();
            await HeadlessTestHelpers.WaitUntilAsync(
                () => Status.Value is not null,
                s_timeout,
                "The change did not begin."
            );
            return running;
        }

        public void Dispose() => ViewModel.Dispose();
    }
}

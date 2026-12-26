using System.Reactive.Disposables;
using System.Runtime.CompilerServices;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Beutl.Configuration;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.OutputTab;
using Beutl.Extensibility;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.Services;
using Beutl.Services.PrimitiveImpls;
using Beutl.Services.StartupTasks;
using Beutl.Services.Tutorials;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.Views;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Reactive.Bindings;

namespace Beutl.HeadlessUITests;

// The main windows of one process, made and shown by the code that App uses, with a runtime and a lifetime of their own. The
// lifetime knows the windows as in the app, and asks for the shutdown itself once the last one has closed. Disposing this
// closes those that are left without saving, and puts the settings back.
internal sealed class ShownMainWindows : IAsyncDisposable
{
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(30);

    private readonly bool _withViews;
    private readonly bool _asInApp;
    private readonly Action _restoreSettings;
    private readonly List<(MainViewModel ViewModel, Window Window)> _opened = [];
    private readonly List<(OutputProfileItem Output, Task Execution)> _exports = [];
    private readonly List<TaskCompletionSource> _drains = [];

    private ShownMainWindows(bool withViews, bool asInApp, Func<EditorService, IDisposable>? keepAwake, bool withKeys)
    {
        _withViews = withViews;
        _asInApp = asInApp;
        _restoreSettings = KeepSettings();
        Runtime = new AppRuntime(
            asInApp ? new ApplicationServices(this) : TestShell.MainViewModel.AppServices,
            TestShell.MainViewModel.SessionId,
            _ => Log.Add(Runtime!.IsRestartRequested ? "hand-off of a restart" : "hand-off")
        );
        Runtime.ExtensionProvider.AddExtensions(0, LoadPrimitiveExtensionTask.PrimitiveExtensions);
        // Before a view attaches the keys, as the app registers the commands while it starts.
        if (withKeys)
            Runtime.ContextCommandManager.Register(MainViewExtension.Instance);
        TrackWindows(Lifetime);
        Runtime.RegisterExitHandler(Lifetime);
        Lifetime.ShutdownRequested += OnShutdownRequested;
        Windows = new MainWindows(
            Runtime,
            Lifetime,
            CreateWindow,
            keepAwake ?? (static _ => Disposable.Empty),
            CreateSceneWindow
        );
        if (asInApp)
            Runtime.LastUsedWindowChanged += _ => FollowMainWindow();
    }

    public AppRuntime Runtime { get; }

    public MainWindows Windows { get; }

    public ClassicDesktopStyleApplicationLifetime Lifetime { get; } = new();

    // Those of the application, with asInApp.
    public TutorialServiceHandler Tutorials =>
        (TutorialServiceHandler)Runtime.AppServices.GetRequiredService<ITutorialService>();

    // What happens on the way out, in the order it happens. "exit" is the end of the process.
    public List<string> Log { get; } = [];

    // Every window that was made.
    public List<Window> Made { get; } = [];

    // Called with each window of a scene once it is made, before it opens.
    public Action<SceneWindow>? SceneWindowCreated { get; set; }

    // The windows opened first to last.
    public MainViewModel this[int index] => _opened[index].ViewModel;

    // withViews gives the windows what they show, which takes a while to make and to lay out. Without it they are empty. The
    // user is in the window opened last, or with usesFirst: false in none yet when there is only one. asInApp gives the
    // application the services that App has for it, whose notifications and tutorials are those of the shell otherwise.
    // withKeys gives the windows the commands of a main window, for their keys, their palette and their commands to run.
    public static async Task<ShownMainWindows> StartAsync(
        int count,
        bool withViews = false,
        Func<EditorService, IDisposable>? keepAwake = null,
        bool usesFirst = true,
        bool asInApp = false,
        bool withKeys = false
    )
    {
        await TestReset.ResetShellAsync();
        var windows = new ShownMainWindows(withViews, asInApp, keepAwake, withKeys);
        windows.OpenFirst(usesFirst);
        while (windows._opened.Count < count)
            windows.Open();

        return windows;
    }

    // The three steps App takes between its own, and what the lifetime does then.
    private void OpenFirst(bool isUsed)
    {
        MainViewModel viewModel = Windows.CreateViewModel();
        Windows.Start(viewModel);
        Window window = Windows.CreateWindow(viewModel);
        Assert.That(Lifetime.MainWindow, Is.SameAs(window), "The lifetime shows it.");
        _opened.Add((viewModel, window));
        if (_asInApp)
            FollowMainWindow();
        window.ShowActivated = isUsed;
        window.Show();
        HeadlessTestHelpers.Settle();
    }

    public MainViewModel Open()
    {
        Assert.That(Windows.TryOpen(out MainViewModel? viewModel), Is.True);
        _opened.Add((viewModel!, Windows.Find(viewModel!)!));
        HeadlessTestHelpers.Settle();
        return viewModel!;
    }

    // A window that Beutl opened itself, as New Window does, from here on one of these.
    public MainViewModel Adopt(MainViewModel viewModel)
    {
        _opened.Add((viewModel, Windows.Find(viewModel)!));
        return viewModel;
    }

    public Window WindowOf(MainViewModel viewModel) =>
        _opened.Single(window => ReferenceEquals(window.ViewModel, viewModel)).Window;

    // The user goes to the window.
    public void Use(MainViewModel viewModel) => Activate(WindowOf(viewModel));

    public static void Activate(Window window)
    {
        window.Activate();
        HeadlessTestHelpers.Settle();
    }

    // The same, and no other window stays active, as on the screen. The headless platform leaves every window active that once
    // was.
    public void GoTo(MainViewModel viewModel) => GoTo(WindowOf(viewModel));

    public void GoTo(Window window)
    {
        foreach (Window left in Lifetime.Windows)
        {
            if (left.IsActive)
                Deactivate(left);
        }

        Activate(window);
    }

    // The titles of the notifications that the window shows, also of those in the list behind its bell.
    public string?[] NotificationsIn(MainViewModel viewModel) =>
        MainWindows.FindMainView(WindowOf(viewModel)) is { } view
            ?
            [
                .. view
                    .NotificationPanel.Children.Concat(view.HiddenNotificationPanel.Children)
                    .OfType<FAInfoBar>()
                    .Select(static bar => bar.Title),
            ]
            : [];

    // With the close button of the window.
    public async Task CloseAsync(MainViewModel viewModel)
    {
        Window window = WindowOf(viewModel);
        window.Close();
        await HeadlessTestHelpers.WaitUntilAsync(() => !window.IsVisible, s_timeout, "The window did not close.");
        await viewModel.WaitForDisposalAsync().WaitAsync(s_timeout);
        HeadlessTestHelpers.Settle();
    }

    // From here on only Beutl can still hold the window, which has closed.
    public void Forget(MainViewModel viewModel)
    {
        Made.Remove(WindowOf(viewModel));
        _opened.RemoveAll(window => ReferenceEquals(window.ViewModel, viewModel));
    }

    public Task WaitForAsync(string entry) =>
        HeadlessTestHelpers.WaitUntilAsync(() => Log.Contains(entry), s_timeout, $"'{entry}' is missing.");

    // Once its close is accepted, the window takes until the returned task is completed to drain, as one does whose editor
    // cancels its background work and waits for it.
    public TaskCompletionSource HoldDrain(MainViewModel viewModel)
    {
        var drain = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _drains.Add(drain);
        ProjectService projects = viewModel.ProjectService;
        // The close of a project takes the tabs with it before the close of the window is accepted.
        if (projects.Sessions.Sessions.Count == 0)
            AddEditor();
        else
            projects.TransitionCommitted += OnTransitionCommitted;
        return drain;

        void OnTransitionCommitted(ProjectService.ProjectTransitionCommit commit)
        {
            if (projects.Sessions.Sessions.Count == 0)
                AddEditor();
        }

        void AddEditor() => viewModel.EditorService.TabItems.Add(new EditorTabItem(new DrainingEditor(drain.Task)));
    }

    // An export that runs until it is stopped.
    public OutputProfileItem StartExport(MainViewModel viewModel, string scene)
    {
        var context = new Mock<IOutputContext>();
        context.Setup(c => c.Object).Returns(new Scene { Uri = new Uri($"file:///{scene}.scene") });
        context.Setup(c => c.Name).Returns(new ReactivePropertySlim<string>("Default"));
        context
            .Setup(c => c.RunAsync(It.IsAny<CancellationToken>()))
            .Returns<CancellationToken>(token => Task.Delay(Timeout.Infinite, token));
        var output = new OutputProfileItem(
            context.Object,
            Mock.Of<IEditorContext>(),
            viewModel.EditorService.ActiveWorkspace.Value
        );
        Assert.That(output.TryStart(out Task? execution), Is.True);
        _exports.Add((output, execution!));
        return output;
    }

    // While the returned object is not disposed, the scenes and projects cannot be saved.
    public static IDisposable FailToSave(params CoreObject[] documents) =>
        StorageWriteTransaction.InjectFaultsForTesting(
            (step, path) =>
            {
                if (step == StorageWriteStep.Replace && documents.Any(document => path == document.Uri!.LocalPath))
                    throw new IOException("save failed");
            }
        );

    private Window CreateWindow()
    {
        // MacWindow is a plain window around the same view, which the headless platform can show on every system.
        Window window = _withViews ? new MacWindow() : HeadlessAppWindow.Create(static () => new MainWindow());
        if (!_withViews)
            window.Content = null;
        Made.Add(window);
        return window;
    }

    private SceneWindow CreateSceneWindow()
    {
        SceneWindow window = HeadlessAppWindow.Create(static () => new SceneWindow());
        SceneWindowCreated?.Invoke(window);
        return window;
    }

    private void OnShutdownRequested(object? sender, ShutdownRequestedEventArgs e)
    {
        // Once the runtime lets the request through, the lifetime closes the windows on the screen. It asks again when the last
        // one has gone, and that request would end the dispatcher that all tests share.
        if (e.Cancel || Lifetime.Windows.Count != 0)
            return;

        Log.Add("exit");
        e.Cancel = true;
    }

    private static Action KeepSettings()
    {
        // An autosave or a close snapshot would write the edits that a test expects to stay in memory.
        VersionControlConfig versionControl = TestShell.Configuration.VersionControlConfig;
        bool autoCommitOnClose = versionControl.AutoCommitOnClose.Value;
        versionControl.AutoCommitOnClose.Value = false;
        bool autoSaveSuppressed = EditViewModel.IsAutoSaveSuppressedForTesting;
        EditViewModel.IsAutoSaveSuppressedForTesting = true;
        ViewConfig view = TestShell.Configuration.ViewConfig;
        string[] recentProjects = [.. view.RecentProjects],
            recentFiles = [.. view.RecentFiles];
        string[] windowProjects = [.. view.WindowProjectFiles];
        var old = (
            view.LastOpenedProjectFile.Value,
            view.IsProjectListExpanded.Value,
            view.WindowPosition.Value,
            view.WindowSize.Value,
            view.IsWindowMaximized.Value
        );
        view.RecentProjects.Clear();
        (view.WindowPosition.Value, view.WindowSize.Value, view.IsWindowMaximized.Value) = (null, null, false);
        return () =>
        {
            versionControl.AutoCommitOnClose.Value = autoCommitOnClose;
            EditViewModel.IsAutoSaveSuppressedForTesting = autoSaveSuppressed;
            view.RecentProjects.Replace(recentProjects);
            view.RecentFiles.Replace(recentFiles);
            view.WindowProjectFiles.Replace(windowProjects);
            (
                view.LastOpenedProjectFile.Value,
                view.IsProjectListExpanded.Value,
                view.WindowPosition.Value,
                view.WindowSize.Value,
                view.IsWindowMaximized.Value
            ) = old;
        };
    }

    // What looks for the main window by itself finds the one of the lifetime, as in the app.
    private void FollowMainWindow() => AppHelper.OverrideTopLevel = Lifetime.MainWindow;

    // What starting Beutl does, so that the lifetime knows the windows opened from here on.
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "BeforeInit")]
    private static extern void TrackWindows(ClassicDesktopStyleApplicationLifetime lifetime);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "HandleDeactivated")]
    private static extern void Deactivate(WindowBase window);

    public async ValueTask DisposeAsync()
    {
        try
        {
            foreach (TaskCompletionSource drain in _drains)
                drain.TrySetResult();

            foreach ((OutputProfileItem output, Task execution) in _exports)
            {
                output.Cancel();
                await execution
                    .WaitAsync(s_timeout)
                    .ConfigureAwait(
                        ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext
                    );
            }

            foreach ((MainViewModel viewModel, Window window) in _opened)
            {
                // What a test left unsaved must not keep its window open.
                viewModel.EditorService.SelectedTabItem.Value = null;
                foreach (EditorTabItem tab in viewModel.EditorService.TabItems.ToArray())
                    await viewModel.EditorService.CloseTabItem(tab, saveChanges: false).AsTask().WaitAsync(s_timeout);
                foreach (EditorTabItem tab in viewModel.EditorService.TakeAllInactiveTabs())
                    await tab.DisposeAsync().AsTask().WaitAsync(s_timeout);

                viewModel.Dispose();
                await viewModel.WaitForDisposalAsync().WaitAsync(s_timeout);
                if (window.IsVisible)
                {
                    window.DataContext = null;
                    window.Close();
                }
            }
        }
        finally
        {
            if (_asInApp)
                AppHelper.OverrideTopLevel = null;
            Windows.Dispose();
            Lifetime.Dispose();
            _restoreSettings();
            HeadlessTestHelpers.Settle();
        }
    }

    // Those that App makes for the application, which are not for a window. The rest is the shell's.
    private sealed class ApplicationServices(ShownMainWindows windows) : IServiceProvider
    {
        private readonly NotificationService _notifications = new(
            new NotificationServiceHandler(() => windows.Windows.FindLastUsedView())
        );
        private readonly TutorialServiceHandler _tutorials = new(new TutorialConfig(), () =>
            windows.Runtime.LastUsedWindow
        );

        public object? GetService(Type serviceType) =>
            serviceType == typeof(INotificationService) ? _notifications
            : serviceType == typeof(ITutorialService) ? _tutorials
            : serviceType == typeof(AppRuntime) ? windows.Runtime
            : TestShell.MainViewModel.AppServices.GetService(serviceType);
    }

    private sealed class DrainingEditor(Task drained) : IEditorContext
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

        public async ValueTask DisposeAsync() => await drained;
    }
}

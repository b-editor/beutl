using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Beutl.Api;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.OutputTab;
using Beutl.Helpers;
using Beutl.Logging;
using Beutl.ProjectSystem;
using Beutl.Services;
using Beutl.Services.SleepPrevention;
using Beutl.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reactive.Bindings.Extensions;

namespace Beutl.Views;

// The main windows on the screen. Every one is made here, on the runtime they share, and the first one is nothing special
// once it is made. This tells the runtime which window the user is in, keeps the lifetime's MainWindow at that one, so that
// code that looks it up finds a window that is open, and brings a window to the front when something is asked for there.
// App has one of these, and a test has one with a lifetime of its own. Used on the UI thread.
internal sealed class MainWindows : IDisposable
{
    private readonly ILogger _logger = Log.CreateLogger<MainWindows>();
    private readonly AppRuntime _runtime;
    private readonly IClassicDesktopStyleApplicationLifetime? _lifetime;
    private readonly Func<Window> _createWindow;
    private readonly Func<SceneWindow> _createSceneWindow;
    private readonly Func<EditorService, IDisposable> _keepAwake;
    private readonly Func<Window, IObservable<ImmutableArray<IRunningOutput>>, IDisposable> _showProgress;
    private readonly List<MainWindowEntry> _windows = [];
    private readonly TaskCompletionSource _opened = new();
    private readonly IDisposable _openings;

    // The lifetime is null in the previewer, which shows no window. Tests give their own way to make a window and the window of
    // a scene, and to keep the system awake while the outputs of one run. The app has the system show how far those are.
    public MainWindows(
        AppRuntime runtime,
        IClassicDesktopStyleApplicationLifetime? lifetime,
        Func<Window>? createWindow = null,
        Func<EditorService, IDisposable>? keepAwake = null,
        Func<SceneWindow>? createSceneWindow = null,
        Func<Window, IObservable<ImmutableArray<IRunningOutput>>, IDisposable>? showProgress = null)
    {
        _runtime = runtime;
        _lifetime = lifetime;
        _createWindow = createWindow ?? (static () => OperatingSystem.IsMacOS() ? new MacWindow() : new MainWindow());
        _createSceneWindow = createSceneWindow ?? (static () => new SceneWindow());
        _keepAwake = keepAwake ?? KeepAwakeWhileOutputsRun;
        _showProgress = showProgress ?? (static (_, _) => Disposable.Empty);
        _runtime.LastUsedWindowChanged += OnLastUsedWindowChanged;
        _runtime.WindowClosed += OnWindowClosed;
        _runtime.LoadedProjects.RequestedElsewhere += OnProjectRequestedElsewhere;
        _runtime.LoadedProjects.ItemRequestedElsewhere += OnItemRequestedElsewhere;
        _runtime.WindowOpener = OpenBeside;
        // Windows of any kind, as the user is in a main window while in one that belongs to it.
        _openings = Window.WindowOpenedEvent.AddClassHandler(typeof(Window), OnAnyWindowOpening);
    }

    // Completes once a main window has opened.
    public Task Opened => _opened.Task;

    // Whether another window would open (AppRuntime.CanOpenWindow).
    public bool CanOpenWindow => _runtime.CanOpenWindow;

    public bool TryOpen([NotNullWhen(true)] out MainViewModel? opened) => TryOpen(null, out opened);

    // Opens another main window, with projects of its own and the start screen, beside the window it is opened from. That is
    // the one used last when nobody says which. False when Beutl is about to exit (AppRuntime.CanOpenWindow), and then nothing
    // is made.
    public bool TryOpen(Window? opener, [NotNullWhen(true)] out MainViewModel? opened)
    {
        Dispatcher.UIThread.VerifyAccess();
        opened = null;
        if (!_runtime.CanOpenWindow)
        {
            _logger.LogInformation("Did not open another window, as Beutl is about to exit.");
            return false;
        }

        opener ??= _runtime.LastUsedWindow is { } lastUsed ? Find(lastUsed) : null;
        MainViewModel viewModel = CreateViewModel();
        try
        {
            Start(viewModel);
            Window window = CreateWindow(viewModel);
            // Instead of the bounds saved last, which it has got with its view model and the first window has too.
            if (opener is not null)
            {
                WindowPlacement.PlaceBeside(
                    window, opener, _windows.Select(static entry => entry.Window).Where(other => other != window));
            }

            window.Show();
        }
        catch
        {
            // Without its window nothing would close it.
            if (Find(viewModel) is { } window)
            {
                window.DataContext = null;
                window.Close();
            }

            viewModel.Dispose();
            throw;
        }

        opened = viewModel;
        return true;
    }

    // What the user asks for in a main window, which is the opener: the window that shows viewModel, and never a tool window
    // of it, which would give the new one its size.
    private MainViewModel? OpenBeside(MainViewModel viewModel)
        => Find(viewModel) is { } opener && TryOpen(opener, out MainViewModel? opened) ? opened : null;

    // The three steps of a main window. App takes them one by one for the first window, between its own: the view model
    // beside the other slow parts of the startup, its start after the startup tasks, and the window once the theme is there.
    // The lifetime then shows it.
    public MainViewModel CreateViewModel() => new(_runtime);

    // What the startup found out for every window, and the window's own live MCP endpoint.
    public void Start(MainViewModel viewModel)
    {
        viewModel.EditorService.ExtensionStartupRestrictedMode = _runtime.ExtensionStartupRestrictedMode;
        viewModel.AgentHostEndpoint.StartInBackground();
    }

    public Window CreateWindow(MainViewModel viewModel)
    {
        Window window = _createWindow();
        window.DataContext = viewModel;
        HostServices.SetFrom(window, viewModel.Services);
        WindowFocusGuard.Add(window);
        var entry = new MainWindowEntry(window, viewModel, new CompositeDisposable(
            _keepAwake(viewModel.EditorService), _showProgress(window, FindAtWork(viewModel.EditorService.RunningOutputs))));
        _windows.Add(entry);
        viewModel.EditorService.Window = window;
        viewModel.EditorService.OpenSceneWindow = scene => OpenSceneWindow(entry, scene);
        viewModel.EditorService.ShowSceneWindow = static scene =>
        {
            if (scene.Window is { IsVisible: true } sceneWindow)
                BringToFront(sceneWindow);
        };
        viewModel.EditorService.ShowInFront = scene => ShowInFrontAsync(entry, scene);
        if (_lifetime is not null && ReferenceEquals(_runtime.LastUsedWindow, viewModel))
            _lifetime.MainWindow = window;

        window.Opened += (_, _) => _opened.TrySetResult();
        // Coming back to Beutl fetches what other environments changed (#5189). The service is looked up each time: it is
        // null when the home's sync files cannot be used.
        window.Activated += (_, _) => _runtime.SettingsSync?.OnMainWindowActivated();
        window.Closed += (_, _) => OnClosed(entry);
        return window;
    }

    private static IDisposable KeepAwakeWhileOutputsRun(EditorService editors)
        => new OutputSleepBlocker(
            FindAtWork(editors.RunningOutputs),
            static () => SleepInhibitor.AcquireAsync(Strings.Output_KeepAwakeReason),
            OutputSleepBlocker.DefaultReleaseDelay);

    // Without those that wait for another computer to come back, which can take days.
    internal static IObservable<ImmutableArray<IRunningOutput>> FindAtWork(IObservable<ImmutableArray<IRunningOutput>> outputs) => outputs
        .ObserveOnUIDispatcher()
        .Select(running => running.IsEmpty
            ? Observable.Return(running)
            : running.Select(output => output.Progress.Select(progress => progress.Elsewhere is { IsCutOff: true }).DistinctUntilChanged())
                .CombineLatest(waits => running.Where((_, i) => !waits[i]).ToImmutableArray()))
        .Switch();

    private void OnClosed(MainWindowEntry entry)
    {
        Remove(entry);
        // Its menus follow the key map, which the windows share, for as long as it has a view model, and would keep it. The last
        // one goes with the process.
        if (_windows.Count > 0)
            entry.Window.DataContext = null;
    }

    private void Remove(MainWindowEntry entry)
    {
        _windows.Remove(entry);
        EditorService editors = entry.ViewModel.EditorService;
        editors.Window = null;
        editors.OpenSceneWindow = null;
        editors.ShowSceneWindow = null;
        editors.ShowInFront = null;
        // Its scenes go with it: their windows belong to it, though not owned by it.
        foreach (SceneWindow sceneWindow in entry.SceneWindows.ToArray())
            sceneWindow.CloseWithMainWindow();
        entry.Dispose();
    }

    // The window of a scene that has just left the main window of entry, beside it. Null when that one is closing.
    private SceneWindow? OpenSceneWindow(MainWindowEntry entry, SceneInItsOwnWindow scene)
    {
        if (!_windows.Contains(entry) || !_runtime.IsOpen(entry.ViewModel) || entry.ViewModel.IsClosing)
            return null;

        // The editor area of the main window has let go of the editor, and its layout has to end before the editor is shown
        // anywhere else.
        entry.Window.UpdateLayout();
        var viewModel = new SceneWindowViewModel(entry.ViewModel, scene);
        SceneWindow window = _createSceneWindow();
        window.MainWindow = entry.Window;
        HostServices.SetFrom(window, entry.ViewModel.Services);
        WindowFocusGuard.Add(window);
        window.DataContext = viewModel;
        scene.Window = window;
        entry.SceneWindows.Add(window);
        window.Closed += (_, _) =>
        {
            entry.SceneWindows.Remove(window);
            if (ReferenceEquals(scene.Window, window))
                scene.Window = null;
            window.DataContext = null;
            viewModel.Dispose();
        };
        // One that opens again with its project goes where it was, and any other beside the main window.
        IEnumerable<Window> others = _windows.Select(static other => other.Window).Concat(entry.SceneWindows).Where(other => other != window);
        SavedWindowBounds? saved = scene.Saved?.Bounds;
        if (scene.Saved is not null)
            WindowPlacement.PlaceSaved(window, saved, entry.Window, others);
        else
            WindowPlacement.PlaceBeside(window, entry.Window, others);

        // One that the user opens takes the keyboard, as any new window does. One that opens again with its project leaves it to
        // the main window, where the user opened the project, and the user goes to it as to any other window.
        bool mainWasActive = entry.Window.IsActive;
        bool showActivated = window.ShowActivated;
        if (scene.Saved is not null)
            window.ShowActivated = false;
        window.Show();
        window.ShowActivated = showActivated;
        WindowPlacement.ApplySavedState(window, saved);
        // Windows activates a window that it maximizes, with no way to keep it in the background. The project opened in the
        // main window, which keeps the keyboard.
        if (scene.Saved is not null && mainWasActive && !entry.Window.IsActive)
            entry.Window.Activate();

        return window;
    }

    // The window that shows viewModel, or null before it is made and once it has closed.
    public Window? Find(MainViewModel viewModel) => FindEntry(viewModel)?.Window;

    private MainWindowEntry? FindEntry(MainViewModel viewModel)
        => _windows.Find(entry => ReferenceEquals(entry.ViewModel, viewModel));

    // The view of a main window that shows its notifications and its tutorials. Null for a window without one, as in a test.
    public static MainView? FindMainView(Window window) => window.Content as MainView;

    // The view that shows the notifications of a window: that of a main window or of the window of a scene.
    public static INotificationHost? FindNotificationHost(Window window) => window.Content as INotificationHost;

    // Where what belongs to the application shows its notifications: the window used last. With none open any more that is the
    // last one, for as long as it drains.
    public MainView? FindLastUsedView()
    {
        Window? window = _runtime.LastUsedWindow is { } viewModel ? Find(viewModel) : _lifetime?.MainWindow;
        return window is { IsVisible: true } ? FindMainView(window) : null;
    }

    // Whether the user is in Beutl.
    public bool IsInFront => _lifetime?.Windows.Any(static window => window.IsActive) == true;

    // For a user who comes from another app and asked for nothing in particular.
    public void BringLastUsedToFront()
    {
        if (_runtime.LastUsedWindow is { } viewModel && Find(viewModel) is { } window)
            BringToFront(window);
    }

    private static async Task ShowInFrontAsync(MainWindowEntry entry, Scene? scene)
    {
        BringToFront(entry.Window);
        if (scene is null || entry.ViewModel.IsClosing)
            return;

        // Its project can be in the background.
        if (scene.FindHierarchicalParent<Project>()?.Uri is { IsFile: true } project)
            await entry.ViewModel.ProjectService.EnsureSessionAsync(project.LocalPath);
        entry.ViewModel.EditorService.ShowTabItem(scene);
    }

    // Restores it when it is minimized. A window that belongs to a minimized one is hidden with it.
    public static void BringToFront(Window window)
    {
        for (WindowBase? current = window; current is not null; current = current.Owner)
        {
            if (current is Window { WindowState: WindowState.Minimized } minimized)
                minimized.WindowState = WindowState.Normal;
        }

        window.Activate();
    }

    // Shows window through show without taking the keyboard from the window the user is in.
    public static void ShowWithoutActivating(Window window, Action show)
    {
        bool showActivated = window.ShowActivated;
        window.SetCurrentValue(Window.ShowActivatedProperty, false);
        try
        {
            show();
        }
        finally
        {
            window.SetCurrentValue(Window.ShowActivatedProperty, showActivated);
        }
    }

    // Closes Beutl. With a single window it does what the close button of that window does, and otherwise what Exit does, as
    // closing one would leave the others.
    public void CloseAll()
    {
        if (_windows is [MainWindowEntry only])
            only.Window.Close();
        else if (_lifetime is not null)
            _runtime.RequestExit(_lifetime);
    }

    private void OnAnyWindowOpening(object? sender, RoutedEventArgs e)
    {
        if (sender is not Window window)
            return;

        // A floating tool window opens again whenever its scene is shown.
        window.Activated -= OnAnyWindowActivated;
        window.Activated += OnAnyWindowActivated;
    }

    private void OnAnyWindowActivated(object? sender, EventArgs e)
    {
        if (sender is Window window && FindMainWindow(window) is { } entry)
        {
            _runtime.MarkUsed(entry.ViewModel);
            entry.ViewModel.EditorService.CheckMediaOfOpenScenes();
        }
    }

    // The main window that window is, or belongs to: tool windows, the settings and the extensions are owned by it. The
    // presentation window and the window of a scene have no owner, and know the window they belong to. Null for any other
    // window.
    private MainWindowEntry? FindMainWindow(Window window)
    {
        WindowBase? current = window;
        while (current is not null)
        {
            if (_windows.Find(entry => ReferenceEquals(entry.Window, current)) is { } main)
                return main;

            current = current switch
            {
                PresentationWindow presentation => presentation.EditorWindow,
                SceneWindow scene => scene.MainWindow,
                _ => current.Owner,
            };
        }

        return null;
    }

    private void OnLastUsedWindowChanged(MainViewModel viewModel)
    {
        if (_lifetime is not null && Find(viewModel) is { } window)
            _lifetime.MainWindow = window;
    }

    // An exit closes the view models, and the lifetime then closes the last window. Those before it go as soon as they have
    // drained: a window after them can still refuse, and they would stay on the screen with nothing behind them.
    private async void OnWindowClosed(MainViewModel viewModel, Task disposal)
    {
        // What its editors would show or ask from here on would go with it. Find still has it.
        viewModel.EditorService.Window = null;
        await disposal.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
        // For a window that is closing itself, this is one more request to do so.
        Find(viewModel)?.Close();
    }

    // A window was asked for a project that another one has, perhaps in the background or still opening. The user is shown
    // the project where it is.
    private async void OnProjectRequestedElsewhere(ProjectSessionRegistry holder, string file)
    {
        if (BringHolderToFront(holder) is not { } entry)
            return;

        try
        {
            await entry.ViewModel.ProjectService.EnsureSessionAsync(file);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to show a project in the window that has it. File: {File}", file);
            await ex.Handle(entry.ViewModel.Services.GetRequiredService<INotificationService>());
        }
    }

    // The same for a scene, or another file that a window shows. Its project is shown first, and the file is looked up in it
    // then, as a transition can have opened the project again.
    private async void OnItemRequestedElsewhere(ProjectSessionRegistry holder, string? project, string file)
    {
        if (BringHolderToFront(holder) is not { } entry)
            return;

        try
        {
            EditorService editors = entry.ViewModel.EditorService;
            IEnumerable<CoreObject?> items = editors.TabItems.Select(static tab => tab.Context.Value?.Object);
            if (project is not null)
            {
                // Without a session it could not be opened, as its window has said, or another request took its place.
                if (await entry.ViewModel.ProjectService.EnsureSessionAsync(project) is not { } session)
                    return;

                items = session.Project.Items;
            }

            if (items.FirstOrDefault(item => item?.Uri is { IsFile: true } uri
                                             && FilePathComparison.AreSameCanonicalPath(uri.LocalPath, file)) is { } found)
            {
                // A scene in a window of its own brings that one to the front.
                editors.ShowTabItem(found);
            }
            else
            {
                _logger.LogInformation("The window no longer has the file that it was asked to show. File: {File}", file);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to show a file in the window that has it. File: {File}", file);
            await ex.Handle(entry.ViewModel.Services.GetRequiredService<INotificationService>());
        }
    }

    // Null for a window that cannot show anything else any more. Its close goes on with the projects it has now, and one that
    // it opened meanwhile would only be closed again.
    private MainWindowEntry? BringHolderToFront(ProjectSessionRegistry holder)
    {
        if (_windows.Find(entry => ReferenceEquals(entry.ViewModel.ProjectService.Sessions, holder)) is not { } entry
            || !_runtime.IsOpen(entry.ViewModel))
        {
            return null;
        }

        BringToFront(entry.Window);
        return entry.ViewModel.IsClosing ? null : entry;
    }

    // Shows the project at file for a start of Beutl that was given it (#5308): in the window that has it, or else in the window
    // used last when it shows the start screen, or else in another one that does, or else in a new window, which comes to the
    // front as the others do. A file that is missing or cannot be read is reported there, as Open Project reports it.
    public async Task OpenProjectAsync(string file)
    {
        Dispatcher.UIThread.VerifyAccess();
        MainWindowEntry? entry = FindWindowFor(file);
        if (entry is null)
        {
            if (!TryOpen(out MainViewModel? opened))
                return;

            entry = FindEntry(opened)!;
        }

        BringToFront(entry.Window);
        try
        {
            await entry.ViewModel.ProjectService.OpenProject(file);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to open a project that Beutl was started with. File: {File}", file);
            await ex.Handle(entry.ViewModel.Services.GetRequiredService<INotificationService>());
        }
    }

    // A window that is still opening the project is not found here. It shows the project all the same, as the window found
    // asks it to (LoadedProjects.RequestedElsewhere).
    private MainWindowEntry? FindWindowFor(string file)
    {
        MainWindowEntry[] open = [.. _windows.Where(entry => _runtime.IsOpen(entry.ViewModel) && !entry.ViewModel.IsClosing)];
        return Array.Find(open, entry => entry.ViewModel.ProjectService.Sessions.Find(file) is not null)
               ?? Array.Find(open, entry => ReferenceEquals(entry.ViewModel, _runtime.LastUsedWindow) && ShowsStartScreen(entry))
               ?? Array.Find(open, ShowsStartScreen);

        static bool ShowsStartScreen(MainWindowEntry entry) => entry.ViewModel.ProjectList.ShowsStartScreen.Value;
    }

    // Opens what a beutl:// link asks for, in the window used last.
    public async Task OpenLinkAsync(BeutlLinkRequest request, BeutlApiApplication clients, CancellationToken cancellationToken)
    {
        if (_runtime.LastUsedWindow is not { } viewModel
            || FindEntry(viewModel) is not { } entry)
        {
            return;
        }

        BringToFront(entry.Window);
        using var untilClosed = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, entry.Closed);
        try
        {
            Task opening = request switch
            {
                RepositoryOpenRequest repository
                    => viewModel.RepositoryClone.OpenAsync(entry.Window, repository, untilClosed.Token),
                PackageInstallRequest package
                    => App.OpenPackageAsync(package, WindowsOf(entry), entry.Window, viewModel, clients, untilClosed.Token),
                _ => Task.CompletedTask,
            };
            // Nobody can answer a question in a window that has closed, and the links after this one wait for it.
            await opening.WaitAsync(untilClosed.Token);
        }
        catch (OperationCanceledException) when (entry.Closed.IsCancellationRequested)
        {
            _logger.LogInformation("The window closed before it had opened a Beutl protocol link.");
        }
    }

    // Those that belong to main whenever they are looked at, as the user can open one meanwhile.
    private IEnumerable<Window> WindowsOf(MainWindowEntry main)
        => _lifetime?.Windows.Where(window => ReferenceEquals(FindMainWindow(window), main)) ?? [];

    public void Dispose()
    {
        _runtime.LastUsedWindowChanged -= OnLastUsedWindowChanged;
        _runtime.WindowClosed -= OnWindowClosed;
        _runtime.LoadedProjects.RequestedElsewhere -= OnProjectRequestedElsewhere;
        _runtime.LoadedProjects.ItemRequestedElsewhere -= OnItemRequestedElsewhere;
        if (ReferenceEquals(_runtime.WindowOpener?.Target, this))
            _runtime.WindowOpener = null;
        _openings.Dispose();
        foreach (MainWindowEntry entry in _windows.ToArray())
            Remove(entry);
    }

    // What a main window has until it closes.
    private sealed class MainWindowEntry(Window window, MainViewModel viewModel, IDisposable followsOutputs) : IDisposable
    {
        private readonly CancellationTokenSource _closed = new();

        public Window Window { get; } = window;

        public MainViewModel ViewModel { get; } = viewModel;

        public CancellationToken Closed => _closed.Token;

        // The windows of its scenes that it shows apart.
        public List<SceneWindow> SceneWindows { get; } = [];

        public void Dispose()
        {
            _closed.Cancel();
            followsOutputs.Dispose();
        }
    }
}

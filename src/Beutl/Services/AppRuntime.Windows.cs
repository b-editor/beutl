using System.Net;
using Avalonia.Threading;
using Beutl.Api.Objects;
using Beutl.Api.Services;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.OutputTab;
using Beutl.Pages;
using Beutl.Services.StartupTasks;
using Beutl.ViewModels;
using Beutl.Views;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NuGet.Packaging.Core;
using Refit;

namespace Beutl.Services;

// The open main windows, in the order the user was in them. What belongs to no window goes to the one used last: the
// palettes in the color pickers, the project that the application calls the active one, and whatever opens by itself.
// MainWindows has the windows on the screen and tells which one the user is in. Used on the UI thread.
internal sealed partial class AppRuntime : IExtensionFinder
{
    // The window used last is at the end. One that was never used is at the front, the newest first. So this is also the
    // order in which an exit closes them.
    private readonly List<MainViewModel> _windows = [];
    // The window used last, once the user has been in one.
    private MainViewModel? _userWindow;
    private readonly SerialDisposable _projectPalettes = new();
    private bool _hasBegunStartupNotices;
    // The running exports that no window started, such as those for other computers.
    private readonly List<IRunningOutput> _outputs = [];

    // The window the user was in last, or the oldest one before the user has been in any. Null while none is open.
    public MainViewModel? LastUsedWindow => _windows is [.., MainViewModel last] ? last : null;

    // Raised when another window has become LastUsedWindow: the user has moved to it, or the one used after it has closed.
    public event Action<MainViewModel>? LastUsedWindowChanged;

    // Raised with the disposal of a window once its close was accepted while others are open.
    public event Action<MainViewModel, Task>? WindowClosed;

    // What the store was asked for since the start. It answers with null for an extension it does not have.
    private readonly Dictionary<string, Task<Package?>> _storePackages = new(StringComparer.OrdinalIgnoreCase);

    // The package that brings each assembly, read from the disk once for what is installed.
    private (PackageIdentity[] Installed, Dictionary<string, string> Packages) _assemblyPackages = ([], []);

    // Whether the extensions were started in the restricted mode, known once they have loaded. No startup tasks, no
    // restricted mode.
    public Task<bool> ExtensionStartupRestrictedMode { get; private set; } = Task.FromResult(false);

    // Whether another window can be opened. One that came while an exit closes the others would be forgotten by it or keep
    // it from ending, and so would one beside the only window while that one closes, which can have started the installer
    // of an update by then. After the last one, what the windows share has gone.
    public bool CanOpenWindow
        => ExitUnderWay is null
           && _shutdownRequestTask is null
           && !_isLastWindowClosed
           && _windows is not [{ IsClosing: true }];

    // Opens another main window beside the one given, and returns it, or null when none opened. MainWindows does it, as it has
    // the windows on the screen; without it, as in the previewer, no window opens.
    public Func<MainViewModel, MainViewModel?>? WindowOpener { get; set; }

    // Whether a window that the user asks for in opener would open. Not beside one that is closing, which can be gone by then.
    public bool CanOpenWindowFor(MainViewModel opener)
        => WindowOpener is not null && CanOpenWindow && IsOpen(opener) && !opener.IsClosing;

    // New Window, and Open in New Window, used in opener.
    public MainViewModel? OpenWindowBeside(MainViewModel opener)
        => CanOpenWindowFor(opener) ? WindowOpener!(opener) : null;

    // Whether a window other than window is open, so that closing it would leave Beutl running.
    public bool HasOtherWindows(MainViewModel window) => _windows.Exists(other => !ReferenceEquals(other, window));

    // Once per process, with the services of the first window.
    public Startup RunStartupTasks(MainViewModel firstWindow)
    {
        IsRunningStartupTasks.Value = true;
        var startup = new Startup(
            ApiApplication, AppServices, firstWindow.ProjectService, firstWindow.EditorService, () => IsOpen(firstWindow),
            () => OpenWindowBeside(firstWindow)?.ProjectService);
        ExtensionStartupRestrictedMode = GetExtensionStartupModeAsync(startup);
        startup.WaitAll().ContinueWith(_ => IsRunningStartupTasks.Value = false);

        return startup;
    }

    private static async Task<bool> GetExtensionStartupModeAsync(Startup startup)
    {
        await startup.WaitLoadingExtensions().ConfigureAwait(false);
        return startup.GetTask<CrashRecoveryPromptTask>().IsRestrictedMode;
    }

    // What a start tells the user, such as the notes of a new release, is for the window that opens first. True for that one,
    // and then never again.
    public bool TryBeginStartupNotices()
    {
        if (_hasBegunStartupNotices)
            return false;

        return _hasBegunStartupNotices = true;
    }

    public bool IsOpen(MainViewModel window) => _windows.Contains(window);

    // A main window adds itself once it is made, so that what belongs to no window can still open something in one, and an
    // exit finds it. It is open until its disposal begins (BeginWindowDisposal).
    public void AddWindow(MainViewModel window)
    {
        _windows.Insert(0, window);
        if (_windows.Count == 1)
            AttachProjectPalettes(window);
        foreach (IRunningOutput output in _outputs)
            window.EditorService.TrackRunningOutputOfAnyProject(output);
    }

    // Lists a running export in every window, those that open later included, until the result is disposed. From any thread.
    internal IDisposable ShowOutput(IRunningOutput output)
    {
        Dispatcher.UIThread.Post(() =>
        {
            _outputs.Add(output);
            foreach (MainViewModel window in _windows)
                window.EditorService.TrackRunningOutputOfAnyProject(output);
        });
        return Disposable.Create(() => Dispatcher.UIThread.Post(() =>
        {
            _outputs.Remove(output);
            foreach (MainViewModel window in _windows)
                window.EditorService.ForgetRunningOutput(output);
        }));
    }

    // The user is in window, or in one that belongs to it. Leaving Beutl changes nothing. Nor does a click on a window that
    // is still on the screen although its close was accepted.
    public void MarkUsed(MainViewModel window)
    {
        if (ReferenceEquals(_userWindow, window) || !IsOpen(window))
            return;

        MainViewModel? before = LastUsedWindow;
        _windows.Remove(window);
        _windows.Add(window);
        _userWindow = window;
        if (!ReferenceEquals(before, window))
            PublishLastUsedWindow(window);

        PublishCurrentProjects(window);
    }

    // Called once window is no longer open and others are. The one used before it takes its place now, and not once it has
    // drained, as whoever looks the window up meanwhile must not find one that is going.
    private void FollowLastUsedWindow(MainViewModel closed)
    {
        if (LastUsedWindow is not { } next)
            return;

        PublishLastUsedWindow(next);
        if (!ReferenceEquals(_userWindow, closed))
            return;

        _userWindow = next;
        PublishCurrentProjects(next);
    }

    private void PublishLastUsedWindow(MainViewModel window)
    {
        try
        {
            LastUsedWindowChanged?.Invoke(window);
            AttachProjectPalettes(window);
        }
        catch (Exception ex)
        {
            // Neither the way to this window nor the close of the one before it ends here.
            _logger.LogError(ex, "Failed to follow the user to another window.");
        }
    }

    // The ledger makes the project that window shows the application's ActiveProject. From the first time on, a window in
    // which a project opens by itself is not where the user is.
    private void PublishCurrentProjects(MainViewModel window)
    {
        try
        {
            LoadedProjects.MakeCurrent(window.ProjectService.Sessions);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to make the projects of another window the current ones.");
        }
    }

    // The color pickers of every window show the palettes of one project, which is enough, as a picker is open in the window
    // the user is in. It is the project that window shows, as long as no other one takes its place.
    private void AttachProjectPalettes(MainViewModel window)
    {
        var colorPalettes = AppServices.GetRequiredService<ColorPaletteService>();
        var attachment = new SerialDisposable();
        IDisposable subscription = window.EditorService.ActiveWorkspace.Subscribe(workspace =>
            attachment.Disposable = workspace.ColorPalettes is { } palettes
                ? colorPalettes.AttachProjectHost(palettes)
                : null);
        _projectPalettes.Disposable = new CompositeDisposable(subscription, attachment);
    }

    // With the last window, which nothing takes the place of.
    public void DisposeProjectPalettes() => _projectPalettes.Dispose();

    // The extensions for the window used last, whose projects close before packages change. Null while none is open.
    public ExtensionsPageViewModel? CreateExtensionsPage()
        => LastUsedWindow is { } window
            ? new ExtensionsPageViewModel(ApiApplication, window.EditorService, window.ProjectService)
            : null;

    // Opens the Extensions window on its Library page, which lists the account's packages with what is installed here, over
    // the window used last.
    public void OpenExtensionsLibrary(bool checkUpdates)
    {
        OpenExtensions(page =>
        {
            if (checkUpdates)
                page.OpenLibraryWithUpdates();
            else
                page.OpenLibrary();
        });
    }

    // Opens the Extensions window on what the store has for keyword, over the window used last.
    void IExtensionFinder.Find(string keyword) => OpenExtensions(page => page.OpenSearch(keyword));

    string? IExtensionFinder.FindInstalledName(string packageId)
        => ApiApplication.GetResource<PackageManager>().FindLoadedPackage(packageId) is [{ } loaded, ..] ? PackageDisplayNames.Default.GetName(loaded)
            : ApiApplication.GetResource<InstalledPackageRepository>().ExistsPackage(packageId) ? PackageDisplayNames.Default.GetName(packageId)
            : FindPackageOf(packageId) is { } other ? PackageDisplayNames.Default.GetName(other)
            : null;

    // A project names the assembly of what it misses, which can be called otherwise than the package that brings it.
    private string? FindPackageOf(string assembly)
    {
        PackageIdentity[] installed = [.. ApiApplication.GetResource<InstalledPackageRepository>().GetLocalPackages()];
        if (!installed.SequenceEqual(_assemblyPackages.Installed))
        {
            var packages = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var everywhere = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true };
            foreach (PackageIdentity package in installed)
            {
                if (Helper.PackagePathResolver.GetInstalledPath(package) is not { } folder) continue;

                string lib = Path.Combine(folder, "lib");
                if (!Directory.Exists(lib)) continue;

                foreach (string file in Directory.EnumerateFiles(lib, "*.dll", everywhere))
                    packages.TryAdd(Path.GetFileNameWithoutExtension(file), package.Id);
            }

            _assemblyPackages = (installed, packages);
        }

        return _assemblyPackages.Packages.GetValueOrDefault(assembly);
    }

    async Task<string?> IExtensionFinder.FindNameAsync(string packageId, CancellationToken cancellationToken)
    {
        // Several things of one extension ask for it once, and one that closes does not take the answer from the others. After a
        // failure the next one asks again.
        if (!_storePackages.TryGetValue(packageId, out Task<Package?>? request) || request.IsFaulted || request.IsCanceled)
            _storePackages[packageId] = request = AskStoreAsync(packageId);

        try
        {
            Package? package = await request.WaitAsync(cancellationToken);
            return package?.DisplayName.Value is { Length: > 0 } name ? name : package?.Name;
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested && PackageDisplayNames.Default.Find(packageId) is not null)
        {
            // It was on this computer once.
            return PackageDisplayNames.Default.GetName(packageId);
        }
    }

    private async Task<Package?> AskStoreAsync(string packageId)
    {
        try
        {
            return await ApiApplication.GetResource<DiscoverService>().GetPackage(packageId, CancellationToken.None);
        }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    void IExtensionFinder.Show(string packageId)
    {
        if (((IExtensionFinder)this).FindInstalledName(packageId) is not null)
            OpenExtensionsLibrary(checkUpdates: false);
        else if (_storePackages.GetValueOrDefault(packageId) is { IsCompletedSuccessfully: true, Result: { } package })
            OpenExtensions(page => page.OpenPackage(package, version: null));
        else
            OpenExtensions(page => page.OpenSearch(packageId));
    }

    async void IExtensionFinder.CheckForUpdates()
    {
        if (LastUsedWindow is not { } window) return;

        var notifications = window.Services.GetRequiredService<INotificationService>();
        try
        {
            await CheckForUpdatesTask.CheckNowAsync(ApiApplication, window.Services.GetRequiredService<AppUpdateController>(), notifications);
        }
        catch (Exception ex)
        {
            await ex.Handle(notifications);
        }
    }

    private async void OpenExtensions(Action<ExtensionsPage> show)
    {
        if (LastUsedWindow is not { EditorService.Window: { } owner } window || CreateExtensionsPage() is not { } context)
            return;

        var notifications = window.Services.GetRequiredService<INotificationService>();
        try
        {
            if (ToolWindowLauncher.CreateWindow(context.Extension, context, owner, notifications) is not { } extensions)
                return;
            if (extensions is ExtensionsPage page)
                show(page);

            try
            {
                await extensions.ShowDialog(owner);
            }
            finally
            {
                context.Dispose();
            }
        }
        catch (Exception ex)
        {
            await ex.Handle(notifications);
        }
    }
}

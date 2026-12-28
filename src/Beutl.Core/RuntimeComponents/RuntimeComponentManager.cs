using System.Collections.Immutable;
using Beutl.Logging;
using Microsoft.Extensions.Logging;

namespace Beutl.RuntimeComponents;

/// <summary>
/// The software that this process installs while it runs, whether Beutl needs it or an extension does. The settings list it, and the
/// title bar shows what is being installed.
/// </summary>
/// <remarks>The events are raised on threads of the pool.</remarks>
public sealed class RuntimeComponentManager : IDisposable
{
    private static readonly ILogger s_logger = Log.CreateLogger<RuntimeComponentManager>();

    // How long after the start what earlier versions left is removed, so that it does not hold up what the user does first.
    private static readonly TimeSpan s_cleanUpDelay = TimeSpan.FromMinutes(1);

    private readonly string _homeDirectory;
    private readonly Func<HttpMessageHandler> _createHandler;
    private readonly CancellationTokenSource _shutdown = new();
    private ImmutableArray<RuntimeComponentInstaller> _installers = [];
    private volatile bool _isStarted;

    public RuntimeComponentManager()
        : this(BeutlEnvironment.GetHomeDirectoryPath(), static () => new SocketsHttpHandler())
    {
    }

    internal RuntimeComponentManager(string homeDirectory, Func<HttpMessageHandler> createHandler)
    {
        _homeDirectory = homeDirectory;
        _createHandler = createHandler;
        Records = new RuntimeComponentRecords(HomeLayout.GetPath(homeDirectory, HomeLayout.RuntimeComponents));
    }

    /// <summary>One installer for each component that is registered.</summary>
    public IReadOnlyList<RuntimeComponentInstaller> Installers => _installers;

    /// <summary>Raised when a component was registered or is no longer.</summary>
    public event Action? InstallersChanged;

    /// <summary>Raised when the status of one of the installers changed.</summary>
    public event Action<RuntimeComponentInstaller>? StatusChanged;

    /// <summary>Raised when one of the components is there after someone was told that it was not.</summary>
    public event Action<RuntimeComponentInstaller>? Installed;

    internal RuntimeComponentRecords Records { get; }

    internal CancellationToken Shutdown => _shutdown.Token;

    // How long a server may send nothing.
    internal TimeSpan StallTimeout { get; init; } = TimeSpan.FromSeconds(30);

    // Whether Start installs anything. Not in a test that starts the host.
    internal bool AllowsStartupInstallations { get; init; } = true;

    /// <summary>Registers software that Beutl itself needs.</summary>
    /// <exception cref="InvalidOperationException">Another component has the same <see cref="RuntimeComponent.Id"/>.</exception>
    public RuntimeComponentInstaller Register(RuntimeComponent component) => Register(component, owner: null);

    /// <summary>Registers software that an extension needs. It must <see cref="Unregister"/> it when it is unloaded.</summary>
    /// <param name="owner">The extension.</param>
    /// <exception cref="InvalidOperationException">Another component has the same <see cref="RuntimeComponent.Id"/>.</exception>
    public RuntimeComponentInstaller Register(RuntimeComponent component, object? owner)
    {
        ArgumentNullException.ThrowIfNull(component);
        var installer = new RuntimeComponentInstaller(this, component, owner);
        ImmutableInterlocked.Update(ref _installers, installers =>
            installers.Any(other => other.Component.Id == component.Id)
                ? throw new InvalidOperationException($"A component with the id '{component.Id}' is already registered.")
                : installers.Add(installer));
        InstallersChanged?.Invoke();
        if (_isStarted)
            _ = InstallAtStartupAsync(installer);
        return installer;
    }

    /// <summary>Takes a component off the list. An installation of it that is under way is stopped.</summary>
    public void Unregister(RuntimeComponent component)
    {
        if (_installers.FirstOrDefault(installer => ReferenceEquals(installer.Component, component)) is not { } removed)
            return;
        ImmutableInterlocked.Update(ref _installers, installers => installers.Remove(removed));
        removed.Stop();
        InstallersChanged?.Invoke();
    }

    /// <summary>The installer of the component with this <see cref="RuntimeComponent.Id"/>, or null when none is registered.</summary>
    public RuntimeComponentInstaller? Find(string id) => _installers.FirstOrDefault(installer => installer.Component.Id == id);

    // The host has started: what is to be there from the start is installed, and so is what is registered later. Some time after, what
    // earlier versions left is removed.
    internal void Start()
    {
        _isStarted = true;
        foreach (RuntimeComponentInstaller installer in _installers)
            _ = InstallAtStartupAsync(installer);
        _ = Task.Delay(s_cleanUpDelay, Shutdown).ContinueWith(
            _ => CleanUpAsync(Shutdown), Shutdown, TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.Default);
    }

    // Whether the component comes by itself, so that nobody has to be asked to install it.
    internal bool InstallsAtStartup(RuntimeComponent component)
        => _isStarted && AllowsStartupInstallations
            && component.AutoInstall == RuntimeComponentAutoInstall.AtStartup && !Records.IsRemoved(component.Id);

    private async Task InstallAtStartupAsync(RuntimeComponentInstaller installer)
    {
        RuntimeComponent component = installer.Component;
        if (!InstallsAtStartup(component))
            return;
        try
        {
            // Asked here first, as the installer says that it installed what it only finds after a while.
            if (await Task.Run(() => component.FindInstalledAsync(Shutdown), Shutdown).ConfigureAwait(false) is null)
                installer.Start();
        }
        catch (OperationCanceledException) when (Shutdown.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            s_logger.LogWarning(ex, "Could not find out whether {Component} is installed", component.Id);
        }
    }

    internal async Task CleanUpAsync(CancellationToken cancellationToken)
    {
        // Software is in a folder of the home itself or of its extension.
        if (Directory.Exists(_homeDirectory))
            RuntimeComponentFiles.DeleteLeftovers(_homeDirectory, s_logger);
        string extensions = Path.Combine(_homeDirectory, BeutlEnvironment.ExtensionsFolderName);
        try
        {
            if (Directory.Exists(extensions))
            {
                foreach (string directory in Directory.EnumerateDirectories(extensions))
                    RuntimeComponentFiles.DeleteLeftovers(directory, s_logger);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            s_logger.LogWarning(ex, "Could not remove what interrupted installations of extensions left");
        }

        foreach (RuntimeComponentInstaller installer in _installers)
        {
            try
            {
                await installer.Component.CleanUpAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                s_logger.LogWarning(ex, "Could not remove what earlier versions of {Component} left", installer.Component.Id);
            }
        }
    }

    internal HttpMessageHandler CreateHandler() => _createHandler();

    internal RuntimeComponentInstallContext CreateContext(Action<RuntimeComponentProgress> report, bool isReinstall)
        => new(CreateHandler(), report, isReinstall, s_logger) { StallTimeout = StallTimeout };

    internal void OnStatusChanged(RuntimeComponentInstaller installer)
    {
        try
        {
            StatusChanged?.Invoke(installer);
        }
        catch (Exception ex)
        {
            s_logger.LogError(ex, "Something that shows the installation of {Component} failed", installer.Component.Id);
        }
    }

    internal void OnInstalled(RuntimeComponentInstaller installer)
    {
        try
        {
            Installed?.Invoke(installer);
        }
        catch (Exception ex)
        {
            s_logger.LogError(ex, "Something that was told that {Component} is installed failed", installer.Component.Id);
        }
    }

    /// <summary>
    /// Stops the installations that are under way. They remove what they had written, so the caller, which is on its way out, is held up
    /// for a moment to let them.
    /// </summary>
    public void Dispose()
    {
        _shutdown.Cancel();
        foreach (RuntimeComponentInstaller installer in _installers)
            installer.Stop();
    }
}

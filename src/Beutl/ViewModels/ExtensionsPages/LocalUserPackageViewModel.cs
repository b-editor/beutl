using Beutl.Api;
using Beutl.Api.Objects;
using Beutl.Api.Services;
using Beutl.Logging;
using Beutl.Services;
using Microsoft.Extensions.Logging;
using NuGet.Packaging.Core;
using NuGet.Versioning;
using Reactive.Bindings;
using Reactive.Bindings.Extensions;

namespace Beutl.ViewModels.ExtensionsPages;

public sealed class LocalUserPackageViewModel : IUserPackageViewModel
{
    private readonly ILogger _logger = Log.CreateLogger<LocalUserPackageViewModel>();
    private readonly CompositeDisposable _disposables = [];
    private readonly BeutlApiApplication _app;
    private readonly PackageOperationHandler _handler;
    private readonly PackageIdentity _packageIdentity;
    private readonly ReactivePropertySlim<string> _displayName;

    public LocalUserPackageViewModel(LocalPackage package, BeutlApiApplication app, EditorService editorService, ProjectService projectService)
    {
        Package = package;
        _app = app;
        _packageIdentity = new PackageIdentity(package.Name, new NuGetVersion(package.Version));
        _displayName = new ReactivePropertySlim<string>(PackageDisplayNames.Default.GetName(package));
        LogoUrl = new ReactivePropertySlim<string>(string.Empty);

        _handler = new PackageOperationHandler(app, editorService, projectService);

        (CanCancel, IsInstallButtonVisible, IsUpdateButtonVisible, IsUninstallButtonVisible) = PackageButtonStates.Create(
            _handler, package.Name, IsBusy, LatestRelease, _disposables, PackageCompatibility.SupportsCurrentBeutlVersion(package.TargetVersion));

        Install = new AsyncReactiveCommand(IsInstallButtonVisible)
            .WithSubscribe(InstallAsync)
            .DisposeWith(_disposables);

        Update = new AsyncReactiveCommand(IsUpdateButtonVisible)
            .WithSubscribe(UpdateAsync)
            .DisposeWith(_disposables);

        Uninstall = new AsyncReactiveCommand(IsBusy.Inverse())
            .WithSubscribe(UninstallAsync)
            .DisposeWith(_disposables);

        Cancel = new AsyncReactiveCommand()
            .WithSubscribe(CancelAsync)
            .DisposeWith(_disposables);

        Restart = new AsyncReactiveCommand()
            .WithSubscribe(_handler.RestartAsync)
            .DisposeWith(_disposables);
    }

    private Task InstallAsync()
    {
        return StorePageCommand.RunAsync(_handler.Notifications,
            IsBusy, "LocalUserPackage.Install", CancellationToken.None, _logger,
            async _ =>
            {
                StatusText.Value = ExtensionsStrings.Installing;

                using var lease = await _app.Lock.LockAsync();
                await _handler.InstallOrQueueAsync(Package, _logger, CancellationToken.None);
            },
            statusText: StatusText);
    }

    private Task UpdateAsync()
    {
        return StorePageCommand.RunAsync(_handler.Notifications,
            IsBusy, "LocalUserPackage.Update", CancellationToken.None, _logger,
            async _ =>
            {
                if (LatestRelease.Value is not { } release)
                    return;

                using IDisposable? projectsHeld = await _handler.CloseProjectsAsync(CancellationToken.None);
                if (projectsHeld is null)
                    return;

                StatusText.Value = ExtensionsStrings.Updating;
                var packageId = new PackageIdentity(Package.Name, new NuGetVersion(release.Version.Value));

                using var lease = await _app.Lock.LockAsync();
                if (!await _handler.EnsureProjectStillClosed(projectsHeld))
                    return;

                await _handler.UpdateOrQueueAsync(
                    Package.Name,
                    packageId,
                    token => _handler.DownloadAndLoadPackage(release, packageId, token),
                    _logger,
                    CancellationToken.None);
            },
            statusText: StatusText);
    }

    private async Task UninstallAsync()
    {
        using Activity? activity = Telemetry.StartActivity("LocalUserPackage.Uninstall");

        try
        {
            IsBusy.Value = true;
            using IDisposable? projectsHeld = await _handler.CloseProjectsAsync(CancellationToken.None);
            if (projectsHeld is null)
                return;

            StatusText.Value = ExtensionsStrings.Uninstalling;

            using var lease = await _app.Lock.LockAsync();
            if (!await _handler.EnsureProjectStillClosed(projectsHeld))
                return;

            if (!await _handler.UnloadPackages(Package.Name))
            {
                throw new Exception("Failed to unload the package. It may still be in use. Uninstallation has been scheduled.");
            }

            if (!await _handler.UninstallSinglePackageAsync(Package.InstalledPath, _packageIdentity))
            {
                PackageNotifications.ScheduledUninstallation(_handler.Notifications, DisplayName.Value);
            }
            else
            {
                PackageNotifications.Uninstalled(_handler.Notifications, DisplayName.Value);
            }
        }
        catch (Exception e)
        {
            activity?.SetStatus(ActivityStatusCode.Error);
            _logger.LogWarning(e, "Immediate uninstall failed, falling back to queue.");
            _handler.Queue.UninstallQueue(_packageIdentity);
            PackageNotifications.ScheduledUninstallation(_handler.Notifications, DisplayName.Value);
        }
        finally
        {
            StatusText.Value = null;
            IsBusy.Value = false;
        }
    }

    private Task CancelAsync()
    {
        return StorePageCommand.RunAsync(_handler.Notifications,
            IsBusy, null, CancellationToken.None, _logger,
            _ =>
            {
                _handler.Cancel(_packageIdentity.Id);
                return Task.CompletedTask;
            });
    }

    // Takes the name the store answered with after this row was listed.
    internal void UpdateDisplayName() => _displayName.Value = PackageDisplayNames.Default.GetName(Package);

    public LocalPackage Package { get; }

    public string Name => Package.Name;

    public IReadOnlyReactiveProperty<string> DisplayName => _displayName;

    public IReadOnlyReactiveProperty<string> LogoUrl { get; }

    public string Publisher => Package.Publisher;

    public ReadOnlyReactivePropertySlim<bool> IsInstallButtonVisible { get; }

    public ReadOnlyReactivePropertySlim<bool> IsUninstallButtonVisible { get; }

    public ReadOnlyReactivePropertySlim<bool> IsUpdateButtonVisible { get; }

    public ReactivePropertySlim<Release?> LatestRelease { get; } = new();

    public ReadOnlyReactivePropertySlim<bool> CanCancel { get; }

    public AsyncReactiveCommand Install { get; }

    public AsyncReactiveCommand Update { get; }

    public AsyncReactiveCommand Uninstall { get; }

    public AsyncReactiveCommand Cancel { get; }

    public AsyncReactiveCommand Restart { get; }

    public ReactivePropertySlim<bool> IsBusy { get; } = new();

    public ReactivePropertySlim<string?> StatusText { get; } = new();

    IReadOnlyReactiveProperty<bool> IUserPackageViewModel.IsUpdateButtonVisible => IsUpdateButtonVisible;

    bool IUserPackageViewModel.IsRemote => false;

    public void Dispose()
    {
        _disposables.Dispose();
    }
}

using Beutl.Api;
using Beutl.Api.Objects;
using Beutl.Api.Services;
using Beutl.Logging;
using Beutl.ViewModels.ExtensionsPages;
using Microsoft.Extensions.Logging;
using NuGet.Packaging.Core;
using NuGet.Versioning;

namespace Beutl.Services;

// An extension that is in the profile. One that is not loaded works once Beutl has been started again.
internal sealed record InstalledExtension(PackageIdentity Package, bool IsLoaded, bool WasThere);

internal enum ExtensionObstacle
{
    // A build of it in the sideload folder.
    Sideload,
    // It is installed at the next start.
    PendingInstallation,
    // It is removed at the next start.
    PendingRemoval,
    // Another kind of package with the same ID.
    OtherPackage,
}

// What keeps an extension from being installed until the user takes care of it.
internal sealed class ExtensionObstacleException(ExtensionObstacle obstacle, string packageId, string message) : InvalidOperationException(message)
{
    public ExtensionObstacle Obstacle => obstacle;

    public string PackageId => packageId;
}

// Installs extensions in the running Beutl and its profile for those who are not at its windows: agents and linked computers.
// Nobody is asked to close a project, so an extension never takes the place of another version of it, which throws a
// PackageVersionConflictException. An update and a removal wait for the next start instead, as those of the Extensions window do
// where they cannot be done at once. No other package changes until this is disposed.
internal sealed class ExtensionInstallation : IDisposable
{
    private static readonly ILogger s_logger = Log.CreateLogger<ExtensionInstallation>();
    private readonly BeutlApiApplication _app;
    private readonly bool _isRestricted;
    private readonly IDisposable _lease;
    private readonly InstalledPackageRepository _repository;
    private readonly PackageManager _manager;
    private readonly PackageChangesQueue _queue;
    private readonly PackageInstaller _installer;

    private ExtensionInstallation(BeutlApiApplication app, bool isRestricted, IDisposable lease)
    {
        _app = app;
        _isRestricted = isRestricted;
        _lease = lease;
        _repository = app.GetResource<InstalledPackageRepository>();
        _manager = app.GetResource<PackageManager>();
        _queue = app.GetResource<PackageChangesQueue>();
        _installer = app.GetResource<PackageInstaller>();
    }

    // restrictedMode tells whether Beutl was started without extensions, so that none is loaded now.
    public static async Task<ExtensionInstallation> BeginAsync(
        BeutlApiApplication app, Task<bool> restrictedMode, CancellationToken cancellationToken)
    {
        bool isRestricted = await restrictedMode.WaitAsync(cancellationToken).ConfigureAwait(false);
        IDisposable lease = await app.Lock.LockAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return new ExtensionInstallation(app, isRestricted, lease);
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    public void Dispose() => _lease.Dispose();

    // Null when it is not installed.
    public InstalledExtension? Find(PackageIdentity package)
    {
        _repository.RequireNoReplacement(package);
        LocalPackage[] active = _manager.FindLoadedPackage(package.Id);
        foreach (LocalPackage other in active)
        {
            if (other.SideLoad)
                throw new ExtensionObstacleException(ExtensionObstacle.Sideload, package.Id,
                    $"'{package.Id}' is already loaded from the sideload directory.");
            var loadedId = new PackageIdentity(other.Name, NuGetVersion.Parse(other.Version));
            if (!package.Equals(loadedId))
                throw new PackageVersionConflictException(loadedId);
        }
        // A sideload waiting for its load decision would load beside a profile copy installed now.
        if (_manager.GetSideLoadPackages().Any(other =>
                StringComparer.OrdinalIgnoreCase.Equals(other.Name, package.Id)))
        {
            throw new ExtensionObstacleException(ExtensionObstacle.Sideload, package.Id,
                $"'{package.Id}' is already side-loaded in the sideload directory.");
        }
        if (!_repository.GetProfilePackages().Contains(package) || PackageManager.ReadInstalledPackage(package) is not { } installedPackage)
            return null;
        if (installedPackage.Tags.GetPackageKind() != PackageKind.Extension)
            throw new ExtensionObstacleException(ExtensionObstacle.OtherPackage, package.Id, $"'{package.Id}' is not an extension package.");
        // A queued uninstall would remove this version at the next launch, so do not report it as settled.
        RequireNoPendingChange(package.Id);
        return new InstalledExtension(package, IsLoaded: active.Length != 0, WasThere: true);
    }

    public void RequireNoPendingChange(string packageId)
    {
        var (installs, uninstalls) = _queue.GetProfileChanges();
        ExtensionObstacle? pending = installs.Any(IsIt) ? ExtensionObstacle.PendingInstallation
            : uninstalls.Any(IsIt) ? ExtensionObstacle.PendingRemoval
            : null;
        if (pending is { } obstacle)
            throw new ExtensionObstacleException(obstacle, packageId,
                $"There is already a pending change for '{packageId}'. Manage it from Beutl's Extensions window.");

        bool IsIt(PackageIdentity package) => StringComparer.OrdinalIgnoreCase.Equals(package.Id, packageId);
    }

    // The version of the extension in the profile, the newest of several. Null when none is installed.
    public PackageIdentity? FindInstalled(string packageId)
    {
        if (_manager.FindLoadedPackage(packageId).Any(static package => package.SideLoad)
            || _manager.GetSideLoadPackages().Any(package => StringComparer.OrdinalIgnoreCase.Equals(package.Name, packageId)))
        {
            throw new ExtensionObstacleException(ExtensionObstacle.Sideload, packageId,
                $"'{packageId}' is in the sideload directory, whose files Beutl does not change.");
        }

        PackageIdentity? installed = _repository.GetProfilePackages()
            .Where(package => StringComparer.OrdinalIgnoreCase.Equals(package.Id, packageId))
            .MaxBy(static package => package.Version);
        if (installed is not null && PackageManager.ReadInstalledPackage(installed) is { } package
            && package.Tags.GetPackageKind() != PackageKind.Extension)
        {
            throw new ExtensionObstacleException(ExtensionObstacle.OtherPackage, packageId, $"'{packageId}' is not an extension package.");
        }

        return installed;
    }

    // Puts the version in the place of the installed one at the next start.
    public void ScheduleUpdate(PackageIdentity package)
    {
        // One that waits already gives way to it.
        _queue.Cancel(package.Id);
        _queue.InstallQueue(package);
    }

    // Removes every version of the extension at the next start.
    public void ScheduleRemoval(string packageId)
    {
        _queue.Cancel(packageId);
        foreach (PackageIdentity package in _repository.GetProfilePackages()
                     .Where(package => StringComparer.OrdinalIgnoreCase.Equals(package.Id, packageId)))
        {
            _queue.UninstallQueue(package);
        }
    }

    // Leaves the extension as it is at the next start. False when nothing was waiting for it.
    public bool CancelScheduledChange(string packageId)
    {
        var (installs, uninstalls) = _queue.GetProfileChanges();
        if (!installs.Concat(uninstalls).Any(package => StringComparer.OrdinalIgnoreCase.Equals(package.Id, packageId)))
            return false;

        _queue.Cancel(packageId);
        return true;
    }

    // Installs the archive of a release of the Store, of a file or of a URL.
    public async Task<InstalledExtension> InstallAsync(Release? release, string? path, Uri? url, CancellationToken cancellationToken)
    {
        string directory = Directory.CreateTempSubdirectory("beutl-extension-install-").FullName;
        try
        {
            ExtensionInstallArchive archive = await _installer.PrepareExtensionArchiveAsync(directory, release, path, url, cancellationToken)
                .ConfigureAwait(false);
            InstalledExtension? alreadyInstalled = null;
            await _installer.TrackInstallOperationAsync(async () =>
            {
                using var fileChanges = await PackageInstaller.LockExtensionInstallAsync(cancellationToken).ConfigureAwait(false);
                alreadyInstalled = Find(archive.Identity);
                if (alreadyInstalled is not null)
                {
                    await PackageInstaller.VerifyExtensionArchiveAsync(archive, cancellationToken).ConfigureAwait(false);
                    return;
                }
                RequireNoPendingChange(archive.Identity.Id);
                await _installer.ResolveExtensionInstallAsync(archive, cancellationToken).ConfigureAwait(false);
                await PackageOperationHandler.ActivateInstalledPackageAsync(_app, archive.Identity, cancellationToken,
                    loadExtension: !_isRestricted, allowReplacement: false).ConfigureAwait(false);
            }).ConfigureAwait(false);
            return alreadyInstalled ?? new InstalledExtension(archive.Identity, IsLoaded: !_isRestricted, WasThere: false);
        }
        finally
        {
            try { Directory.Delete(directory, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                s_logger.LogWarning(ex, "Could not remove extension install staging at {Directory}.", directory);
            }
        }
    }
}

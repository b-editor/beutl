using System.Collections.Concurrent;
using Beutl.Api.Services;
using Beutl.Extensibility;
using Beutl.Logging;
using Beutl.RuntimeComponents;
using Microsoft.Extensions.Logging;

namespace Beutl.Services;

// Remembers the folders below the Beutl home that the extensions have installed software in. It stays when an extension is uninstalled,
// and only this knows then that it is there, for the settings to offer to remove it.
internal sealed class ExtensionComponentRecorder : IDisposable
{
    private static readonly ILogger s_logger = Log.CreateLogger<ExtensionComponentRecorder>();

    private readonly RuntimeComponentManager _components;
    private readonly string _homeDirectory;
    // One look at a component at a time. A look that began before an installation and ended after the next one
    // would put down that nothing is there.
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _looks = new(StringComparer.Ordinal);

    public ExtensionComponentRecorder(RuntimeComponentManager components, string homeDirectory)
    {
        _components = components;
        _homeDirectory = homeDirectory;
        components.InstallersChanged += RecordAll;
        components.Installed += Record;
    }

    public void Dispose()
    {
        _components.InstallersChanged -= RecordAll;
        _components.Installed -= Record;
    }

    private void RecordAll()
    {
        foreach (RuntimeComponentInstaller installer in _components.Installers)
            Record(installer);
    }

    private void Record(RuntimeComponentInstaller installer)
    {
        // Not that of a package that its developer has put into the folder for those: nothing says when it is uninstalled.
        if (installer.Owner is Extension extension && ExtensionGuard.GetPackage(extension) is { SideLoad: false } package)
            _ = Task.Run(() => RecordAsync(installer.Component, package.Name));
    }

    private async Task RecordAsync(RuntimeComponent component, string packageId)
    {
        SemaphoreSlim look = _looks.GetOrAdd(component.Id, static _ => new SemaphoreSlim(1, 1));
        await look.WaitAsync().ConfigureAwait(false);
        try
        {
            RuntimeComponentInfo? info = await component.FindInstalledAsync(CancellationToken.None).ConfigureAwait(false);
            if (info is { Origin: RuntimeComponentOrigin.Beutl, Directory: { } directory }
                // Never the home itself, which the settings would offer to delete.
                && !FilePathComparison.IsSameOrDescendant(directory, _homeDirectory)
                && FilePathComparison.IsSameOrDescendant(_homeDirectory, directory))
            {
                _components.Records.Remember(new RuntimeComponentRecord(component.Id, component.DisplayName, packageId, Path.GetFullPath(directory)));
            }
            else
            {
                _components.Records.Forget(component.Id);
            }
        }
        catch (Exception ex)
        {
            s_logger.LogWarning(ex, "Could not find out what of {Component} is installed.", component.Id);
        }
        finally
        {
            look.Release();
        }
    }
}

// Software that an extension installed and that stayed when the extension was uninstalled. It can only be removed.
internal sealed class LeftoverComponent(RuntimeComponentRecord record, Action removed) : RuntimeComponent
{
    public override string Id => record.Id;

    public override string DisplayName => record.Name;

    internal override string Purpose => ComponentStrings.ExtensionUninstalled;

    public override RuntimeComponentAutoInstall AutoInstall => RuntimeComponentAutoInstall.Never;

    public override Task<RuntimeComponentInfo?> FindInstalledAsync(CancellationToken cancellationToken)
        => Task.FromResult(Directory.Exists(record.Directory)
            ? new RuntimeComponentInfo(null, record.Directory) { CanInstall = false, IsUnused = true }
            : null);

    public override Task InstallAsync(RuntimeComponentInstallContext context, CancellationToken cancellationToken)
        => throw new NotSupportedException("Its extension is uninstalled.");

    public override async Task UninstallAsync(CancellationToken cancellationToken)
    {
        await RuntimeComponentFiles.DeleteDirectoryAsync(record.Directory, cancellationToken).ConfigureAwait(false);
        removed();
    }
}

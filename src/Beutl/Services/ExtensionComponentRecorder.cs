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
    private readonly Dictionary<string, Task> _pending = new(StringComparer.Ordinal);

    public ExtensionComponentRecorder(RuntimeComponentManager components, string homeDirectory)
    {
        _components = components;
        _homeDirectory = homeDirectory;
        components.InstallersChanged += RecordAll;
        components.Installed += Record;
    }

    internal Action<Func<Task>> Schedule { get; init; } = work => _ = Task.Run(work);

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
        {
            // Reserve the position here. The thread pool can start the callbacks in a different order.
            RuntimeComponent component = installer.Component;
            string packageId = package.Name;
            string id = component.Id;
            var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Task? previous;
            lock (_pending)
            {
                // An installation can outlive unregistration. If another installer owns the ID now, record what that installer's
                // component finds with its package; when none owns it, keep what this installation left for removal.
                if (_components.Find(id) is { } current && current != installer)
                {
                    if (current.Owner is not Extension owner || ExtensionGuard.GetPackage(owner) is not { SideLoad: false } currentPackage)
                        return;
                    component = current.Component;
                    packageId = currentPackage.Name;
                }

                _pending.TryGetValue(id, out previous);
                _pending[id] = completed.Task;
            }

            Schedule(async () =>
            {
                try
                {
                    if (previous != null)
                        await previous.ConfigureAwait(false);
                    await RecordAsync(component, packageId).ConfigureAwait(false);
                }
                finally
                {
                    lock (_pending)
                    {
                        if (_pending[id] == completed.Task)
                            _pending.Remove(id);
                    }

                    completed.SetResult();
                }
            });
        }
    }

    private async Task RecordAsync(RuntimeComponent component, string packageId)
    {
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

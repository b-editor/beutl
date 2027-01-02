using System.Collections.Concurrent;
using Beutl.Api.Services;
using Beutl.Configuration;
using Beutl.Logging;
using Beutl.Services;
using Microsoft.Extensions.Logging;
using NuGet.Packaging.Core;
using NuGet.Versioning;

namespace Beutl.Services.StartupTasks;

public sealed class LoadInstalledExtensionTask : StartupTask
{
    private readonly ILogger<LoadInstalledExtensionTask> _logger = Log.CreateLogger<LoadInstalledExtensionTask>();
    private readonly PackageManager _manager;
    private readonly ConcurrentDictionary<string, PackageIdentity> _replaceable = new(StringComparer.OrdinalIgnoreCase);

    public LoadInstalledExtensionTask(PackageManager manager, Startup startup)
    {
        _manager = manager;

        Task = Task.Run(async () =>
        {
            using (Activity? activity = Telemetry.StartActivity("LoadInstalledExtensionTask"))
            {
                ResolvePackageDependenciesTask resolveTask =
                    startup.GetTask<ResolvePackageDependenciesTask>();
                await resolveTask.Task;

                HashSet<string> failedPackageIds = new(
                    resolveTask.Failures.Select(f => f.Package.Id),
                    StringComparer.OrdinalIgnoreCase);

                CrashRecoveryPromptTask promptTask = startup.GetTask<CrashRecoveryPromptTask>();
                await promptTask.Task;

                if (!promptTask.IsRestrictedMode)
                {
                    activity?.AddEvent(new ActivityEvent("Started loading installed packages."));
                    await LoadInstalledAsync(startup, failedPackageIds, activity);
                    activity?.AddEvent(new ActivityEvent("Finished loading installed packages."));
                }
                else
                {
                    _logger.LogWarning("Running in restricted mode, skipping package loading.");
                }
            }
        });
    }

    public override Task Task { get; }

    public ConcurrentBag<(LocalPackage, Exception)> Failures { get; } = [];

    // The check for updates that began before the extensions loaded. It goes on when loading no longer waits for it.
    internal (Task<(int Staged, IReadOnlyList<PackageUpdate> Remaining)> Check, ExtensionUpdateRound Round)? EarlyCheck { get; private set; }

    // Extensions that failed before any of their code ran, so that an update can take their place while Beutl runs.
    internal IReadOnlyList<PackageIdentity> ReplaceableFailures => [.. _replaceable.Values];

    internal void ForgetReplaceable(PackageIdentity package) => _replaceable.TryRemove(package.Id, out _);

    private async Task LoadInstalledAsync(Startup startup, HashSet<string> failedPackageIds, Activity? activity)
    {
        var operations = startup.CreatePackageOperations();
        NuGetVersion host = NuGetVersion.Parse(BeutlApplication.Version);
        PackageIdentity[] installed = [.. operations.InstalledPackageRepository.GetLocalPackages()
            .OrderBy(p => p.Id, StringComparer.OrdinalIgnoreCase)];
        await PrepareUpdatesAsync(startup, installed, host);

        PreparedPackage? Prepare(LocalPackage package)
        {
            try
            {
                return _manager.Prepare(package);
            }
            catch
            {
                _replaceable[package.Name] = new PackageIdentity(package.Name, NuGetVersion.Parse(package.Version));
                throw;
            }
        }


        // A staged replacement loads in the same position as the original extension. The packages
        // before and after it still prepare in parallel, just as on a launch without updates.
        Task primitives = startup.GetTask<LoadPrimitiveExtensionTask>().Task;
        var batch = new List<LocalPackage>();
        async Task LoadBatchAsync()
        {
            await LoadPackagesAsync(batch, Prepare, primitives, prepared => _manager.Load(prepared), _logger, activity, Failures);
            batch.Clear();
        }

        bool anyUpdated = false;
        foreach (PackageIdentity package in installed)
        {
            if (await operations.TryApplyStagedExtensionUpdateAsync(package, host, LoadBatchAsync))
            {
                anyUpdated = true;
                continue;
            }
            if (PackageManager.ReadInstalledPackage(package) is not { } item) continue;
            if (failedPackageIds.Contains(item.Name))
            {
                _logger.LogWarning("Skipping package {PackageName} due to dependency re-resolution failure.", item.Name);
                _replaceable[package.Id] = package;
                Failures.Add((item, new InvalidOperationException($"Dependency re-resolution failed for package '{item.Name}'.")));
            }
            else
            {
                batch.Add(item);
            }
        }
        await LoadBatchAsync();

        if (anyUpdated)
            startup.Notifications.ShowSuccess(ExtensionsStrings.AutomaticExtensionUpdateCompleted, string.Empty);
    }

    // Gives updates a chance to load on this launch. A download that takes longer goes on in the background, and the
    // check after loading picks it up without keeping a project waiting for the store. After a Beutl upgrade the
    // installed versions are more likely not to load, so startup waits longer.
    private async Task PrepareUpdatesAsync(Startup startup, PackageIdentity[] installed, NuGetVersion host)
    {
        bool appUpdate = startup.IsAppUpgrade;
        if (!startup.Configuration.UpdateConfig.ShouldUpdateExtensions(appUpdate) || !installed.Any(IsExtension)) return;

        var downloading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var round = new ExtensionUpdateRound { Downloading = () => downloading.TrySetResult() };
        Task authentication = startup.GetTask<AuthenticationTask>().Task;
        Task<(int Staged, IReadOnlyList<PackageUpdate> Remaining)> check = Task.Run(async () =>
        {
            await authentication;
            return await _manager.StageExtensionUpdatesAsync(host, appUpdate, CancellationToken.None, installed, round);
        });
        EarlyCheck = (check, round);

        (TimeSpan forCheck, TimeSpan forDownloads) = appUpdate
            ? (TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10))
            : (TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5));
        if (startup.ExtensionUpdateWait is { } wait) (forCheck, forDownloads) = (wait, wait);
        using var done = new CancellationTokenSource();
        try
        {
            await Task.WhenAny(check, downloading.Task, Task.Delay(forCheck, done.Token));
            if (!check.IsCompleted && downloading.Task.IsCompleted)
                await Task.WhenAny(check, Task.Delay(forDownloads, done.Token));
            if (!check.IsCompleted)
                _logger.LogInformation("Continuing startup before all extension updates are ready.");
        }
        finally
        {
            done.Cancel();
        }
    }

    private static bool IsExtension(PackageIdentity package)
    {
        try
        {
            return PackageManager.ReadInstalledPackage(package)?.Tags.GetPackageKind() == PackageKind.Extension;
        }
        catch (Exception)
        {
            // Loading reports it.
            return false;
        }
    }

    // Assemblies load in parallel; Load() then runs after loadAfter, one package at a time in name order.
    internal static async Task LoadPackagesAsync(
        IEnumerable<LocalPackage> packages,
        Func<LocalPackage, PreparedPackage?> prepare,
        Task loadAfter,
        Action<PreparedPackage> load,
        ILogger logger,
        Activity? activity,
        ConcurrentBag<(LocalPackage, Exception)> failures)
    {
        var prepared = new ConcurrentBag<PreparedPackage>();
        Parallel.ForEach(packages, package => TryLoadPackage(package, () =>
        {
            if (prepare(package) is { } result)
                prepared.Add(result);
        }, logger, activity, failures));

        await loadAfter.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        foreach (PreparedPackage package in prepared.OrderBy(item => item.Package.Name, StringComparer.OrdinalIgnoreCase))
        {
            TryLoadPackage(package.Package, () => load(package), logger, activity, failures);
        }
    }

    // A package that fails to load is recorded for the failure report and does not stop the others.
    private static void TryLoadPackage(
        LocalPackage package,
        Action load,
        ILogger logger,
        Activity? activity,
        ConcurrentBag<(LocalPackage, Exception)> failures)
    {
        try
        {
            load();
        }
        catch (Exception e)
        {
            activity?.SetStatus(ActivityStatusCode.Error);
            logger.LogError(e, "Failed to load package: {PackageName}", package.Name);
            failures.Add((package, e));
        }
    }
}

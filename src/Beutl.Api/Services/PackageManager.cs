using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using Beutl.Api.Objects;
using Beutl.Configuration;
using Beutl.Extensibility;
using Beutl.Logging;
using Microsoft.Extensions.Logging;
using NuGet.Frameworks;
using NuGet.Packaging;
using NuGet.Packaging.Core;
using NuGet.Versioning;
using Telemetry = Beutl.Api.Services.PackageManagementActivitySource;

namespace Beutl.Api.Services;

public record LoadedPackageInfo(LocalPackage Package, PluginLoadContext? LoadContext);

// A package whose assemblies are loaded and whose extensions are not created yet.
internal sealed record PreparedPackage(LocalPackage Package, Assembly[] Assemblies, PluginLoadContext? LoadContext, Type[] ExtensionTypes);

public sealed partial class PackageManager : IBeutlApiResource
{
    private readonly InstalledPackageRepository installedPackageRepository;
    private readonly IExtensionRegistry extensionRegistry;
    private readonly ContextCommandManager commandManager;
    private readonly BeutlApiApplication apiApplication;
    private readonly UpdateConfig _updateConfig;
    private readonly ILogger _logger = Log.CreateLogger<PackageManager>();
    private readonly ConcurrentDictionary<int, LoadedPackageInfo> _loadedPackages = new();
    private readonly Dictionary<int, Task<bool>> _unloadOperations = [];
    private readonly HashSet<int> _quarantinedPackages = [];
    private readonly HashSet<int> _loadingPackages = [];
    private readonly object _packageLifecycleGate = new();
    private readonly ExtensionSettingsStore _settingsStore;
    private readonly PackageCompatibility _compatibility = new(new PackageApiCheckCache());

    // The settings store is this home's unless one is given, as a test does that runs several homes in one process.
    internal PackageManager(
        InstalledPackageRepository installedPackageRepository,
        IExtensionRegistry extensionRegistry,
        ContextCommandManager commandManager,
        BeutlApiApplication apiApplication,
        IServiceProvider services, UpdateConfig updateConfig,
        ExtensionSettingsStore? settingsStore = null)
    {
        _settingsStore = settingsStore ?? new ExtensionSettingsStore();
        this.installedPackageRepository = installedPackageRepository;
        this.extensionRegistry = extensionRegistry;
        this.commandManager = commandManager;
        this.apiApplication = apiApplication;
        ExtensionContext = new ExtensionContext(services);
        _updateConfig = updateConfig;
    }

    public IEnumerable<LocalPackage> LoadedPackage => _loadedPackages.Values.Select(x => x.Package);

    internal IExtensionContext ExtensionContext { get; }

    internal IExtensionRegistry ExtensionRegistry => extensionRegistry;

    internal Action? AfterExtensionRegistration { get; set; }

    public ContextCommandManager ContextCommandManager => commandManager;

    public IReadOnlyList<LocalPackage> GetLocalSourcePackages()
    {
        if (!Directory.Exists(Helper.LocalSourcePath))
        {
            return [];
        }

        string[] files = Directory.GetFiles(Helper.LocalSourcePath, "*.nupkg");
        var list = new List<LocalPackage>(files.Length);
        var packages = _loadedPackages.Values;

        foreach (string file in files)
        {
            try
            {
                using FileStream stream = File.OpenRead(file);
                if (Helper.ReadLocalPackageFromNupkgFile(stream) is { } localPackage
                    && !packages.Any(x => StringComparer.OrdinalIgnoreCase.Equals(x.Package.Name, localPackage.Name)))
                {
                    list.Add(localPackage);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Unable to read local package {Path}; continuing with other packages.", file);
            }
        }

        return list;
    }

    public Task<IReadOnlyList<PackageUpdate>> CheckUpdate(CancellationToken cancellationToken)
        => CheckUpdatesForHost(null, cancellationToken);

    internal async Task<IReadOnlyList<PackageUpdate>> CheckUpdatesForHost(NuGetVersion? host, CancellationToken cancellationToken,
        IReadOnlyList<PackageIdentity>? packages = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var (discover, lifetime) = apiApplication.GetResourceWithLifetime<DiscoverService>(cancellationToken);
        using CancellationTokenSource operationCts = lifetime;
        CancellationToken operationToken = operationCts.Token;
        using (Telemetry.ActivitySource.StartActivity("CheckUpdate"))
        {
            packages ??= installedPackageRepository.GetLocalPackages().ToArray();

            // Each package takes a few store requests, so the packages are checked together.
            PackageUpdate?[] updates = await Task.WhenAll(
                    packages.Select(pkg => CheckUpdateOrLogAsync(discover, pkg, host, operationToken)))
                .ConfigureAwait(false);

            operationToken.ThrowIfCancellationRequested();
            return [.. updates.OfType<PackageUpdate>()];
        }
    }

    private async Task<PackageUpdate?> CheckUpdateOrLogAsync(
        DiscoverService discover,
        PackageIdentity pkg,
        NuGetVersion? host,
        CancellationToken cancellationToken)
    {
        string versionStr = pkg.Version.ToString();
        try
        {
            Package remotePackage = await discover
                .GetPackage(pkg.Id, cancellationToken)
                .ConfigureAwait(false);

            PackageUpdate? update = await FindUpdateAsync(remotePackage, pkg.Version, versionStr, cancellationToken, host)
                .ConfigureAwait(false);
            if (update is not null)
            {
                _logger.LogInformation("Update found for package {PackageId}: {OldVersion} -> {NewVersion}", pkg.Id, versionStr, update.NewVersion.Version.Value);
            }

            return update;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex,
                "An exception occurred while checking for package updates. (PackageId: {PackageId})", pkg.Id);
            return null;
        }
    }

    public async Task<PackageUpdate?> CheckUpdate(string name, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var (discover, lifetime) = apiApplication.GetResourceWithLifetime<DiscoverService>(cancellationToken);
        using CancellationTokenSource operationCts = lifetime;
        CancellationToken operationToken = operationCts.Token;
        using (Activity? activity = Telemetry.ActivitySource.StartActivity("CheckUpdate"))
        {

            LocalPackage? pkg = _loadedPackages.Values
                .Select(x => x.Package)
                .FirstOrDefault(v =>
                    !v.SideLoad && StringComparer.OrdinalIgnoreCase.Equals(v.Name, name));
            if (pkg != null)
            {
                string versionStr = pkg.Version;
                var version = new NuGetVersion(versionStr);
                activity?.AddEvent(new("Checking updates"));
                activity?.SetTag("PackageName", pkg.Name);
                activity?.SetTag("Version", versionStr);
                Package remotePackage = await discover
                    .GetPackage(pkg.Name, operationToken)
                    .ConfigureAwait(false);
                activity?.AddEvent(new("Checked updates"));

                PackageUpdate? update = await FindUpdateAsync(remotePackage, version, pkg.Version, operationToken)
                    .ConfigureAwait(false);
                if (update is not null)
                {
                    _logger.LogInformation("Update found for package {PackageName}: {OldVersion} -> {NewVersion}", pkg.Name, versionStr, update.NewVersion.Version.Value);
                    return update;
                }
            }

            operationToken.ThrowIfCancellationRequested();
            return null;
        }
    }

    private static async Task<PackageUpdate?> FindUpdateAsync(
        Package remotePackage,
        NuGetVersion installedVersion,
        string installedVersionText,
        CancellationToken cancellationToken,
        NuGetVersion? host = null)
    {
        NuGetVersion? automaticUpdateHost = remotePackage.Tags.Value.GetPackageKind() == PackageKind.Extension ? host : null;
        Release? release = await remotePackage
            .GetLatestCompatibleReleaseAsync(cancellationToken, installedVersion, automaticUpdateHost)
            .ConfigureAwait(false);
        if (release is null)
            return null;

        // The library displays the installed release; automatic updates only need the candidate.
        Release? oldRelease = host == null
            ? await TryGetReleaseAsync(remotePackage, installedVersionText, cancellationToken).ConfigureAwait(false)
            : null;
        return new PackageUpdate(remotePackage, oldRelease, release);
    }

    private static async Task<Release?> TryGetReleaseAsync(
        Package package,
        string version,
        CancellationToken cancellationToken)
    {
        try
        {
            return await package.GetReleaseAsync(version, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    public Task<IReadOnlyList<LocalPackage>> GetPackages()
    {
        using (Activity? activity = Telemetry.ActivitySource.StartActivity("GetPackages"))
        {
            PackageIdentity[] packages = installedPackageRepository.GetLocalPackages().ToArray();
            activity?.SetTag("PackagesCount", packages.Length);

            return Task.FromResult<IReadOnlyList<LocalPackage>>([.. packages.Select(ReadInstalledPackage).OfType<LocalPackage>()]);
        }
    }

    internal static LocalPackage? ReadInstalledPackage(PackageIdentity package)
    {
        string? directory = Helper.PackagePathResolver.GetInstalledPath(package);
        if (!Directory.Exists(directory)) return null;
        using var reader = new PackageFolderReader(directory);
        return new LocalPackage(reader.NuspecReader) { InstalledPath = directory };
    }

    public IReadOnlyList<LocalPackage> GetSideLoadPackages()
    {
        if (Directory.Exists(Helper.SideLoadsPath))
        {
            string[] items = Directory.GetDirectories(Helper.SideLoadsPath);
            var list = new List<LocalPackage>(items.Length);
            foreach (string item in items)
            {
                string name = Path.GetFileName(item);

                if (File.Exists(Path.Combine(item, $"{name}.dll")))
                {
                    list.Add(new LocalPackage
                    {
                        Name = name,
                        DisplayName = name,
                        InstalledPath = item,
                        SideLoad = true
                    });
                    _logger.LogInformation("Side-loaded package found: {PackageName}", name);
                }
            }

            return list;
        }

        return Array.Empty<LocalPackage>();
    }

    // The newest copy of each development build (b-editor/beutl#5386), loaded at startup without the sideload
    // confirmation: a reload put it there at the request of the user or an agent they work with. A sideload or an
    // installed package of the same name takes precedence.
    public IReadOnlyList<LocalPackage> GetDevelopmentPackages()
    {
        IReadOnlyList<LocalPackage> sideloads = GetSideLoadPackages();
        return
        [
            .. DevelopmentExtensions.GetLatest(DevelopmentExtensions.Root)
                .Where(development => !installedPackageRepository.GetLocalPackages(development.Name).Any()
                                      && !sideloads.Any(package =>
                                          StringComparer.OrdinalIgnoreCase.Equals(package.Name, development.Name)))
        ];
    }

    public Assembly[] Load(LocalPackage package)
        => Prepare(package) is { } prepared ? Load(prepared) : [];

    // Runs no extension code, so packages can be prepared in parallel.
    internal PreparedPackage? Prepare(LocalPackage package)
    {
        using (Activity? activity = Telemetry.ActivitySource.StartActivity("Load"))
        {
            activity?.SetTag("PackageName", package.Name);
            activity?.SetTag("PackageVersion", package.Version);

            // A material or template package ships no lib/ directory, so resolving a target
            // framework for it would throw. Its payload was already copied into the home
            // directory at install time and there is nothing to load here.
            if (package.Tags.GetPackageKind() != PackageKind.Extension)
            {
                activity?.SetTag("AssemblyCount", 0);
                return null;
            }

            if (package.InstalledPath == null)
            {
                var packageId = new PackageIdentity(package.Name, NuGetVersion.Parse(package.Version));
                package.InstalledPath = Helper.PackagePathResolver.GetInstallPath(packageId);
            }

            (Assembly[] Assemblies, PluginLoadContext LoadContext) result = !package.SideLoad
                ? Load(package, package.InstalledPath)
                : SideLoad(package, package.InstalledPath);

            activity?.AddEvent(new ActivityEvent("Assemblies loaded"));
            activity?.SetTag("AssemblyCount", result.Assemblies.Length);

            try
            {
                // Strict on purpose: GetExportedTypes throws on an unresolvable type so a broken plugin
                // fails the load and rolls back instead of registering with extensions silently skipped.
                // Unload stays lenient (GetLoadableTypes) since cleanup must proceed regardless.
                return new PreparedPackage(
                    package,
                    result.Assemblies,
                    result.LoadContext,
                    [.. result.Assemblies.SelectMany(assembly => assembly.GetExportedTypes())]);
            }
            catch
            {
                TryUnloadLoadContext(package.Name, result.LoadContext);
                throw;
            }
        }
    }

    // Creates the extensions and calls their Load; callers load one package at a time.
    internal Assembly[] Load(PreparedPackage prepared)
    {
        using (Activity? activity = Telemetry.ActivitySource.StartActivity("LoadExtensions"))
        {
            activity?.SetTag("PackageName", prepared.Package.Name);
            return LoadExtensionsAndRegister(
                activity,
                prepared.Package,
                prepared.Assemblies,
                prepared.LoadContext,
                prepared.ExtensionTypes);
        }
    }

    private (Assembly[] Assemblies, PluginLoadContext LoadContext) Load(LocalPackage package, string installedPath)
    {
        using var reader = new PackageFolderReader(installedPath);
        (string mainDirectory, string[] asmFiles) = GetCompatibleAssemblyPaths(package, installedPath, reader);

        var loadContext = new PluginLoadContext(mainDirectory, reader);
        Assembly[] assemblies = new Assembly[asmFiles.Length];

        int index = 0;
        foreach (string asmFile in asmFiles)
        {
            assemblies[index++] = loadContext.LoadFromAssemblyPath(asmFile);
        }

        return (assemblies, loadContext);
    }

    internal void CheckInstalledExtensionCompatibility(LocalPackage package)
    {
        using var reader = new PackageFolderReader(package.InstalledPath!);
        GetCompatibleAssemblyPaths(package, package.InstalledPath!, reader);
    }

    private (string Directory, string[] Assemblies) GetCompatibleAssemblyPaths(
        LocalPackage package, string installedPath, PackageFolderReader reader)
    {
        NuGetFramework framework = Helper.GetFrameworkName();
        NuGetFramework nearest = Helper.FrameworkReducer
            .GetNearest(framework, reader.GetLibItems().Select(x => x.TargetFramework))
            ?? Helper.FrameworkReducer.GetNearest(framework, reader.GetPackageDependencies().Select(x => x.TargetFramework))
            ?? throw new Exception("Unknown Framework");
        string directory = Path.Combine(installedPath, "lib", nearest.ToString());
        string[] assemblies = Directory.GetFiles(directory, "*.dll");
        // Extensions load in assembly order, and file systems list files in different orders.
        Array.Sort(assemblies, StringComparer.Ordinal);
        EnsureCompatible(package, directory, reader, assemblies);
        return (directory, assemblies);
    }

    private (Assembly[] Assemblies, PluginLoadContext LoadContext) SideLoad(LocalPackage package, string installedPath)
    {
        string mainDirectory = Path.Combine(installedPath);
        string name = Path.GetFileName(mainDirectory);
        string asmFile = Path.Combine(mainDirectory, $"{name}.dll");
        EnsureCompatible(package, mainDirectory, null, [asmFile]);

        var loadContext = new PluginLoadContext(mainDirectory);
        return ([loadContext.LoadFromAssemblyPath(asmFile)], loadContext);
    }

    // Runs before anything loads; references to assemblies that the package brings itself are not checked.
    private void EnsureCompatible(LocalPackage package, string mainDirectory, PackageFolderReader? reader, string[] assemblies)
    {
        _compatibility.EnsureCompatible(package, assemblies, () => PackageCompatibility.HostAssemblies(
            assemblies.Select(Path.GetFileNameWithoutExtension).OfType<string>()
                .Concat(new PluginDependencyResolver(mainDirectory, reader).AssemblyNames)));
    }

    // The load context of a loaded package; null for one not loaded, or loaded into the default context.
    internal PluginLoadContext? GetLoadContext(LocalPackage package)
        => _loadedPackages.TryGetValue(package.LocalId, out LoadedPackageInfo? info) ? info.LoadContext : null;

    public LocalPackage[] FindLoadedPackage(string name)
    {
        return [.. _loadedPackages.Values
            .Select(x => x.Package)
            .Where(x => StringComparer.OrdinalIgnoreCase.Equals(x.Name, name))];
    }
}

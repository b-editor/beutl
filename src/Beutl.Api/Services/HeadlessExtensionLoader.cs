using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Beutl.Extensibility;
using Microsoft.Extensions.Logging;
using NuGet.Packaging;
using NuGet.Packaging.Core;

namespace Beutl.Api.Services;

/// <summary>
/// Loads the <see cref="McpToolExtension"/>s of a profile's installed packages into a process that has no editor, such as
/// the MCP server agents install. Nothing else of a package is created: its other extensions are for the editor. A package
/// or an extension that cannot load here, for example because it needs the editor's UI types, is skipped and logged, and
/// the rest still load.
/// </summary>
internal sealed class HeadlessExtensionLoader : IAsyncDisposable
{
    private static readonly TimeSpan s_drainTimeout = TimeSpan.FromSeconds(5);

    private readonly string _profileDirectory;
    private readonly ExtensionProvider _provider;
    private readonly ExtensionContext _context;
    private readonly ExtensionSettingsStore _settings;
    private readonly PackageAssemblyLoader _assemblies;
    private readonly ILogger _logger;
    private readonly object _gate = new();
    private readonly List<LoadedPackage> _loaded = [];
    private bool _disposed;

    // services are what Extension.Load sees as IExtensionContext.Services.
    public HeadlessExtensionLoader(string profileDirectory, ExtensionProvider provider, IServiceProvider services, ILogger logger)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profileDirectory);
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(logger);
        _profileDirectory = profileDirectory;
        _provider = provider;
        _context = new ExtensionContext(services);
        _logger = logger;
        _settings = new ExtensionSettingsStore(Path.Combine(profileDirectory, "extensionsSettings.json"));
        // The editor's check results name the assemblies of the editor, which this host does not have, so this host keeps
        // its own: one file for both would have each overwrite the other's result for the same package.
        _assemblies = new PackageAssemblyLoader(new PackageCompatibility(
            new PackageApiCheckCache(Path.Combine(profileDirectory, "packageApiChecks.mcp.json"))));
    }

    // Loads the packages the profile has installed, in the order of their names, as the editor does.
    public void LoadInstalledPackages()
    {
        var repository = new InstalledPackageRepository(_profileDirectory);
        var resolver = new PackagePathResolver(Path.Combine(_profileDirectory, "packages"));
        foreach (PackageIdentity identity in repository.GetLocalPackages().OrderBy(package => package.Id, StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                if (PackageManager.ReadInstalledPackage(identity, resolver) is { } package)
                    LoadPackage(package);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Skipping the MCP tools of package {PackageId}: it could not be read.", identity.Id);
            }
        }
    }

    private void LoadPackage(LocalPackage package)
    {
        if (package.Tags.GetPackageKind() != PackageKind.Extension)
            return;

        // A package that never mentions McpToolExtension cannot hold one, so it is not worth loading and checking.
        if (!_assemblies.FindAssemblyPaths(package.InstalledPath).Any(ReferencesMcpToolExtension))
            return;

        PluginLoadContext? loadContext = null;
        var extensions = new List<McpToolExtension>();
        try
        {
            Assembly[] assemblies;
            (assemblies, loadContext) = _assemblies.Load(package, package.InstalledPath);
            foreach (Assembly assembly in assemblies)
            {
                foreach (Type type in FindExtensionTypes(assembly, package))
                {
                    if (TryCreate(type, package) is { } extension)
                        extensions.Add(extension);
                }
            }

            if (extensions.Count == 0)
            {
                Unload(package, loadContext);
                return;
            }

            foreach (McpToolExtension extension in extensions)
                ExtensionGuard.SetPackage(extension, package);
            _provider.AddExtensions(package.LocalId, extensions);
            lock (_gate)
            {
                _loaded.Add(new LoadedPackage(package, loadContext, extensions));
            }

            _logger.LogInformation(
                "Loaded {Count} MCP tool extension(s) of package {PackageId}.", extensions.Count, package.Name);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Skipping the MCP tools of package {PackageId}: it could not be loaded here.", package.Name);
            foreach (McpToolExtension extension in extensions)
                RollBack(extension, unload: true);
            Unload(package, loadContext);
        }
    }

    // The public types that are exported as extensions and derive from McpToolExtension. A type that needs what this host
    // lacks, such as the editor's UI types, cannot load, and the others of the assembly still do.
    private IEnumerable<Type> FindExtensionTypes(Assembly assembly, LocalPackage package)
    {
        Type[] types;
        try
        {
            types = assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException ex)
        {
            _logger.LogInformation(
                "{Count} type(s) of {Assembly} in package {PackageId} cannot load here and are skipped: {Reason}",
                ex.Types.Count(type => type is null), assembly.GetName().Name, package.Name,
                ex.LoaderExceptions.FirstOrDefault()?.Message);
            types = [.. ex.Types.OfType<Type>()];
        }

        foreach (Type type in types)
        {
            bool isExtension;
            try
            {
                isExtension = type.IsVisible
                              && !type.IsAbstract
                              && type.IsAssignableTo(typeof(McpToolExtension))
                              && type.GetCustomAttribute<ExportAttribute>() is not null;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Skipping type {Type} of package {PackageId}: it could not be inspected.", type.FullName, package.Name);
                continue;
            }

            if (isExtension)
                yield return type;
        }
    }

    private McpToolExtension? TryCreate(Type type, LocalPackage package)
    {
        McpToolExtension? extension = null;
        var loadStarted = false;
        try
        {
            extension = (McpToolExtension)Activator.CreateInstance(type)!;
            SetUpSettings(extension);
            loadStarted = true;
            extension.Load(_context);
            return extension;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Skipping extension {Type} of package {PackageId}: it could not be loaded here.", type.FullName, package.Name);
            if (extension is not null)
                RollBack(extension, loadStarted);
            return null;
        }
    }

    // As PackageManager does for an extension of the editor, so that the settings of one are those the editor saved.
    private void SetUpSettings(Extension extension)
    {
        if (extension.Settings is not { } settings)
            return;

        _settings.Restore(extension, settings);
        EventHandler handler = (_, _) => _settings.Save(extension, settings);
        extension.SettingsChangedHandler = handler;
        settings.ConfigurationChanged += handler;
    }

    private void RollBack(Extension extension, bool unload)
    {
        TryCleanUpSettings(extension);
        if (!unload)
            return;

        try
        {
            extension.Unload(_context);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Extension {Type} failed to unload.", extension.GetType().FullName);
        }
    }

    private void TryCleanUpSettings(Extension extension)
    {
        try
        {
            if (extension.Settings is { } settings && extension.SettingsChangedHandler is { } handler)
            {
                settings.ConfigurationChanged -= handler;
                extension.SettingsChangedHandler = null;
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not detach the settings of {Type}.", extension.GetType().FullName);
        }
    }

    private void Unload(LocalPackage package, PluginLoadContext? loadContext)
    {
        if (loadContext is null)
            return;

        try
        {
            loadContext.Unload();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not unload the assemblies of package {PackageId}.", package.Name);
        }
    }

    private static bool ReferencesMcpToolExtension(string path)
    {
        try
        {
            using FileStream stream = File.OpenRead(path);
            using var peReader = new PEReader(stream);
            if (!peReader.HasMetadata)
                return false;

            MetadataReader reader = peReader.GetMetadataReader();
            foreach (TypeReferenceHandle handle in reader.TypeReferences)
            {
                TypeReference reference = reader.GetTypeReference(handle);
                if (reader.StringComparer.Equals(reference.Name, nameof(McpToolExtension))
                    && reader.StringComparer.Equals(reference.Namespace, "Beutl.Extensibility"))
                {
                    return true;
                }
            }

            return false;
        }
        catch (Exception ex) when (ex is IOException or BadImageFormatException or UnauthorizedAccessException)
        {
            // The load itself reports the problem.
            return true;
        }
    }

    // Unloads the extensions once the calls that run in them are done. The process is ending, so the assemblies stay.
    public async ValueTask DisposeAsync()
    {
        LoadedPackage[] loaded;
        lock (_gate)
        {
            if (_disposed)
                return;

            _disposed = true;
            loaded = [.. _loaded];
            _loaded.Clear();
        }

        for (int i = loaded.Length - 1; i >= 0; i--)
        {
            LoadedPackage package = loaded[i];
            try
            {
                ExtensionRemoval removal;
                try
                {
                    removal = _provider.RemoveExtensions(package.Package.LocalId);
                }
                catch (ExtensionRemovalNotificationException ex)
                {
                    removal = ex.Removal;
                }

                await removal.DrainAsync().AsTask().WaitAsync(s_drainTimeout).ConfigureAwait(false);
                for (int j = package.Extensions.Count - 1; j >= 0; j--)
                    RollBack(package.Extensions[j], unload: true);
            }
            catch (TimeoutException)
            {
                _logger.LogWarning(
                    "A tool of package {PackageId} was still running at shutdown, so its extensions were not unloaded.",
                    package.Package.Name);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not unload the extensions of package {PackageId}.", package.Package.Name);
            }
        }
    }

    private sealed record LoadedPackage(LocalPackage Package, PluginLoadContext LoadContext, IReadOnlyList<McpToolExtension> Extensions);
}

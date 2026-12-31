using Beutl.AgentToolkit.Rendering;
using Beutl.Api.Services;
using Beutl.Configuration;
using Beutl.Extensibility;
using Beutl.RuntimeComponents;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Beutl.AgentToolkit.Extensions;

// The tools of extensions in the installed server: those of the packages the profile has installed, which it loads once as
// it starts. A package installed later is listed from the next start of the server. The assemblies of every installed
// extension package load, with or without tools, so that the types a project names resolve; the Packages say which did. The
// encoders of the packages are there for exports.
internal sealed class HeadlessExtensionTools(
    ExtensionToolCatalog catalog,
    IAsyncDisposable? owned = null,
    IReadOnlyList<InstalledExtensionPackage>? packages = null,
    ExtensionProvider? extensions = null) : IAsyncDisposable, IDisposable, IInstalledExtensionPackages, IExtensionEncoders
{
    public ExtensionToolCatalog Catalog => catalog;

    public IReadOnlyList<InstalledExtensionPackage> Packages { get; } = packages ?? [];

    public IReadOnlyList<ControllableEncodingExtension> Encoders => extensions is null ? [] : [.. extensions.GetExtensions<ControllableEncodingExtension>()];

    public static HeadlessExtensionTools Load(
        string profileDirectory,
        GlobalConfiguration configuration,
        Beutl.Services.LibraryService library,
        RuntimeComponentManager components,
        ILoggerFactory? loggers)
    {
        var extensions = new ExtensionProvider(configuration.ExtensionConfig);
        var services = new HeadlessExtensionServices(extensions, components);
        var loader = new HeadlessExtensionLoader(
            profileDirectory, extensions, services, library,
            CreateLogger<HeadlessExtensionLoader>(loggers));
        try
        {
            loader.LoadInstalledPackages();
            // After the packages are loaded, so that the catalog starts with their tools.
            return new HeadlessExtensionTools(
                new ExtensionToolCatalog(
                    extensions, new HeadlessExtensionToolRunner(services),
                    CreateLogger<ExtensionToolCatalog>(loggers)),
                loader,
                [.. loader.Packages.Select(package => new InstalledExtensionPackage(
                    package.Name, package.Version, package.Assemblies, package.Failure))],
                extensions);
        }
        catch
        {
            loader.DisposeAsync().AsTask().GetAwaiter().GetResult();
            throw;
        }
    }

    private static ILogger CreateLogger<T>(ILoggerFactory? loggers)
        => loggers is null ? NullLogger.Instance : loggers.CreateLogger<T>();

    // A host disposed without waiting, as a test's, unloads the extensions the same way.
    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();

    public async ValueTask DisposeAsync()
    {
        catalog.Dispose();
        if (owned is not null)
            await owned.DisposeAsync().ConfigureAwait(false);
    }
}

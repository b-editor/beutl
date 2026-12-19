using Beutl.Api.Services;
using Beutl.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Beutl.AgentToolkit.Extensions;

// The tools of extensions in the installed server: those of the packages the profile has installed, which it loads once as
// it starts. A package installed later is listed from the next start of the server.
internal sealed class HeadlessExtensionTools(ExtensionToolCatalog catalog, IAsyncDisposable? owned = null) : IAsyncDisposable, IDisposable
{
    public ExtensionToolCatalog Catalog => catalog;

    public static HeadlessExtensionTools Load(string profileDirectory, GlobalConfiguration configuration, ILoggerFactory? loggers)
    {
        var extensions = new ExtensionProvider(configuration.ExtensionConfig);
        var services = new HeadlessExtensionServices(extensions);
        var loader = new HeadlessExtensionLoader(
            profileDirectory, extensions, services,
            CreateLogger<HeadlessExtensionLoader>(loggers));
        try
        {
            loader.LoadInstalledPackages();
            // After the packages are loaded, so that the catalog starts with their tools.
            return new HeadlessExtensionTools(
                new ExtensionToolCatalog(
                    extensions, new HeadlessExtensionToolRunner(services),
                    CreateLogger<ExtensionToolCatalog>(loggers)),
                loader);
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

using System.Net;
using Beutl.Api;
using Beutl.Api.Objects;
using Beutl.Api.Services;
using NuGet.Packaging.Core;
using Refit;

namespace Beutl.Services;

// What the extension is called that a project misses, by the ID of its package or the name of its assembly, which is what the
// project has of it.
internal sealed class ExtensionNames(BeutlApiApplication api)
{
    // What the store was asked for since the start. It answers with null for an extension it does not have.
    private readonly Dictionary<string, Task<Package?>> _answers = new(StringComparer.OrdinalIgnoreCase);

    // The package that brings each assembly, read from the disk once for what is installed.
    private (PackageIdentity[] Installed, Dictionary<string, string> Packages) _assemblies = ([], []);

    // Null for one that is not on this computer.
    public string? FindInstalled(string id)
        => api.GetResource<PackageManager>().FindLoadedPackage(id) is [{ } loaded, ..] ? PackageDisplayNames.Default.GetName(loaded)
            : api.GetResource<InstalledPackageRepository>().ExistsPackage(id) ? PackageDisplayNames.Default.GetName(id)
            : FindPackageOf(id) is { } other ? PackageDisplayNames.Default.GetName(other)
            : null;

    // Null for one that the store does not have.
    public async Task<string?> AskStoreAsync(string id, CancellationToken cancellationToken)
    {
        // Several things of one extension ask for it once, and one that closes does not take the answer from the others. After a
        // failure the next one asks again.
        if (!_answers.TryGetValue(id, out Task<Package?>? answer) || answer.IsFaulted || answer.IsCanceled)
            _answers[id] = answer = AskStoreAsync(id);

        try
        {
            Package? package = await answer.WaitAsync(cancellationToken);
            return package?.DisplayName.Value is { Length: > 0 } name ? name : package?.Name;
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested && PackageDisplayNames.Default.Find(id) is not null)
        {
            // It was on this computer once.
            return PackageDisplayNames.Default.GetName(id);
        }
    }

    // What the store had for id, or null while it was not asked.
    public Package? FindAnswer(string id) => _answers.GetValueOrDefault(id) is { IsCompletedSuccessfully: true, Result: var package } ? package : null;

    private async Task<Package?> AskStoreAsync(string id)
    {
        try
        {
            return await api.GetResource<DiscoverService>().GetPackage(id, CancellationToken.None);
        }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private string? FindPackageOf(string assembly)
    {
        PackageIdentity[] installed = [.. api.GetResource<InstalledPackageRepository>().GetLocalPackages()];
        if (!installed.SequenceEqual(_assemblies.Installed))
        {
            var packages = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var everywhere = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true };
            foreach (PackageIdentity package in installed)
            {
                if (Helper.PackagePathResolver.GetInstalledPath(package) is not { } folder) continue;

                string lib = Path.Combine(folder, "lib");
                if (!Directory.Exists(lib)) continue;

                foreach (string file in Directory.EnumerateFiles(lib, "*.dll", everywhere))
                    packages.TryAdd(Path.GetFileNameWithoutExtension(file), package.Id);
            }

            _assemblies = (installed, packages);
        }

        return _assemblies.Packages.GetValueOrDefault(assembly);
    }
}

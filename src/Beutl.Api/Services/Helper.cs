using System.IO.Compression;
using System.Reflection;
using System.Runtime.Versioning;
using NuGet.Common;
using NuGet.Frameworks;
using NuGet.Packaging;
using NuGet.Packaging.Core;
using NuGet.Protocol.Core.Types;
using static Beutl.Api.Services.CoreLibraries;

namespace Beutl.Api.Services;

internal static class Helper
{
    // The source PackageInstaller adds for the extracted packages in InstallPath.
    public const string InstalledPackagesSourceName = "Beutl Installed Packages";

    public static readonly string AppRoot;
    public static readonly string LocalSourcePath;
    public static readonly string InstallPath;
    public static readonly string SideLoadsPath;
    public static readonly PackagePathResolver PackagePathResolver;
    public static readonly FrameworkReducer FrameworkReducer;

    static Helper()
    {
        AppRoot = BeutlEnvironment.GetHomeDirectoryPath();
        LocalSourcePath = Path.Combine(AppRoot, "packageSource");
        InstallPath = BeutlEnvironment.GetPackagesDirectoryPath();
        SideLoadsPath = BeutlEnvironment.GetSideloadsDirectoryPath();

        PackagePathResolver = new PackagePathResolver(InstallPath);

        FrameworkReducer = new FrameworkReducer();
    }

    public static NuGetFramework GetFrameworkName()
    {
        TargetFrameworkAttribute fx = Assembly.GetExecutingAssembly().GetCustomAttribute<TargetFrameworkAttribute>()!;
        TargetPlatformAttribute? platform = Assembly
            .GetExecutingAssembly()
            .GetCustomAttribute<TargetPlatformAttribute>();
        var frameworkName = new FrameworkName(fx.FrameworkName);

        if (platform != null)
        {
            return NuGetFramework.ParseComponents(frameworkName.FullName, platform.PlatformName);
        }

        return NuGetFramework.Parse(frameworkName.FullName);
    }

    public static async Task GetPackageDependencies(
        PackageIdentity package,
        NuGetFramework framework,
        SourceCacheContext cacheContext,
        ILogger logger,
        IEnumerable<SourceRepository> repositories,
        ISet<SourcePackageDependencyInfo> availablePackages,
        IReadOnlyDictionary<string, PackageIdentity>? selectedPackages = null,
        CancellationToken cancellationToken = default,
        bool useCurrentHostLibraries = true
    )
    {
        // Only Beutl's own assemblies are guaranteed to come from a future host.
        if (
            availablePackages.Contains(package)
            || (
                useCurrentHostLibraries
                    ? IncludedInPackageDependencies(package.Id, package.Version)
                    : CoreLibraries.IsBeutlLibrary(package.Id)
            )
        )
            return;
        bool SuppliedByHost(PackageDependency dep) =>
            useCurrentHostLibraries
                ? IncludedInPackageDependencies(dep.Id, dep.VersionRange)
                : CoreLibraries.IsBeutlLibrary(dep.Id);

        foreach (SourceRepository sourceRepository in repositories)
        {
            DependencyInfoResource? dependencyInfoResource = await sourceRepository
                .GetResourceAsync<DependencyInfoResource>(cancellationToken)
                .ConfigureAwait(false);

            if (dependencyInfoResource == null)
                continue;

            SourcePackageDependencyInfo? dependencyInfo;
            try
            {
                dependencyInfo = await dependencyInfoResource
                    .ResolvePackage(package, framework, cacheContext, logger, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (FatalProtocolException) when (sourceRepository.PackageSource.Name == InstalledPackagesSourceName)
            {
                // An unreadable archive in the install folder is a cache miss; another source may have the package.
                continue;
            }

            if (dependencyInfo == null)
                continue;

            if (dependencyInfo.Dependencies.Any(SuppliedByHost))
            {
                dependencyInfo = new SourcePackageDependencyInfo(
                    dependencyInfo,
                    dependencyInfo.Dependencies.Where(x => !SuppliedByHost(x)),
                    dependencyInfo.Listed,
                    dependencyInfo.Source,
                    dependencyInfo.DownloadUri,
                    dependencyInfo.PackageHash
                );
            }

            availablePackages.Add(dependencyInfo);
            foreach (PackageDependency? dependency in dependencyInfo.Dependencies)
            {
                // The selected version is the one installed, in its installed spelling; the edge's minimum may not be.
                PackageIdentity next =
                    selectedPackages?.GetValueOrDefault(dependency.Id) is { } selected
                    && dependency.VersionRange.Satisfies(selected.Version)
                        ? selected
                        : new PackageIdentity(dependency.Id, dependency.VersionRange.MinVersion);
                await GetPackageDependencies(
                        next,
                        framework,
                        cacheContext,
                        logger,
                        repositories,
                        availablePackages,
                        selectedPackages,
                        cancellationToken,
                        useCurrentHostLibraries
                    )
                    .ConfigureAwait(false);
            }

            // The first source that has the package is the one used. Asking the remaining sources
            // only adds requests, which fail when a remote source cannot be reached.
            return;
        }
    }

    public static string GetNupkgFilePath(string packageId, string version)
    {
        return Path.Combine(LocalSourcePath, $"{packageId}.{version}.nupkg");
    }

    // GetInstalledPath keys off the package's .nupkg file, so a directory whose .nupkg was deleted
    // resolves to null even though its extracted files remain. Fall back to the deterministic install
    // path so cleanup still reaches them; callers use Directory.Exists to tell gone from still-there.
    public static string ResolveInstalledDirectory(PackageIdentity package)
    {
        return PackagePathResolver.GetInstalledPath(package) ?? PackagePathResolver.GetInstallPath(package);
    }

    public static LocalPackage? ReadLocalPackageFromNupkgFile(Stream stream)
    {
        using var zip = new ZipArchive(stream);

        ZipArchiveEntry? nuspecEntry = zip.Entries.FirstOrDefault(x =>
            x.Name.EndsWith(".nuspec") && !x.FullName.Contains('/')
        );
        if (nuspecEntry is { })
        {
            using (Stream nuspecStream = nuspecEntry.Open())
            {
                var nuspecReader = new NuspecReader(nuspecStream);

                return new LocalPackage(nuspecReader);
            }
        }

        return null;
    }
}

using System.Diagnostics.CodeAnalysis;
using NuGet.Packaging.Core;

namespace Beutl.Api.Services;

public class PackageUninstallContext
{
    internal PackageUninstallContext(PackageIdentity packageIdentity, string installedPath)
    {
        Id = packageIdentity;
        PackageId = Id.Id;
        Version = Id.Version.ToString();
        InstalledPath = installedPath;
    }

    public PackageIdentity Id { get; }

    [AllowNull]
    internal PackageIdentity[] UnnecessaryPackages { get; init; }

    public string InstalledPath { get; }

    public string PackageId { get; }

    public string Version { get; }

    public long SizeToBeReleased { get; init; }

    internal bool RecheckDependencies { get; init; }

    [AllowNull]
    public IReadOnlyList<string> FailedPackages { get; internal set; }
}

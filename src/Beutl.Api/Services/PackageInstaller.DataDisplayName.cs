using Beutl.Logging;
using Microsoft.Extensions.Logging;

namespace Beutl.Api.Services;

public partial class PackageInstaller
{
    private static readonly ILogger s_displayNameLogger = Log.CreateLogger<PackageInstaller>();

    /// <summary>
    /// The name the store shows for the package whose materials or templates <paramref name="directory"/>
    /// holds, or <see langword="null"/> when no package installed the directory or the store's name for the
    /// package is not known.
    /// </summary>
    /// <remarks>
    /// The directory keeps the package ID as its name, because uninstall and recovery find it by that name.
    /// This is the name to show in its place. <see cref="PackageDisplayNames.Changed"/> tells when it changes.
    /// </remarks>
    internal static string? FindDataPackageDisplayName(string directory)
    {
        try
        {
            string fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
            string? parent = Path.GetDirectoryName(fullPath);
            if (
                parent is null
                || (
                    !IsSameDirectory(parent, BeutlEnvironment.GetTemplatesDirectoryPath())
                    && !IsSameDirectory(parent, BeutlEnvironment.GetMaterialsDirectoryPath())
                )
            )
            {
                return null;
            }

            // A folder of the user's own has no marker. Asking first keeps it from costing an exception per call.
            if (!File.Exists(Path.Combine(fullPath, PayloadOwnerFileName)))
                return null;

            // The same rule that lets the installer replace the directory: a copy the user renamed is theirs.
            PayloadOwner? owner = ReadPayloadOwner(fullPath);
            if (owner is null || !StringComparer.OrdinalIgnoreCase.Equals(owner.Name, Path.GetFileName(fullPath)))
                return null;

            // Not the title in the package's nuspec: the store writes the name of the release there.
            return PackageDisplayNames.Default.Find(owner.Name);
        }
        catch (Exception ex)
        {
            // A name is all that is lost, so an unreadable marker must not break the list that shows it.
            s_displayNameLogger.LogDebug(ex, "Failed to find the package name for {Directory}.", directory);
            return null;
        }
    }

    private static bool IsSameDirectory(string left, string right)
    {
        return string.Equals(
            left,
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(right)),
            OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase
        );
    }
}

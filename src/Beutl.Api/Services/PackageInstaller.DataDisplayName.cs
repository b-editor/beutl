using System.Collections.Concurrent;
using Beutl.Logging;
using Microsoft.Extensions.Logging;
using NuGet.Packaging;
using NuGet.Packaging.Core;
using NuGet.Versioning;

namespace Beutl.Api.Services;

public partial class PackageInstaller
{
    // A version of a package never changes its title, so one read of its nuspec answers every later lookup.
    // An empty string records a package that states no title.
    private static readonly ConcurrentDictionary<string, string> s_dataPackageTitles = new(StringComparer.OrdinalIgnoreCase);

    private static readonly ILogger s_displayNameLogger = Log.CreateLogger<PackageInstaller>();

    /// <summary>
    /// The title of the package whose materials or templates <paramref name="directory"/> holds, or
    /// <see langword="null"/> when no package installed the directory or the package states no title.
    /// </summary>
    /// <remarks>
    /// The directory keeps the package ID as its name, because uninstall and recovery find it by that name.
    /// This is the name to show in its place.
    /// </remarks>
    internal static string? FindDataPackageDisplayName(string directory)
    {
        try
        {
            string fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
            string? parent = Path.GetDirectoryName(fullPath);
            if (parent is null
                || (!IsSameDirectory(parent, BeutlEnvironment.GetTemplatesDirectoryPath())
                    && !IsSameDirectory(parent, BeutlEnvironment.GetMaterialsDirectoryPath())))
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

            string key = $"{owner.Name}/{owner.Version}";
            if (!s_dataPackageTitles.TryGetValue(key, out string? title))
            {
                string installed = Helper.ResolveInstalledDirectory(
                    new PackageIdentity(owner.Name, NuGetVersion.Parse(owner.Version)));
                // Not cached: the extracted package can still appear, as it does while an install is recovered.
                if (!Directory.Exists(installed))
                    return null;

                using var reader = new PackageFolderReader(installed);
                title = reader.NuspecReader.GetTitle()?.Trim() ?? string.Empty;
                s_dataPackageTitles[key] = title;
            }

            return title.Length == 0 ? null : title;
        }
        catch (Exception ex)
        {
            // A name is all that is lost, so an unreadable nuspec must not break the list that shows it.
            s_displayNameLogger.LogDebug(ex, "Failed to read the package title for {Directory}.", directory);
            return null;
        }
    }

    private static bool IsSameDirectory(string left, string right)
    {
        return string.Equals(
            left,
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(right)),
            OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);
    }
}

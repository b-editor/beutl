using Beutl.AgentToolkit.Tools;
using Beutl.Serialization;

namespace Beutl.AgentToolkit.Extensions;

// What open_project says about the objects of a project whose types belong to an installed extension package that this host
// could not use: which package, how many objects, and why.
internal static class InstalledExtensionPackageNotes
{
    // For a package that loaded, a type of it that did not resolve: it may need what the host lacks, such as the editor's UI
    // types, or the installed version may not have it.
    private const string TypeNotLoaded =
        "its types could not be loaded here: they may need the editor's UI types, or this version of the package may not have them";

    // The installed packages that hold the types the written type names (as a $type holds them, "[Assembly]Namespace:Type")
    // name, each with the number of names that are its types. A name of none installed is not counted, and the packages come
    // in the order of their first name.
    public static IReadOnlyList<(InstalledExtensionPackage Package, int Objects)> Find(
        IReadOnlyList<InstalledExtensionPackage> packages,
        IEnumerable<string?> typeNames
    )
    {
        if (packages.Count == 0)
            return [];

        var counts = new List<(InstalledExtensionPackage Package, int Objects)>();
        foreach (string? typeName in typeNames)
        {
            if (FindPackage(packages, typeName) is not { } package)
                continue;

            int index = counts.FindIndex(entry => entry.Package == package);
            if (index < 0)
                counts.Add((package, 1));
            else
                counts[index] = (package, counts[index].Objects + 1);
        }

        return counts;
    }

    // The installed packages that hold the types of the incidents whose type did not resolve, as Find counts them. An
    // incident of another reason, such as an object whose type loaded and whose saved values failed to read, is not put
    // down to its package: it keeps its own reason and message.
    public static IReadOnlyList<(InstalledExtensionPackage Package, int Objects)> FindUnresolved(
        IReadOnlyList<InstalledExtensionPackage> packages,
        IEnumerable<RecoveryIncident> incidents
    )
    {
        return Find(
            packages,
            incidents
                .Where(incident => incident.Reason == nameof(FallbackReason.TypeNotFound))
                .Select(incident => incident.TypeName)
        );
    }

    // The sentence for the packages Find returned, which names each with its version, its objects and why they were not
    // loaded.
    public static string Describe(IEnumerable<(InstalledExtensionPackage Package, int Objects)> found)
    {
        return string.Join(
            "; ",
            found.Select(entry =>
                FormattableString.Invariant(
                    $"{entry.Package.Name} {entry.Package.Version} ({entry.Objects} object(s); {entry.Package.LoadFailure ?? TypeNotLoaded})"
                )
            )
        );
    }

    private static InstalledExtensionPackage? FindPackage(
        IReadOnlyList<InstalledExtensionPackage> packages,
        string? typeName
    )
    {
        // The assembly is in brackets in front of the namespace; a type argument's own brackets come after the type.
        if (typeName is null || typeName.Length < 3 || typeName[0] != '[')
            return null;

        int end = typeName.IndexOf(']');
        if (end < 2)
            return null;

        string assembly = typeName[1..end];
        // The package that brings the assembly holds the type, whichever package's id the assembly's name looks like.
        foreach (InstalledExtensionPackage package in packages)
        {
            if (package.Assemblies.Contains(assembly, StringComparer.OrdinalIgnoreCase))
                return package;
        }

        // A package that could not even be read has no assemblies listed, and is named by its id, which an extension's
        // assembly is named after as a rule.
        foreach (InstalledExtensionPackage package in packages)
        {
            if (
                package.Assemblies.Count == 0
                && string.Equals(package.Name, assembly, StringComparison.OrdinalIgnoreCase)
            )
                return package;
        }

        return null;
    }
}

using System.Text.Json;
using Beutl.Logging;
using Microsoft.Extensions.Logging;
using NuGet.Packaging;
using NuGet.Versioning;

namespace Beutl.Api.Services;

/// <summary>
/// The names to show for packages in place of their IDs: the ones the store has, as it last answered.
/// </summary>
/// <remarks>
/// An installed package does not state the store's name itself. The title in an extension's nuspec is its
/// author's, and the one in a data package's nuspec is whatever the release was called. The names of the
/// installed packages are kept in a file, so that they are still known before the store answers and while it
/// cannot be reached.
/// </remarks>
internal sealed class PackageDisplayNames(string filePath)
{
    private static readonly ILogger s_logger = Log.CreateLogger<PackageDisplayNames>();

    private readonly Lock _gate = new();

    // What the store answered since the process started; null for a package it has no name for.
    private readonly Dictionary<string, string?> _answered = new(StringComparer.OrdinalIgnoreCase);

    private Dictionary<string, string>? _saved;

    public static PackageDisplayNames Default { get; } = new(Path.Combine(Helper.AppRoot, "packageDisplayNames.json"));

    /// <summary>
    /// Raised, on the thread that reported the name, when the name this process knows for an installed package
    /// changes.
    /// </summary>
    public event Action? Changed;

    public string? Find(string packageId)
    {
        lock (_gate)
        {
            return FindCore(packageId);
        }
    }

    /// <summary>
    /// The name to show for a package: the store's, then the title an extension has from its author. Only a
    /// package without either is shown by its ID.
    /// </summary>
    /// <remarks>
    /// The title is read from the extracted package, so this is asked before an uninstall removes it.
    /// </remarks>
    public string GetName(string packageId)
    {
        return Find(packageId) ?? FindTitle(ReadExtracted(packageId)) ?? packageId;
    }

    /// <inheritdoc cref="GetName(string)"/>
    public string GetName(LocalPackage package)
    {
        return Find(package.Name) ?? FindTitle(package) ?? package.Name;
    }

    public void Remember(string packageId, string? displayName)
    {
        string? name = string.IsNullOrWhiteSpace(displayName) ? null : displayName.Trim();
        bool changed;
        lock (_gate)
        {
            // Against the name this process showed, not the file: another process may have saved the new name already.
            changed = FindCore(packageId) != name;
            _answered[packageId] = name;
            if (!SaveIfInstalled(packageId, name))
                return;
        }

        if (changed)
            Changed?.Invoke();
    }

    /// <summary>
    /// Saves the name the store answered with before <paramref name="packageId"/> was installed, so that a
    /// start without the store right after the install knows it.
    /// </summary>
    public void KeepInstalled(string packageId)
    {
        lock (_gate)
        {
            if (_answered.TryGetValue(packageId, out string? name))
                SaveIfInstalled(packageId, name);
        }
    }

    private static string? FindTitle(LocalPackage? package)
    {
        return
            package?.Tags.GetPackageKind() == PackageKind.Extension && !string.IsNullOrWhiteSpace(package.DisplayName)
            ? package.DisplayName
            : null;
    }

    private string? FindCore(string packageId)
    {
        return _answered.TryGetValue(packageId, out string? answered)
            ? answered
            : (_saved ??= Load()).GetValueOrDefault(packageId);
    }

    // False for a package that is not installed. The store lists far more packages than are installed; the
    // file keeps only the ones that are asked about again.
    private bool SaveIfInstalled(string packageId, string? name)
    {
        if (!IsInstalled(packageId))
            return false;

        // Read again, so that a name another process saved in the meantime is kept.
        Dictionary<string, string> saved = Load();
        _saved = saved;
        if (saved.GetValueOrDefault(packageId) != name)
        {
            if (name is null)
                saved.Remove(packageId);
            else
                saved[packageId] = name;
            Save(saved);
        }

        return true;
    }

    private static bool IsInstalled(string packageId)
    {
        return Directory.Exists(Path.Combine(BeutlEnvironment.GetTemplatesDirectoryPath(), packageId))
            || Directory.Exists(Path.Combine(BeutlEnvironment.GetMaterialsDirectoryPath(), packageId))
            || FindExtracted(packageId) is not null;
    }

    private static LocalPackage? ReadExtracted(string packageId)
    {
        try
        {
            if (FindExtracted(packageId) is not { } directory)
                return null;

            using var reader = new PackageFolderReader(directory);
            return new LocalPackage(reader.NuspecReader);
        }
        catch (Exception ex)
        {
            // A name is all that is lost, so an unreadable nuspec must not break what shows it.
            s_logger.LogDebug(ex, "Could not read the extracted package {PackageId}.", packageId);
            return null;
        }
    }

    // The directory the newest version of the package is extracted into, which is named "<ID>.<version>".
    private static string? FindExtracted(string packageId)
    {
        try
        {
            return Directory.Exists(Helper.InstallPath)
                ? Directory
                    .EnumerateDirectories(Helper.InstallPath)
                    .Where(directory => FindVersion(directory) is not null)
                    .MaxBy(FindVersion)
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            s_logger.LogDebug(ex, "Could not list the extracted packages.");
            return null;
        }

        NuGetVersion? FindVersion(string directory)
        {
            string name = Path.GetFileName(directory);
            return
                name.StartsWith(packageId + ".", StringComparison.OrdinalIgnoreCase)
                && NuGetVersion.TryParse(name[(packageId.Length + 1)..], out NuGetVersion? version)
                ? version
                : null;
        }
    }

    private Dictionary<string, string> Load()
    {
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (
                File.Exists(filePath)
                && JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(filePath)) is { } read
            )
            {
                foreach ((string id, string name) in read)
                {
                    if (!string.IsNullOrWhiteSpace(name))
                        names[id] = name;
                }
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            // The store answers again at the next update check, so a lost file costs the names only until then.
            s_logger.LogDebug(ex, "Could not read the saved package names.");
        }

        return names;
    }

    private void Save(Dictionary<string, string> names)
    {
        try
        {
            JsonSerializer.SerializeToNode(names)!.JsonSave(filePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            s_logger.LogDebug(ex, "Could not save the package names.");
        }
    }
}

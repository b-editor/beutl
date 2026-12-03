using System.Text.Json;
using Beutl.Logging;
using Microsoft.Extensions.Logging;

namespace Beutl.Api.Services;

/// <summary>
/// The names the store shows for packages, as it last answered.
/// </summary>
/// <remarks>
/// An installed package states no such name itself: the title in its nuspec is whatever the release was
/// called. The names of the packages that have data installed are kept in a file, so that they are still
/// known before the store answers and while it cannot be reached.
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
    /// Raised, on the thread that reported the name, when the name this process knows for a package that has
    /// data installed changes.
    /// </summary>
    public event Action? Changed;

    public string? Find(string packageId)
    {
        lock (_gate)
        {
            return FindCore(packageId);
        }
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
    /// Saves the name the store answered with before <paramref name="packageId"/> had data installed, so
    /// that a start without the store right after the install knows it.
    /// </summary>
    public void KeepInstalled(string packageId)
    {
        lock (_gate)
        {
            if (_answered.TryGetValue(packageId, out string? name))
                SaveIfInstalled(packageId, name);
        }
    }

    private string? FindCore(string packageId)
    {
        return _answered.TryGetValue(packageId, out string? answered)
            ? answered
            : (_saved ??= Load()).GetValueOrDefault(packageId);
    }

    // False for a package without installed data. The store lists far more packages than are installed;
    // the file keeps only the ones that are asked about again.
    private bool SaveIfInstalled(string packageId, string? name)
    {
        if (!HasInstalledData(packageId))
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

    private static bool HasInstalledData(string packageId)
    {
        return Directory.Exists(Path.Combine(BeutlEnvironment.GetTemplatesDirectoryPath(), packageId))
               || Directory.Exists(Path.Combine(BeutlEnvironment.GetMaterialsDirectoryPath(), packageId));
    }

    private Dictionary<string, string> Load()
    {
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (File.Exists(filePath)
                && JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(filePath)) is { } read)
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

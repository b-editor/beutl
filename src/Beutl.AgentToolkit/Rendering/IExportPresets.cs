using System.Text.Json;
using System.Text.Json.Nodes;
using Beutl.Configuration;
using Beutl.Models;

namespace Beutl.AgentToolkit.Rendering;

/// <summary>The presets that the user saved in the export panel, which are for the scenes of every project.</summary>
public interface IExportPresets
{
    IReadOnlyList<ExportPreset> List();

    /// <summary>Keeps <paramref name="preset"/>, in place of one with its name.</summary>
    void Save(ExportPreset preset);

    /// <returns>False when there is no preset of that name.</returns>
    bool Delete(string name);
}

/// <summary>
/// The presets in the file of a profile, for a host without the editor. An editor that runs keeps what is changed here when it
/// saves its own presets, and shows it from its next start on.
/// </summary>
internal sealed class ProfileExportPresets(string file) : IExportPresets
{
    public IReadOnlyList<ExportPreset> List()
        => [.. ReadEntries().OfType<JsonObject>().Select(Read).OfType<ExportPreset>()];

    public void Save(ExportPreset preset) => Change(entries =>
    {
        var entry = new JsonObject
        {
            [ExportPresetFormat.EntryExtension] = ExportPresetFormat.SceneOutput,
            [ExportPresetFormat.EntrySettings] = preset.Settings.DeepClone(),
            [ExportPresetFormat.EntryName] = preset.Name,
        };
        int index = Find(entries, preset.Name);
        if (index >= 0) entries[index] = entry;
        else entries.Add((JsonNode)entry);
        return true;
    });

    public bool Delete(string name) => Change(entries =>
    {
        int index = Find(entries, name);
        if (index < 0) return false;

        entries.RemoveAt(index);
        return true;
    });

    private bool Change(Func<JsonArray, bool> change)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        // The lock that the editor takes too, so that neither loses what the other one saves.
        using FileStream? held = ConfigurationFileLock.TryAcquire(file);
        JsonArray entries = ReadEntries();
        if (!change(entries)) return false;

        entries.JsonSave(file);
        return true;
    }

    // Throws for a file that cannot be read, which a save would replace otherwise.
    private JsonArray ReadEntries()
    {
        if (!File.Exists(file)) return [];

        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        return JsonNode.Parse(stream) as JsonArray ?? throw new JsonException($"'{file}' does not hold export presets.");
    }

    private static int Find(JsonArray entries, string name)
    {
        for (int i = 0; i < entries.Count; i++)
        {
            if (entries[i] is JsonObject entry && Read(entry)?.Name == name) return i;
        }

        return -1;
    }

    // Null for one that is not for scenes, or that the export panel does not offer either.
    private static ExportPreset? Read(JsonObject entry)
        => entry.TryGetPropertyValueAsJsonValue(ExportPresetFormat.EntryName, out string? name)
           && entry.TryGetPropertyValueAsJsonValue(ExportPresetFormat.EntryExtension, out string? extension)
           && extension == ExportPresetFormat.SceneOutput
           && entry[ExportPresetFormat.EntrySettings] is JsonObject settings
           && !ExportPresetFormat.IsBuiltIn(name, entry.TryGetPropertyValueAsJsonValue(ExportPresetFormat.EntryKey, out string? key) ? key : null, settings)
            ? new ExportPreset(name, settings)
            : null;
}

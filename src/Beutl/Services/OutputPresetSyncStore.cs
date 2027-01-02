using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Nodes;
using Beutl.Api.Services.SettingsSync;
using Beutl.Editor.Components.OutputTab;
using Beutl.Logging;
using Beutl.Models;
using Microsoft.Extensions.Logging;

namespace Beutl.Services;

// A synced output preset that an edit changed: its value now, or null when it is gone.
internal readonly record struct OutputPresetSyncChange(string Key, JsonObject? Value);

// The output presets as settings sync (#5191) reads and replaces them: the entries of output-presets.json, each as the
// file keeps it, so that a preset this PC cannot load is handled like any other.
//
// Until something shows the presets, the entries are read from and written to the file, and OutputPresetService stays
// unloaded: at startup it would read the file before the extensions that bring some presets' outputs are loaded. Once the
// service is loaded, the entries are its presets in memory.
//
// Which presets sync is decided here: the user's own (one that an earlier version of Beutl made for a platform has a
// PresetKey), and of several with one name the first. The others stay in the file, untouched.
internal sealed class OutputPresetSyncStore
{
    internal const string KeyPrefix = "preset/";

    private const string ExtensionProperty = nameof(OutputPresetItem.Extension);
    private const string JsonProperty = nameof(OutputPresetItem.Json);
    private const string NameProperty = nameof(OutputPresetItem.Name);
    private const string PresetKeyProperty = nameof(OutputPresetItem.PresetKey);
    // An absolute path of the PC a preset was made on with "Convert to preset". Applying a preset ignores it.
    internal const string DestinationFileProperty = "DestinationFile";

    private readonly ILogger _logger = Log.CreateLogger<OutputPresetSyncStore>();
    private readonly string _filePath;
    private OutputPresetService? _service;
    // The synced presets as they were when the service was attached, and after each edit and replacement since.
    private Dictionary<string, JsonObject> _known = new(StringComparer.Ordinal);

    public OutputPresetSyncStore(string filePath)
    {
        _filePath = filePath;
    }

    // The app's presets. OutputPresetService.Instance attaches itself when something loads it.
    public static OutputPresetSyncStore App { get; } = new(
        HomeLayout.GetPath(HomeLayout.OutputPresets));

    // Raised with the synced presets that an edit of the user's changed. Replace does not raise it.
    public event Action<IReadOnlyList<OutputPresetSyncChange>>? Edited;

    internal static string KeyOf(string name) => KeyPrefix + name;

    // The name of the preset a key is for. False for a key this build does not write.
    internal static bool TryGetName(string key, [NotNullWhen(true)] out string? name)
    {
        name = key.StartsWith(KeyPrefix, StringComparison.Ordinal) ? key[KeyPrefix.Length..] : null;
        return name is not null;
    }

    // Whether an entry is one of the user's presets, and its name. A platform preset has a PresetKey.
    internal static bool TryGetSyncedName(JsonNode? entry, [NotNullWhen(true)] out string? name)
    {
        name = null;
        return entry is JsonObject preset
               && !(preset[PresetKeyProperty] is JsonValue presetKey && presetKey.TryGetValue(out string? _))
               && preset[NameProperty] is JsonValue value
               && value.TryGetValue(out name)
               && name is not null;
    }

    // Whether a value from the cloud is a preset this build can keep in the file: an extension and its settings, and no
    // PresetKey, which would make a platform preset of it.
    internal static bool IsSyncValue([NotNullWhen(true)] JsonNode? value)
        => value is JsonObject preset
           && preset[ExtensionProperty] is JsonValue extension && extension.TryGetValue(out string? _)
           && preset[JsonProperty] is JsonObject
           && !preset.ContainsKey(PresetKeyProperty);

    // The value an entry syncs as: the entry without its name, which the key has, and without the destination file.
    internal static JsonObject ToSyncValue(JsonObject entry)
    {
        var value = (JsonObject)entry.DeepClone();
        value.Remove(NameProperty);
        // One of the user's presets has no PresetKey, or one that is no text, which IsSyncValue would refuse.
        value.Remove(PresetKeyProperty);
        if (value[JsonProperty] is JsonObject json)
        {
            if (LegacyFileExtension(entry) is { } extension)
                json[ExportPresetFormat.FileExtension] = extension;
            json.Remove(DestinationFileProperty);
        }

        return value;
    }

    // The ending that a preset of an earlier version has only in its destination file, which does not sync. Null for .mp4, which
    // a preset without one is for anyway, and for the former defaults: an ending of their own would make them the user's.
    internal static string? LegacyFileExtension(JsonObject entry)
    {
        if (entry[ExtensionProperty] is not JsonValue output || !output.TryGetValue(out string? type) || type != ExportPresetFormat.SceneOutput
            || entry[JsonProperty] is not JsonObject json || json.ContainsKey(ExportPresetFormat.FileExtension)
            || json[DestinationFileProperty] is not JsonValue destination || !destination.TryGetValue(out string? file)
            || Path.GetExtension(file) is not { Length: > 1 } ending)
        {
            return null;
        }

        if (entry[NameProperty] is JsonValue name && name.TryGetValue(out string? text) && ExportPresetFormat.IsBuiltIn(text, null, json))
            return null;

        ending = ending.ToLowerInvariant();
        return ending == ".mp4" ? null : ending;
    }

    // Whether the entry here is what the synced value says. Earlier versions synced a preset without the ending of its destination file.
    internal static bool IsSyncedAs(JsonObject entry, JsonObject value)
    {
        JsonObject here = ToSyncValue(entry);
        if (SettingsSyncJson.DeepEquals(here, value))
            return true;

        if (value[JsonProperty] is not JsonObject json || json.ContainsKey(ExportPresetFormat.FileExtension) || LegacyFileExtension(entry) is null)
            return false;

        here[JsonProperty]!.AsObject().Remove(ExportPresetFormat.FileExtension);
        return SettingsSyncJson.DeepEquals(here, value);
    }

    // The entry a synced value makes here, with the destination file of the entry it replaces.
    internal static JsonObject ToEntry(string name, JsonObject value, JsonObject? replaced)
    {
        var entry = (JsonObject)value.DeepClone();
        entry[NameProperty] = name;
        if (entry[JsonProperty] is JsonObject json)
        {
            json.Remove(DestinationFileProperty);
            if (replaced?[JsonProperty] is JsonObject local
                && local.TryGetPropertyValue(DestinationFileProperty, out JsonNode? destinationFile))
            {
                json[DestinationFileProperty] = destinationFile?.DeepClone();
            }
        }

        return entry;
    }

    // The presets that sync, by key: of the user's presets with one name, the first.
    internal static Dictionary<string, JsonObject> SyncedPresets(JsonArray entries)
    {
        var presets = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        foreach (JsonNode? entry in entries)
        {
            if (TryGetSyncedName(entry, out string? name))
                presets.TryAdd(KeyOf(name), ToSyncValue((JsonObject)entry!));
        }

        return presets;
    }

    // The file's entries in their order, or null when they could not be read.
    public JsonArray? Read()
    {
        if (_service is { } service)
            return service.ReadEntries();

        try
        {
            if (!File.Exists(_filePath))
                return [];

            using var stream = new FileStream(_filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            return JsonNode.Parse(stream) as JsonArray;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            _logger.LogWarning(ex, "Could not read the output presets for settings sync.");
            return null;
        }
    }

    // Replaces the file's entries, without raising Edited. False, and nothing changes, when they could not be written.
    public bool Replace(JsonArray entries)
    {
        if (_service is { } service)
        {
            if (!service.ReplaceEntries(entries))
                return false;

            _known = SyncedPresets(service.ReadEntries() ?? []);
            return true;
        }

        try
        {
            entries.JsonSave(_filePath);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not write the synced output presets.");
            return false;
        }
    }

    // Makes the loaded service what the store goes through.
    internal void Attach(OutputPresetService service)
    {
        if (ReferenceEquals(_service, service))
            return;

        if (_service is not null)
            throw new InvalidOperationException("The output presets already have a service.");

        _service = service;
        _known = SyncedPresets(service.ReadEntries() ?? []);
        service.Saved += OnSaved;
    }

    // An edit of the user's was saved. What it changed is the difference between the synced presets before and after.
    private void OnSaved()
    {
        try
        {
            Dictionary<string, JsonObject> now = SyncedPresets(_service?.ReadEntries() ?? []);
            var changes = new List<OutputPresetSyncChange>();
            foreach (string key in _known.Keys)
            {
                if (!now.ContainsKey(key))
                    changes.Add(new OutputPresetSyncChange(key, null));
            }

            foreach ((string key, JsonObject value) in now)
            {
                if (!_known.TryGetValue(key, out JsonObject? before) || !SettingsSyncJson.DeepEquals(before, value))
                    changes.Add(new OutputPresetSyncChange(key, value));
            }

            _known = now;
            if (changes.Count > 0)
                Edited?.Invoke(changes);
        }
        catch (Exception ex)
        {
            // Raised inside the edit, which has saved the presets and must not fail now.
            _logger.LogError(ex, "Could not find what an output preset edit changed for settings sync.");
        }
    }
}

using System.Text.Json.Nodes;
using Beutl.Api.Services.SettingsSync;
using Beutl.Editor.Components.OutputTab;

namespace Beutl.Services;

// What a save of the output presets writes once another Beutl instance on the same home has written the file since
// this one last read or wrote it (#5235): the file's entries, with this instance's edit applied to them.
//
// The presets have no operations to replay: the view changes the list and then saves. So the edit is the difference
// between the baseline, memory's entries when this instance last read or wrote the file, and memory's entries now.
// An entry has no identity either, and names repeat, so an entry is found in the file by its content.
internal static class OutputPresetFileMerge
{
    private const string JsonProperty = nameof(OutputPresetItem.Json);
    private const string NameProperty = nameof(OutputPresetItem.Name);
    private const string PresetKeyProperty = nameof(OutputPresetItem.PresetKey);

    // The file's entries after the edit that made memory of the baseline. Every entry the edit does not touch stays
    // as the file has it, and where the file has it.
    public static JsonArray Apply(JsonArray file, JsonArray baseline, JsonArray memory)
    {
        // An entry both have is not part of the edit, wherever it is: a new order is not written to the file.
        bool[] kept = new bool[baseline.Count];
        bool[] known = new bool[memory.Count];
        // The entries at one index are paired first, so that of several equal ones the one that changed is told.
        for (int i = 0; i < Math.Min(baseline.Count, memory.Count); i++)
        {
            kept[i] = known[i] = SettingsSyncJson.DeepEquals(baseline[i], memory[i]);
        }

        for (int j = 0; j < memory.Count; j++)
        {
            if (known[j]) continue;

            for (int i = 0; i < baseline.Count; i++)
            {
                if (!kept[i] && SettingsSyncJson.DeepEquals(baseline[i], memory[j]))
                {
                    kept[i] = known[j] = true;
                    break;
                }
            }
        }

        var entries = new List<JsonNode?>(file.Count + memory.Count);
        foreach (JsonNode? entry in file)
        {
            entries.Add(entry?.DeepClone());
        }

        for (int i = 0; i < baseline.Count; i++)
        {
            if (kept[i]) continue;

            JsonNode old = baseline[i]!;
            // Where the other instance made the same edit, the file has the entry only as often as memory still does,
            // and what is left of it there is an entry this instance keeps.
            int index = Count(entries, old) > Count(memory, old) ? IndexOf(entries, old) : -1;
            if (index >= 0)
            {
                entries.RemoveAt(index);
            }

            // An entry that is gone and one that is new at the same index are one preset that changed, as a rename
            // leaves them. It keeps its place in the file.
            if (i >= memory.Count || known[i]) continue;

            known[i] = true;
            JsonNode changed = memory[i]!;
            if (Has(entries, memory, changed)) continue;

            if (index >= 0)
            {
                entries.Insert(index, changed.DeepClone());
                continue;
            }

            // The file no longer has the preset as this instance knew it. Where the other instance changed it as well,
            // the later save wins and replaces the other's version. Where the other removed it, it comes back as it is
            // here, at the end.
            index = IndexOfOtherVersion(entries, baseline, memory, old, changed);
            if (index >= 0)
            {
                entries[index] = changed.DeepClone();
            }
            else
            {
                entries.Add(changed.DeepClone());
            }
        }

        for (int j = 0; j < memory.Count; j++)
        {
            if (known[j]) continue;

            JsonNode added = memory[j]!;
            if (!Has(entries, memory, added) && !HasPlatformPresetOf(entries, added))
            {
                entries.Add(added.DeepClone());
            }
        }

        return new JsonArray([.. entries]);
    }

    // Where the file has an entry of this instance: the equal one, or else the same preset with another destination.
    private static int IndexOf(List<JsonNode?> entries, JsonNode entry)
    {
        int index = entries.FindIndex(other => SettingsSyncJson.DeepEquals(other, entry));
        return index >= 0 ? index : entries.FindIndex(other => IsSamePreset(other, entry));
    }

    // Whether the file already has an entry as often as memory does. Both instances make the same edit when settings
    // sync brings each the same change, or when both update the platform presets at their start, and the second save
    // must not write the entry again. Counting keeps a preset the user really has twice.
    private static bool Has(List<JsonNode?> entries, JsonArray memory, JsonNode entry)
        => Count(entries, entry) >= Count(memory, entry);

    private static int Count(IEnumerable<JsonNode?> entries, JsonNode entry)
        => entries.Count(other => IsSamePreset(other, entry));

    // A platform preset is one per key, and each instance that finds none at its start creates its own, which differ
    // in the ids of their settings.
    private static bool HasPlatformPresetOf(List<JsonNode?> entries, JsonNode entry)
        => PresetKeyOf(entry) is { } key && entries.Exists(other => PresetKeyOf(other) == key);

    // The entry the other instance made of a preset that this instance changed as well, or -1. Only an entry this
    // instance never had can be one, so no preset it knows is replaced.
    private static int IndexOfOtherVersion(
        List<JsonNode?> entries, JsonArray baseline, JsonArray memory, JsonNode old, JsonNode changed)
    {
        string? key = PresetKeyOf(changed) ?? PresetKeyOf(old);
        string? name = NameOf(old);
        JsonNode? unnamed = name == NameOf(changed) ? null : WithoutName(old);
        return entries.FindIndex(other =>
        {
            if (other is null
                || baseline.Any(entry => IsSamePreset(entry, other))
                || memory.Any(entry => IsSamePreset(entry, other)))
            {
                return false;
            }

            // A platform preset is the one of its key, as the load finds it.
            string? otherKey = PresetKeyOf(other);
            if (key is not null || otherKey is not null) return key == otherKey;

            // One of the user's presets that was renamed here is the entry that differs from it only in its name. One
            // that changed under its name is the entry of that name, which is what settings sync takes a preset by.
            return unnamed is not null
                ? IsSamePreset(WithoutName(other), unnamed)
                : name is not null && NameOf(other) == name;
        });
    }

    // Equal apart from the destination file, a path a preset keeps from the output it was made of. Applying a preset
    // ignores it and settings sync does not carry it, so the instance that made a preset has it with the path, and one
    // that got it from the cloud without.
    private static bool IsSamePreset(JsonNode? left, JsonNode? right)
        => SettingsSyncJson.DeepEquals(left, right)
           || ((HasDestinationFile(left) || HasDestinationFile(right))
               && SettingsSyncJson.DeepEquals(WithoutDestinationFile(left), WithoutDestinationFile(right)));

    private static bool HasDestinationFile(JsonNode? entry)
        => entry is JsonObject preset
           && preset[JsonProperty] is JsonObject json
           && json.ContainsKey(OutputPresetSyncStore.DestinationFileProperty);

    private static JsonNode? WithoutDestinationFile(JsonNode? entry)
    {
        if (!HasDestinationFile(entry)) return entry;

        JsonNode copy = entry!.DeepClone();
        // Settings sync carries the ending in its place.
        if (OutputPresetSyncStore.LegacyFileExtension((JsonObject)entry) is { } extension)
            copy[JsonProperty]![OutputPresetService.FileExtensionKey] = extension;
        copy[JsonProperty]!.AsObject().Remove(OutputPresetSyncStore.DestinationFileProperty);
        return copy;
    }

    private static JsonNode WithoutName(JsonNode entry)
    {
        JsonNode copy = entry.DeepClone();
        (copy as JsonObject)?.Remove(NameProperty);
        return copy;
    }

    private static string? NameOf(JsonNode? entry) => TextOf(entry, NameProperty);

    // As the load reads it: only a key that is text makes a platform preset.
    private static string? PresetKeyOf(JsonNode? entry) => TextOf(entry, PresetKeyProperty);

    private static string? TextOf(JsonNode? entry, string property)
        => entry is JsonObject preset && preset[property] is JsonValue value && value.TryGetValue(out string? text)
            ? text
            : null;
}

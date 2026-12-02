using System.Text.Json;
using System.Text.Json.Nodes;
using Beutl.Configuration;
using Beutl.Logging;
using Microsoft.Extensions.Logging;

namespace Beutl.Api.Services.SettingsSync;

// The "picker-pins" document (#5190): the pinned items of the pickers, each list under the preference key that holds
// it.
//
//   { "schema": 1, "pins": { "FontManager.PinnedItems": ["Noto Sans JP"], "OutputPicker.PinnedPresets": [] } }
//
// A list is ordered and its names have no ids, so it is one value: when two environments change the same list, the
// later sync's list wins. Turning sync on appends the names here that the cloud's list lacks, whatever the choice. A
// name is never resolved here, so one this environment cannot use, such as a font that is not installed, stays in its
// list. The other preferences, such as the pickers' view state and the file browser's favorites, are not in it.
//
// A picker reads its list when it opens and writes the whole list back on a pin or an unpin, so one that is open while
// a sync applies writes the list it opened with.
internal sealed class SettingsSyncPickerPinsDocument : SettingsSyncDocument, ISettingsSyncFileDocument
{
    public const string DocumentName = "picker-pins";

    // The preference keys of the lists, which are the document's keys too. The pickers that own them are in assemblies
    // this one cannot reference, so their names are repeated here.
    internal static readonly IReadOnlyList<string> Keys =
    [
        "FontManager.PinnedItems",
        "LibraryService.PinnedItems",
        "FFmpegEncoder.VideoCodec.PinnedItems",
        "FFmpegEncoder.AudioCodec.PinnedItems",
        "OutputPicker.PinnedProfiles",
        "OutputPicker.PinnedPresets",
    ];

    internal const string PinsProperty = "pins";

    private readonly ILogger _logger = Log.CreateLogger<SettingsSyncPickerPinsDocument>();
    private readonly DefaultPreferences _preferences;

    public SettingsSyncPickerPinsDocument(DefaultPreferences preferences)
    {
        _preferences = preferences;
        preferences.Edited += OnPreferenceEdited;
    }

    public override string Name => DocumentName;

    public override void Dispose() => _preferences.Edited -= OnPreferenceEdited;

    public override JsonObject CaptureLocal()
    {
        var local = new JsonObject();
        foreach (string key in Keys)
            local[key] = ToJson(ReadLocal(key));

        return local;
    }

    public override JsonObject Merge(
        JsonObject? cloud, JsonObject local, IReadOnlyList<SettingsSyncOutboxEntry> pending,
        SettingsSyncMergeContext context)
    {
        JsonObject content = CopyOrCreate(cloud);
        JsonObject pins = GetOrAddObject(content, PinsProperty);

        // Only turning sync on takes names from here; in a regular cycle the cloud's lists are the lists.
        if (context.IsEnabling)
        {
            foreach (string key in Keys)
            {
                // A list a newer build wrote in another form stays as it is.
                if (pins[key] is not (null or JsonArray))
                    continue;

                if (pins[key] is not JsonArray list)
                    pins[key] = list = [];

                HashSet<string> known = new(Names(list), StringComparer.Ordinal);
                foreach (string name in Names(local[key] as JsonArray))
                {
                    if (known.Add(name))
                        list.Add(name);
                }
            }
        }

        foreach (SettingsSyncOutboxEntry entry in pending.OrderBy(entry => entry.Sequence))
        {
            if (entry.Slot != SettingsSyncSlot.Default || !Keys.Contains(entry.Key))
                continue;

            if (entry.Removed)
                pins.Remove(entry.Key);
            else
                pins[entry.Key] = entry.Value?.DeepClone();
        }

        return content;
    }

    public override SettingsSyncApplyResult Apply(
        JsonObject content, SettingsSyncMergeContext context, IReadOnlySet<string> keep)
    {
        try
        {
            if (content[PinsProperty] is not JsonObject pins)
                return SettingsSyncApplyResult.None;

            List<string> applied = [];
            foreach (string key in Keys)
            {
                // The outbox has a newer list of this environment's, or the cloud has none this build can read.
                if (keep.Contains(key) || pins[key] is not JsonArray list)
                    continue;

                string[] names = Names(list);
                if (names.SequenceEqual(ReadLocal(key), StringComparer.Ordinal))
                    continue;

                // As the pickers write it: a JSON array of names, in a string.
                _preferences.SetWithoutNotifying(key, JsonSerializer.Serialize(names));
                applied.Add(key);
            }

            return applied.Count == 0 ? SettingsSyncApplyResult.None : new SettingsSyncApplyResult(applied);
        }
        catch (Exception ex)
        {
            // Such as preferences that cannot be written. Nothing may escape: it would end the cycle before the
            // documents after this one.
            _logger.LogWarning(ex, "Could not apply the synced pinned items.");
            return SettingsSyncApplyResult.None;
        }
    }

    // A file (#5196) keeps the lists as the document does: { "pins": { "FontManager.PinnedItems": ["Noto Sans JP"] } }
    public JsonObject? ExportToFile() => new() { [PinsProperty] = CaptureLocal() };

    public bool IsFilePart(JsonObject part) => part[PinsProperty] is JsonObject;

    // The names here stay, in their order, and the file's names that are not here follow them.
    public IReadOnlyList<SettingsSyncLocalChange>? ImportFromFile(JsonObject part, SettingsSyncFileImportContext context)
    {
        var changes = new List<SettingsSyncLocalChange>();
        JsonObject pins = part[PinsProperty] as JsonObject ?? [];
        foreach (string key in Keys)
        {
            if (pins[key] is not JsonArray list)
                continue;

            string[] local = ReadLocal(key);
            HashSet<string> known = new(local, StringComparer.Ordinal);
            string[] added = [.. Names(list).Where(known.Add)];
            if (added.Length == 0)
                continue;

            // As the pickers write it, and as an apply does: saved, and not raised as an edit, which this returns.
            string[] merged = [.. local, .. added];
            _preferences.SetWithoutNotifying(key, JsonSerializer.Serialize(merged));
            changes.Add(new SettingsSyncLocalChange(key, ToJson(merged)));
        }

        return changes;
    }

    // A write of this process's own, to any preference. An apply writes without raising this.
    private void OnPreferenceEdited(string key)
    {
        try
        {
            if (Keys.Contains(key))
                OnLocalChanged([new SettingsSyncLocalChange(key, ToJson(ReadLocal(key)))]);
        }
        catch (Exception ex)
        {
            // Raised inside Set, which has saved the value and must not fail now.
            _logger.LogError(ex, "Could not record a change of the pinned items for settings sync.");
        }
    }

    // The list the preferences hold under a key. A value that is no JSON array is no list.
    private string[] ReadLocal(string key)
    {
        try
        {
            return Names(JsonNode.Parse(_preferences.Get(key, "[]")) as JsonArray);
        }
        catch (JsonException)
        {
            return [];
        }
    }

    // The names of a list. Anything else in it, which no picker writes, is left out.
    private static string[] Names(JsonArray? list)
        => list is null
            ? []
            : [.. list.Select(item => item is JsonValue value && value.TryGetValue(out string? name) ? name : null).OfType<string>()];

    private static JsonArray ToJson(IEnumerable<string> names) => new([.. names.Select(name => (JsonNode)name)]);
}

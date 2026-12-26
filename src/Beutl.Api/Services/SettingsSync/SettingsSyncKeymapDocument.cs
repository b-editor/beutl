using System.Text.Json.Nodes;
using Beutl.Logging;
using Microsoft.Extensions.Logging;

namespace Beutl.Api.Services.SettingsSync;

// The "keymap" document: the shortcuts the user changed, as keymap.json stores them, on every platform it carries.
//
//   { "schema": 1, "entries": { "<Platform>/<commandId>": ["Ctrl+S", null] } }
//
// The platform is spelled as OSPlatform.ToString(). An entry missing from the cloud was reset on another environment,
// so it is reset here too unless the outbox has it. An entry this build cannot read, or of a platform it does not
// carry, stays in the document as it is and is never applied.
internal sealed class SettingsSyncKeymapDocument : SettingsSyncDocument, ISettingsSyncFileDocument
{
    public const string DocumentName = "keymap";

    private const string EntriesProperty = "entries";

    private readonly ILogger _logger = Log.CreateLogger<SettingsSyncKeymapDocument>();
    private readonly ContextCommandManager _commands;

    // This environment's platform, spelled as OSPlatform.ToString().
    private readonly string _platform;
    private readonly object _gate = new();

    // The saved gestures as this process last saw them, which an edit is told from.
    private Dictionary<string, JsonArray> _lastSeen;

    public SettingsSyncKeymapDocument(ContextCommandManager commands, string platform)
    {
        _commands = commands;
        _platform = platform;
        _lastSeen = Store.GetSyncedOverrides();
        Store.OverridesChanged += OnOverridesChanged;
    }

    public override string Name => DocumentName;

    private ContextCommandSettingsStore Store => _commands.SettingsStore;

    public override void Dispose() => Store.OverridesChanged -= OnOverridesChanged;

    public override JsonObject CaptureLocal()
    {
        var entries = new JsonObject();
        foreach ((string key, JsonArray gestures) in Store.GetSyncedOverrides())
            entries[key] = gestures;

        return entries;
    }

    public override JsonObject Merge(
        JsonObject? cloud,
        JsonObject local,
        IReadOnlyList<SettingsSyncOutboxEntry> pending,
        SettingsSyncMergeContext context
    )
    {
        JsonObject content = CopyOrCreate(cloud);
        JsonObject entries = GetOrAddObject(content, EntriesProperty);

        // Turning sync on with an empty cloud uploads every shortcut here.
        if (context.IsEnabling && cloud is null)
        {
            foreach ((string key, JsonNode? gestures) in local)
                entries[key] = gestures?.DeepClone();
        }
        // Replacing the cloud replaces this platform's shortcuts. Another platform's are another environment's choice,
        // as on a Mac when this is Windows, so they stay, and only what the cloud lacks of them is added.
        else if (context.EnableChoice == SettingsSyncEnableChoice.ReplaceCloud)
        {
            foreach ((string key, _) in entries.ToArray())
            {
                if (IsThisPlatform(key))
                    entries.Remove(key);
            }

            foreach ((string key, JsonNode? gestures) in local)
            {
                if (IsThisPlatform(key) || !entries.ContainsKey(key))
                    entries[key] = gestures?.DeepClone();
            }
        }
        // Using the cloud takes this platform's shortcuts from it when it has some. A cloud with none, as on a Mac after
        // only Windows turned sync on, says nothing about them, so this platform's go up as with an empty cloud.
        else if (
            context.EnableChoice == SettingsSyncEnableChoice.UseCloud
            && !entries.Any(pair => IsThisPlatform(pair.Key))
        )
        {
            foreach ((string key, JsonNode? gestures) in local)
            {
                if (IsThisPlatform(key))
                    entries[key] = gestures?.DeepClone();
            }
        }

        OverlayDefaults(entries, pending, key => ContextCommandSettingsStore.TryParseSyncKey(key, out _, out _));

        return content;
    }

    public override SettingsSyncApplyResult Apply(
        JsonObject content,
        SettingsSyncMergeContext context,
        IReadOnlySet<string> keep
    )
    {
        Dictionary<string, JsonArray> current = Store.GetSyncedOverrides();
        var target = new Dictionary<string, JsonArray>(StringComparer.Ordinal);
        JsonObject entries = content[EntriesProperty] as JsonObject ?? [];
        foreach ((string key, JsonNode? node) in entries)
        {
            if (keep.Contains(key) || !ContextCommandSettingsStore.TryParseSyncKey(key, out _, out _))
                continue;

            if (node is JsonArray gestures && IsReadable(gestures))
                target[key] = (JsonArray)gestures.DeepClone();
            else if (current.TryGetValue(key, out JsonArray? unchanged))
                target[key] = unchanged;
        }

        // The keys the outbox still has stay as they are here.
        foreach (string key in keep)
        {
            if (current.TryGetValue(key, out JsonArray? unchanged))
                target[key] = unchanged;
        }

        string[] changed =
        [
            .. current
                .Keys.Union(target.Keys)
                .Where(key =>
                    !(
                        current.TryGetValue(key, out JsonArray? before)
                        && target.TryGetValue(key, out JsonArray? after)
                        && SettingsSyncJson.DeepEquals(before, after)
                    )
                )
                .Order(StringComparer.Ordinal),
        ];
        if (changed.Length == 0)
            return SettingsSyncApplyResult.None;

        Store.ReplaceSyncedOverrides(target);
        lock (_gate)
            _lastSeen = Store.GetSyncedOverrides();
        _commands.ReapplySavedGestures();
        return new SettingsSyncApplyResult(changed);
    }

    // A file (#5196) keeps the shortcuts of this environment's platform, which its header names:
    //
    //   { "entries": { "<Platform>/<commandId>": ["Ctrl+S", null] } }
    public JsonObject? ExportToFile()
    {
        var entries = new JsonObject();
        foreach ((string key, JsonArray gestures) in Store.GetSyncedOverrides())
        {
            if (IsThisPlatform(key))
                entries[key] = gestures;
        }

        return new JsonObject { [EntriesProperty] = entries };
    }

    public bool IsFilePart(JsonObject part) => part[EntriesProperty] is JsonObject;

    // The file's shortcuts are taken only on the OS it was exported on: another OS has another keyboard, and other
    // defaults. A shortcut changed here that the file does not mention stays as it is.
    public IReadOnlyList<SettingsSyncLocalChange>? ImportFromFile(
        JsonObject part,
        SettingsSyncFileImportContext context
    )
    {
        var changes = new List<SettingsSyncLocalChange>();
        if (!context.IsSameOs)
            return changes;

        Dictionary<string, JsonArray> target = Store.GetSyncedOverrides();
        foreach ((string name, JsonNode? node) in part[EntriesProperty] as JsonObject ?? [])
        {
            if (
                !IsThisPlatform(name)
                || node is not JsonArray gestures
                || !IsReadable(gestures)
                || !ContextCommandSettingsStore.TryParseSyncKey(name, out var platform, out string? command)
            )
            {
                continue;
            }

            // The key as the store spells it, whatever the case of the platform in the file.
            string key = ContextCommandSettingsStore.SyncKey(platform, command);
            if (target.TryGetValue(key, out JsonArray? current) && SettingsSyncJson.DeepEquals(current, gestures))
                continue;

            target[key] = (JsonArray)gestures.DeepClone();
            changes.Add(new SettingsSyncLocalChange(key, gestures.DeepClone()));
        }

        if (changes.Count == 0)
            return changes;

        Store.ReplaceSyncedOverrides(target);
        lock (_gate)
            _lastSeen = Store.GetSyncedOverrides();
        _commands.ReapplySavedGestures();
        return changes;
    }

    // A user's edit: the store raises no event for an apply.
    private void OnOverridesChanged(object? sender, EventArgs e)
    {
        try
        {
            Dictionary<string, JsonArray> current = Store.GetSyncedOverrides();
            Dictionary<string, JsonArray> previous;
            lock (_gate)
            {
                previous = _lastSeen;
                _lastSeen = current;
            }

            var changes = new List<SettingsSyncLocalChange>();
            foreach ((string key, JsonArray gestures) in current)
            {
                if (!(previous.TryGetValue(key, out JsonArray? old) && SettingsSyncJson.DeepEquals(old, gestures)))
                    changes.Add(new SettingsSyncLocalChange(key, gestures.DeepClone()));
            }

            foreach (string key in previous.Keys.Where(key => !current.ContainsKey(key)))
                changes.Add(new SettingsSyncLocalChange(key, null, Removed: true));

            OnLocalChanged(changes);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not record a shortcut change for settings sync.");
        }
    }

    private bool IsThisPlatform(string key) =>
        ContextCommandSettingsStore.TryParseSyncKey(key, out var platform, out _)
        && string.Equals(platform.ToString(), _platform, StringComparison.OrdinalIgnoreCase);

    // keymap.json's form: each slot a gesture or null for one the user cleared.
    private static bool IsReadable(JsonArray gestures) =>
        gestures.All(node => node is null || (node is JsonValue value && value.TryGetValue(out string? _)));
}

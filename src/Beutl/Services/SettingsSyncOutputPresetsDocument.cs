using System.Text.Json.Nodes;
using Beutl.Api.Services.SettingsSync;
using Beutl.Logging;
using Microsoft.Extensions.Logging;

namespace Beutl.Services;

// The "output-presets" document (#5191): the output presets the user made, each as output-presets.json keeps it, under
// its name.
//
//   { "schema": 1, "presets": { "preset/Web 1080p": { "Extension": "[Beutl]…:SceneOutputExtension", "Json": { … } } } }
//
// Not in it: the platform presets, which each PC makes for itself, and a preset's destination file, an absolute path of
// the PC it was made on. Names are not unique in the file: of several presets with one name the first is the synced
// one, and the others stay here untouched.
//
// A preset missing from the cloud was removed on another environment, so it is removed here too unless the outbox has
// it. A rename is a removal and an addition. Turning sync on adds the presets here that the cloud lacks; for a name
// both have, the choice decides. A preset whose extension is not installed here, or that names an encoder or a codec
// this PC lacks, is kept as it is, in the file and in the cloud.
internal sealed class SettingsSyncOutputPresetsDocument : SettingsSyncDocument, ISettingsSyncFileDocument
{
    public const string DocumentName = "output-presets";

    private const string PresetsProperty = "presets";

    private readonly ILogger _logger = Log.CreateLogger<SettingsSyncOutputPresetsDocument>();
    private readonly OutputPresetSyncStore _store;
    // Whether the last capture read the presets of this environment.
    private volatile bool _captured;

    public SettingsSyncOutputPresetsDocument(OutputPresetSyncStore store)
    {
        _store = store;
        store.Edited += OnEdited;
    }

    public override string Name => DocumentName;

    public override void Dispose() => _store.Edited -= OnEdited;

    public override JsonObject CaptureLocal()
    {
        _captured = false;
        var presets = new JsonObject();
        try
        {
            if (_store.Read() is { } entries)
            {
                foreach ((string key, JsonObject value) in OutputPresetSyncStore.SyncedPresets(entries))
                    presets[key] = value;

                _captured = true;
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not read the output presets for settings sync.");
        }

        return presets;
    }

    public override JsonObject Merge(
        JsonObject? cloud, JsonObject local, IReadOnlyList<SettingsSyncOutboxEntry> pending,
        SettingsSyncMergeContext context)
    {
        JsonObject content = CopyOrCreate(cloud);
        JsonObject presets = GetOrAddObject(content, PresetsProperty);

        // Only turning sync on takes presets from here. In a regular cycle a preset the cloud lacks was removed on
        // another environment, and filling it in from here would bring it back.
        if (context.IsEnabling)
        {
            // Turned on without the presets here, the next cycle would take them all for removed and remove them.
            if (!_captured)
                throw new SettingsSyncException(SettingsSyncErrorKind.Unknown, Name);

            // Both choices keep both sides' presets. The choice only settles a name both have.
            bool replace = context.EnableChoice == SettingsSyncEnableChoice.ReplaceCloud;
            foreach ((string key, JsonNode? value) in local)
            {
                if (replace || !presets.ContainsKey(key))
                    presets[key] = value?.DeepClone();
            }
        }

        foreach (SettingsSyncOutboxEntry entry in pending.OrderBy(entry => entry.Sequence))
        {
            if (entry.Slot != SettingsSyncSlot.Default || !OutputPresetSyncStore.TryGetName(entry.Key, out _))
                continue;

            if (entry.Removed)
                presets.Remove(entry.Key);
            else
                presets[entry.Key] = entry.Value?.DeepClone();
        }

        return content;
    }

    public override SettingsSyncApplyResult Apply(
        JsonObject content, SettingsSyncMergeContext context, IReadOnlySet<string> keep)
    {
        try
        {
            if (_store.Read() is not { } current)
                return SettingsSyncApplyResult.None;

            var cloud = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
            // The keys of presets this build cannot read, which stay as they are here.
            var unreadable = new HashSet<string>(StringComparer.Ordinal);
            foreach ((string key, JsonNode? value) in content[PresetsProperty] as JsonObject ?? [])
            {
                if (!OutputPresetSyncStore.TryGetName(key, out _))
                    continue;

                if (OutputPresetSyncStore.IsSyncValue(value))
                    cloud[key] = (JsonObject)value;
                else
                    unreadable.Add(key);
            }

            var next = new JsonArray();
            var changed = new SortedSet<string>(StringComparer.Ordinal);
            // The keys whose preset is here, and of those the ones this apply removes.
            var here = new HashSet<string>(StringComparer.Ordinal);
            var removed = new HashSet<string>(StringComparer.Ordinal);
            var promoted = new List<SettingsSyncLocalChange>();
            foreach (JsonNode? node in current)
            {
                // A platform preset, and anything that is no preset of the user's, stays as it is.
                if (!OutputPresetSyncStore.TryGetSyncedName(node, out string? name))
                {
                    next.Add(node?.DeepClone());
                    continue;
                }

                var entry = (JsonObject)node!;
                string key = OutputPresetSyncStore.KeyOf(name);
                if (!here.Add(key))
                {
                    // A later preset of the name stays here. After the first one's removal it is the first, and so the
                    // synced one: it goes up as this environment's edit, or the next cycle would take it for removed too.
                    if (removed.Remove(key))
                        promoted.Add(new SettingsSyncLocalChange(key, OutputPresetSyncStore.ToSyncValue(entry)));

                    next.Add(entry.DeepClone());
                }
                else if (keep.Contains(key) || unreadable.Contains(key))
                {
                    next.Add(entry.DeepClone());
                }
                else if (!cloud.TryGetValue(key, out JsonObject? value))
                {
                    // Removed on another environment.
                    changed.Add(key);
                    removed.Add(key);
                }
                else if (SettingsSyncJson.DeepEquals(OutputPresetSyncStore.ToSyncValue(entry), value))
                {
                    next.Add(entry.DeepClone());
                }
                else
                {
                    next.Add(OutputPresetSyncStore.ToEntry(name, value, entry));
                    changed.Add(key);
                }
            }

            // Kept and not here: the outbox has its removal.
            foreach ((string key, JsonObject value) in cloud)
            {
                if (!here.Contains(key) && !keep.Contains(key) && OutputPresetSyncStore.TryGetName(key, out string? name))
                {
                    next.Add(OutputPresetSyncStore.ToEntry(name, value, null));
                    changed.Add(key);
                }
            }

            // A file that cannot be written keeps its presets, and the next cycle tries again.
            if (changed.Count == 0 || !_store.Replace(next))
                return SettingsSyncApplyResult.None;

            OnLocalChanged(promoted);
            return new SettingsSyncApplyResult([.. changed]);
        }
        catch (Exception ex)
        {
            // Such as an open preset list failing on the change. Nothing may escape: it would end the cycle before the
            // documents after this one.
            _logger.LogWarning(ex, "Could not apply the synced output presets.");
            return SettingsSyncApplyResult.None;
        }
    }

    // A file (#5196) keeps the user's presets as the document does, so without a preset's destination file:
    //
    //   { "presets": { "preset/Web 1080p": { "Extension": "…", "Json": { … } } } }
    //
    // Null when the presets could not be read.
    public JsonObject? ExportToFile()
    {
        if (_store.Read() is not { } entries)
            return null;

        var presets = new JsonObject();
        foreach ((string key, JsonObject value) in OutputPresetSyncStore.SyncedPresets(entries))
            presets[key] = value;

        return new JsonObject { [PresetsProperty] = presets };
    }

    public bool IsFilePart(JsonObject part) => part[PresetsProperty] is JsonObject;

    // The file's presets are added to those here, and one whose name is here takes the file's version in its place,
    // with the destination file it had here. None here is removed. A preset this build cannot read is skipped. Null
    // when the presets could not be read or written.
    public IReadOnlyList<SettingsSyncLocalChange>? ImportFromFile(JsonObject part, SettingsSyncFileImportContext context)
    {
        if (_store.Read() is not { } current)
            return null;

        var imported = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        foreach ((string key, JsonNode? value) in part[PresetsProperty] as JsonObject ?? [])
        {
            // As the document keeps a preset: a destination file that a file names all the same is not taken.
            if (OutputPresetSyncStore.TryGetName(key, out string? name) && OutputPresetSyncStore.IsSyncValue(value))
            {
                imported[key] = OutputPresetSyncStore.ToSyncValue(
                    OutputPresetSyncStore.ToEntry(name, (JsonObject)value, null));
            }
        }

        var next = new JsonArray();
        var changes = new List<SettingsSyncLocalChange>();
        var here = new HashSet<string>(StringComparer.Ordinal);
        foreach (JsonNode? node in current)
        {
            // A platform preset, anything that is no preset of the user's, and a later preset of a name, which is not
            // the synced one, stay as they are.
            if (!OutputPresetSyncStore.TryGetSyncedName(node, out string? name)
                || !here.Add(OutputPresetSyncStore.KeyOf(name))
                || !imported.TryGetValue(OutputPresetSyncStore.KeyOf(name), out JsonObject? value)
                || SettingsSyncJson.DeepEquals(OutputPresetSyncStore.ToSyncValue((JsonObject)node!), value))
            {
                next.Add(node?.DeepClone());
                continue;
            }

            next.Add(OutputPresetSyncStore.ToEntry(name, value, (JsonObject)node!));
            changes.Add(new SettingsSyncLocalChange(OutputPresetSyncStore.KeyOf(name), value.DeepClone()));
        }

        foreach ((string key, JsonObject value) in imported)
        {
            if (here.Contains(key) || !OutputPresetSyncStore.TryGetName(key, out string? name))
                continue;

            next.Add(OutputPresetSyncStore.ToEntry(name, value, null));
            changes.Add(new SettingsSyncLocalChange(key, value.DeepClone()));
        }

        if (changes.Count == 0)
            return changes;

        // As an apply replaces them: saved and shown, and not raised as an edit, which this returns.
        return _store.Replace(next) ? changes : null;
    }

    // An edit of the user's presets. An apply replaces them without raising this.
    private void OnEdited(IReadOnlyList<OutputPresetSyncChange> changes)
    {
        try
        {
            OnLocalChanged(
            [
                .. changes.Select(change => new SettingsSyncLocalChange(change.Key, change.Value, Removed: change.Value is null)),
            ]);
        }
        catch (Exception ex)
        {
            // Raised inside the edit, which has saved the presets and must not fail now.
            _logger.LogError(ex, "Could not record an output preset change for settings sync.");
        }
    }
}

using System.Text.Json.Nodes;
using Beutl.Api.Services.SettingsSync;
using Beutl.Editor.Components.DockLayoutTab;
using Beutl.Logging;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Beutl.Editor.Components.SettingsSync;

// The "dock-layouts" document (#5191): the dock layout presets, each as dock-layout-presets.json keeps it, under its
// name as the store compares names: trimmed, and whatever the case.
//
//   { "schema": 1, "presets": { "preset/EDITING": { "Name": "Editing", "Layout": { … } } } }
//
// A preset missing from the cloud was removed on another environment, so it is removed here too unless the outbox has
// it. A rename is a removal and an addition. Turning sync on adds the presets here that the cloud lacks; for a name
// both have, the choice decides. A layout travels whole: the positions and sizes of its floating windows, and the tabs
// of extensions that are not installed here, which applying a layout skips. A preset this build cannot read stays in
// the document as it is and is never applied.
internal sealed class SettingsSyncDockLayoutsDocument : SettingsSyncDocument, ISettingsSyncFileDocument
{
    public const string DocumentName = "dock-layouts";

    private const string PresetsProperty = "presets";
    private const string KeyPrefix = "preset/";

    private readonly ILogger _logger = Log.CreateLogger<SettingsSyncDockLayoutsDocument>();
    private readonly DockLayoutPresetService _service;
    // Whether the last capture had every preset of this environment.
    private volatile bool _captured;

    public SettingsSyncDockLayoutsDocument(DockLayoutPresetService service)
    {
        _service = service;
        service.Edited += OnEdited;
    }

    public override string Name => DocumentName;

    // The key of a preset: its name as DockLayoutPresetService.Find compares names.
    internal static string KeyOf(string name) => KeyPrefix + name.Trim().ToUpperInvariant();

    public override void Dispose() => _service.Edited -= OnEdited;

    public override JsonObject CaptureLocal()
    {
        var presets = new JsonObject();
        foreach (DockLayoutPresetItem item in _service.Items)
        {
            // Of two presets under one key, as a file edited by hand can have, the first is the synced one.
            string key = KeyOf(item.Name.Value);
            if (!presets.ContainsKey(key))
                presets[key] = DockLayoutPresetItem.ToJson(item);
        }

        // A store that could not be read has presets this process does not know.
        _captured = _service.IsRestored;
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
            if (entry.Slot != SettingsSyncSlot.Default || !IsKey(entry.Key))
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
            // A store that could not be read is not written, and the presets here are not all it has.
            if (!_service.IsRestored)
                return SettingsSyncApplyResult.None;

            var cloud = new Dictionary<string, DockLayoutPresetItem>(StringComparer.Ordinal);
            // The keys of presets this build cannot read, which stay as they are here.
            var unreadable = new HashSet<string>(StringComparer.Ordinal);
            foreach ((string key, JsonNode? value) in content[PresetsProperty] as JsonObject ?? [])
            {
                if (!IsKey(key))
                    continue;

                // A preset under another key than its name's would be applied under one key and recorded under the other.
                if (value is not null
                    && DockLayoutPresetItem.FromJson(value, NullLogger.Instance) is { } preset
                    && KeyOf(preset.Name.Value) == key)
                {
                    cloud[key] = preset;
                }
                else
                {
                    unreadable.Add(key);
                }
            }

            var target = new List<DockLayoutPresetItem>();
            var changed = new SortedSet<string>(StringComparer.Ordinal);
            var here = new HashSet<string>(StringComparer.Ordinal);
            foreach (DockLayoutPresetItem item in _service.Items)
            {
                string key = KeyOf(item.Name.Value);
                // A second preset under one key, as a file edited by hand can have, is not synced.
                if (!here.Add(key) || keep.Contains(key) || unreadable.Contains(key))
                {
                    target.Add(item);
                }
                else if (!cloud.TryGetValue(key, out DockLayoutPresetItem? synced))
                {
                    // Removed on another environment.
                    changed.Add(key);
                }
                else if (item.Name.Value == synced.Name.Value && SettingsSyncJson.DeepEquals(item.Layout, synced.Layout))
                {
                    target.Add(item);
                }
                else
                {
                    target.Add(synced);
                    changed.Add(key);
                }
            }

            // Kept and not here: the outbox has its removal.
            foreach ((string key, DockLayoutPresetItem synced) in cloud)
            {
                if (!here.Contains(key) && !keep.Contains(key))
                {
                    target.Add(synced);
                    changed.Add(key);
                }
            }

            if (changed.Count == 0)
                return SettingsSyncApplyResult.None;

            // A store that cannot be written keeps its presets, and the next cycle tries again.
            return _service.ReplaceItems(target)
                ? new SettingsSyncApplyResult([.. changed])
                : SettingsSyncApplyResult.None;
        }
        catch (Exception ex)
        {
            // Such as an open layout list failing on the change. Nothing may escape: it would end the cycle before the
            // documents after this one.
            _logger.LogWarning(ex, "Could not apply the synced dock layouts.");
            return SettingsSyncApplyResult.None;
        }
    }

    // A file (#5196) keeps the presets as the document does:
    //
    //   { "presets": { "preset/EDITING": { "Name": "Editing", "Layout": { … } } } }
    //
    // Null for a store that could not be read: the presets here are not all it has.
    public JsonObject? ExportToFile()
    {
        if (!_service.IsRestored)
            return null;

        var presets = new JsonObject();
        foreach (DockLayoutPresetItem item in _service.Items)
        {
            // Of two presets under one key the first, as in CaptureLocal.
            string key = KeyOf(item.Name.Value);
            if (!presets.ContainsKey(key))
                presets[key] = DockLayoutPresetItem.ToJson(item);
        }

        return new JsonObject { [PresetsProperty] = presets };
    }

    public bool IsFilePart(JsonObject part) => part[PresetsProperty] is JsonObject;

    // The file's presets are added to those here, and one whose name is here takes the file's version in its place.
    // None here is removed. A preset this build cannot read is skipped. Null for a store that could not be read, or
    // cannot be written.
    public IReadOnlyList<SettingsSyncLocalChange>? ImportFromFile(JsonObject part, SettingsSyncFileImportContext context)
    {
        if (!_service.IsRestored)
            return null;

        var imported = new Dictionary<string, DockLayoutPresetItem>(StringComparer.Ordinal);
        foreach ((string key, JsonNode? value) in part[PresetsProperty] as JsonObject ?? [])
        {
            // Under its name's key only, as an apply reads them.
            if (IsKey(key) && value is not null
                && DockLayoutPresetItem.FromJson(value, NullLogger.Instance) is { } preset
                && KeyOf(preset.Name.Value) == key)
            {
                imported[key] = preset;
            }
        }

        var target = new List<DockLayoutPresetItem>();
        var changes = new List<SettingsSyncLocalChange>();
        var here = new HashSet<string>(StringComparer.Ordinal);
        foreach (DockLayoutPresetItem item in _service.Items)
        {
            string key = KeyOf(item.Name.Value);
            // A second preset under one key, as a file edited by hand can have, is not synced, and stays.
            if (!here.Add(key) || !imported.TryGetValue(key, out DockLayoutPresetItem? preset)
                || (item.Name.Value == preset.Name.Value && SettingsSyncJson.DeepEquals(item.Layout, preset.Layout)))
            {
                target.Add(item);
                continue;
            }

            target.Add(preset);
            changes.Add(new SettingsSyncLocalChange(key, DockLayoutPresetItem.ToJson(preset)));
        }

        foreach ((string key, DockLayoutPresetItem preset) in imported)
        {
            if (here.Contains(key))
                continue;

            target.Add(preset);
            changes.Add(new SettingsSyncLocalChange(key, DockLayoutPresetItem.ToJson(preset)));
        }

        if (changes.Count == 0)
            return changes;

        // As an apply replaces them: saved and shown, and not raised as an edit, which this returns.
        return _service.ReplaceItems(target) ? changes : null;
    }

    // A saved, renamed or removed preset. An apply replaces the presets without raising this.
    private void OnEdited(DockLayoutPresetEdit edit)
    {
        try
        {
            var changes = new List<SettingsSyncLocalChange>(2);
            string? savedKey = edit.Saved is { } saved ? KeyOf(saved.Name.Value) : null;
            // A rename that only changes the case keeps the key.
            if (edit.RemovedName is { } removedName && KeyOf(removedName) != savedKey)
                changes.Add(new SettingsSyncLocalChange(KeyOf(removedName), null, Removed: true));

            if (edit.Saved is { } item)
                changes.Add(new SettingsSyncLocalChange(savedKey!, DockLayoutPresetItem.ToJson(item)));

            OnLocalChanged(changes);
        }
        catch (Exception ex)
        {
            // Raised inside the edit, which has saved the presets and must not fail now.
            _logger.LogError(ex, "Could not record a dock layout change for settings sync.");
        }
    }

    // A key as this build writes it. Any other, such as a kind a newer build added, stays in the document as it is.
    private static bool IsKey(string key)
        => key.Length > KeyPrefix.Length && key.StartsWith(KeyPrefix, StringComparison.Ordinal);
}

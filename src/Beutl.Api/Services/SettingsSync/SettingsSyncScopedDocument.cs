using System.Diagnostics.CodeAnalysis;
using System.Reactive.Disposables;
using System.Text.Json.Nodes;
using Beutl.Configuration;
using Beutl.Logging;
using Beutl.Serialization;
using Microsoft.Extensions.Logging;

namespace Beutl.Api.Services.SettingsSync;

// Which keys a document of scoped settings syncs, and how.
internal abstract class SettingsSyncKeyRules
{
    // The scope of a synced key. False for a key that is not synced: one this build does not know, or a NotSynced one.
    public abstract bool IsSynced(string key, out SettingSyncScope scope);

    // The same for a pending edit, which by default is that of its key.
    public virtual bool IsSynced(SettingsSyncOutboxEntry entry, out SettingSyncScope scope) =>
        IsSynced(entry.Key, out scope);

    // Whether an edit made here may write another environment's own value of the key (#5192).
    public virtual bool CanWriteForOtherEnvironments(string key) => false;
}

// A document of settings that each have a scope (#5084), with a default and the environments' own values per key:
//
//   { "schema": 1, "values": { "Section.Key": { "default": value, "environments": { "<environmentId>": value } } } }
//
// The settings are those of the document's sections: settings objects, each with the name its keys start with. "settings"
// has the sections of settings.json, and "extension-settings" (#5194) the settings objects of the loaded extensions. A
// key this build does not know, or does not sync, stays in the document as it is and is never applied.
internal abstract class SettingsSyncScopedDocument : SettingsSyncDocument, ISettingsSyncFileDocument
{
    private const string ValuesProperty = "values";
    private const string DefaultProperty = "default";
    private const string EnvironmentsProperty = "environments";

    private readonly ILogger _logger = Log.CreateLogger<SettingsSyncScopedDocument>();
    private readonly object _gate = new();

    // Each section as this process last saw it, which an edit is told from: another process's stale values are never
    // taken for edits.
    private readonly Dictionary<string, JsonObject> _lastSeen = new(StringComparer.Ordinal);

    // Values an apply could not set here, such as one a newer build wrote, so that the next cycle does not try again.
    private readonly Dictionary<string, JsonNode?> _rejected = new(StringComparer.Ordinal);
    private int _applyingThread;
    private int _suspended;

    // The sections as they are now. The list itself never changes, so any thread may walk it.
    protected abstract IReadOnlyList<Section> Sections { get; }

    protected abstract SettingsSyncKeyRules Rules { get; }

    public override JsonObject CaptureLocal()
    {
        var values = new JsonObject();
        foreach ((string name, ConfigurationBase config) in Sections)
        {
            foreach ((string member, JsonNode? value) in Serialize(config))
            {
                if (Rules.IsSynced($"{name}.{member}", out _))
                    values[$"{name}.{member}"] = value?.DeepClone();
            }
        }

        return values;
    }

    public override JsonObject Merge(
        JsonObject? cloud,
        JsonObject local,
        IReadOnlyList<SettingsSyncOutboxEntry> pending,
        SettingsSyncMergeContext context
    )
    {
        JsonObject content = CopyOrCreate(cloud);
        JsonObject values = GetOrAddObject(content, ValuesProperty);
        Overlay(Rules, values, pending, context.EnvironmentId, context.Environments);

        string environmentId = context.EnvironmentId;
        foreach ((string key, JsonNode? value) in local)
        {
            if (!Rules.IsSynced(key, out SettingSyncScope scope) || !TryGetSlots(values, key, out JsonObject? slots))
                continue;

            switch (scope, context.EnableChoice)
            {
                // The cloud takes this environment's value as the default, and this environment uses it.
                case (SettingSyncScope.Shared, SettingsSyncEnableChoice.ReplaceCloud):
                    slots[DefaultProperty] = value?.DeepClone();
                    RemoveOwnValue(slots, environmentId);
                    break;

                // Missing from the cloud means not uploaded yet: filled from here, never reset to a default.
                case (SettingSyncScope.Shared, _):
                    if (!slots.ContainsKey(DefaultProperty) && !HasOwnValue(slots, environmentId))
                        slots[DefaultProperty] = value?.DeepClone();
                    break;

                // Turning sync on always uploads this environment's own values.
                case (SettingSyncScope.PerEnvironment, not null):
                    GetOrAddObject(slots, EnvironmentsProperty)[environmentId] = value?.DeepClone();
                    break;

                // An environment's first sync uploads its values as its own.
                case (SettingSyncScope.PerEnvironment, null):
                    if (!HasOwnValue(slots, environmentId))
                        GetOrAddObject(slots, EnvironmentsProperty)[environmentId] = value?.DeepClone();
                    break;
            }
        }

        return content;
    }

    public override SettingsSyncApplyResult Apply(
        JsonObject content,
        SettingsSyncMergeContext context,
        IReadOnlySet<string> keep
    )
    {
        var effective = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
        if (content[ValuesProperty] is JsonObject values)
        {
            foreach ((string key, JsonNode? node) in values)
            {
                if (
                    !keep.Contains(key)
                    && node is JsonObject slots
                    && Rules.IsSynced(key, out _)
                    && TryGetEffectiveValue(slots, context.EnvironmentId, out JsonNode? value)
                )
                {
                    effective[key] = value;
                }
            }
        }

        return ApplyValues(effective);
    }

    public override IEnumerable<SettingsSyncWrite> ToWrites(
        SettingsSyncLocalChange change,
        SettingsSyncEditScope scope,
        IReadOnlySet<string> splitKeys
    )
    {
        if (!Rules.IsSynced(change.Key, out SettingSyncScope keyScope))
            yield break;

        // A PerEnvironment value is only ever this environment's own.
        if (keyScope == SettingSyncScope.PerEnvironment)
        {
            yield return new SettingsSyncWrite(change.Key, SettingsSyncSlot.Environment, change.Value, change.Removed);
            yield break;
        }

        switch (scope)
        {
            case SettingsSyncEditScope.AllEnvironments:
                yield return new SettingsSyncWrite(change.Key, SettingsSyncSlot.Default, change.Value, change.Removed);
                yield return new SettingsSyncWrite(change.Key, SettingsSyncSlot.Environment, null, Removed: true);
                break;
            case SettingsSyncEditScope.ThisEnvironment:
                yield return new SettingsSyncWrite(
                    change.Key,
                    SettingsSyncSlot.Environment,
                    change.Value,
                    change.Removed
                );
                break;
            default:
                SettingsSyncSlot slot = splitKeys.Contains(change.Key)
                    ? SettingsSyncSlot.Environment
                    : SettingsSyncSlot.Default;
                yield return new SettingsSyncWrite(change.Key, slot, change.Value, change.Removed);
                break;
        }
    }

    // A file (#5196) keeps the value this environment uses of every synced setting of the sections that are here now,
    // Shared and PerEnvironment alike, and no setting that is not synced:
    //
    //   { "values": { "Section.Key": value } }
    public JsonObject? ExportToFile() => new() { [ValuesProperty] = CaptureLocal() };

    public bool IsFilePart(JsonObject part) => part[ValuesProperty] is JsonObject;

    // A Shared setting takes the file's value. A PerEnvironment one does only when the file was exported from this
    // environment: it belongs to the PC, as a GPU does. A key this build does not sync is skipped, whether a newer
    // build wrote it, its extension is not loaded here, or it never syncs.
    public IReadOnlyList<SettingsSyncLocalChange>? ImportFromFile(
        JsonObject part,
        SettingsSyncFileImportContext context
    )
    {
        var values = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
        foreach ((string key, JsonNode? value) in part[ValuesProperty] as JsonObject ?? [])
        {
            if (
                Rules.IsSynced(key, out SettingSyncScope scope)
                && (scope != SettingSyncScope.PerEnvironment || context.IsSameEnvironment)
            )
            {
                values[key] = value;
            }
        }

        // What changed is told from the settings before and after, as an edit is told (OnSectionChanged), and not from
        // the values asked for: a setting may take another value than the file's, and that one is the edit then.
        JsonObject before = CaptureLocal();
        ApplyValues(values);
        JsonObject after = CaptureLocal();
        var changes = new List<SettingsSyncLocalChange>();
        foreach ((string key, JsonNode? value) in after)
        {
            // A key that was not here before belongs to a section that came meanwhile, and is no edit.
            if (before.TryGetPropertyValue(key, out JsonNode? old) && !SettingsSyncJson.DeepEquals(old, value))
                changes.Add(new SettingsSyncLocalChange(key, value?.DeepClone()));
        }

        return changes;
    }

    // The current value of a synced key here, or false for a key this build does not sync.
    internal bool TryGetLocalValue(string key, out JsonNode? value)
    {
        value = null;
        if (!Rules.IsSynced(key, out _))
            return false;

        foreach ((string name, ConfigurationBase config) in Sections)
        {
            if (TryGetMember(name, key, out string? member))
                return Serialize(config).TryGetPropertyValue(member, out value);
        }

        return false;
    }

    // Writes the outbox entries over the document in their order. An entry writes only where this environment may: the
    // default or every environment of a Shared key, its own value of a synced key and, for an entry that names another
    // environment (#5192), that environment's own value. Such an entry is left out when the rules do not let this
    // environment write the key for another, and when the environments are given and no longer list that environment.
    internal static void Overlay(
        SettingsSyncKeyRules rules,
        JsonObject values,
        IEnumerable<SettingsSyncOutboxEntry> entries,
        string environmentId,
        IReadOnlySet<string>? environments = null
    )
    {
        foreach (SettingsSyncOutboxEntry entry in entries.OrderBy(entry => entry.Sequence))
        {
            if (!rules.IsSynced(entry, out SettingSyncScope scope))
                continue;

            string target = environmentId;
            if (entry.EnvironmentId is { } other && other != environmentId)
            {
                if (
                    entry.Slot != SettingsSyncSlot.Environment
                    || !rules.CanWriteForOtherEnvironments(entry.Key)
                    || environments?.Contains(other) == false
                )
                {
                    continue;
                }

                target = other;
            }

            if (!TryGetSlots(values, entry.Key, out JsonObject? slots))
                continue;

            switch (entry.Slot)
            {
                case SettingsSyncSlot.Environment when entry.Removed:
                    RemoveOwnValue(slots, target);
                    break;
                case SettingsSyncSlot.Environment:
                    GetOrAddObject(slots, EnvironmentsProperty)[target] = entry.Value?.DeepClone();
                    break;
                // A PerEnvironment key never gets a default in stage 1, so no one environment can set it for another.
                case SettingsSyncSlot.Default when scope == SettingSyncScope.Shared && entry.Removed:
                    slots.Remove(DefaultProperty);
                    break;
                case SettingsSyncSlot.Default when scope == SettingSyncScope.Shared:
                    slots[DefaultProperty] = entry.Value?.DeepClone();
                    break;
                case SettingsSyncSlot.Every when scope == SettingSyncScope.Shared && !entry.Removed:
                    slots[DefaultProperty] = entry.Value?.DeepClone();
                    slots.Remove(EnvironmentsProperty);
                    break;
            }

            if (slots.Count == 0)
                values.Remove(entry.Key);
        }
    }

    // Removes an environment's own values, as removing that environment does.
    internal static bool RemoveEnvironment(JsonObject content, string environmentId)
    {
        if (content[ValuesProperty] is not JsonObject values)
            return false;

        bool removed = false;
        foreach ((string key, JsonNode? node) in values.ToArray())
        {
            if (node is JsonObject slots && RemoveOwnValue(slots, environmentId))
            {
                removed = true;
                if (slots.Count == 0)
                    values.Remove(key);
            }
        }

        return removed;
    }

    // The Shared keys an environment has its own value for.
    internal static IEnumerable<string> SplitKeysOf(
        SettingsSyncKeyRules rules,
        JsonObject content,
        string environmentId
    ) =>
        content[ValuesProperty] is JsonObject values
            ? values
                .Where(pair =>
                    pair.Value is JsonObject slots
                    && HasOwnValue(slots, environmentId)
                    && rules.IsSynced(pair.Key, out SettingSyncScope scope)
                    && scope == SettingSyncScope.Shared
                )
                .Select(pair => pair.Key)
            : [];

    // The keys in the content with the outbox entries over them. A key that is not synced has no result.
    internal static Dictionary<string, SettingsSyncKeyValues> ReadKeys(
        SettingsSyncKeyRules rules,
        JsonObject? content,
        IEnumerable<SettingsSyncOutboxEntry> pending,
        IEnumerable<string> keys,
        string environmentId
    )
    {
        var scopes = new Dictionary<string, SettingSyncScope>(StringComparer.Ordinal);
        foreach (string key in keys)
        {
            if (rules.IsSynced(key, out SettingSyncScope scope))
                scopes[key] = scope;
        }

        // Only the keys asked for are copied out of the document. An entry writes under its own key alone, so one
        // overlay over them gives each key what an overlay of that key's entries gives it.
        JsonObject? known = content?[ValuesProperty] as JsonObject;
        var values = new JsonObject();
        foreach (string key in scopes.Keys)
        {
            if (known is not null && known.TryGetPropertyValue(key, out JsonNode? node))
                values[key] = node?.DeepClone();
        }

        Overlay(rules, values, pending.Where(entry => scopes.ContainsKey(entry.Key)), environmentId);

        var result = new Dictionary<string, SettingsSyncKeyValues>(scopes.Count, StringComparer.Ordinal);
        foreach ((string key, SettingSyncScope scope) in scopes)
        {
            JsonObject? slots = values[key] as JsonObject;
            var environments = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
            if (slots?[EnvironmentsProperty] is JsonObject own)
            {
                foreach ((string id, JsonNode? value) in own)
                    environments[id] = value?.DeepClone();
            }

            bool hasDefault = slots?.TryGetPropertyValue(DefaultProperty, out _) == true;
            result[key] = new SettingsSyncKeyValues(
                key,
                scope,
                environmentId,
                hasDefault,
                hasDefault ? slots![DefaultProperty]?.DeepClone() : null,
                environments
            );
        }

        return result;
    }

    // The value an environment uses of every synced setting it has one for, from the content with the outbox entries
    // over it: its own value, otherwise the default. A setting it has neither of is left out.
    internal static Dictionary<string, JsonNode?> ReadEnvironment(
        SettingsSyncKeyRules rules,
        JsonObject? content,
        IEnumerable<SettingsSyncOutboxEntry> pending,
        string thisEnvironmentId,
        string environmentId
    )
    {
        JsonObject values = content?[ValuesProperty] is JsonObject known ? (JsonObject)known.DeepClone() : [];
        Overlay(rules, values, pending, thisEnvironmentId);
        var effective = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
        foreach ((string key, JsonNode? node) in values)
        {
            if (
                node is JsonObject slots
                && rules.IsSynced(key, out _)
                && TryGetEffectiveValue(slots, environmentId, out JsonNode? value)
            )
            {
                effective[key] = value?.DeepClone();
            }
        }

        return effective;
    }

    // Until the result is disposed, what changes a section is taken for how it now is and not for an edit (#5192): what
    // a settings page writes while it is created, loaded or closed, without the user's doing.
    internal IDisposable SuspendRecording()
    {
        Interlocked.Increment(ref _suspended);
        return Disposable.Create(() => Interlocked.Decrement(ref _suspended));
    }

    // Sets values here without recording them, as an apply does.
    internal SettingsSyncApplyResult ApplyValues(IReadOnlyDictionary<string, JsonNode?> values)
    {
        var applied = new List<string>();
        foreach (Section section in Sections)
        {
            (string name, ConfigurationBase config) = section;
            JsonObject current = Serialize(config);
            var changes = new List<(string Member, string Key, JsonNode? Value)>();
            foreach ((string key, JsonNode? value) in values)
            {
                if (!TryGetMember(name, key, out string? member))
                    continue;

                lock (_gate)
                {
                    if (
                        current.TryGetPropertyValue(member, out JsonNode? now)
                        && SettingsSyncJson.DeepEquals(now, value)
                    )
                        _rejected.Remove(key);
                    else if (
                        !(
                            _rejected.TryGetValue(key, out JsonNode? rejected)
                            && SettingsSyncJson.DeepEquals(rejected, value)
                        )
                    )
                        changes.Add((member, key, value));
                }
            }

            if (changes.Count == 0)
                continue;

            // A section is read whole: ViewConfig resets Theme and the window bounds when their keys are missing, so
            // the changed keys go over the section as it is now.
            var overlay = (JsonObject)current.DeepClone();
            foreach ((string member, _, JsonNode? value) in changes)
                overlay[member] = value?.DeepClone();

            _applyingThread = Environment.CurrentManagedThreadId;
            try
            {
                CoreSerializer.PopulateFromJsonObject(config, config.GetType(), overlay);
            }
            finally
            {
                _applyingThread = 0;
            }

            foreach ((string property, Exception exception) in config.TakeDeserializeFailures())
                _logger.LogWarning(exception, "Could not apply the synced {Section}.{Setting}.", name, property);

            JsonObject after = Serialize(config);
            lock (_gate)
            {
                // Not for a section that left while it was being set.
                if (_lastSeen.ContainsKey(name))
                    _lastSeen[name] = after;

                foreach ((string member, string key, JsonNode? value) in changes)
                {
                    if (after.TryGetPropertyValue(member, out JsonNode? now) && SettingsSyncJson.DeepEquals(now, value))
                    {
                        _rejected.Remove(key);
                        applied.Add(key);
                    }
                    else
                    {
                        // The value stays as it is in the cloud, and this one is not pushed back over it.
                        _rejected[key] = value?.DeepClone();
                        _logger.LogWarning("The synced {Key} could not be set here, so it keeps its value.", key);
                    }
                }
            }

            OnApplied(section);
        }

        return new SettingsSyncApplyResult(applied);
    }

    // A section is the document's from here on: how it is now is how this process first saw it.
    protected void Track(Section section)
    {
        JsonObject seen = Serialize(section.Config);
        lock (_gate)
            _lastSeen[section.Name] = seen;
    }

    // The section left the document, and nothing of it is kept.
    protected void Forget(Section section)
    {
        lock (_gate)
        {
            _lastSeen.Remove(section.Name);
            foreach (string key in _rejected.Keys.Where(key => TryGetMember(section.Name, key, out _)).ToArray())
                _rejected.Remove(key);
        }
    }

    // An apply set values of the section here. Called on the UI thread.
    protected virtual void OnApplied(Section section) { }

    // A section says that it changed: finds the keys an edit changed by comparing it with how this process last saw it.
    // Nothing escapes: the section raises this from inside a setter, or before it is saved.
    protected void OnSectionChanged(Section section)
    {
        try
        {
            if (_applyingThread == Environment.CurrentManagedThreadId)
                return;

            (string name, ConfigurationBase config) = section;
            JsonObject current = Serialize(config);
            JsonObject? previous;
            lock (_gate)
            {
                // A section that left the document is no longer followed.
                if (!_lastSeen.TryGetValue(name, out previous))
                    return;

                _lastSeen[name] = current;
            }

            if (Volatile.Read(ref _suspended) > 0)
                return;

            var changes = new List<SettingsSyncLocalChange>();
            foreach ((string member, JsonNode? value) in current)
            {
                string key = $"{name}.{member}";
                if (
                    !Rules.IsSynced(key, out _)
                    || (
                        previous.TryGetPropertyValue(member, out JsonNode? old)
                        && SettingsSyncJson.DeepEquals(old, value)
                    )
                )
                {
                    continue;
                }

                lock (_gate)
                    _rejected.Remove(key);
                changes.Add(new SettingsSyncLocalChange(key, value?.DeepClone()));
            }

            OnLocalChanged(changes);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not record a settings change for settings sync.");
        }
    }

    // The member of a section that a key names. A section's name may hold dots, as a type's full name does; a member's
    // never does, so "A.B.C" is no member of a section "A".
    private static bool TryGetMember(string section, string key, [NotNullWhen(true)] out string? member)
    {
        if (
            key.Length > section.Length + 1
            && key[section.Length] == '.'
            && key.StartsWith(section, StringComparison.Ordinal)
            && key.IndexOf('.', section.Length + 1) < 0
        )
        {
            member = key[(section.Length + 1)..];
            return true;
        }

        member = null;
        return false;
    }

    // The key's slots, added when the key is missing. False when a newer build wrote the key in a form this one cannot
    // read, which then stays as it is.
    private static bool TryGetSlots(JsonObject values, string key, [NotNullWhen(true)] out JsonObject? slots)
    {
        if (!values.TryGetPropertyValue(key, out JsonNode? node))
        {
            slots = [];
            values[key] = slots;
            return true;
        }

        slots = node as JsonObject;
        return slots is not null;
    }

    private static bool HasOwnValue(JsonObject slots, string environmentId) =>
        slots[EnvironmentsProperty] is JsonObject own && own.ContainsKey(environmentId);

    private static bool RemoveOwnValue(JsonObject slots, string environmentId)
    {
        if (slots[EnvironmentsProperty] is not JsonObject own || !own.Remove(environmentId))
            return false;

        if (own.Count == 0)
            slots.Remove(EnvironmentsProperty);
        return true;
    }

    // This environment's own value, otherwise the default.
    private static bool TryGetEffectiveValue(JsonObject slots, string environmentId, out JsonNode? value)
    {
        if (slots[EnvironmentsProperty] is JsonObject own && own.TryGetPropertyValue(environmentId, out value))
            return true;

        return slots.TryGetPropertyValue(DefaultProperty, out value);
    }

    private static JsonObject Serialize(ConfigurationBase config) => CoreSerializer.SerializeToJsonObject(config);

    // A settings object, and the name its keys start with.
    protected readonly record struct Section(string Name, ConfigurationBase Config);
}

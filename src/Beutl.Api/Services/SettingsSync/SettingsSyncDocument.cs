using System.Text.Json.Nodes;

namespace Beutl.Api.Services.SettingsSync;

// One document a user turns sync on and off for: how its content merges with the outbox and this environment's values,
// and how it applies here. Stage 1 has "settings" and "keymap" here, and "color-palettes" (#5087) in
// Beutl.Editor.Components, which sees the services they sync.
internal abstract class SettingsSyncDocument : IDisposable
{
    // The format this build writes. A document with a higher number is left alone.
    public const int Schema = 1;

    // The server's name for the document.
    public abstract string Name { get; }

    // Raised with the keys this process changed, on the thread that changed them. Not raised while applying.
    public event Action<SettingsSyncDocument, IReadOnlyList<SettingsSyncLocalChange>>? LocalChanged;

    // Raised when values came to be here that no cycle of this process has seen, such as the settings of an extension
    // that just loaded (#5194), on the thread that brought them. The service then applies the content this home last
    // synced to them, and reads the document in its next cycle, which completes the cloud from them. A handler neither
    // throws nor waits: the document may raise this where it must not be held up.
    public event Action<SettingsSyncDocument>? LocalSourceAdded;

    // This environment's values, keyed as the document keys them. Called on the UI thread.
    public abstract JsonObject CaptureLocal();

    // The content to upload: a copy of the cloud's content (null when the document does not exist yet) with the pending
    // outbox entries over it, in their order, and completed from this environment's values as the document's rules say.
    // The copy is patched, never rebuilt, so what this build does not know stays as it is.
    public abstract JsonObject Merge(
        JsonObject? cloud,
        JsonObject local,
        IReadOnlyList<SettingsSyncOutboxEntry> pending,
        SettingsSyncMergeContext context
    );

    // Applies merged content here without recording it, leaving the keys in keep as they are. Called on the UI thread.
    public abstract SettingsSyncApplyResult Apply(
        JsonObject content,
        SettingsSyncMergeContext context,
        IReadOnlySet<string> keep
    );

    // Where a local edit goes in the document. By default every key has one value, the default.
    public virtual IEnumerable<SettingsSyncWrite> ToWrites(
        SettingsSyncLocalChange change,
        SettingsSyncEditScope scope,
        IReadOnlySet<string> splitKeys
    )
    {
        yield return new SettingsSyncWrite(change.Key, SettingsSyncSlot.Default, change.Value, change.Removed);
    }

    public virtual void Dispose() { }

    protected void OnLocalChanged(IReadOnlyList<SettingsSyncLocalChange> changes)
    {
        if (changes.Count > 0)
            LocalChanged?.Invoke(this, changes);
    }

    protected void OnLocalSourceAdded() => LocalSourceAdded?.Invoke(this);

    // A copy of the cloud's content, or a new document.
    internal static JsonObject CopyOrCreate(JsonObject? cloud)
    {
        JsonObject content = cloud is null ? [] : (JsonObject)cloud.DeepClone();
        content["schema"] ??= Schema;
        return content;
    }

    // Writes the pending default-slot entries whose key the document accepts over target, in their order.
    protected static void OverlayDefaults(
        JsonObject target,
        IEnumerable<SettingsSyncOutboxEntry> pending,
        Func<string, bool> accepts
    )
    {
        foreach (SettingsSyncOutboxEntry entry in pending.OrderBy(entry => entry.Sequence))
        {
            if (entry.Slot != SettingsSyncSlot.Default || !accepts(entry.Key))
                continue;

            if (entry.Removed)
                target.Remove(entry.Key);
            else
                target[entry.Key] = entry.Value?.DeepClone();
        }
    }

    // Adds local's entries to target, and over the ones both have when the choice replaces the cloud.
    protected static void AddLocalEntries(JsonObject target, JsonObject local, SettingsSyncEnableChoice? choice)
    {
        bool replace = choice == SettingsSyncEnableChoice.ReplaceCloud;
        foreach ((string key, JsonNode? value) in local)
        {
            if (replace || !target.ContainsKey(key))
                target[key] = value?.DeepClone();
        }
    }

    // The object under the name, added when it is missing or not an object.
    internal static JsonObject GetOrAddObject(JsonObject parent, string name)
    {
        if (parent[name] is JsonObject child)
            return child;

        child = [];
        parent[name] = child;
        return child;
    }

    // Whether this build can read the document: one without a schema number is taken as this build's.
    internal static bool IsSupported(JsonObject content) =>
        content["schema"] is not JsonValue value
        || (value.TryGetValue(out int schema) && schema <= Schema)
        || (value.TryGetValue(out double number) && number <= Schema);
}

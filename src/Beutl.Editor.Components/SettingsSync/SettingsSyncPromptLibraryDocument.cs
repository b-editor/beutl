using System.Text.Json.Nodes;
using Beutl.Api.Services.SettingsSync;
using Beutl.Editor.Components.AiWorkspaceTab.Services;
using Beutl.Logging;
using Microsoft.Extensions.Logging;

namespace Beutl.Editor.Components.SettingsSync;

// The "prompt-library" document (#5087): the templates and the pinned prompts of the signed-in account's library file,
// each as the file stores it, under its id.
//
//   { "schema": 1, "entries": { "template/<id>": { "name": "…", "taskKind": "image", … }, "history/<id>": { … } } }
//
// An entry missing from the cloud was removed on another environment, so it is removed here too unless the outbox has
// it. Turning sync on adds the entries here that the cloud lacks, whatever the choice: nothing here is dropped. An
// entry this build cannot read stays in the document as it is and is never applied. Unpinned prompts are in no file,
// and are not synced.
internal sealed class SettingsSyncPromptLibraryDocument : SettingsSyncDocument, ISettingsSyncFileDocument
{
    public const string DocumentName = "prompt-library";

    private const string EntriesProperty = "entries";
    private const string TemplatePrefix = "template/";
    private const string HistoryPrefix = "history/";

    private readonly ILogger _logger = Log.CreateLogger<SettingsSyncPromptLibraryDocument>();
    private readonly Func<PersistentPromptLibrary?> _currentLibrary;
    private readonly IDisposable _subscription;
    // The file the last capture read, or null when it could not read one.
    private volatile string? _capturedPath;

    // The function gives the signed-in account's library, the same one each time, or null when no account is signed in.
    public SettingsSyncPromptLibraryDocument(Func<PersistentPromptLibrary?> currentLibrary)
    {
        _currentLibrary = currentLibrary;
        _subscription = PromptLibraryChangeHub.SubscribeEdits(OnEdited);
    }

    public override string Name => DocumentName;

    internal static string TemplateKey(Guid id) => TemplatePrefix + id.ToString("D");

    internal static string HistoryKey(Guid id) => HistoryPrefix + id.ToString("D");

    public override void Dispose() => _subscription.Dispose();

    // Reads the file rather than the library's memory, which lacks what another process saved since.
    public override JsonObject CaptureLocal()
    {
        _capturedPath = null;
        var entries = new JsonObject();
        if (TryGetLibrary() is not { } library)
            return entries;

        try
        {
            entries = ReadEntries(library);
            _capturedPath = library.StoragePath;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not read the prompt library for settings sync.");
        }

        return entries;
    }

    // A file (#5196) keeps the entries as the document does:
    //
    //   { "entries": { "template/<id>": { "name": "…", … }, "history/<id>": { … } } }
    //
    // Null without a library to read: no account is signed in, or its file cannot be opened.
    public JsonObject? ExportToFile()
    {
        if (TryGetLibrary() is not { } library)
            return null;

        try
        {
            return new JsonObject { [EntriesProperty] = ReadEntries(library) };
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not read the prompt library for an export.");
            return null;
        }
    }

    public bool IsFilePart(JsonObject part) => part[EntriesProperty] is JsonObject;

    // The file's templates and pinned prompts are added to those here, and one whose id is here takes the file's
    // version. Nothing here is removed. An entry this build cannot read is skipped. Null without a library to write.
    public IReadOnlyList<SettingsSyncLocalChange>? ImportFromFile(JsonObject part, SettingsSyncFileImportContext context)
    {
        if (TryGetLibrary() is not { } library)
            return null;

        var templates = new Dictionary<Guid, PromptTemplate>();
        var history = new Dictionary<Guid, PromptHistoryEntry>();
        foreach ((string key, JsonNode? value) in part[EntriesProperty] as JsonObject ?? [])
        {
            if (!TryParseKey(key, out bool isTemplate, out Guid id))
                continue;

            // A template and a prompt never share an id; a load rejects a file where two do.
            if (isTemplate && !history.ContainsKey(id)
                && PersistentPromptLibrary.TryReadSyncTemplate(id, value, out PromptTemplate? template))
            {
                templates[id] = template;
            }
            else if (!isTemplate && !templates.ContainsKey(id)
                     && PersistentPromptLibrary.TryReadSyncHistory(id, value, out PromptHistoryEntry? entry))
            {
                history[id] = entry;
            }
        }

        PromptLibraryEdit? edit = null;
        // As an apply replaces them: saved and shown, and not published as an edit, which this returns.
        library.ReplacePersisted(current =>
        {
            // Nor does an entry of the file take the id of an entry of the other kind here.
            HashSet<Guid> historyIds = [.. current.History.Select(item => item.Id)];
            HashSet<Guid> templateIds = [.. current.Templates.Select(item => item.Id)];
            var target = new PromptLibraryPersistedEntries(
                Union(current.History, history, item => item.Id, templateIds),
                Union(current.Templates, templates, item => item.Id, historyIds));
            edit = PromptLibraryEdit.Between(current, target);
            return target;
        });

        return edit is null
            ? []
            :
            [
                .. edit.Templates.Select(template => new SettingsSyncLocalChange(
                    TemplateKey(template.Id), PersistentPromptLibrary.ToSyncValue(template))),
                .. edit.History.Select(entry => new SettingsSyncLocalChange(
                    HistoryKey(entry.Id), PersistentPromptLibrary.ToSyncValue(entry))),
            ];
    }

    // The entries here with those of a file: each one here, or the file's version of it, and then the file's entries
    // that are not here. An entry of the file whose id is taken by the other kind here is left out.
    private static List<T> Union<T>(
        IReadOnlyList<T> current, Dictionary<Guid, T> file, Func<T, Guid> idOf, HashSet<Guid> takenIds)
    {
        var result = new List<T>(current.Count + file.Count);
        var here = new HashSet<Guid>();
        foreach (T item in current)
        {
            Guid id = idOf(item);
            here.Add(id);
            result.Add(file.TryGetValue(id, out T? imported) ? imported : item);
        }

        result.AddRange(file.Where(pair => !here.Contains(pair.Key) && !takenIds.Contains(pair.Key)).Select(pair => pair.Value));
        return result;
    }

    // The entries the library's file keeps, each under its key.
    private static JsonObject ReadEntries(PersistentPromptLibrary library)
    {
        var entries = new JsonObject();
        PromptLibraryPersistedEntries persisted = library.ReadPersisted();
        foreach (PromptTemplate template in persisted.Templates)
            entries[TemplateKey(template.Id)] = PersistentPromptLibrary.ToSyncValue(template);

        foreach (PromptHistoryEntry entry in persisted.History)
            entries[HistoryKey(entry.Id)] = PersistentPromptLibrary.ToSyncValue(entry);

        return entries;
    }

    public override JsonObject Merge(
        JsonObject? cloud, JsonObject local, IReadOnlyList<SettingsSyncOutboxEntry> pending,
        SettingsSyncMergeContext context)
    {
        JsonObject content = CopyOrCreate(cloud);
        JsonObject entries = GetOrAddObject(content, EntriesProperty);

        // Only turning sync on takes entries from here. In a regular cycle an entry the cloud lacks was removed on
        // another environment, and filling it in from here would bring it back.
        if (context.IsEnabling)
        {
            // Turned on without the entries here, the next cycle would take them all for removed and remove them.
            if (_capturedPath is null)
                throw new SettingsSyncException(SettingsSyncErrorKind.Unknown, Name);

            // Both choices keep both sides' entries. The choice only settles an entry both have.
            bool replace = context.EnableChoice == SettingsSyncEnableChoice.ReplaceCloud;
            foreach ((string key, JsonNode? value) in local)
            {
                if (replace || !entries.ContainsKey(key))
                    entries[key] = value?.DeepClone();
            }
        }

        OverlayDefaults(entries, pending, key => TryParseKey(key, out _, out _));

        return content;
    }

    public override SettingsSyncApplyResult Apply(
        JsonObject content, SettingsSyncMergeContext context, IReadOnlySet<string> keep)
    {
        try
        {
            // Another file than the one captured means another account signed in while the cycle ran: the content is
            // not that account's library.
            if (TryGetLibrary() is not { } library || library.StoragePath != _capturedPath)
                return SettingsSyncApplyResult.None;

            var templates = new Dictionary<Guid, PromptTemplate>();
            var history = new Dictionary<Guid, PromptHistoryEntry>();
            // The keys of entries this build cannot read, which stay as they are here.
            var unreadable = new HashSet<string>(StringComparer.Ordinal);
            JsonObject entries = content[EntriesProperty] as JsonObject ?? [];
            foreach ((string key, JsonNode? value) in entries)
            {
                if (!TryParseKey(key, out bool isTemplate, out Guid id))
                    continue;

                // A template and a prompt never share an id; a load rejects a file where two do.
                if (isTemplate && !history.ContainsKey(id)
                    && PersistentPromptLibrary.TryReadSyncTemplate(id, value, out PromptTemplate? template))
                {
                    templates[id] = template;
                }
                else if (!isTemplate && !templates.ContainsKey(id)
                         && PersistentPromptLibrary.TryReadSyncHistory(id, value, out PromptHistoryEntry? entry))
                {
                    history[id] = entry;
                }
                else
                {
                    unreadable.Add(key);
                }
            }

            string[] changed = [];
            library.ReplacePersisted(current =>
            {
                var target = new PromptLibraryPersistedEntries(
                    Resolve(current.History, history, HistoryKey, item => item.Id, keep, unreadable),
                    Resolve(current.Templates, templates, TemplateKey, item => item.Id, keep, unreadable));
                PromptLibraryEdit difference = PromptLibraryEdit.Between(current, target);
                changed =
                [
                    .. difference.Templates.Select(item => item.Id).Concat(difference.RemovedTemplates).Select(TemplateKey)
                        .Concat(difference.History.Select(item => item.Id).Concat(difference.RemovedHistory).Select(HistoryKey))
                        .Order(StringComparer.Ordinal)
                ];
                return target;
            });

            return changed.Length == 0 ? SettingsSyncApplyResult.None : new SettingsSyncApplyResult(changed);
        }
        catch (Exception ex)
        {
            // The library is left as it is, and the next cycle tries again. Nothing may escape: it would end the cycle
            // before the documents after this one.
            _logger.LogWarning(ex, "Could not apply the synced prompt library.");
            return SettingsSyncApplyResult.None;
        }
    }

    // The entries of one kind after an apply: the cloud's, with those the outbox still has, and those the cloud has in
    // a form this build cannot read, left as they are here.
    private static List<T> Resolve<T>(
        IReadOnlyList<T> current, Dictionary<Guid, T> cloud, Func<Guid, string> keyOf, Func<T, Guid> idOf,
        IReadOnlySet<string> keep, HashSet<string> unreadable)
        where T : class
    {
        var result = new List<T>();
        var here = new HashSet<Guid>();
        foreach (T item in current)
        {
            Guid id = idOf(item);
            string key = keyOf(id);
            here.Add(id);
            if (keep.Contains(key) || unreadable.Contains(key))
                result.Add(item);
            else if (cloud.TryGetValue(id, out T? synced))
                result.Add(synced);
        }

        // Kept and not here: the outbox has its removal.
        result.AddRange(cloud.Where(pair => !here.Contains(pair.Key) && !keep.Contains(keyOf(pair.Key)))
            .Select(pair => pair.Value));
        return result;
    }

    // A write of this process's own. An apply is published as a change only, so it never comes here.
    private void OnEdited(string storagePath, PromptLibraryEdit edit)
    {
        try
        {
            // Another account's library, as a generation that ends after its account signed out writes, is not this
            // sync's.
            if (TryGetLibrary()?.StoragePath != storagePath)
                return;

            OnLocalChanged(
            [
                .. edit.Templates.Select(template => new SettingsSyncLocalChange(
                    TemplateKey(template.Id), PersistentPromptLibrary.ToSyncValue(template))),
                .. edit.History.Select(entry => new SettingsSyncLocalChange(
                    HistoryKey(entry.Id), PersistentPromptLibrary.ToSyncValue(entry))),
                .. edit.RemovedTemplates.Select(id => new SettingsSyncLocalChange(TemplateKey(id), null, Removed: true)),
                .. edit.RemovedHistory.Select(id => new SettingsSyncLocalChange(HistoryKey(id), null, Removed: true)),
            ]);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not record a prompt library change for settings sync.");
        }
    }

    private PersistentPromptLibrary? TryGetLibrary()
    {
        try
        {
            return _currentLibrary();
        }
        catch (Exception ex)
        {
            // Such as a file a newer build wrote, which the library refuses to open.
            _logger.LogWarning(ex, "The prompt library is unavailable to settings sync.");
            return null;
        }
    }

    // A key as this build writes it. Any other, such as a kind a newer build added, stays in the document as it is.
    private static bool TryParseKey(string key, out bool isTemplate, out Guid id)
    {
        isTemplate = key.StartsWith(TemplatePrefix, StringComparison.Ordinal);
        string prefix = isTemplate ? TemplatePrefix : HistoryPrefix;
        id = default;
        return key.StartsWith(prefix, StringComparison.Ordinal)
               && Guid.TryParseExact(key.AsSpan(prefix.Length), "D", out id)
               && id != Guid.Empty
               && string.Equals(key, prefix + id.ToString("D"), StringComparison.Ordinal);
    }
}

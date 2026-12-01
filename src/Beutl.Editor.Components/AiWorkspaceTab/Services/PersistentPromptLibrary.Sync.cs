using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Beutl.Editor.Components.AiWorkspaceTab.Services;

// What settings sync (#5087) needs from the library: the entries the file keeps, read from the file and replaced in it
// under the writers' lock, and each entry in the form the file stores it.
internal partial class PersistentPromptLibrary
{
    private const string IdProperty = "id";
    private const string IsPinnedProperty = "isPinned";

    // The entries the file keeps, read from the file now, so that another process's writes are among them.
    internal PromptLibraryPersistedEntries ReadPersisted()
    {
        lock (_gate)
        {
            using FileStream writeLock = BeginWrite();
            ReloadForWrite();
            return Persisted(_history, _templates);
        }
    }

    // Replaces the entries the file keeps with what the function makes of them as the file has them now. The unpinned
    // history stays. Published as a change, so that open views refresh, but not as an edit: this is how settings sync
    // applies another environment's entries. False when nothing changed.
    internal bool ReplacePersisted(Func<PromptLibraryPersistedEntries, PromptLibraryPersistedEntries> replace)
    {
        ArgumentNullException.ThrowIfNull(replace);
        lock (_gate)
        {
            using FileStream writeLock = BeginWrite();
            ReloadForWrite();
            PromptLibraryPersistedEntries current = Persisted(_history, _templates);
            PromptLibraryPersistedEntries next = replace(current);
            if (next.History.Any(item => !item.IsPinned))
            {
                throw new ArgumentException("The file keeps pinned history only.", nameof(replace));
            }

            // Read as a load reads them: a file a load rejects is set aside as corrupt, with everything in it.
            var ids = new HashSet<Guid>();
            List<PromptHistoryEntry> history = LoadHistory([.. next.History.Select(StoredHistoryEntry.FromModel)], ids);
            List<PromptTemplate> templates = LoadTemplates([.. next.Templates.Select(StoredTemplate.FromModel)], ids);
            if (PromptLibraryEdit.Between(current, new PromptLibraryPersistedEntries(history, templates)).IsEmpty)
            {
                return false;
            }

            history.InsertRange(0, _history.Where(item => !item.IsPinned && !ids.Contains(item.Id)));
            TrimRecentHistory(history);
            Commit(history, templates, writeLock, isEdit: false);
        }

        PromptLibraryChangeHub.Publish(StoragePath);
        return true;
    }

    // A template as settings sync keeps it under its id: as the file stores it, without the id.
    internal static JsonObject ToSyncValue(PromptTemplate template)
    {
        JsonObject value = JsonSerializer.SerializeToNode(StoredTemplate.FromModel(template), s_jsonOptions)!.AsObject();
        value.Remove(IdProperty);
        return value;
    }

    // A pinned prompt as settings sync keeps it under its id: as the file stores it, without the id and without the
    // pin, which every prompt the file keeps has.
    internal static JsonObject ToSyncValue(PromptHistoryEntry entry)
    {
        JsonObject value = JsonSerializer.SerializeToNode(StoredHistoryEntry.FromModel(entry), s_jsonOptions)!.AsObject();
        value.Remove(IdProperty);
        value.Remove(IsPinnedProperty);
        return value;
    }

    // Reads what ToSyncValue wrote by the rules a load reads the file by. False for a value those reject, which
    // therefore must not reach the file.
    internal static bool TryReadSyncTemplate(Guid id, JsonNode? value, [NotNullWhen(true)] out PromptTemplate? template)
    {
        template = null;
        try
        {
            if (value is not JsonObject || value.Deserialize<StoredTemplate>(s_jsonOptions) is not { } stored)
            {
                return false;
            }

            stored.Id = id;
            template = LoadTemplates([stored], [])[0];
            return true;
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException)
        {
            return false;
        }
    }

    internal static bool TryReadSyncHistory(Guid id, JsonNode? value, [NotNullWhen(true)] out PromptHistoryEntry? entry)
    {
        entry = null;
        try
        {
            if (value is not JsonObject || value.Deserialize<StoredHistoryEntry>(s_jsonOptions) is not { } stored)
            {
                return false;
            }

            stored.Id = id;
            stored.IsPinned = true;
            entry = LoadHistory([stored], [])[0];
            return true;
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException)
        {
            return false;
        }
    }
}

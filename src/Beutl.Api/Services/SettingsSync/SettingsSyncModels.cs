using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Beutl.Configuration;

namespace Beutl.Api.Services.SettingsSync;

// Where an outbox entry writes in a document.
internal enum SettingsSyncSlot
{
    // The default, which every environment without its own value uses.
    Default,

    // An environment's own value: this environment's, or that of the environment the entry names.
    Environment,

    // The default, with every environment's own value removed. Shared keys only.
    Every,
}

// How an edit of a Shared key is recorded. The Settings dialog sets it from its scope selector (#5089).
internal enum SettingsSyncEditScope
{
    // Writes the value this environment uses: its own if it has one, otherwise the default.
    Auto,

    // Writes the default and removes this environment's own value, so the edit applies here too.
    AllEnvironments,

    // Writes this environment's own value.
    ThisEnvironment,
}

// What turning sync on does when the cloud already has data. Neither touches another environment's own values.
internal enum SettingsSyncEnableChoice
{
    // This environment takes the cloud's defaults and shortcuts.
    UseCloud,

    // The cloud takes this environment's values as its defaults and shortcuts.
    ReplaceCloud,
}

internal enum SettingsSyncStatusKind
{
    Off,

    // Sync is on, but its account is not signed in. Edits are still recorded and go up after signing in again.
    SignedOut,

    Idle,

    Syncing,

    // The last cycle failed, or a document stopped syncing (Error tells which).
    Error,

    // Sync stopped and asks to be turned on again (StopReason tells why). Nothing local was deleted.
    Stopped,
}

internal enum SettingsSyncStopReason
{
    // A document this environment synced is gone, such as after "Delete synced data" on another environment.
    CloudDataDeleted,

    // Another environment removed this one.
    EnvironmentRemoved,
}

internal sealed record SettingsSyncStatus(
    SettingsSyncStatusKind Kind,
    DateTimeOffset? LastSyncAt = null,
    SettingsSyncErrorKind? Error = null,
    string? ErrorDocument = null,
    SettingsSyncStopReason? StopReason = null,
    IReadOnlyList<string>? EnabledDocuments = null
)
{
    public static SettingsSyncStatus Off { get; } = new(SettingsSyncStatusKind.Off);

    // The parts of a document that stayed here at its last sync, when some did. Only with Idle: sync itself works.
    public SettingsSyncPartsLeftLocal? PartsLeftLocal { get; init; }
}

// How many parts of a composite document, such as templates, are only here: too large for the server, or more than it
// keeps for one account.
internal sealed record SettingsSyncPartsLeftLocal(string Document, int TooLarge, int OverLimit);

// The signed-in account sync talks to the server as.
internal sealed record SettingsSyncAccount(string Id, ISettingsSyncServer Server);

// A local edit a document found: the new value of a key, or that the key is gone.
internal sealed record SettingsSyncLocalChange(string Key, JsonNode? Value, bool Removed = false);

// A local edit waiting to be pushed. The outbox keeps the last one per document, key, slot and environment.
// EnvironmentId is null for an edit of this home's environment, and names the environment of an edit made here for
// another one (#5192), whose slot is then that environment's own value.
internal sealed record SettingsSyncOutboxEntry(
    string Document,
    string Key,
    SettingsSyncSlot Slot,
    JsonNode? Value,
    bool Removed,
    long Sequence,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? EnvironmentId = null
);

// What an outbox entry will write, before it has a sequence number.
internal readonly record struct SettingsSyncWrite(
    string Key,
    SettingsSyncSlot Slot,
    JsonNode? Value,
    bool Removed = false,
    string? EnvironmentId = null
);

// How a merge treats the cloud's content: a regular cycle, or turning a document on with a choice.
internal sealed record SettingsSyncMergeContext(string EnvironmentId, SettingsSyncEnableChoice? EnableChoice = null)
{
    public bool IsEnabling => EnableChoice is not null;

    // The environments the account lists, as the cycle just synced them. An edit made here for one that has left is not
    // pushed. Null where the list is not known, which leaves no such edit out.
    public IReadOnlySet<string>? Environments { get; init; }
}

// The keys an apply changed here.
internal sealed record SettingsSyncApplyResult(IReadOnlyList<string> AppliedKeys)
{
    public static SettingsSyncApplyResult None { get; } = new([]);
}

// A Shared or PerEnvironment key across the environments: the default and each environment's own value.
internal sealed record SettingsSyncKeyValues(
    string Key,
    SettingSyncScope Scope,
    string ThisEnvironmentId,
    bool HasDefault,
    JsonNode? Default,
    IReadOnlyDictionary<string, JsonNode?> EnvironmentValues
)
{
    public bool HasOwnValue => EnvironmentValues.ContainsKey(ThisEnvironmentId);

    // The value an environment uses: its own, otherwise the default. False when it has neither.
    public bool TryGetEffectiveValue(string environmentId, out JsonNode? value)
    {
        if (EnvironmentValues.TryGetValue(environmentId, out value))
            return true;

        value = Default;
        return HasDefault;
    }
}

internal sealed record SettingsSyncEnvironmentInfo(
    string Id,
    string Name,
    string Os,
    string? ClientVersion,
    DateTimeOffset? RegisteredAt,
    DateTimeOffset? LastSyncAt,
    bool IsThisEnvironment
)
{
    // The packages the environment has installed (#5195). None for one whose build does not list them.
    public IReadOnlyList<SettingsSyncEnvironmentPackage> Packages { get; init; } = [];
}

// The local files. state.json, outbox.json and environment.json are plain JSON that only settings sync reads; they are
// no settings.json section, so CoreSerializer never sees them.

internal sealed class SettingsSyncStateFile
{
    public bool Enabled { get; set; }

    public string? AccountId { get; set; }

    // The environment this home registered in the account's cloud. Another id than environment.json's means the home
    // was copied or moved, and is a new environment.
    public string? EnvironmentId { get; set; }

    public SettingsSyncStopReason? StopReason { get; set; }

    public DateTimeOffset? LastSyncAt { get; set; }

    public SettingsSyncErrorKind? LastError { get; set; }

    public string? LastErrorDocument { get; set; }

    // The Shared keys this environment has its own value for, as far as this home knows. An edit of one writes that value
    // rather than the default.
    public List<string> SplitKeys { get; set; } = [];

    public Dictionary<string, SettingsSyncDocumentState> Documents { get; set; } = new(StringComparer.Ordinal);
}

internal sealed class SettingsSyncDocumentState
{
    public bool Enabled { get; set; }

    // The revision this home last read or wrote.
    public long? Revision { get; set; }

    // Why sync turned the document off by itself (TooLarge, DocumentLimitReached), until the user turns it on again.
    public SettingsSyncErrorKind? StopReason { get; set; }

    // Of a composite document: how many of its parts stayed here at its last sync, too large for the server or more
    // than it keeps. The document itself stays on.
    public int PartsTooLarge { get; set; }

    public int PartsOverLimit { get; set; }
}

internal sealed class SettingsSyncOutboxFile
{
    // The account the entries belong to. Entries of another account are dropped, never pushed.
    public string? AccountId { get; set; }

    public long NextSequence { get; set; } = 1;

    // Every pending entry: this environment's, and those made here for other environments.
    [JsonIgnore]
    public List<SettingsSyncOutboxEntry> Entries { get; set; } = [];

    // On disk the entries are two lists. A build from before #5192 reads "entries" only and takes each of them for its
    // own environment's, so an entry for another environment is kept out of that list: such a build never sees it, and
    // drops it the next time it writes the file.
    [JsonPropertyName("entries")]
    public IEnumerable<SettingsSyncOutboxEntry> OwnEntries
    {
        get => Entries.Where(entry => entry.EnvironmentId is null);
        set => Entries.AddRange(value.Where(entry => entry.EnvironmentId is null));
    }

    [JsonPropertyName("otherEnvironmentEntries")]
    public IEnumerable<SettingsSyncOutboxEntry> OtherEnvironmentEntries
    {
        get => Entries.Where(entry => entry.EnvironmentId is not null);
        set => Entries.AddRange(value.Where(entry => entry.EnvironmentId is not null));
    }
}

internal sealed class SettingsSyncEnvironmentFile
{
    public string Id { get; set; } = "";

    // For display, and what tells the machine when there is no MachineIdHash.
    public string MachineName { get; set; } = "";

    // The hash of the machine's id (SettingsSyncMachineId), never the id. Null when the id could not be read, and in a
    // file from a build that did not write it.
    public string? MachineIdHash { get; set; }

    public string Os { get; set; } = "";

    public string HomePath { get; set; } = "";

    // The name the user sees, which they can change.
    public string Name { get; set; } = "";
}

// The last content of a document this home read or wrote.
internal sealed class SettingsSyncCachedDocument
{
    public long Revision { get; set; }

    public JsonObject Content { get; set; } = [];
}

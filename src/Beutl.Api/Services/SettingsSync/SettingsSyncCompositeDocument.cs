using System.Text.Json.Nodes;

namespace Beutl.Api.Services.SettingsSync;

// A document that keeps other documents beside its own, its parts: an index with one document for each thing it lists
// (#5193). The parts are no categories of their own, and only this document reads, writes and deletes them.
//
// It syncs itself. A cycle gives it a session, through which it reaches its own document, its parts and the copy this
// home keeps, and nothing else. It records nothing in the outbox, so it tells an edit made here in its own way, such as
// by comparing what is here with what this home last synced.
internal abstract class SettingsSyncCompositeDocument : SettingsSyncDocument
{
    // What the names of the parts start with. No other document's name may start with it.
    public abstract string PartPrefix { get; }

    // Raised when what is here may have changed since this process last synced the document, on any thread. A cycle then
    // starts soon, and asks HasLocalChanges.
    public event Action<SettingsSyncCompositeDocument>? LocalChangeSuspected;

    // Whether what is here changed since this process last synced the document. A light cycle asks each time, before it
    // leaves alone a document whose revision is the one applied, so the answer has to be cheap.
    public abstract bool HasLocalChanges();

    // Syncs the document and its parts with what is here. Called on the thread of the cycle, never the UI thread's.
    public abstract Task<SettingsSyncCompositeResult> SyncAsync(
        SettingsSyncCompositeSession session,
        CancellationToken cancellationToken
    );

    // Nothing of it goes through the outbox or the UI thread.
    public sealed override JsonObject CaptureLocal() => [];

    public sealed override JsonObject Merge(
        JsonObject? cloud,
        JsonObject local,
        IReadOnlyList<SettingsSyncOutboxEntry> pending,
        SettingsSyncMergeContext context
    ) => throw new NotSupportedException($"{Name} syncs itself.");

    public sealed override SettingsSyncApplyResult Apply(
        JsonObject content,
        SettingsSyncMergeContext context,
        IReadOnlySet<string> keep
    ) => SettingsSyncApplyResult.None;

    protected void OnLocalChangeSuspected() => LocalChangeSuspected?.Invoke(this);
}

// What a cycle lets a composite document do. Every request is bound to the cycle's account.
internal abstract class SettingsSyncCompositeSession
{
    // The choice of the turn-on this is, or null in a regular cycle.
    public abstract SettingsSyncEnableChoice? EnableChoice { get; }

    public bool IsEnabling => EnableChoice is not null;

    // The document as the cloud has it. Null only while it is turned on: in a regular cycle a document that is gone
    // stops sync, and one a newer build wrote fails the cycle, as for every other document.
    public abstract Task<SettingsSyncRemoteDocument?> ReadAsync(CancellationToken cancellationToken);

    // Writes the document when its revision is baseRevision, or when it does not exist and baseRevision is null, and
    // returns the new revision. Anything else throws a Conflict.
    public abstract Task<long> WriteAsync(long? baseRevision, JsonObject content, CancellationToken cancellationToken);

    // The same for a part, by its name. Null when there is no such part.
    public abstract Task<SettingsSyncRemoteDocument?> ReadPartAsync(string name, CancellationToken cancellationToken);

    public abstract Task<long> WritePartAsync(
        string name,
        long? baseRevision,
        JsonObject content,
        CancellationToken cancellationToken
    );

    // A part that is not there is not an error.
    public abstract Task DeletePartAsync(string name, CancellationToken cancellationToken);

    // What this home kept of the document at its last sync. Null when it kept nothing: the document was never synced
    // here, or sync was off since.
    public abstract JsonObject? ReadSynced();

    // Keeps the content as what this home has synced, with how many parts stayed here: too large for the server, or
    // more than it keeps.
    public abstract void WriteSynced(long revision, JsonObject content, int partsTooLarge, int partsOverLimit);

    // Throws when the cycle's account is no longer the one signed in: what was read is then not to be applied here.
    public abstract void EnsureCurrent();
}

// How a composite document's sync ended: the revision of its document that was synced, and whether a cycle may leave
// the document alone while that revision stays. False when another try could do more though nothing changed, such as
// after a file that could not be written here: the next cycle then syncs the document again.
internal readonly record struct SettingsSyncCompositeResult(long Revision, bool Applied);

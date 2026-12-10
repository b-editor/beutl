using System.Text.Json.Nodes;
using Beutl.AgentToolkit.Sessions;
using Beutl.ProjectSystem;
using Beutl.Serialization;

namespace Beutl.AgentToolkit.Reconciliation;

// Reads the scene of a session again from its files, so the copy an editor holds catches up with what another writer saved:
// an agent's own tools, a file session, git or another program. The files become the desired document, so only what differs
// changes, as one edit through the session's history that undo takes back, unsaved edits included. Locked elements keep
// agents' and automatic reads out, as they do any edit; honorLocks false is for the user's own Read again.
public static class SceneReload
{
    public const string HistoryName = "Reload from disk";

    public static ReconcileResult FromDisk(IEditingSession session, Uri file, CancellationToken cancellationToken = default)
        => FromDisk(session, file, honorLocks: true, cancellationToken);

    public static ReconcileResult FromDisk(
        IEditingSession session, Uri file, bool honorLocks, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(file);

        DateTime readSince = DateTime.UtcNow;
        // Read in the session's own dispatch, so an edit cannot land between reading the open copy and replacing it.
        ReconcileResult result = new Reconciler(session.Fonts).ApplyFromCurrent(session, () =>
        {
            JsonObject current = session.Documents.Read(session.Root);
            JsonObject desired = session.Documents.Read(CoreSerializer.RestoreFromUri<Scene>(file));
            // The files are what the scene becomes, so every object they hold that the open copy lacks is new: an
            // element, and as well a brush or an effect saved in a property in place of another or of none.
            HashSet<Guid> newIds = CollectionReconciler.CollectIds(desired);
            newIds.ExceptWith(CollectionReconciler.CollectIds(current));
            return (desired, newIds);
        }, HistoryName, cancellationToken, readFromFiles: true, honorLocks: honorLocks);
        (session as LiveEditingSession)?.DiskRead?.ReadFromDisk(readSince);
        return result;
    }
}

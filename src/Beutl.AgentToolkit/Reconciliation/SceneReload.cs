using System.Text.Json.Nodes;
using Beutl.AgentToolkit.Sessions;
using Beutl.Editor.Html;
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

    public static ReconcileResult FromDisk(
        IEditingSession session,
        Uri file,
        CancellationToken cancellationToken = default
    ) => FromDisk(session, file, honorLocks: true, cancellationToken);

    public static ReconcileResult FromDisk(
        IEditingSession session,
        Uri file,
        bool honorLocks,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(file);

        DateTime readSince = DateTime.UtcNow;
        // What the files of the scene put back in the elements is older than what an agent has written to a composition since, so it is
        // not a change of the elements to write to the composition: the elements follow that file when it is read after this.
        using IDisposable? unwritten = session.Root is Scene scene
            ? HtmlCompositionSync.For(scene)?.PauseWriting()
            : null;
        Scene? read = null;
        // Read in the session's own dispatch, so an edit cannot land between reading the open copy and replacing it.
        ReconcileResult result = new Reconciler(session.Fonts).ApplyFromCurrent(
            session,
            () =>
            {
                JsonObject current = session.Documents.Read(session.Root);
                read = CoreSerializer.RestoreFromUri<Scene>(file);
                JsonObject desired = session.Documents.Read(read);
                // The files are what the scene becomes, so every object they hold that the open copy lacks is new: an
                // element, and as well a brush or an effect saved in a property in place of another or of none.
                HashSet<Guid> newIds = CollectionReconciler.CollectIds(desired);
                newIds.ExceptWith(CollectionReconciler.CollectIds(current));
                return (desired, newIds);
            },
            HistoryName,
            cancellationToken,
            readFromFiles: true,
            honorLocks: honorLocks,
            written: plan =>
            {
                // What the files remember of source files is not in a document, and comes from them as well.
                if (session.Root is Scene open && read is not null)
                {
                    open.SourceParts.CopyPartsFrom(read.SourceParts);
                    // What the compositions had given the elements that were put back is given to them again: each file is read again,
                    // against what the files of the scene remember of it. The files can list the elements in another order than the
                    // open scene has them, which puts nothing back.
                    if (plan.Changes.Any(change => change.Operation != ChangeOperations.MoveChild))
                    {
                        open.SourceParts.CopyReadingsFrom(read.SourceParts);
                        HtmlCompositionSync.For(open)?.ReadAgainFromScene();
                    }
                }
            }
        );
        (session as LiveEditingSession)?.DiskRead?.ReadFromDisk(readSince);
        return result;
    }
}

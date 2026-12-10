using System.ComponentModel;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Reconciliation;
using Beutl.AgentToolkit.Sessions;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using ModelContextProtocol.Server;

namespace Beutl.AgentToolkit.Tools;

public sealed record ReloadFromDiskResponse(
    string SceneId,
    string FilePath,
    int ChangeCount,
    IReadOnlyDictionary<string, int> Operations,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<ChangeSetEntry>? Changes = null);

public sealed partial class EditTools
{
    internal const string ReloadFromDiskToolName = "reload_from_disk";
    private const string ReloadFromDiskHistoryName = "Reload from disk";

    // Agents may write a loaded project's files with any tool they like. This lets the copy Beutl holds catch up, as an
    // edit like any other: the scene read from its files becomes the desired document, so only what differs changes, and
    // undo brings back what the reload replaced.
    [McpServerTool(Name = ReloadFromDiskToolName)]
    [Description("Reads the scene again from its files on disk, with its elements, after they were written outside this session: by your own tools, a file session, git or another program. The open copy becomes what the files hold through Beutl history as one edit, so undo brings back what it replaced, unsaved edits included. In live MCP, pass sceneId; a scene of a project kept in the background is reloaded there without being shown. Call it after writing the files of a project that a running Beutl has loaded. The project's list of scenes is not read again.")]
    public ToolResult<ReloadFromDiskResponse> ReloadFromDisk(
        [Description("When false, the response also lists each change the reload made.")]
        bool quiet = true,
        CancellationToken cancellationToken = default)
    {
        return Execute(() =>
        {
            IEditingSession session = sessions.RequireSession();
            (string sceneId, Uri file) = session.ReadOnSession(() => session.Root is Scene { Uri: { IsFile: true } uri } scene
                ? (scene.Id.Value.ToString(), uri)
                : throw new ReconcileException(new ToolError(
                    ErrorCode.ValidationRejected,
                    "The scene has no file to read again.",
                    null,
                    "Save the scene to a file first; reload_from_disk reads what is on disk.")));

            // Read in the session's own dispatch, so an edit cannot land between reading the open copy and replacing it.
            ReconcileResult result = ReconcilerFor(session).ApplyFromCurrent(session, () =>
            {
                JsonObject current = session.Documents.Read(session.Root);
                JsonObject desired = session.Documents.Read(CoreSerializer.RestoreFromUri<Scene>(file));
                // The files are what the scene becomes, so every object they hold that the open copy lacks is new: an
                // element, and as well a brush or an effect saved in a property in place of another or of none.
                HashSet<Guid> newIds = CollectionReconciler.CollectIds(desired);
                newIds.ExceptWith(CollectionReconciler.CollectIds(current));
                return (desired, newIds);
            }, ReloadFromDiskHistoryName, cancellationToken, readFromFiles: true);

            return new ReloadFromDiskResponse(
                sceneId, file.LocalPath, result.Plan.ChangeCount, result.Plan.Operations, quiet ? null : result.Plan.Changes);
        });
    }
}

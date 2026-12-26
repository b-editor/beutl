using System.ComponentModel;
using System.Text.Json.Serialization;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Reconciliation;
using Beutl.AgentToolkit.Sessions;
using Beutl.Editor.Html;
using Beutl.ProjectSystem;
using ModelContextProtocol.Server;

namespace Beutl.AgentToolkit.Tools;

public sealed record ReloadFromDiskResponse(
    string SceneId,
    string FilePath,
    int ChangeCount,
    IReadOnlyDictionary<string, int> Operations,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        IReadOnlyList<ChangeSetEntry>? Changes = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        IReadOnlyList<ReloadedComposition>? Compositions = null
);

// What reading an HTML composition again changed in the scene: the clips of the file by their ids, and the clips that left it with
// something of Beutl's own on their elements, which went with them.
public sealed record ReloadedComposition(
    string Path,
    IReadOnlyList<string> Added,
    IReadOnlyList<string> Removed,
    IReadOnlyList<string> Updated,
    IReadOnlyList<LostClipAdditions> Lost,
    IReadOnlyList<string> Notes,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        IReadOnlyList<CopiedClipElement>? Copies = null
);

public sealed record LostClipAdditions(string ClipId, string ElementName, IReadOnlyList<string> Additions);

// An element that is a copy of the element of a clip (it was duplicated or pasted): it stays as it is, and does not follow the file.
public sealed record CopiedClipElement(string ClipId, string ElementName);

public sealed partial class EditTools
{
    internal const string ReloadFromDiskToolName = "reload_from_disk";

    // Agents may write a loaded project's files with any tool they like. This lets the copy Beutl holds catch up, as an
    // edit like any other: the scene read from its files becomes the desired document, so only what differs changes, and
    // undo brings back what the reload replaced.
    [McpServerTool(Name = ReloadFromDiskToolName)]
    [Description(
        "Reads the scene again from its files on disk, with its elements, after they were written outside this session: by your own tools, a file session, git or another program. The open copy becomes what the files hold through Beutl history as one edit, so undo brings back what it replaced, unsaved edits included. In live MCP, pass sceneId; a scene of a project kept in the background is reloaded there without being shown. Call it after writing the files of a project that a running Beutl has loaded. The project's list of scenes is not read again. It also reads the HTML compositions of the scene again: new clips get elements, removed clips lose theirs, and the others follow the file. The result lists that under compositions, including clips that left the file with something of Beutl's own on their elements (an effect, a transition, markers), which went with them, and, under copies, elements that are copies of a clip (duplicated or pasted), which stay as they are and do not follow the file; each is told once. Beutl writes moves, trims and layer changes of those elements to the file itself."
    )]
    public ToolResult<ReloadFromDiskResponse> ReloadFromDisk(
        [Description("When false, the response also lists each change the reload made.")] bool quiet = true,
        CancellationToken cancellationToken = default
    )
    {
        return Execute(() =>
        {
            IEditingSession session = sessions.RequireSession();
            (string sceneId, Uri file) = session.ReadOnSession(() =>
                session.Root is Scene { Uri: { IsFile: true } uri } scene
                    ? (scene.Id.Value.ToString(), uri)
                    : throw new ReconcileException(
                        new ToolError(
                            ErrorCode.ValidationRejected,
                            "The scene has no file to read again.",
                            null,
                            "Save the scene to a file first; reload_from_disk reads what is on disk."
                        )
                    )
            );

            HtmlCompositionSync? sync = session.Root is Scene current ? HtmlCompositionSync.For(current) : null;
            // Where the page puts the images and the videos the files have gained is asked of the browser before the scene is changed.
            sync?.PrepareAll();
            ReconcileResult result;
            IReadOnlyList<ReloadedComposition>? compositions;
            // The elements are put back to what the files of the scene hold and then follow the compositions, which an agent may have
            // written since: none of that is written to the compositions, and writes are allowed again when the compositions were read.
            using (sync?.PauseWriting())
            {
                result = SceneReload.FromDisk(session, file, cancellationToken);
                compositions = ReloadCompositions(session, sync);
            }

            return new ReloadFromDiskResponse(
                sceneId,
                file.LocalPath,
                result.Plan.ChangeCount,
                result.Plan.Operations,
                quiet ? null : result.Plan.Changes,
                compositions
            );
        });
    }

    // The files of HTML compositions are read again, and what the editor already did to the scene since the last call is told too.
    private static IReadOnlyList<ReloadedComposition>? ReloadCompositions(
        IEditingSession session,
        HtmlCompositionSync? sync
    )
    {
        if (sync is null)
        {
            return null;
        }

        session.InvokeEdit(() => sync.ReconcileAll());
        IReadOnlyList<HtmlCompositionChanges> taken = sync.TakeChanges();
        if (taken.Count == 0)
        {
            return null;
        }

        if (session is FileEditingSession { } file)
        {
            // What the files changed in the elements is for the next save to write.
            file.MarkDirty();
        }

        return
        [
            .. taken.Select(changes => new ReloadedComposition(
                changes.Path,
                changes.Added,
                changes.Removed,
                changes.Updated,
                [
                    .. changes.LostAdditions.Select(lost => new LostClipAdditions(
                        lost.ClipId,
                        lost.Name,
                        lost.Additions
                    )),
                ],
                changes.Notes,
                changes.Copies.Count == 0
                    ? null
                    : [.. changes.Copies.Select(copy => new CopiedClipElement(copy.ClipId, copy.Name))]
            )),
        ];
    }
}

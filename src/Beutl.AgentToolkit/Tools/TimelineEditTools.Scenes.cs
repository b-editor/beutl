using System.ComponentModel;
using System.Text.Json.Serialization;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Reconciliation;
using Beutl.AgentToolkit.Sessions;
using Beutl.Editor;
using Beutl.Editor.Services;
using Beutl.Language;
using Beutl.ProjectSystem;
using ModelContextProtocol.Server;

namespace Beutl.AgentToolkit.Tools;

public sealed record CombineIntoSceneResponse(string SceneId, string SceneName, IReadOnlyList<string> PlacedElementIds)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? SkippedLockedElementIds { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Warnings { get; init; }
}

public sealed record ExpandSceneResponse(IReadOnlyList<string> CreatedElementIds)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Warnings { get; init; }
}

public sealed partial class TimelineEditTools
{
    [McpServerTool(Name = "combine_into_scene")]
    [Description("Moves elements into a new scene of the project and shows that scene in their place, as Combine into a Scene on the timeline does, so that several layers are placed, trimmed and given effects as one. The new scene has this scene's frame size and rates, lasts from the first of the elements to the last, and takes its name from the first text in them. The elements keep their IDs in it, and those linked with or grouped under the given ones go along. Its picture and its sound become one element each, linked with each other. To edit what is inside, pass the returned sceneId in a running editor; in a file session, call save_project, then open_project with that sceneId. expand_scene puts the elements back. One undo step, which also removes the new scene.")]
    public ValueTask<ToolResult<CombineIntoSceneResponse>> CombineIntoScene(
        [Description("IDs of the elements to combine, from read_document_summary. At least two of them, counting linked and grouped ones, must be unlocked.")]
        string[] elementIds,
        CancellationToken cancellationToken = default)
        => EditScene(CommandNames.CollectIntoScene, (session, scene, history) =>
        {
            Element[] elements = DuplicateHelper.FindTargets(scene, ReadElements(scene, elementIds).Select(element => element.Id.Value));
            Element[] locked = [.. elements.Where(scene.IsElementLocked)];
            if (!SceneCollectionService.CanCollect(scene, elements))
            {
                if (locked.Length > 0) throw LockedEdit(scene, locked[0]);
                throw ReconcileException.Rejected("Supply at least two elements that hold something.", nameof(elementIds));
            }

            SceneCollection collected;
            try
            {
                collected = CreateSceneCollections(session, history).Collect(scene, elements);
            }
            catch (InvalidOperationException ex)
            {
                // The editor adds no scene while something else, such as a restore of a version, changes the project's files.
                throw new ReconcileException(new ToolError(ErrorCode.WorkspaceBusy,
                    $"The new scene could not be added to the project: {ex.Message}", nameof(elementIds), "Nothing was changed. Try again later."));
            }

            var warnings = new List<string>();
            if (collected.LooksDifferent)
                warnings.Add("An effect, a matte or a blend reached between these elements and one that stayed outside, so the picture can look different. Compare it with render_still.");
            if (collected.Crossed is { } crossed)
                warnings.Add($"The new element is now drawn on the other side of element '{crossed.Id.Value}' than some of the combined ones were.");
            return new CombineIntoSceneResponse(
                collected.Scene.Id.Value.ToString(), collected.Scene.Name.Value ?? string.Empty, ElementIds(collected.Placed))
            {
                SkippedLockedElementIds = locked.Length > 0 ? ElementIds(locked) : null,
                Warnings = warnings.Count > 0 ? warnings : null,
            };
        }, cancellationToken);

    [McpServerTool(Name = "expand_scene")]
    [Description("Replaces a placed scene by the elements in it, as Expand Scene on the timeline does: they get new IDs, the timing and layers that they had in the placement, and the values that this placement gives the scene's inputs. The linked element with the sound of the same scene is replaced with it. The scene itself stays in the project, and other placements of it do not change. One undo step.")]
    public ValueTask<ToolResult<ExpandSceneResponse>> ExpandScene(
        [Description("ID of the element that shows or plays a scene, from read_document_summary.")]
        string elementId,
        CancellationToken cancellationToken = default)
        => EditScene(CommandNames.ExpandScene, (session, scene, history) =>
        {
            Element element = ReadElement(scene, elementId);
            if (scene.IsElementLocked(element)) throw LockedEdit(scene, element);
            if (!SceneCollectionService.CanExpand(scene, element))
                throw ReconcileException.Rejected("The element shows no scene, or one without elements.", nameof(elementId));

            SceneExpansion expanded = CreateSceneCollections(session, history).Expand(scene, element);
            return new ExpandSceneResponse(ElementIds(expanded.Elements))
            {
                Warnings = expanded.HasLostSettings
                    ?
                    [
                        "The placed scene had settings of its own, such as a position, an effect or another frame size, that its elements did not take over. Compare the picture with render_still, and undo if it matters."
                    ]
                    : null,
            };
        }, cancellationToken);

    private SceneCollectionService CreateSceneCollections(IEditingSession session, HistoryManager history)
        => new(history, configuration.EditorConfig, decoders, session switch
        {
            LiveEditingSession { ProjectScenes: { } live } => live,
            FileEditingSession file => new FileProjectScenes(file),
            _ => throw new SessionUnavailableException(),
        });
}

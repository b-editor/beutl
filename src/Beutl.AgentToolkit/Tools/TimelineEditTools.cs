using System.ComponentModel;
using System.Text.Json.Serialization;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Reconciliation;
using Beutl.AgentToolkit.Sessions;
using Beutl.Configuration;
using Beutl.Editor;
using Beutl.Editor.Services;
using Beutl.Language;
using Beutl.Media.Decoding;
using Beutl.ProjectSystem;
using ModelContextProtocol.Server;

namespace Beutl.AgentToolkit.Tools;

public sealed record TimelineEditResponse(
    bool Changed,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<string>? CreatedElementIds = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<string>? SkippedLockedElementIds = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? ChangedElementIds { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<TimelineSilenceRange>? RemovedRanges { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? ClosedGapCount { get; init; }
}

public sealed record TimelineGap(int Layer, double StartSeconds, double EndSeconds);

public sealed record FindGapsResponse(IReadOnlyList<TimelineGap> Gaps)
{
    // Gap times are timeline seconds; subtract this for the scene-relative times that links and render_still use.
    public double SceneStartSeconds { get; init; }
}

[McpServerToolType]
public sealed partial class TimelineEditTools(
    AgentSessionManager sessions, GlobalConfiguration configuration, DecoderRegistry decoders) : ToolBase
{
    [McpServerTool(Name = "split_elements")]
    [Description("Splits the specified elements at one timeline time and returns the IDs of the new right halves. Each half must span at least one frame.")]
    public ValueTask<ToolResult<TimelineEditResponse>> SplitElements(
        [Description("Element IDs from read_document_summary. Include every clip that should be split together.")]
        string[] elementIds,
        [Description("Cut position in seconds from timeline zero, rounded to the nearest frame.")]
        double timeSeconds,
        CancellationToken cancellationToken = default)
        => EditElements(elementIds, CommandNames.SplitElement, (scene, history, elements) =>
        {
            MediaTime at = ReadFrameTime(scene, timeSeconds, nameof(timeSeconds));
            HashSet<Element> originalChildren = [.. scene.Children];
            new ElementStructureService(history, configuration.EditorConfig, decoders).Split(scene, elements, at);
            string[] created = ElementIds(scene.Children.Where(element => !originalChildren.Contains(element)));
            return new TimelineEditResponse(created.Length > 0, CreatedElementIds: created);
        }, cancellationToken);

    [McpServerTool(Name = "slip_elements")]
    [Description("Shifts the source media windows of the specified elements by a shared amount while keeping their timeline positions and lengths. The editor clamps the shift to available media.")]
    public ValueTask<ToolResult<TimelineEditResponse>> SlipElements(
        [Description("Element IDs from read_document_summary. Include linked clips to keep their source windows in sync.")]
        string[] elementIds,
        [Description("Signed shift in timeline seconds, rounded to the nearest frame. Positive values use later source media.")]
        double deltaSeconds,
        CancellationToken cancellationToken = default)
        => EditElements(elementIds, CommandNames.SlipElement, (scene, history, elements) =>
        {
            MediaTime delta = ReadFrameTime(scene, deltaSeconds, nameof(deltaSeconds), signed: true);
            bool changed = new ElementSlipService(history, decoders).Slip(scene, elements, delta);
            return new TimelineEditResponse(changed);
        }, cancellationToken);

    [McpServerTool(Name = "ripple_delete")]
    [Description("Deletes the specified elements and shifts following clips left on their respective layers by the removed durations, subject to timeline locks.")]
    public ValueTask<ToolResult<TimelineEditResponse>> RippleDelete(
        [Description("Element IDs from read_document_summary to delete together.")]
        string[] elementIds,
        CancellationToken cancellationToken = default)
        => EditElements(elementIds, CommandNames.DeleteElement, (scene, history, elements) =>
        {
            new ElementStructureService(history, configuration.EditorConfig, decoders).Delete(scene, elements, ripple: true);
            return new TimelineEditResponse(true);
        }, cancellationToken, removingElements: true);

    [McpServerTool(Name = "close_gap")]
    [Description("Closes the first gap after an element's contiguous run on its layer by shifting unlocked followers left up to the first locked clip.")]
    public ValueTask<ToolResult<TimelineEditResponse>> CloseGap(
        [Description("Element ID before the gap, from read_document_summary. The anchor itself stays in place.")]
        string elementId,
        CancellationToken cancellationToken = default)
        => EditTimeline(CommandNames.CloseGap, (scene, history) =>
        {
            Element anchor = ReadElement(scene, elementId);
            bool changed = new ElementGapService(history, configuration.EditorConfig).CloseGapAfter(scene, anchor);
            return new TimelineEditResponse(changed);
        }, cancellationToken);

    [McpServerTool(Name = "find_gaps", ReadOnly = true)]
    [Description("Lists gaps between clips per layer, in timeline seconds; sceneStartSeconds is the scene's start in the same seconds. Includes gaps blocked by locks. Leading and trailing space is excluded.")]
    public ToolResult<FindGapsResponse> FindGaps(
        [Description("Optional timeline layer indices (ZIndex). Omit to inspect all layers.")]
        int[]? layers = null)
        => Execute(() =>
        {
            IEditingSession session = sessions.RequireSession();
            HashSet<int>? selectedLayers = layers?.ToHashSet();
            return session.ReadOnSession(() =>
            {
                Scene scene = RequireSceneRoot(session);
                return new FindGapsResponse(
                    scene.EnumerateGaps()
                        .Where(gap => selectedLayers == null || selectedLayers.Contains(gap.ZIndex))
                        .Select(gap => new TimelineGap(gap.ZIndex, gap.Range.Start.ToSeconds(), gap.Range.End.ToSeconds()))
                        .ToArray())
                {
                    SceneStartSeconds = scene.Start.Value.ToSeconds()
                };
            });
        });

    [McpServerTool(Name = "close_all_gaps")]
    [Description("Closes gaps between clips on the selected layers, shifting unlocked followers left. Locked layers are skipped and locked clips act as barriers. Returns the number of gaps closed.")]
    public ValueTask<ToolResult<TimelineEditResponse>> CloseAllGaps(
        [Description("Optional timeline layer indices (ZIndex). Omit to edit all layers.")]
        int[]? layers = null,
        CancellationToken cancellationToken = default)
        => EditTimeline(CommandNames.CloseAllGaps, (scene, history) =>
        {
            int closed = new ElementGapService(history, configuration.EditorConfig).CloseAllGaps(scene, layers?.ToHashSet());
            return new TimelineEditResponse(closed > 0) { ClosedGapCount = closed };
        }, cancellationToken);

    private ValueTask<ToolResult<TimelineEditResponse>> EditElements(
        string[] elementIds,
        string commandName,
        Func<Scene, HistoryManager, Element[], TimelineEditResponse> edit,
        CancellationToken cancellationToken,
        bool removingElements = false,
        bool includeTargets = false)
        => EditTimeline(commandName, (scene, history) => EditUnlockedElements(scene,
            ReadElements(scene, elementIds, includeLinked: includeTargets, includeContents: includeTargets), elements => edit(scene, history, elements), removingElements),
            cancellationToken);

    private static TimelineEditResponse EditUnlockedElements(Scene scene, IEnumerable<Element> elements,
        Func<Element[], TimelineEditResponse> edit, bool removingElements = false)
    {
        var editable = new List<Element>();
        var locked = new List<Element>();
        foreach (Element element in elements)
        {
            // A removal leaves the retained file intact. Like the UI, it checks only user locks.
            bool isLocked = removingElements ? scene.IsElementLockedByUser(element) : scene.IsElementLocked(element);
            (isLocked ? locked : editable).Add(element);
        }

        if (editable.Count == 0) throw LockedEdit(scene, locked[0]);

        TimelineEditResponse result = edit([.. editable]);
        return locked.Count == 0 ? result : result with { SkippedLockedElementIds = ElementIds(locked) };
    }

    private ValueTask<ToolResult<TimelineEditResponse>> EditTimeline(
        string commandName, Func<Scene, HistoryManager, TimelineEditResponse> edit, CancellationToken cancellationToken)
        => ExecuteAsync(() => ApplyTimelineAsync(sessions.RequireSession(), commandName, edit, cancellationToken));

    private static ValueTask<TimelineEditResponse> ApplyTimelineAsync(
        IEditingSession session, string commandName, Func<Scene, HistoryManager, TimelineEditResponse> edit,
        CancellationToken cancellationToken)
        => MutateSceneAsync(session, (scene, history) =>
        {
            TimelineEditResponse result = new(false);
            history.ExecuteInTransaction(() =>
            {
                Action? validate = scene.HasTransitions ? CaptureLockedTransitionValidation(scene) : null;
                // The services' own transactions join this one, so a rejected edit rolls back whole.
                result = edit(scene, history);
                if (result.Changed) validate?.Invoke();
            }, commandName, cancellationToken: cancellationToken);
            return (result.Changed, result);
        }, cancellationToken);

    // For an edit that either changes the scene or is refused, with a response of its own.
    private ValueTask<ToolResult<T>> EditScene<T>(
        string commandName, Func<Scene, HistoryManager, T> edit, CancellationToken cancellationToken)
        => EditScene(commandName, (_, scene, history) => edit(scene, history), cancellationToken);

    // The session is the one that the scene belongs to, also when another project is opened meanwhile.
    private ValueTask<ToolResult<T>> EditScene<T>(
        string commandName, Func<IEditingSession, Scene, HistoryManager, T> edit, CancellationToken cancellationToken)
        => ExecuteAsync(() =>
        {
            IEditingSession session = sessions.RequireSession();
            return MutateSceneAsync(session, (scene, history) =>
            {
                T response = default!;
                history.ExecuteInTransaction(() =>
                {
                    Action? validate = scene.HasTransitions ? CaptureLockedTransitionValidation(scene) : null;
                    response = edit(session, scene, history);
                    validate?.Invoke();
                }, commandName, cancellationToken: cancellationToken);
                return (true, response);
            }, cancellationToken);
        });

    private static Element ReadElement(Scene scene, string elementId)
    {
        Guid id = ReadElementId(elementId);
        return RequireElement(scene.Children.Where(element => element.Id.Value == id), id, scene);
    }

    // With includeContents, what the group elements among them hold comes along.
    private static Element[] ReadElements(Scene scene, string[] elementIds, bool includeLinked, bool includeContents = false)
    {
        Element[] selected = ReadElements(scene, elementIds);
        if (!includeLinked) return selected;

        var byId = scene.Children.ToLookup(element => element.Id.Value);
        Guid[] seeds = [.. selected.Select(element => element.Id.Value)];
        Element[] members = includeContents
            ? DuplicateHelper.FindTargets(scene, seeds)
            : DuplicateHelper.FindWithGroupSiblings(scene, seeds);
        foreach (Element member in members)
        {
            Guid id = member.Id.Value;
            RequireElement(byId[id], id);
        }

        return members;
    }
}

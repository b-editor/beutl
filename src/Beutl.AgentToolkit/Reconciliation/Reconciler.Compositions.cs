using System.Text.Json.Nodes;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Sessions;
using Beutl.Editor.Html;
using Beutl.Graphics;
using Beutl.ProjectSystem;

namespace Beutl.AgentToolkit.Reconciliation;

public sealed partial class Reconciler
{
    // Set for the edit of an agent: an Element that the edit inserts, and that holds a page with timed clips (a composition) and no ClipId,
    // gets the Elements that a person gets by adding the file to the timeline, and an HtmlClip that it adds or gives another page gets the
    // variables that the page declares (Reconciler.PageVariables), in the same step of history. An edit that the toolkit builds from what
    // the scene already holds, such as a duplicate, and what is read from the scene's files do not: their Elements are not new media.
    internal bool SplitsCompositions { get; init; }

    private readonly record struct CompositionSplits(
        IReadOnlyList<ChangeSetEntry> Changes,
        IReadOnlyList<ValidationOutcome> Notes,
        IReadOnlyDictionary<string, JsonNode?> Pages
    )
    {
        public static CompositionSplits None { get; } = new([], [], new Dictionary<string, JsonNode?>());

        // What was applied: the plan, with each page as it is now, and what the sync did beside it.
        public ReconcilePlan Add(ReconcilePlan plan) =>
            Changes.Count == 0 && Notes.Count == 0 && Pages.Count == 0
                ? plan
                : plan with
                {
                    Changes = [.. plan.Changes.Select(ShowPageAsItIs), .. Changes],
                    Validation = [.. plan.Validation, .. Notes],
                };

        // The Element that the edit inserted is the page of its composition now: its clip id and its size are what the composition gives it.
        private ChangeSetEntry ShowPageAsItIs(ChangeSetEntry change) =>
            change is { Operation: ChangeOperations.InsertChild, Path: "$/Elements", TargetId: { } id }
            && Pages.TryGetValue(id, out JsonNode? page)
                ? change with
                {
                    NewValue = page,
                }
                : change;
    }

    // The Ids of the Elements that an edit inserts into the scene.
    private static HashSet<Guid> InsertedElementIds(IEnumerable<ChangeSetEntry> changes)
    {
        var inserted = new HashSet<Guid>();
        foreach (ChangeSetEntry change in changes)
        {
            if (
                change is { Operation: ChangeOperations.InsertChild, Path: "$/Elements" }
                && Guid.TryParse(change.TargetId, out Guid id)
            )
            {
                inserted.Add(id);
            }
        }

        return inserted;
    }

    // A composition that the edit inserts puts the Elements of its clips on the layers that its tracks ask for, counted from the layer of its
    // page, and no edit of an agent places an Element on a locked layer or over a locked Element (see ThrowIfLockedChanges). A person's add
    // of the file goes around the locked layers instead, because the timeline chooses the layers for the person; an agent writes the layer
    // of each Element it adds, so the edit is refused, as it is when the agent writes an Element onto such a row itself. A row that an
    // unlocked Element holds is no reason to refuse: an Element that an agent inserts overlaps what is there on its layer, as it is written.
    // Run on the sandbox, before anything is applied, and asking the sandbox which files are placed: the scene as the edit leaves it, in
    // which an edit that takes the placement of a file away and inserts a page of it makes clips, and where only the first page of a file
    // that the edit inserts makes them, as the apply step does.
    private static void ThrowIfCompositionClipsAreLocked(
        IEditingSession session,
        Scene sandbox,
        IReadOnlyList<ChangeSetEntry> changes
    )
    {
        if (session.Root is not Scene scene)
        {
            return;
        }

        Element[] lockedElements = scene.Children.Where(scene.IsElementLockedByUser).ToArray();
        if (lockedElements.Length == 0 && !scene.Layers.Any(layer => layer.IsLocked.Value))
        {
            return;
        }

        HashSet<Guid> inserted = InsertedElementIds(changes);
        if (inserted.Count == 0 || HtmlCompositionSync.For(scene) is not { } sync)
        {
            return;
        }

        var claimed = new HashSet<string>(
            OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
                ? StringComparer.OrdinalIgnoreCase
                : StringComparer.Ordinal
        );
        foreach (Element page in sandbox.Children.Where(item => inserted.Contains(item.Id.Value)))
        {
            // The page that the edit inserts holds no clip id yet, so it is not a placement of its file.
            if (sync.PlanSplit(page, sandbox) is not { Placements.Count: > 0 } split || !claimed.Add(split.Path))
            {
                continue;
            }

            string file = Path.GetFileName(split.Path);
            foreach (HtmlSplitPlacement placement in split.Placements)
            {
                if (scene.IsLayerLocked(placement.Layer))
                {
                    throw new ReconcileException(
                        new ToolError(
                            ErrorCode.ValidationRejected,
                            $"Layer {placement.Layer} is locked, so the element for the clip '{placement.ClipId}' of the composition '{file}' cannot be placed on it.",
                            ElementTarget(page),
                            $"The clips of a composition go on the layers that its tracks ask for, counted from the layer of its page element. Give {DescribeElement(page)} a layer (ZIndex) from which none of them is locked, or ask the user to unlock layer {placement.Layer} in the timeline. {LockHint}"
                        )
                    );
                }

                foreach (Element locked in lockedElements)
                {
                    if (locked.ZIndex.Value == placement.Layer && locked.Range.Intersects(placement.Range))
                    {
                        throw new ReconcileException(
                            new ToolError(
                                ErrorCode.ValidationRejected,
                                $"The element for the clip '{placement.ClipId}' of the composition '{file}' would overlap locked element {DescribeElement(locked)} on layer {placement.Layer}.",
                                ElementTarget(page),
                                $"Give {DescribeElement(page)} another layer (ZIndex), so that the clips are placed on other layers, or ask the user to unlock the locked element in the timeline. {LockHint}"
                            )
                        );
                    }
                }
            }
        }
    }

    // Run inside the step of history of the edit, after its document was written: the Elements that it inserted are in the scene.
    private static CompositionSplits SplitInsertedCompositions(IEditingSession session, Scene scene, ReconcilePlan plan)
    {
        HashSet<Guid> inserted = InsertedElementIds(plan.Changes);
        if (inserted.Count == 0 || HtmlCompositionSync.For(scene) is not { } sync)
        {
            return CompositionSplits.None;
        }

        var changes = new List<ChangeSetEntry>();
        var notes = new List<ValidationOutcome>();
        var pages = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
        MediaTime durationBefore = scene.Duration.Value;
        string[] groupsBefore = ElementGroups.Write(scene.Groups);
        foreach (Element element in scene.Children.Where(item => inserted.Contains(item.Id.Value)).ToArray())
        {
            if (sync.SplitAddedPage(element) is not { } split)
            {
                continue;
            }

            notes.AddRange(
                split.Notes.Select(note => ValidationOutcome.Warning(Path.GetFileName(split.Path), note, options: null))
            );
            if (HtmlCompositionElements.FindTie(element) is null)
            {
                // The file is placed in the scene already, so the Element stays what the edit wrote.
                continue;
            }

            // The Element the agent inserted is the page of the composition from now on, with the clip id, the size and the variables that
            // the composition gives it, and each clip has an Element of its own.
            pages[element.Id.Value.ToString()] = session.Documents.Read(element);
            foreach (Element clip in split.Clips)
            {
                changes.Add(
                    new ChangeSetEntry(
                        ChangeOperations.InsertChild,
                        "$/Elements",
                        clip.Id.Value.ToString(),
                        null,
                        session.Documents.Read(clip),
                        scene.Children.IndexOf(clip)
                    )
                );
            }
        }

        if (pages.Count > 0)
        {
            // A scene that is too short for the clips grows, as it does when a person adds the file to the timeline.
            if (scene.Duration.Value != durationBefore)
            {
                changes.Add(
                    new ChangeSetEntry(
                        ChangeOperations.SetProperty,
                        $"$/{nameof(Scene.Duration)}",
                        scene.Id.Value.ToString(),
                        JsonValue.Create(durationBefore.ToTimeSpan().ToString("c")),
                        JsonValue.Create(scene.Duration.Value.ToTimeSpan().ToString("c"))
                    )
                );
            }

            // The picture of a video and its sound are put in a group, as the importer does.
            string[] groupsAfter = ElementGroups.Write(scene.Groups);
            if (!groupsBefore.SequenceEqual(groupsAfter, StringComparer.Ordinal))
            {
                changes.Add(
                    new ChangeSetEntry(
                        ChangeOperations.SetProperty,
                        $"$/{nameof(Scene.Groups)}",
                        scene.Id.Value.ToString(),
                        ToJsonArray(groupsBefore),
                        ToJsonArray(groupsAfter)
                    )
                );
            }
        }

        return changes.Count == 0 && notes.Count == 0 && pages.Count == 0
            ? CompositionSplits.None
            : new CompositionSplits(changes, notes, pages);
    }

    private static JsonArray ToJsonArray(string[] values) =>
        new([.. values.Select(value => (JsonNode?)JsonValue.Create(value))]);
}

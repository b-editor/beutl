using System.Text.Json.Nodes;
using Beutl.AgentToolkit.Sessions;
using Beutl.Editor.Html;
using Beutl.Graphics;
using Beutl.ProjectSystem;

namespace Beutl.AgentToolkit.Reconciliation;

public sealed partial class Reconciler
{
    // Set for the edit of an agent: an Element that the edit inserts, and that holds a page with timed clips (a composition) and no ClipId,
    // gets the Elements that a person gets by adding the file to the timeline, in the same step of history. An edit that the toolkit
    // builds from what the scene already holds, such as a duplicate, and what is read from the scene's files do not: their Elements
    // are not new media.
    internal bool SplitsCompositions { get; init; }

    private readonly record struct CompositionSplits(IReadOnlyList<ChangeSetEntry> Changes, IReadOnlyList<ValidationOutcome> Notes)
    {
        public static CompositionSplits None { get; } = new([], []);

        // What was applied: the plan, and what the sync did beside it.
        public ReconcilePlan Add(ReconcilePlan plan)
            => Changes.Count == 0 && Notes.Count == 0
                ? plan
                : plan with { Changes = [.. plan.Changes, .. Changes], Validation = [.. plan.Validation, .. Notes] };
    }

    // Run inside the step of history of the edit, after its document was written: the Elements that it inserted are in the scene.
    private static CompositionSplits SplitInsertedCompositions(IEditingSession session, Scene scene, ReconcilePlan plan)
    {
        var inserted = new HashSet<Guid>();
        foreach (ChangeSetEntry change in plan.Changes)
        {
            if (change is { Operation: ChangeOperations.InsertChild, Path: "$/Elements" } && Guid.TryParse(change.TargetId, out Guid id))
            {
                inserted.Add(id);
            }
        }

        if (inserted.Count == 0 || HtmlCompositionSync.For(scene) is not { } sync)
        {
            return CompositionSplits.None;
        }

        var changes = new List<ChangeSetEntry>();
        var notes = new List<ValidationOutcome>();
        MediaTime durationBefore = scene.Duration.Value;
        foreach (Element element in scene.Children.Where(item => inserted.Contains(item.Id.Value)).ToArray())
        {
            if (sync.SplitAddedPage(element) is not { } split)
            {
                continue;
            }

            notes.AddRange(split.Notes.Select(note => ValidationOutcome.Warning(Path.GetFileName(split.Path), note, options: null)));
            if (split.Clips.Count == 0 || HtmlCompositionElements.FindTie(element) is not { } page)
            {
                continue;
            }

            // The Element the agent inserted is the page of the composition from now on, and each clip has an Element of its own.
            changes.Add(new ChangeSetEntry(
                ChangeOperations.SetProperty,
                $"$/Elements[Id={element.Id.Value}]/Objects[Id={page.Id.Value}]/{nameof(HtmlClip.ClipId)}",
                page.Id.Value.ToString(),
                null,
                JsonValue.Create(string.Empty)));
            foreach (Element clip in split.Clips)
            {
                changes.Add(new ChangeSetEntry(
                    ChangeOperations.InsertChild,
                    "$/Elements",
                    clip.Id.Value.ToString(),
                    null,
                    session.Documents.Read(clip),
                    scene.Children.IndexOf(clip)));
            }
        }

        // A scene that is too short for the clips grows, as it does when a person adds the file to the timeline.
        if (changes.Count > 0 && scene.Duration.Value != durationBefore)
        {
            changes.Add(new ChangeSetEntry(
                ChangeOperations.SetProperty,
                $"$/{nameof(Scene.Duration)}",
                scene.Id.Value.ToString(),
                JsonValue.Create(durationBefore.ToTimeSpan().ToString("c")),
                JsonValue.Create(scene.Duration.Value.ToTimeSpan().ToString("c"))));
        }

        return changes.Count == 0 && notes.Count == 0 ? CompositionSplits.None : new CompositionSplits(changes, notes);
    }
}

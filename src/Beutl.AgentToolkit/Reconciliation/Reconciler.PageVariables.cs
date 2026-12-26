using System.Text.Json.Nodes;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Sessions;
using Beutl.Editor.Html;
using Beutl.Graphics;
using Beutl.Media.Html;
using Beutl.ProjectSystem;

namespace Beutl.AgentToolkit.Reconciliation;

// A person who adds a page to the timeline gets a variable for each declaration in its data-composition-variables, and so does an agent:
// an HtmlClip that its edit adds, or gives another Source, gets the ones that it has none for, in the step of history of the edit. The
// split of a composition (Reconciler.Compositions) gives the Elements that it makes theirs.
public sealed partial class Reconciler
{
    // What an HtmlClip was before an edit: the file of its page, and the variables it had.
    private sealed record ClipBefore(string? Page, HashSet<Guid> Variables);

    // A clip that an edit added or gave another page, with the variables it had before.
    private readonly record struct PlacedClip(HtmlClip Clip, string Page, HashSet<Guid> Had);

    // What was done to the variables of a clip: the ones that were made for it, and the ones that were taken off it.
    private sealed record DeclaredVariables(Guid Clip, Guid[] Added, (Guid Id, JsonObject Value, int Index)[] Replaced);

    // The HTML clips of the Elements that the plan touches, which is where an edit can add one or set its Source.
    private static IEnumerable<HtmlClip> FindTouchedClips(Scene scene, ReconcilePlan plan)
    {
        HashSet<Guid> affected = GetAffectedIds(plan);
        return scene
            .Children.Where(element => affected.Contains(element.Id.Value))
            .SelectMany(element => ChildObjects.Walk(element).OfType<HtmlClip>());
    }

    private static Dictionary<Guid, ClipBefore> ReadClips(Scene scene, ReconcilePlan plan)
    {
        var clips = new Dictionary<Guid, ClipBefore>();
        foreach (HtmlClip clip in FindTouchedClips(scene, plan))
        {
            clips.TryAdd(
                clip.Id.Value,
                new ClipBefore(
                    HtmlCompositionElements.GetPath(clip),
                    [.. clip.Variables.Select(variable => variable.Id.Value)]
                )
            );
        }

        return clips;
    }

    private static PlacedClip[] FindPlacedClips(Scene scene, ReconcilePlan plan, Dictionary<Guid, ClipBefore> before)
    {
        var placed = new List<PlacedClip>();
        foreach (HtmlClip clip in FindTouchedClips(scene, plan))
        {
            ClipBefore? was = before.GetValueOrDefault(clip.Id.Value);
            if (HtmlCompositionElements.GetPath(clip) is { } page && !HtmlCompositionElements.SamePath(was?.Page, page))
            {
                placed.Add(new PlacedClip(clip, page, was?.Variables ?? []));
            }
        }

        return [.. placed];
    }

    // Run inside the step of history of the edit, after its document was written. A page that is missing or cannot be read changes nothing.
    private static List<DeclaredVariables> AddDeclaredVariables(
        IEditingSession session,
        PlacedClip[] clips,
        ReconcilePlan plan
    )
    {
        var declared = new List<DeclaredVariables>();
        foreach ((HtmlClip clip, string page, HashSet<Guid> had) in clips)
        {
            // A page is text of a few kilobytes, as a composition is; a larger file is not read.
            if (new FileInfo(page) is not { Exists: true, Length: <= HtmlCompositionPlanner.MaxFileBytes })
            {
                continue;
            }

            IReadOnlyList<HtmlVariableDeclaration> declarations = HtmlVariableDeclaration.ReadFile(page);
            HtmlVariable[] held = [.. clip.Variables];
            // What the edit wrote itself stays as it wrote it, whatever its type.
            HtmlVariable[] written =
            [
                .. held.Where(variable => !had.Contains(variable.Id.Value) || Writes(plan, variable.Id.Value)),
            ];
            HashSet<string> given = [.. written.Select(variable => variable.Name.Value)];
            // One that the clip had under a given name gives way to it where the page declares that name, as the page reads the first.
            foreach (
                HtmlVariable old in held.Except(written)
                    .Where(variable =>
                        given.Contains(variable.Name.Value) && declarations.Any(d => d.Id == variable.Name.Value)
                    )
            )
            {
                clip.Variables.Remove(old);
            }

            // The other declarations get the variables that the clip has none for, and one of another type gives way, as when a
            // person picks the file.
            clip.SyncVariables([.. declarations.Where(d => !given.Contains(d.Id))], removeUndeclared: false);
            if (held.SequenceEqual(clip.Variables))
            {
                continue;
            }

            declared.Add(
                new DeclaredVariables(
                    clip.Id.Value,
                    [.. clip.Variables.Except(held).Select(variable => variable.Id.Value)],
                    [
                        .. held.Select((variable, index) => (Variable: variable, Index: index))
                            .Where(item => !clip.Variables.Contains(item.Variable))
                            .Select(item => (item.Variable.Id.Value, ReadRemoved(session, item.Variable), item.Index)),
                    ]
                )
            );
        }

        return declared;
    }

    // Whether the edit put the object on its clip or changed it; a move writes nothing of it.
    private static bool Writes(ReconcilePlan plan, Guid id)
    {
        string text = id.ToString();
        return plan.Changes.Any(change =>
            change.Operation != ChangeOperations.MoveChild
            && (
                string.Equals(change.TargetId, text, StringComparison.OrdinalIgnoreCase)
                || change.Path.Contains($"[Id={text}]", StringComparison.OrdinalIgnoreCase)
            )
        );
    }

    // As the change set holds an entry that was taken out of a list.
    private static JsonObject ReadRemoved(IEditingSession session, HtmlVariable variable)
    {
        JsonObject value = session.Documents.Read(variable);
        value.Remove(SchemaVersion.PropertyName);
        return value;
    }

    // The change set tells what was done, so that createdIds names the variables. Where the edit wrote the clip whole, they are part
    // of what it wrote, as the variables of the Elements of a composition are; a clip that was there has changes of its own.
    private static ReconcilePlan TellDeclaredVariables(
        ReconcilePlan plan,
        List<DeclaredVariables> declared,
        JsonObject document
    )
    {
        if (declared.Count == 0)
        {
            return plan;
        }

        Dictionary<Guid, JsonObject> objects = IndexObjectsById(document);
        List<ChangeSetEntry> changes = [.. plan.Changes];
        // The change that wrote each object whole.
        var writers = new Dictionary<Guid, int>();
        for (int i = 0; i < changes.Count; i++)
        {
            if (changes[i].NewValue is JsonObject value)
            {
                foreach (Guid id in IndexObjectsById(value).Keys)
                {
                    writers.TryAdd(id, i);
                }
            }
        }

        foreach (DeclaredVariables item in declared)
        {
            if (
                !objects.TryGetValue(item.Clip, out JsonObject? clip)
                || clip[nameof(HtmlClip.Variables)] is not JsonArray held
            )
            {
                continue;
            }

            if (writers.TryGetValue(item.Clip, out int writer))
            {
                var value = (JsonObject)changes[writer].NewValue!.DeepClone();
                IndexObjectsById(value)[item.Clip][nameof(HtmlClip.Variables)] = held.DeepClone();
                changes[writer] = changes[writer] with { NewValue = value };
            }
            else if (
                changes.FirstOrDefault(change =>
                    change.Operation == ChangeOperations.SetProperty
                    && string.Equals(change.TargetId, item.Clip.ToString(), StringComparison.OrdinalIgnoreCase)
                    && change.Path.EndsWith($"/{nameof(HtmlClip.Source)}", StringComparison.Ordinal)
                ) is
                { } source
            )
            {
                // The list of the variables, beside the Source that the edit set.
                string path = source.Path[..^nameof(HtmlClip.Source).Length] + nameof(HtmlClip.Variables);
                changes.AddRange(
                    item.Replaced.Select(replaced => new ChangeSetEntry(
                        ChangeOperations.RemoveChild,
                        path,
                        replaced.Id.ToString(),
                        replaced.Value,
                        null,
                        replaced.Index
                    ))
                );
                changes.AddRange(
                    item.Added.Select(id => new ChangeSetEntry(
                        ChangeOperations.InsertChild,
                        path,
                        id.ToString(),
                        null,
                        objects[id].DeepClone(),
                        held.IndexOf(objects[id])
                    ))
                );
            }
        }

        return plan with
        {
            Changes = changes,
        };
    }
}

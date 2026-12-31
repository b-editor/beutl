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

// Lufs is that of all elements of the same recording together, which get the same change.
public sealed record LeveledElement(string ElementId, double? Lufs, double GainDb, string Status);

public sealed record LevelElementVolumesResponse(bool Changed, double TargetLufs, IReadOnlyList<LeveledElement> Elements)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? LimitedElementIds { get; init; }
}

public sealed partial class TimelineEditTools
{
    [McpServerTool(Name = "level_element_volumes")]
    [Description("Brings the voices of several elements to one loudness by their volumes, as Level Volume on the timeline does. Each element is measured by itself, with its volume and effects and without the rest of the mix, which measure_audio_loudness cannot do. All cuts of one recording get the same change, so quiet words stay quiet and the noise behind a voice does not jump at the cuts; when every element is from the same recording, the cuts are brought to each other instead. A limiter at -1 dB is added where a peak would clip. Without a target the elements meet at their average. Use it before ducking and mixing, and loudnessLufs of export_video for the loudness of the whole. Returns what each element measured and by how much it changed. One undo step.")]
    public ValueTask<ToolResult<LevelElementVolumesResponse>> LevelElementVolumes(
        [Description("IDs of the elements to level, from read_document_summary. An element with only a picture stands for the sounds linked with it.")]
        string[] elementIds,
        [Description("Loudness to bring them to, in LUFS from -40 to -5. Supply this, referenceElementId, or neither.")]
        double? loudnessLufs = null,
        [Description("ID of one of the elements whose recording stays as it is and gives the loudness for the others.")]
        string? referenceElementId = null,
        CancellationToken cancellationToken = default)
        => ExecuteAsync(async () =>
        {
            if (loudnessLufs is not null && referenceElementId is not null)
                throw ReconcileException.Rejected("Supply loudnessLufs or referenceElementId, not both.", nameof(referenceElementId));
            if (loudnessLufs is { } lufs && lufs is not (>= VolumeTarget.LeastLufs and <= VolumeTarget.MostLufs))
            {
                throw ReconcileException.Rejected(
                    $"loudnessLufs must be from {VolumeTarget.LeastLufs} to {VolumeTarget.MostLufs}.", nameof(loudnessLufs));
            }

            IEditingSession session = sessions.RequireSession();
            SceneAnalysisGuard? guard = null;
            try
            {
                // A copy is measured, as the scene can be edited meanwhile, and so that a file session is not held up.
                (Scene copy, Guid[] ids, HashSet<Guid> locked, Guid? reference) = session.ReadOnSession(() =>
                {
                    Scene scene = RequireSceneRoot(session);
                    Element[] targets = VolumeLevels.FindTargets(scene, ReadElements(scene, elementIds));
                    if (targets.Length == 0)
                        throw ReconcileException.Rejected("None of these elements has a sound that can be measured.", nameof(elementIds));
                    if (targets.All(scene.IsElementLocked)) throw LockedEdit(scene, targets[0]);
                    if (loudnessLufs is null && targets.Length < 2)
                        throw ReconcileException.Rejected("Supply at least two elements with a sound, or loudnessLufs.", nameof(elementIds));

                    Element? chosen = referenceElementId is null
                        ? null
                        : VolumeLevels.FindTargets(scene, [ReadElement(scene, referenceElementId)]).FirstOrDefault(targets.Contains)
                          ?? throw ReconcileException.Rejected("The reference must be one of the elements, with a sound.", nameof(referenceElementId));
                    guard = new SceneAnalysisGuard(session, scene, "level_element_volumes", "loudness measurement");
                    ObservePlacedScenes(guard, scene);
                    // Asked here, as the copy does not know which elements are kept for recovery.
                    return (SceneSnapshot.Create(scene), targets.Select(element => element.Id.Value).ToArray(),
                        targets.Where(scene.IsElementLocked).Select(element => element.Id.Value).ToHashSet(), chosen?.Id.Value);
                });

                Element[] measured = [.. ids.Select(id => RequireElement(copy.Children.Where(element => element.Id.Value == id), id))];
                VolumeGroup[] groups = VolumeLevels.Group(measured);
                var target = new VolumeTarget(
                    reference is { } own ? groups.First(group => group.Elements.Any(element => element.Id.Value == own)) : null, loudnessLufs);
                using var levels = new VolumeLevels(copy, measured, session.Fonts, decoders);
                VolumeResult result = await levels.FindAsync(groups, target, progress: null, cancellationToken).ConfigureAwait(false)
                    ?? throw ReconcileException.Rejected(
                        reference is null ? "These elements are silent, or heard for less than 0.4 seconds." : "The reference is silent, or heard for less than 0.4 seconds.",
                        reference is null ? nameof(elementIds) : nameof(referenceElementId));
                result = result with
                {
                    Changes = result.Changes.Where(change => !locked.Contains(change.Key.Id.Value)).ToDictionary(),
                    Loud = [.. result.Loud.Where(element => !locked.Contains(element.Id.Value))],
                };
                (IReadOnlyList<VolumeChange> plan, double? reached) = levels.Plan(groups, target);
                LeveledElement[] reports = [.. measured.Select(Describe)];
                string[] limited = ElementIds(result.Loud);
                if (result.Changes.Count == 0)
                {
                    return session.ReadOnSession(() =>
                    {
                        guard!.Check(RequireSceneRoot(session));
                        return new LevelElementVolumesResponse(false, reached!.Value, reports);
                    });
                }

                return await MutateSceneAsync(session, (scene, history) =>
                {
                    guard!.Check(scene);
                    history.ExecuteInTransaction(
                        () => VolumeLevels.Apply(result with
                        {
                            Changes = result.Changes.ToDictionary(change => Find(change.Key), change => change.Value),
                            Loud = [.. result.Loud.Select(Find)],
                        }),
                        CommandNames.LevelVolume, cancellationToken: cancellationToken);
                    return (true, new LevelElementVolumesResponse(true, reached!.Value, reports)
                    {
                        LimitedElementIds = limited.Length > 0 ? limited : null,
                    });

                    Element Find(Element element)
                        => RequireElement(scene.Children.Where(child => child.Id.Value == element.Id.Value), element.Id.Value);
                }, cancellationToken).ConfigureAwait(false);

                LeveledElement Describe(Element element)
                {
                    VolumeChange change = plan.First(entry => entry.Group.Elements.Contains(element));
                    string status = result.Changes.ContainsKey(element) ? "changed"
                        : change.Lufs is null ? "silent"
                        : !change.IsNeeded ? "even"
                        : locked.Contains(element.Id.Value) ? "locked"
                        : "driven_by_expression";
                    return new LeveledElement(
                        element.Id.Value.ToString(), change.Lufs, result.Changes.GetValueOrDefault(element), status);
                }
            }
            finally
            {
                guard?.Dispose();
            }
        });

    // An edit of a scene that an element plays changes its sound too, and does not count as one of the scene around it.
    private static void ObservePlacedScenes(SceneAnalysisGuard guard, Scene scene)
    {
        var known = new HashSet<Scene> { scene };
        var open = new Queue<Scene>(known);
        while (open.TryDequeue(out Scene? current))
        {
            foreach (Scene placed in SceneSnapshot.EnumerateReferenceTargets(current).OfType<Scene>().Where(known.Add))
            {
                guard.Observe(placed);
                open.Enqueue(placed);
            }
        }
    }
}

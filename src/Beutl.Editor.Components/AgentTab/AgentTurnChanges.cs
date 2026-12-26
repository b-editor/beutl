using Beutl.Agents;
using Beutl.Editor.VersionControl.Changes;
using Beutl.Media;

namespace Beutl.Editor.Components.AgentTab;

// How a thread keeps what the version control feature tells of the changes between two states of a scene, of which the
// path is the scene's Id.
internal static class AgentTurnChanges
{
    // Enough to go through one by one. What a turn changed beyond that is only counted.
    private const int MaxElements = 30;
    private const int MaxChanges = 12;

    public static int CountOf(SceneChanges scene) =>
        scene.SceneItems.Sum(item => item.Count) + scene.Elements.Sum(element => element.Items.Sum(item => item.Count));

    public static AgentTurnSceneEdits ToRecord(SceneChanges scene, string name, int transactionCount) =>
        new(
            name,
            transactionCount,
            scene.ScenePath,
            ToRecords(scene.SceneItems),
            [
                .. scene
                    .Elements.Take(MaxElements)
                    .Select(element => new AgentElementChanges(
                        element.ElementId.ToString("D"),
                        element.Name,
                        element.Status switch
                        {
                            ElementChangeStatus.Added => AgentElementStatus.Added,
                            ElementChangeStatus.Removed => AgentElementStatus.Removed,
                            _ => AgentElementStatus.Changed,
                        },
                        element.Start.ToSeconds(),
                        element.Length.ToSeconds(),
                        element.Layer,
                        ToRecords(element.Items)
                    )),
            ],
            scene.Elements.Count,
            CountOf(scene)
        );

    // Null for a scene of which the thread only keeps the number of edits.
    public static SceneChanges? FromRecord(AgentTurnSceneEdits edits) =>
        edits is { SceneId: { } id, Elements: { } elements }
            ? new SceneChanges(
                id,
                edits.Scene,
                FromRecords(edits.Changes),
                [
                    .. elements
                        .Where(element => Guid.TryParse(element.ElementId, out _))
                        .Select(element => new ElementChanges(
                            Guid.Parse(element.ElementId),
                            element.Status switch
                            {
                                AgentElementStatus.Added => ElementChangeStatus.Added,
                                AgentElementStatus.Removed => ElementChangeStatus.Removed,
                                _ => ElementChangeStatus.Modified,
                            },
                            element.Name,
                            "",
                            element.Layer,
                            MediaTime.FromSeconds(element.StartSeconds),
                            MediaTime.FromSeconds(element.DurationSeconds),
                            default,
                            FromRecords(element.Changes)
                        )),
                ]
            )
            : null;

    private static AgentSceneChange[] ToRecords(IReadOnlyList<ProjectChange> items) =>
        [
            .. items
                .Take(MaxChanges)
                .Select(item => new AgentSceneChange(
                    item.Kind.ToString(),
                    item.Title,
                    item.Path,
                    ToRecord(item.OldValue),
                    ToRecord(item.NewValue),
                    item.Time?.ToSeconds(),
                    item.ObjectPath.Count > 0 ? [.. item.ObjectPath.Select(id => id.ToString("D"))] : null,
                    item.PropertyName,
                    item.KeyFrameId?.ToString("D"),
                    item.MarkerId?.ToString("D"),
                    item.Count
                )),
        ];

    private static AgentSceneValue? ToRecord(ProjectChangeValue? value) =>
        value is null ? null : new(value.Text, value.Color?.ToString(), value.Time?.ToSeconds());

    private static ProjectChange[] FromRecords(IReadOnlyList<AgentSceneChange>? changes) =>
        [
            .. (changes ?? []).Select(change => new ProjectChange(
                Enum.TryParse(change.Kind, out ProjectChangeKind kind) ? kind : ProjectChangeKind.Other,
                change.Title,
                change.Path,
                FromRecord(change.OldValue),
                FromRecord(change.NewValue),
                change.TimeSeconds is { } time ? MediaTime.FromSeconds(time) : null,
                [.. (change.ObjectIds ?? []).Select(ToId).OfType<Guid>()],
                change.Property,
                ToId(change.KeyFrameId),
                ToId(change.MarkerId),
                change.Count
            )),
        ];

    private static ProjectChangeValue? FromRecord(AgentSceneValue? value) =>
        value is null
            ? null
            : new(
                value.Text,
                Color.TryParse(value.Color, out Color color) ? color : null,
                value.Seconds is { } seconds ? MediaTime.FromSeconds(seconds) : null
            );

    private static Guid? ToId(string? text) => Guid.TryParse(text, out Guid id) ? id : null;
}

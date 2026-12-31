using Beutl.Engine;
using Beutl.Media;
using Beutl.Serialization;

namespace Beutl.ProjectSystem;

// An object that puts a scene into another one: SceneDrawable its picture, SceneSound its sound. What it gives to an input of
// the scene holds for this placement only.
internal interface IScenePlacement : IHierarchical
{
    IExpressionProperty<Scene?> ReferencedScene { get; }

    // Saved only when there are any.
    IListProperty<SceneInputValue> InputValues { get; }

    IProperty<TimeRange> TimeRange { get; }

    // The properties that say which moment of the scene is there when.
    IReadOnlyList<IProperty> TimeMapping { get; }

    // Whether the scene runs along with the timeline, so that a moment of it stays at its place there.
    bool RunsWithTimeline => true;

    // How the moments of scene lie on the timeline while this placement shows the one at time.
    SceneClock CreateClock(Scene scene, MediaTime time);
}

internal static class ScenePlacementExtensions
{
    // The values that the scene has inputs for, each with the name of its input, in the order of the scene.
    public static IEnumerable<(SceneInputValue Value, string Name)> GetNamedInputValues(this IScenePlacement placement)
        => placement.InputValues.Count == 0 || SceneReference.Find(placement, placement.ReferencedScene) is not { } scene
            ? []
            : scene.Inputs.SelectMany(input => placement.InputValues
                .Where(value => value.InputId.Value == input.Id.Value)
                .Take(1)
                .Select(value => (value, input.Name.Value)));

    // The objects that the values are, such as a brush with a video. They are the placement's own and run on its clock. What an expression
    // or a presenter names belongs to something else.
    public static IEnumerable<EngineObject> GetOwnedInputs(this IScenePlacement placement)
        => placement.InputValues.SelectMany(static value => value.GetValueProperties())
            .Where(static property => property is not IExpressionProperty { HasExpression: true })
            .Select(static property => property.Value).OfType<EngineObject>()
            .Where(static obj => !PaintInputs.IsPresenter(obj));

    // What the inputs of scene, which placement shows, are read with while it shows time.
    public static EvaluationContext CreateInputContext(this IScenePlacement placement, Scene scene, MediaTime time)
    {
        using SceneClock clock = placement.CreateClock(scene, time);
        MediaTime sceneTime = clock.ToScene(time);
        return new EvaluationContext(sceneTime) { Substitution = placement.CreateSubstitution(scene, time - sceneTime, null) };
    }

    // What stands in for the inputs of scene while placement shows it. timeOffset leads from a time of scene to the one of the
    // scene that the placement is in, for which outer stands in.
    public static ObjectSubstitution? CreateSubstitution(
        this IScenePlacement placement, Scene scene, MediaTime timeOffset, ObjectSubstitution? outer)
        => placement.CreateStandIns(scene) is { } standIns ? new ObjectSubstitution(standIns, timeOffset, outer) : null;

    // The values by the Ids of the holders that they stand in for, or null when none does.
    public static IReadOnlyDictionary<Guid, IReadOnlyList<IProperty>>? CreateStandIns(this IScenePlacement placement, Scene scene)
    {
        if (placement.InputValues.Count == 0) return null;

        Dictionary<Guid, IReadOnlyList<IProperty>>? standIns = null;
        foreach (SceneInputValue value in placement.InputValues)
        {
            // The scene's own value shows where it has no such input, and while the type of this holder is missing.
            if (value.GetValueProperties() is { Count: > 0 } properties && value.FindInput(scene)?.Holder.Value is { } holder)
                (standIns ??= []).TryAdd(holder.Id.Value, properties);
        }

        return standIns;
    }

    public static void SerializeInputValues(this IScenePlacement placement, ICoreSerializationContext context)
    {
        if (placement.InputValues.Count > 0)
            context.SetValue(nameof(IScenePlacement.InputValues), placement.InputValues);
    }

    public static void DeserializeInputValues(this IScenePlacement placement, ICoreSerializationContext context)
    {
        if (context.GetValue<SceneInputValue[]>(nameof(IScenePlacement.InputValues)) is { } values)
            placement.InputValues.Replace(values);
    }
}

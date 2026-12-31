namespace Beutl.ProjectSystem;

// A value that one placement gives to an input of the scene it draws or plays, so that another placement of the same scene
// can show something else. Its keyframes count from the start of the placed element.
public sealed partial class SceneInputValue : SceneInputContent
{
    public SceneInputValue()
    {
        ScanProperties<SceneInputValue>();
        InputId.Edited += (_, _) => RaiseEdited();
    }

    // The Id of the SceneInput whose value this gives the scene.
    public IProperty<Guid> InputId { get; } = Property.CreateValue(Guid.Empty);

    // The placement that this is a copy of the scene's value for, until an edit makes it one of the placement's. Null once it is.
    internal IScenePlacement? DraftFor { get; set; }

    // Whether property belongs to such a copy, which nothing in the project can refer to.
    internal static bool IsDraft(IProperty property) => FindDraftPlacement(property) is not null;

    internal static IScenePlacement? FindDraftPlacement(IProperty property)
        => (property.GetOwnerObject() as IHierarchical)?.FindHierarchicalParent<SceneInputValue>(includeSelf: true)?.DraftFor;

    // That input, or null where scene has none.
    internal SceneInput? FindInput(Scene scene) => scene.Inputs.FirstOrDefault(input => input.Id.Value == InputId.Value);
}

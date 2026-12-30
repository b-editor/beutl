namespace Beutl.ProjectSystem;

// A value that one placement gives to an input of the scene it draws, so that another placement of the same scene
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

    // That input, or null where scene has none.
    internal SceneInput? FindInput(Scene scene) => scene.Inputs.FirstOrDefault(input => input.Id.Value == InputId.Value);
}

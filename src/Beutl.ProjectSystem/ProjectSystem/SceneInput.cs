namespace Beutl.ProjectSystem;

// A named value of a scene that the properties of the scene's objects can link to, so that one value drives all of
// them. Its keyframes count from the start of the scene.
public sealed partial class SceneInput : SceneInputContent
{
    public SceneInput()
    {
        ScanProperties<SceneInput>();
    }

    // The input whose value property holds, or null.
    public static SceneInput? Find(IProperty property)
    {
        ArgumentNullException.ThrowIfNull(property);
        return property.GetOwnerObject() is { } owner
               && owner is IHierarchical { HierarchicalParent: SceneInput input }
               && ReferenceEquals(input.Holder.Value, owner)
               && input.PropertyNames.Contains(property.Name)
            ? input
            : null;
    }
}

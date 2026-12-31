using Beutl.Engine.Expressions;

namespace Beutl.ProjectSystem;

// How SceneDrawable and SceneSound read the scene their ReferencedScene names. The editor stores a reference and leaves
// the value null, and playback reads the reference over any value that is stored.
internal static class SceneReference
{
    // A plain reference names one scene for the whole clip; any other expression can pick another as it plays.
    public static bool IsDynamic(IExpressionProperty<Scene?> property)
        => property.Expression is not (null or IReferenceExpression { HasPropertyPath: false });

    // Null when no scene is named or a reference finds none, which plays nothing. A referenced scene is an item of the
    // project, so this needs no walk of the object graph, which edits would repeat for every gesture.
    public static MediaTime? GetDuration(IHierarchical owner, IExpressionProperty<Scene?> property) => Find(owner, property)?.Duration.Value;

    // The one scene that property names for the whole clip. Null as above, and where the scene can change.
    public static Scene? Find(IHierarchical owner, IExpressionProperty<Scene?> property)
        => Find(owner.FindHierarchicalParent<Project>(), property);

    // The same for a property whose owner is not in project itself, as the copy that is shown for several elements.
    public static Scene? Find(Project? project, IExpressionProperty<Scene?> property)
        => property.Expression switch
        {
            null => property.Value,
            IReferenceExpression { HasPropertyPath: false } reference => project?.Items
                .FirstOrDefault(item => item.Id.Value == reference.ObjectId) as Scene,
            _ => null
        };
}

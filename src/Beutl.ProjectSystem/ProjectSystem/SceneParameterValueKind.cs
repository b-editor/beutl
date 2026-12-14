namespace Beutl.ProjectSystem;

// Which value slot a scene parameter or a SceneDrawable's override of it holds. One
// parameter has one kind, so every instance of the scene reads its value the same way;
// a number serves the int, float and double properties it may be bound to.
public enum SceneParameterValueKind
{
    String,
    Number,
    Bool,
    Color
}

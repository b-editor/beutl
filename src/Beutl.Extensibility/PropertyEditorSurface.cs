namespace Beutl.Extensibility;

// Where an editor's control is shown.
internal enum PropertyEditorSurface
{
    Panel,
    Node,
    ListItem,
    Settings,

    // The property panel of an element, where the name is inside the box and two boxes fit in a row.
    Field,

    // Below an input of a node that holds an object: what the object has. An editor without a control for nodes shows the one
    // that it has for the panel.
    NodeObject,
}

internal static class PropertyEditorSurfaces
{
    // Whether editors look like the fields of the property panel there: the name inside the box, and the value at its end.
    public static bool ShowsFields(this PropertyEditorSurface surface)
        => surface is PropertyEditorSurface.Field || surface.IsInNode();

    public static bool IsInNode(this PropertyEditorSurface surface)
        => surface is PropertyEditorSurface.Node or PropertyEditorSurface.NodeObject;
}

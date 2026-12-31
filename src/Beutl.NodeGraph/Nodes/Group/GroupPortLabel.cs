using Beutl.Serialization;

namespace Beutl.NodeGraph.Nodes.Group;

// The name and the label of a port that leads a port of an inner node out of a group, or out of the graph. The label is that of the inner
// port, unless the user gave the port a name of its own.
internal static class GroupPortLabel
{
    // Making the link gives the port the name of the inner one.
    public static void Take(INodeMember port, INodeMember? inner)
    {
        if (inner is null) return;

        port.Name.Value = inner.Name.Value;
        port.Display.Value = inner.Display.Value;
    }

    // Reading a file and replaying the history bring the link back too, and the port may have been renamed since it was made.
    public static void Restore(INodeMember port, INodeMember? inner)
    {
        if (inner is not null && (string.IsNullOrEmpty(port.Name.Value) || IsNamedAfter(port, inner))) Take(port, inner);
    }

    public static void Update(INodeMember port, IEnumerable<INodeMember?> inner)
        => port.Display.Value = inner.FirstOrDefault(other => other is not null && IsNamedAfter(port, other))?.Display.Value;

    // An inner port is named after its property, which can have been renamed since the file was saved.
    private static bool IsNamedAfter(INodeMember port, INodeMember inner)
        => FormerPersistedNames.IsMemberKey(port.Name.Value, inner.Name.Value, inner.Property?.GetEngineProperty()?.GetAttributes());
}

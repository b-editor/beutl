using System.Text.Json.Nodes;
using Beutl.Language;
using Beutl.NodeGraph;

namespace Beutl.Editor.VersionControl.Changes;

// A node graph is reported as nodes and connections, not member by member. What records a connection besides the
// connection itself adds nothing: the ports' references to it, its status, and the expression that a connected port
// puts on the property it stands for.
internal sealed partial class ElementChangeClassifier
{
    private const string NodesKey = nameof(GraphModel.Nodes);
    private const string ConnectionsKey = nameof(GraphModel.AllConnections);
    private const string PositionKey = nameof(GraphNode.Position);
    private const string EditorSizeKey = nameof(GraphNode.EditorSize);
    private const string IsExpandedKey = nameof(GraphNode.IsExpanded);
    private const string ItemsKey = nameof(GraphNode.Items);
    private const string NestedInputPortsKey = nameof(GraphNode.NestedInputPorts);
    private const string InputKey = nameof(Connection.Input);
    private const string OutputKey = nameof(Connection.Output);

    // An input port saves the Id of its connection, an output port the Ids of its connections.
    private const string PortConnectionKey = "Connection";
    private const string PortConnectionsKey = "Connections";

    // A port's value, as NodePropertyAdapter saves it.
    private const string SetterKey = "Setter";

    // The animation a Setter wrapper holds when the port is animated, beside its Value.
    private const string AnimationKey = "Animation";

    private static bool IsGraph(Type? type) => type is not null && typeof(GraphModel).IsAssignableFrom(type);

    private static bool IsNodeMember(Type? type) => type is not null && typeof(NodeMember).IsAssignableFrom(type);

    private static bool IsPortBookkeeping(string name) => name is PortConnectionKey or PortConnectionsKey;

    private void CompareGraph(Frame frame, JsonObject oldGraph, JsonObject newGraph)
    {
        foreach (
            (string name, string? oldKey, string? newKey) in PersistedMembers.PairMembers(
                oldGraph,
                newGraph,
                frame.OwnerType
            )
        )
        {
            if (name is PersistedJson.IdKey or PersistedJson.TypeKey)
            {
                continue;
            }

            JsonNode? oldNode = PersistedJson.Get(oldGraph, oldKey);
            JsonNode? newNode = PersistedJson.Get(newGraph, newKey);
            if (
                name == NodesKey
                && oldNode is JsonArray oldNodes
                && newNode is JsonArray newNodes
                && IsIdentityArray(oldNodes, newNodes)
            )
            {
                CompareNodes(frame, oldNodes, newNodes);
            }
            else if (
                name == ConnectionsKey
                && oldNode is JsonArray oldConnections
                && newNode is JsonArray newConnections
                && IsIdentityArray(oldConnections, newConnections)
            )
            {
                CompareConnections(
                    frame,
                    oldConnections,
                    newConnections,
                    GetPortLabels(oldGraph[NodesKey] as JsonArray),
                    GetPortLabels(newGraph[NodesKey] as JsonArray)
                );
            }
            else
            {
                CompareMember(frame, name, oldGraph, oldKey, newGraph, newKey, ProjectChangeKind.PropertyChanged);
            }
        }
    }

    // Moving, resizing or folding nodes is one item for the graph, counting the nodes; the order of the nodes in the
    // list is not shown.
    private void CompareNodes(Frame frame, JsonArray oldArray, JsonArray newArray)
    {
        var (oldNodes, oldPositions) = IdentityItems.Of(oldArray);
        var (newNodes, newPositions) = IdentityItems.Of(newArray);

        foreach ((Guid id, JsonObject node) in oldNodes)
        {
            if (!newPositions.ContainsKey(id))
            {
                AddNode(Strings.VersionChange_RemovedFormat, frame, node);
            }
        }

        foreach ((Guid id, JsonObject node) in newNodes)
        {
            if (!oldPositions.ContainsKey(id))
            {
                AddNode(Strings.VersionChange_AddedFormat, frame, node);
            }
        }

        int rearranged = 0;
        foreach ((Guid id, JsonObject node) in newNodes)
        {
            if (!oldPositions.TryGetValue(id, out int oldPosition))
            {
                continue;
            }

            JsonObject oldNode = oldNodes[oldPosition].Item;
            if (
                !PersistedJson.Equal(oldNode[PositionKey], node[PositionKey])
                || !PersistedJson.Equal(oldNode[EditorSizeKey], node[EditorSizeKey])
                || !PersistedJson.Equal(oldNode[IsExpandedKey], node[IsExpandedKey])
            )
            {
                rearranged++;
            }

            PersistedType oldType = PersistedType.Of(oldNode, null);
            PersistedType newType = PersistedType.Of(node, null);
            if (oldType.IsSameAs(newType))
            {
                CompareNode(frame.Enter(id, GetObjectName(node, newType), newType.Type), oldNode, node);
            }
            else
            {
                AddNode(Strings.VersionChange_RemovedFormat, frame, oldNode);
                AddNode(Strings.VersionChange_AddedFormat, frame, node);
            }
        }

        if (rearranged > 0)
        {
            _items.Add(
                new ProjectChange(
                    ProjectChangeKind.NodeGraphChanged,
                    Strings.VersionChange_NodesRearranged,
                    frame.GetPath(null),
                    null,
                    null,
                    null,
                    frame.ObjectPath,
                    NodesKey,
                    Count: rearranged
                )
            );
        }
    }

    private void CompareNode(Frame frame, JsonObject oldNode, JsonObject newNode)
    {
        foreach (
            (string name, string? oldKey, string? newKey) in PersistedMembers.PairMembers(
                oldNode,
                newNode,
                frame.OwnerType
            )
        )
        {
            if (name is PersistedJson.IdKey or PersistedJson.TypeKey or PositionKey or EditorSizeKey or IsExpandedKey)
            {
                continue;
            }

            CompareMember(frame, name, oldNode, oldKey, newNode, newKey, ProjectChangeKind.PropertyChanged);
        }
    }

    // A port's Setter wrapper holds the port's value and, when the port is animated, its animation
    // (PropertyEntrySerializer). Comparing the wrapper as one value would show the whole animation as JSON, so
    // when both sides hold one the value stays the port's own change and the animation is compared as an ordinary
    // property's animation is, except that the port frame already ends at the port: key frame items add no
    // further name to its path. Their times count from the element's start, as other animations' do.
    private void ComparePortSetter(Frame frame, JsonObject oldSetter, JsonObject newSetter)
    {
        var oldAnimation = (JsonObject)oldSetter[AnimationKey]!;
        var newAnimation = (JsonObject)newSetter[AnimationKey]!;

        if (!PersistedType.Of(oldAnimation, null).IsSameAs(PersistedType.Of(newAnimation, null)))
        {
            // A different animation type replaces the animation, as CompareAnimations reports for a property;
            // comparing members across types would pair up key frames of different kinds.
            AddValueChange(frame, SetterKey, oldSetter, newSetter, ProjectChangeKind.PropertyChanged);
            return;
        }

        if (!PersistedValues.Match(oldSetter[ValueKey], newSetter[ValueKey], GetNodeMemberValueType(frame.OwnerType)))
        {
            AddValueChange(
                frame,
                SetterKey,
                oldSetter[ValueKey],
                newSetter[ValueKey],
                ProjectChangeKind.PropertyChanged
            );
        }

        Guid? animationId = PersistedJson.TryGetId(newAnimation, out Guid id) ? id : null;
        Frame animationFrame = frame with
        {
            OwnerType = PersistedType.Of(newAnimation, null).Type,
            ObjectPath = animationId is { } animationGuid ? [.. frame.ObjectPath, animationGuid] : frame.ObjectPath,
        };
        foreach (
            (string name, string? oldKey, string? newKey) in PersistedMembers.PairMembers(
                oldAnimation,
                newAnimation,
                animationFrame.OwnerType
            )
        )
        {
            if (name is PersistedJson.IdKey or PersistedJson.TypeKey)
            {
                continue;
            }

            if (
                name == KeyFramesKey
                && PersistedJson.Get(oldAnimation, oldKey) is JsonArray oldKeyFrames
                && PersistedJson.Get(newAnimation, newKey) is JsonArray newKeyFrames
            )
            {
                CompareKeyFrames(
                    frame,
                    SetterKey,
                    null,
                    oldKeyFrames,
                    newKeyFrames,
                    GetTimeOrigin(oldAnimation, frame.OldAnchorStart),
                    GetTimeOrigin(newAnimation, frame.NewAnchorStart)
                );
            }
            else
            {
                CompareMember(
                    animationFrame,
                    name,
                    oldAnimation,
                    oldKey,
                    newAnimation,
                    newKey,
                    ProjectChangeKind.PropertyChanged
                );
            }
        }
    }

    // A connection is named by its ends, each "node › port", the output first. One whose ends changed is a
    // connection removed and another added.
    private void CompareConnections(
        Frame frame,
        JsonArray oldArray,
        JsonArray newArray,
        Dictionary<Guid, string> oldPorts,
        Dictionary<Guid, string> newPorts
    )
    {
        var (oldConnections, oldPositions) = IdentityItems.Of(oldArray);
        var (newConnections, newPositions) = IdentityItems.Of(newArray);

        foreach ((Guid id, JsonObject connection) in oldConnections)
        {
            if (!newPositions.ContainsKey(id))
            {
                AddConnection(Strings.VersionChange_DisconnectedFormat, frame, connection, oldPorts);
            }
        }

        foreach ((Guid id, JsonObject connection) in newConnections)
        {
            if (!oldPositions.TryGetValue(id, out int oldPosition))
            {
                AddConnection(Strings.VersionChange_ConnectedFormat, frame, connection, newPorts);
                continue;
            }

            JsonObject oldConnection = oldConnections[oldPosition].Item;
            if (
                !PersistedJson.Equal(oldConnection[InputKey], connection[InputKey])
                || !PersistedJson.Equal(oldConnection[OutputKey], connection[OutputKey])
            )
            {
                AddConnection(Strings.VersionChange_DisconnectedFormat, frame, oldConnection, oldPorts);
                AddConnection(Strings.VersionChange_ConnectedFormat, frame, connection, newPorts);
            }
        }
    }

    private void AddNode(string format, Frame frame, JsonObject node)
    {
        Add(
            ProjectChangeKind.NodeGraphChanged,
            Format(format, GetObjectName(node, PersistedType.Of(node, null))),
            frame,
            null,
            NodesKey
        );
    }

    private void AddConnection(string format, Frame frame, JsonObject connection, Dictionary<Guid, string> ports)
    {
        Add(
            ProjectChangeKind.NodeGraphChanged,
            Format(format, GetPortLabel(connection[OutputKey], ports), GetPortLabel(connection[InputKey], ports)),
            frame,
            null,
            ConnectionsKey
        );
    }

    // "node › port" of each port of the nodes, keyed by the port's Id.
    private static Dictionary<Guid, string> GetPortLabels(JsonArray? nodes)
    {
        var labels = new Dictionary<Guid, string>();
        foreach (JsonNode? node in nodes ?? [])
        {
            if (node is not JsonObject nodeObject)
            {
                continue;
            }

            PersistedType nodeType = PersistedType.Of(nodeObject, null);
            string nodeName = GetObjectName(nodeObject, nodeType);
            foreach (string listKey in (string[])[ItemsKey, NestedInputPortsKey])
            {
                foreach (JsonNode? port in nodeObject[listKey] as JsonArray ?? [])
                {
                    if (port is JsonObject portObject && PersistedJson.TryGetId(portObject, out Guid id))
                    {
                        labels.TryAdd(id, nodeName + PathSeparator + GetPortName(portObject, nodeType.Type));
                    }
                }
            }
        }

        return labels;
    }

    private static string GetPortLabel(JsonNode? reference, Dictionary<Guid, string> ports)
    {
        string text = reference is null ? string.Empty : PersistedJson.ToText(reference);
        return Guid.TryParse(text, out Guid id) && ports.TryGetValue(id, out string? label) ? label : text;
    }

    // A port is named after the node property it stands for, as the node shows it, when the node declares one.
    private static string GetPortName(JsonObject port, Type? nodeType) =>
        PersistedJson.GetString(port, NameKey) is { Length: > 0 } name
            ? PersistedMembers.DisplayName(nodeType, name)
            : PersistedType.Of(port, null).DisplayName;

    // T of NodeMember<T>, the value type of a port.
    private static Type? GetNodeMemberValueType(Type? type)
    {
        for (Type? current = type; current is not null; current = current.BaseType)
        {
            if (current.IsGenericType && current.GetGenericTypeDefinition() == typeof(NodeMember<>))
            {
                return current.GetGenericArguments()[0];
            }
        }

        return null;
    }

    // A connected port drives the property it stands for with a NodePortExpression; the connection reports it.
    private static JsonNode? WithoutPortExpression(JsonNode? expression) =>
        expression is JsonObject obj
        && PersistedType.Of(obj, null).Type is { } type
        && typeof(INodePortExpression).IsAssignableFrom(type)
            ? null
            : expression;
}

using System.Text.Json.Nodes;
using Beutl.NodeGraph;
using Beutl.NodeGraph.Nodes.Group;
using Beutl.NodeGraph.Nodes.Shaders;
using Beutl.Serialization;

namespace Beutl.AgentToolkit.Reconciliation;

// A port that was added to a node, as to the boundary of a group, can be removed again. The document of an agent may leave out just that
// port, while its links, what the ports at their other ends say of them and the port on the outside of the group still name it.
public sealed partial class Reconciler
{
    // Those of node that entries, all of its ports in the desired document, have no more. An entry whose Id no port has stands for the
    // port of its name, as it does where the node reads it.
    internal static IDynamicPort[] FindRemovedPorts(GraphNode node, JsonArray entries)
    {
        IDynamicPort[] ports = [.. node.Items.OfType<IDynamicPort>()];
        if (ports.Length == 0) return [];

        var ids = new HashSet<Guid>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (JsonObject entry in entries.OfType<JsonObject>())
        {
            if (CollectionReconciler.TryGetId(entry, out Guid id) && ports.Any(port => port.Id.Value == id)) ids.Add(id);
            else if (entry.TryGetPropertyValueAsJsonValue(nameof(CoreObject.Name), out string? name)) names.Add(name);
        }

        return [.. ports.Where(port => !ids.Contains(port.Id.Value) && !names.Contains(port.Name.Value))];
    }

    // Takes all that belongs to such ports out of the desired document as well, so that the change is reported and applied as a whole.
    private static void TakeOutRemovedPorts(CoreObject root, JsonObject currentDocument, JsonObject desiredDocument)
    {
        HashSet<Guid> gone = CollectionReconciler.CollectIds(currentDocument);
        gone.ExceptWith(CollectionReconciler.CollectIds(desiredDocument));
        if (gone.Count == 0) return;

        var objects = new ObjectLookup(root);
        Dictionary<Guid, JsonObject>? desired = null;
        var removed = new HashSet<Guid>();
        foreach (GraphNode node in gone.Select(objects.Find).OfType<IDynamicPort>()
                     .Select(port => port.FindHierarchicalParent<GraphNode>()).OfType<GraphNode>().Distinct())
        {
            // The node itself can be gone, or not say anything of its ports.
            if (node.FindHierarchicalParent<GraphModel>() is not { } graph
                || !(desired ??= IndexObjectsById(desiredDocument)).TryGetValue(node.Id.Value, out JsonObject? json)
                || json[nameof(GraphNode.Items)] is not JsonArray entries)
            {
                continue;
            }

            foreach (IDynamicPort port in FindRemovedPorts(node, entries))
            {
                Add(graph, node, port);
                // The way out of a state of a loop goes with the state.
                if (ShaderLoopBoundary.FindPartner(node, port) is { } partner)
                    Add(graph, partner.FindHierarchicalParent<GraphNode>()!, partner);
            }
        }

        if (removed.Count > 0) TakeOut(desiredDocument);

        void Add(GraphModel graph, GraphNode node, INodeMember port)
        {
            INodeMember? outer = (graph.HierarchicalParent as GroupNode)?.FindOuterPort(node, port);
            foreach (INodeMember member in new[] { port, outer }.OfType<INodeMember>())
            {
                removed.Add(member.Id.Value);
                foreach (Reference<Connection> link in GraphModel.GetPortConnections(member).Where(link => !link.IsNull))
                {
                    // The document can have moved the link to another port.
                    if (!desired!.TryGetValue(link.Id, out JsonObject? moved)
                        || Is(moved[nameof(Connection.Input)], member.Id.Value) || Is(moved[nameof(Connection.Output)], member.Id.Value))
                    {
                        removed.Add(link.Id);
                    }
                }
            }
        }

        // Ports, links and the Ids of links in the lists of their ports. An input without a link has an empty Id.
        void TakeOut(JsonNode? node)
        {
            if (node is JsonObject obj)
            {
                foreach ((string key, JsonNode? member) in obj.ToArray())
                {
                    if (key == nameof(IInputPort.Connection) && Names(member)) obj[key] = Guid.Empty.ToString();
                    else TakeOut(member);
                }
            }
            else if (node is JsonArray array)
            {
                for (int i = array.Count - 1; i >= 0; i--)
                {
                    if (Names(array[i] is JsonObject item ? item[nameof(CoreObject.Id)] : array[i])) array.RemoveAt(i);
                    else TakeOut(array[i]);
                }
            }
        }

        bool Names(JsonNode? id) => ReadId(id) is { } guid && removed.Contains(guid);

        static bool Is(JsonNode? id, Guid guid) => ReadId(id) == guid;

        static Guid? ReadId(JsonNode? id)
            => id is JsonValue value && (value.TryGetValue(out Guid guid) || value.TryGetValue(out string? text) && Guid.TryParse(text, out guid))
                ? guid
                : null;
    }
}

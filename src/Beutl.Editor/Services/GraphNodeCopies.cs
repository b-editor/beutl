using Beutl.NodeGraph;
using Beutl.ProjectSystem;

namespace Beutl.Editor.Services;

/// <summary>Copies nodes together with the connections between them, in a graph of their own.</summary>
internal static class GraphNodeCopies
{
    /// <summary>Copies <paramref name="nodes"/>, which <paramref name="graph"/> holds. The copies keep the Ids of the originals.</summary>
    public static GraphModel Take(GraphModel graph, IEnumerable<GraphNode> nodes)
    {
        HashSet<Guid> ids = [.. nodes.Select(node => node.Id.Value)];
        // The whole graph first, as the ports of a node tell its connections by their Ids.
        GraphModel copy = ObjectRegeneration.CopyForMove(graph);
        Remove(copy, node => !ids.Contains(node.Id.Value));
        return copy;
    }

    /// <summary>
    /// Leaves out of <paramref name="copy"/> what <paramref name="graph"/> does not take, such as a second input node of a group.
    /// </summary>
    public static void LeaveOutUnfit(GraphModel graph, GraphModel copy)
    {
        Func<Type, bool> takes = NodeGraphMutationService.GetNodeTypeFilter(graph);
        Remove(copy, node => !takes(node.GetType()));
    }

    /// <summary>Moves everything in <paramref name="copy"/> into <paramref name="graph"/>, without committing.</summary>
    public static GraphNode[] MoveInto(GraphModel graph, GraphModel copy, double offsetX, double offsetY)
    {
        GraphNode[] nodes = [.. copy.Nodes];
        Connection[] connections = [.. copy.AllConnections];
        copy.AllConnections.Clear();
        copy.Nodes.Clear();
        foreach (GraphNode node in nodes)
        {
            (double x, double y) = node.Position.Value;
            node.Position.Value = (x + offsetX, y + offsetY);
            graph.Nodes.Add(node);
        }

        graph.AllConnections.AddRange(connections);
        return nodes;
    }

    private static void Remove(GraphModel copy, Func<GraphNode, bool> predicate)
    {
        foreach (GraphNode node in copy.Nodes.Where(predicate).ToArray())
            NodeGraphMutationService.RemoveNodeCore(copy, node);
    }
}

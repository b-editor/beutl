using System.Text.Json.Nodes;
using Beutl.Serialization;

namespace Beutl.NodeGraph;

// The type of a port can be missing, such as one of an extension that is not loaded. The node goes on without that port and saves it as
// it was read, so its value, its key frames and its links are back once the type is.
public abstract partial class GraphNode
{
    private List<(int Index, JsonObject Json)> _unreadPorts = [];

    // In their order.
    private protected IReadOnlyList<(int Index, JsonObject Json)> UnreadPorts => _unreadPorts;

    // The Ids that links name them by.
    internal IEnumerable<Guid> UnreadPortIds => _unreadPorts.Select(static port => ReadId(port.Json[nameof(Id)])).OfType<Guid>();

    // Gives those of entries, the saved ports, whose type is there, and keeps the others.
    private protected List<(int Index, JsonObject Json)> TakeReadablePorts(JsonArray entries, Type portType)
    {
        (int Index, JsonObject Json, Guid? Id)[] all =
            [.. entries.OfType<JsonObject>().Select(static (entry, index) => (index, entry, ReadId(entry[nameof(Id)])))];
        // Where all ports that are there are named, one that is not has been removed. A new port can also come alone.
        if (all.Length == 0 || (Items.Count > 0 && Items.All(port => all.Any(entry => entry.Id == port.Id.Value))))
            _unreadPorts.RemoveAll(port => !all.Any(entry => entry.Id == ReadId(port.Json[nameof(Id)])));

        var readable = new List<(int, JsonObject)>();
        foreach ((int index, JsonObject entry, Guid? id) in all)
        {
            // It can be there by now.
            _unreadPorts.RemoveAll(port => ReadId(port.Json[nameof(Id)]) == id);
            if (!entry.ContainsKey("$type") || CoreSerializer.ResolveActualType(entry, portType) is not null) readable.Add((index, entry));
            // A port that is there was made while its type was, and saves itself.
            else if (id is null || !Items.Any(port => port.Id.Value == id)) _unreadPorts.Add((index, entry.DeepClone().AsObject()));
        }

        _unreadPorts = [.. _unreadPorts.OrderBy(static port => port.Index)];
        return readable;
    }

    // Where they are among all ports of the node, in their order.
    internal virtual IEnumerable<int> PlaceUnreadPorts() => PlaceUnreadPorts(Items.Count);

    private protected IEnumerable<int> PlaceUnreadPorts(int count) => _unreadPorts.Select((port, i) => Math.Min(port.Index, count + i));

    // Puts them back into items, the ports as they are saved.
    private void WriteUnreadPorts(JsonArray items)
    {
        if (_unreadPorts.Count == 0) return;

        GraphModel? graph = this.FindHierarchicalParent<GraphModel>();
        foreach ((int index, JsonObject json) in PlaceUnreadPorts().Zip(_unreadPorts, static (index, port) => (index, port.Json)).ToArray())
        {
            JsonObject port = json.DeepClone().AsObject();
            if (graph is not null) TakeOutLinks(port, graph);
            items.Insert(Math.Min(index, items.Count), port);
        }
    }

    // A link goes with the node at its other end. The port would count as connected otherwise.
    private static void TakeOutLinks(JsonObject port, GraphModel graph)
    {
        if (port[nameof(IInputPort.Connection)] is { } link && IsGone(link)) port[nameof(IInputPort.Connection)] = Guid.Empty;
        if (port[nameof(IListPort.Connections)] is JsonArray links)
        {
            for (int i = links.Count - 1; i >= 0; i--)
            {
                if (IsGone(links[i])) links.RemoveAt(i);
            }
        }

        bool IsGone(JsonNode? node)
            => ReadId(node) is { } id && id != Guid.Empty && !graph.AllConnections.Any(connection => connection.Id.Value == id);
    }

    // It is text when it was read from a file.
    private static Guid? ReadId(JsonNode? node)
        => node is JsonValue value && (value.TryGetValue(out Guid id) || value.TryGetValue(out string? text) && Guid.TryParse(text, out id)) ? id : null;
}

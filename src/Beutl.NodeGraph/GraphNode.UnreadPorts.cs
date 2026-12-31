using System.Text.Json.Nodes;
using Beutl.Serialization;

namespace Beutl.NodeGraph;

// The type of a port can be missing, such as one of an extension that is not loaded. The node goes on without that port and saves it as
// it was read, so its value, its key frames and its links are back once the type is.
public abstract partial class GraphNode
{
    private List<(int Index, JsonObject Json)>? _unreadPorts;

    // Whether entry, at index in the saved ports, is of a type that is missing. It is kept then.
    private protected bool KeepUnread(JsonObject entry, int index, Type portType)
    {
        if (!entry.ContainsKey("$type") || CoreSerializer.ResolveActualType(entry, portType) is not null) return false;

        // A port that is there was made while its type was, and saves itself.
        if (ReadId(entry[nameof(Id)]) is { } id && Items.Any(port => port.Id.Value == id)) return true;

        _unreadPorts ??= [];
        _unreadPorts.RemoveAll(known => ReadId(known.Json[nameof(Id)]) == ReadId(entry[nameof(Id)]));
        _unreadPorts.Add((index, entry.DeepClone().AsObject()));
        return true;
    }

    // Puts them back into items, the ports as they are saved.
    private void WriteUnreadPorts(JsonArray items)
    {
        if (_unreadPorts is null) return;

        GraphModel? graph = this.FindHierarchicalParent<GraphModel>();
        foreach ((int index, JsonObject json) in _unreadPorts.OrderBy(static port => port.Index))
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

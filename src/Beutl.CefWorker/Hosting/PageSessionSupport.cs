using System.Text.Json;

namespace Beutl.CefWorker.Hosting;

// The parts of a page session that ordinary tests exercise without CEF; the session itself is covered by the real-CEF tests.
internal static class PageSessionSupport
{
    // Defines what a HyperFrames page reads before its own scripts run: the values of the variables, and a getVariables()
    // that merges them over the declared defaults, as HyperFrames' runtime does. A page that brings its own runtime replaces
    // the object; nothing here is known to the page by name. The values go in as the text of a JSON string that is parsed
    // in the page, so that they are data whatever they hold.
    private const string BootstrapTemplate = """
        (function () {
          Object.defineProperty(window, '__hfVariables', { value: JSON.parse(__VARIABLES__), writable: true, configurable: true, enumerable: false });
          if (!window.__hyperframes) {
            var getVariables = function () {
              var merged = {};
              var nodes = [].slice.call(document.querySelectorAll('[data-composition-variables]'));
              for (var i = 0; i < nodes.length; i++) {
                var raw = nodes[i].getAttribute('data-composition-variables');
                if (!raw) continue;
                var list;
                try { list = JSON.parse(raw); } catch (e) { continue; }
                if (!Array.isArray(list)) continue;
                for (var j = 0; j < list.length; j++) {
                  var entry = list[j];
                  if (entry && typeof entry === 'object' && typeof entry.id === 'string' && 'default' in entry) merged[entry.id] = entry.default;
                }
              }
              var overrides = window.__hfVariables;
              if (overrides && typeof overrides === 'object' && !Array.isArray(overrides)) Object.assign(merged, overrides);
              return merged;
            };
            Object.defineProperty(window, '__hyperframes', { value: { getVariables: getVariables }, writable: true, configurable: true, enumerable: false });
          }
        })();
        """;

    /// Ranks the clips <paramref name="ids"/> by where the browser paints them, from a DOM snapshot: a clip is where the first of the boxes
    /// of the element that has the <c>id</c>, and of everything in it, is painted, which counts the page's stacking contexts and
    /// z-indexes; clips that are in one stacking context, such as boxes in the flow of the page, are painted in the order of the document.
    /// A clip that the page has and that paints nothing, such as one that is not displayed or is hidden, has 0, which says that it does
    /// not matter where it is; an id that the snapshot does not have is left out, since nothing is known of it.
    /// </summary>
    internal static IReadOnlyList<PageClipFact> ReadPaintOrder(JsonElement snapshot, IReadOnlyList<string> ids)
    {
        JsonElement strings = snapshot.GetProperty("strings");
        JsonElement document = snapshot.GetProperty("documents")[0];
        JsonElement nodes = document.GetProperty("nodes");
        JsonElement layout = document.GetProperty("layout");

        JsonElement parentIndex = nodes.GetProperty("parentIndex");
        int count = parentIndex.GetArrayLength();
        var parents = new int[count];
        for (int i = 0; i < count; i++)
        {
            parents[i] = parentIndex[i].GetInt32();
        }

        var wanted = new HashSet<string>(ids, StringComparer.Ordinal);
        var nodeOfId = new Dictionary<string, int>(StringComparer.Ordinal);
        int node = 0;
        foreach (JsonElement attributes in nodes.GetProperty("attributes").EnumerateArray())
        {
            int length = attributes.GetArrayLength();
            for (int a = 0; a + 1 < length; a += 2)
            {
                if (ReadString(strings, attributes[a]) == "id"
                    && ReadString(strings, attributes[a + 1]) is { } value
                    && wanted.Contains(value))
                {
                    nodeOfId.TryAdd(value, node);
                }
            }

            node++;
        }

        // The nodes are listed in the order of the document, parents first, so one pass from the end gives each node the smallest order of
        // its subtree.
        var smallest = new int[count];
        Array.Fill(smallest, int.MaxValue);
        JsonElement layoutNodes = layout.GetProperty("nodeIndex");
        JsonElement paintOrders = layout.GetProperty("paintOrders");
        int boxes = Math.Min(layoutNodes.GetArrayLength(), paintOrders.GetArrayLength());

        // The elements whose box is a stacking context: the snapshot lists them as indexes of its boxes.
        HashSet<int>? stacking = null;
        if (layout.TryGetProperty("stackingContexts", out JsonElement contexts)
            && contexts.TryGetProperty("index", out JsonElement contextBoxes))
        {
            stacking = [];
            foreach (JsonElement box in contextBoxes.EnumerateArray())
            {
                int at = box.GetInt32();
                if ((uint)at < (uint)layoutNodes.GetArrayLength())
                {
                    stacking.Add(layoutNodes[at].GetInt32());
                }
            }
        }

        for (int i = 0; i < boxes; i++)
        {
            int owner = layoutNodes[i].GetInt32();
            int order = paintOrders[i].GetInt32();
            // A box that is not painted, such as one that is hidden, has no order.
            if ((uint)owner < (uint)count && order > 0)
            {
                smallest[owner] = Math.Min(smallest[owner], order);
            }
        }

        for (int i = count - 1; i > 0; i--)
        {
            int parent = parents[i];
            if (parent >= 0 && smallest[i] < smallest[parent])
            {
                smallest[parent] = smallest[i];
            }
        }

        var painted = new List<(string Id, int Order, int Node)>(ids.Count);
        var unpainted = new List<(string Id, int Node)>();
        foreach (string id in ids)
        {
            if (!nodeOfId.TryGetValue(id, out int index))
            {
                continue;
            }

            if (smallest[index] != int.MaxValue)
            {
                painted.Add((id, smallest[index], index));
            }
            else
            {
                unpainted.Add((id, index));
            }
        }

        // Boxes of one stacking context share an order, and are painted in the order of the document.
        painted.Sort(static (x, y) => x.Order != y.Order ? x.Order.CompareTo(y.Order) : x.Node.CompareTo(y.Node));
        var facts = new List<PageClipFact>(painted.Count + unpainted.Count);
        for (int i = 0; i < painted.Count; i++)
        {
            facts.Add(new PageClipFact(painted[i].Id, i + 1, stacking?.Contains(painted[i].Node) == true));
        }

        foreach ((string id, int nodeIndex) in unpainted)
        {
            facts.Add(new PageClipFact(id, 0, stacking?.Contains(nodeIndex) == true));
        }

        return facts;
    }

    // The snapshot writes the index -1 for an empty string, such as the value of id="".
    private static string? ReadString(JsonElement strings, JsonElement index)
    {
        int at = index.GetInt32();
        return at < 0 ? string.Empty : strings[at].GetString();
    }

    /// <summary>The script that gives a page its variables; <paramref name="variablesJson"/> must be a JSON object, or empty.</summary>
    /// <exception cref="ArgumentException">The variables are not a JSON object.</exception>
    internal static string BuildBootstrap(string? variablesJson)
        => BootstrapTemplate.Replace("__VARIABLES__", JsonSerializer.Serialize(NormalizeVariables(variablesJson)), StringComparison.Ordinal);

    private static string NormalizeVariables(string? variablesJson)
    {
        if (string.IsNullOrWhiteSpace(variablesJson))
        {
            return "{}";
        }

        try
        {
            using JsonDocument document = JsonDocument.Parse(variablesJson);
            return document.RootElement.ValueKind == JsonValueKind.Object
                ? document.RootElement.GetRawText()
                : throw new ArgumentException("The variables must be a JSON object.", nameof(variablesJson));
        }
        catch (JsonException ex)
        {
            throw new ArgumentException("The variables are not valid JSON: " + ex.Message, nameof(variablesJson), ex);
        }
    }
}

using System.Text.Json.Nodes;
using Beutl.AgentToolkit.Common;
using Beutl.ProjectSystem;

namespace Beutl.AgentToolkit.Reconciliation;

// Says where an Id that was looked for in the wrong place is.
internal static class MisplacedId
{
    public static ReconcileException Explain(ReconcileException error, JsonObject document)
    {
        if (error.Error is not { Code: ErrorCode.StaleHandle, Target: { } target }
            || !Guid.TryParse(target, out Guid id)
            || FindPath(document, id, "$") is not { } path)
        {
            return error;
        }

        return new ReconcileException(error.Error with
        {
            Hint = $"Id '{id}' is at '{path}' in this document. Address it in that place. {error.Error.Hint}".TrimEnd()
        });
    }

    public static string? Explain(Scene scene, Guid id)
    {
        if (scene.FindById(id) is not IHierarchical found || found is Element)
        {
            return null;
        }

        string type = found.GetType().Name;
        return found.FindHierarchicalParent<Element>() is { } element
            ? $"'{id}' is the Id of a {type} inside element '{element.Id.Value}'. Pass the element's Id."
            : $"'{id}' is the Id of a {type} in this scene, which is no element. Pass an element Id from read_document_summary.";
    }

    private static string? FindPath(JsonNode? node, Guid id, string path)
    {
        switch (node)
        {
            case JsonObject obj:
                if (CollectionReconciler.TryGetId(obj, out Guid own) && own == id)
                {
                    return path;
                }

                foreach ((string name, JsonNode? child) in obj)
                {
                    if (FindPath(child, id, $"{path}/{name}") is { } found) return found;
                }

                break;
            case JsonArray array:
                for (int i = 0; i < array.Count; i++)
                {
                    string item = array[i] is JsonObject entry && CollectionReconciler.TryGetId(entry, out Guid itemId)
                        ? $"{path}[Id={itemId}]"
                        : $"{path}[{i}]";
                    if (FindPath(array[i], id, item) is { } found) return found;
                }

                break;
        }

        return null;
    }
}

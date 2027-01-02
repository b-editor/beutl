using System.Text.Json.Nodes;
using Beutl.Editor.Components.PropertyEditors.Services;
using Beutl.Editor.PropertyEditors;
using Beutl.Editor.Services;
using Reactive.Bindings;

namespace Beutl.Editor.Components.Helpers;

public static class NestedEditorContextHelper
{
    public static void AcceptChildren(
        IPropertyEditorContextVisitor visitor,
        IPropertyEditorContext? group,
        IPropertiesEditorViewModel? properties)
    {
        group?.Accept(visitor);
        if (properties != null)
        {
            foreach (IPropertyEditorContext item in properties.Properties)
            {
                item.Accept(visitor);
            }
        }
    }

    // A null slot keeps a missing editor's place, since ReadEditorArray matches editors by position.
    public static void WriteEditorArray(JsonObject json, string key, IEnumerable<IJsonSerializable?> editors)
    {
        var array = new JsonArray();
        foreach (IJsonSerializable? item in editors)
        {
            if (item == null)
            {
                array.Add(null);
            }
            else
            {
                var node = new JsonObject();
                item.WriteToJson(node);
                array.Add(node);
                for (int i = KeptSlots(item); i > 0; i--) array.Add(new JsonObject());
            }
        }

        json[key] = array;
    }

    public static void ReadEditorArray(JsonObject json, string key, IEnumerable<IJsonSerializable?> editors)
    {
        if (json.TryGetPropertyValue(key, out JsonNode? propsNode)
            && propsNode is JsonArray propsArray)
        {
            int index = 0;
            foreach (IJsonSerializable? context in editors)
            {
                if (index >= propsArray.Count) break;

                if (context != null && propsArray[index] is { } node)
                {
                    context.ReadFromJson(node.AsObject());
                }

                index += 1 + KeptSlots(context);
            }
        }
    }

    // The element panel had a field for each of two properties that now share one. Their saved state keeps a slot for each, so
    // that what earlier versions saved still reaches the fields after them.
    private static int KeptSlots(IJsonSerializable? editor)
        => editor is PropertyEditorViewModel { EditedProperties.Count: 2 } joined
           && PropertyEditorResolver.RegistrationOf(joined)?.Surface == PropertyEditorSurface.Field
            ? 1
            : 0;

    public static void ReadNestedJson(
        JsonObject json,
        ReactivePropertySlim<bool> isExpanded,
        IPropertiesEditorViewModel? properties,
        IJsonSerializable? group = null)
    {
        ReadNestedJson(json, isExpanded, () => properties, () => group);
    }

    // For editors that create their children on the first expansion: they are read after it.
    internal static void ReadNestedJson(
        JsonObject json,
        ReactivePropertySlim<bool> isExpanded,
        Func<IPropertiesEditorViewModel?> properties,
        Func<IJsonSerializable?> group)
    {
        try
        {
            if (json.TryGetPropertyValue("IsExpanded", out JsonNode? isExpandedNode)
                && isExpandedNode is JsonValue isExpandedValue)
            {
                isExpanded.Value = (bool)isExpandedValue;
            }

            properties()?.ReadFromJson(json);

            if (group() is { } groupContext
                && json.TryGetPropertyValue("Group", out JsonNode? groupNode)
                && groupNode is JsonObject groupJson)
            {
                groupContext.ReadFromJson(groupJson);
            }
        }
        catch
        {
        }
    }

    // Reads nested JSON for editors whose child properties are created lazily on first expansion.
    // Returns a cloned snapshot when collapsed so saved child state is preserved until expansion or next save.
    internal static JsonObject? ReadLazyNestedJson(
        JsonObject json,
        ReactivePropertySlim<bool> isExpanded,
        Func<IPropertiesEditorViewModel?> properties)
    {
        ReadNestedJson(json, isExpanded, properties, () => null);
        return properties() is null && (json.Count > 1 || (json.Count == 1 && !json.ContainsKey("IsExpanded")))
            ? json.DeepClone().AsObject()
            : null;
    }

    internal static void WriteLazyNestedJson(
        JsonObject json,
        bool isExpanded,
        IPropertiesEditorViewModel? properties,
        JsonObject? pendingChildJson)
    {
        if (properties is not null)
        {
            WriteNestedJson(json, isExpanded, properties);
            return;
        }

        try
        {
            json["IsExpanded"] = isExpanded;
            if (pendingChildJson is not null)
            {
                foreach (KeyValuePair<string, JsonNode?> kv in pendingChildJson)
                {
                    if (kv.Key != "IsExpanded")
                        json[kv.Key] = kv.Value?.DeepClone();
                }
            }
        }
        catch
        {
        }
    }

    public static void WriteNestedJson(
        JsonObject json,
        bool isExpanded,
        IPropertiesEditorViewModel? properties,
        IJsonSerializable? group = null)
    {
        try
        {
            json["IsExpanded"] = isExpanded;
            properties?.WriteToJson(json);

            if (group != null)
            {
                var groupJson = new JsonObject();
                group.WriteToJson(groupJson);
                json["Group"] = groupJson;
            }
        }
        catch
        {
        }
    }
}

public sealed record ChildVisitor(IServiceProvider Owner) : IServiceProvider, IPropertyEditorContextVisitor
{
    public object? GetService(Type serviceType) => Owner.GetService(serviceType);

    public void Visit(IPropertyEditorContext context)
    {
    }
}

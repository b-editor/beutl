using System.Text.Json.Nodes;
using Beutl.Serialization;

namespace Beutl.Engine;

internal static class PersistedMembers
{
    // Whether what is read has the property: its value, its keyframes or its expression. A part of an object, such as what an agent
    // changes, has only some of them.
    public static bool Has(ICoreSerializationContext context, string property)
        => context.Contains(property)
            || (context is IJsonSerializationContext json
                && new[] { "Animations", "Expressions" }.Any(member => json.GetNode(member) is JsonObject entries && entries.ContainsKey(property)));
}

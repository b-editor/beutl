using System.ComponentModel;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Schema;
using System.Text.Json.Serialization;

namespace Beutl.RemoteControl;

// Generates docs/remote-control/protocol.schema.json from the C# message types. The mobile apps generate their Swift
// and Kotlin types from that file, so every type a peer reads or writes is a named definition there.
public static class RemoteProtocolSchema
{
    public const string FileName = "protocol.schema.json";

    // Polymorphic bases: each derived type becomes its own definition, with its "type" constant.
    private static readonly Type[] s_unions = [typeof(RemoteFrame), typeof(RemoteSessionMessage)];

    // Plain types, referenced by name wherever they appear.
    private static readonly Type[] s_types =
    [
        typeof(RemoteRejectReason),
        typeof(RemoteResume),
        typeof(RemotePeerInfo),
        typeof(RemoteInitializeParams),
        typeof(RemoteInitializeResult),
        typeof(RemoteVersionRange),
        typeof(RemoteCancelParams),
        typeof(RemoteRpcError),
        typeof(RemoteAgentState),
        typeof(RemoteSceneSummary),
        typeof(RemoteProject),
        typeof(RemoteProjectList),
        typeof(RemoteThumbnailParams),
        typeof(RemoteThumbnail),
        typeof(RemoteProjectsChanged),
        typeof(RemoteSceneInfo),
        typeof(RemoteThreadSummary),
        typeof(RemoteProjectOpenParams),
        typeof(RemoteProjectOpened),
        typeof(RemoteProjectCloseParams),
    ];

    public static string Generate()
    {
        var definitions = new SortedDictionary<string, JsonNode>(StringComparer.Ordinal);
        foreach (Type type in s_types)
            definitions[type.Name] = Export(type);

        foreach (Type union in s_unions)
        {
            var schema = (JsonObject)Export(union);
            var members = new JsonArray();
            foreach (var (derived, discriminator) in DerivedTypes(union))
            {
                // The exporter lists derived types in attribute order, each with its discriminator as a constant.
                JsonObject member = schema["anyOf"]!.AsArray()
                    .Select(node => node!.AsObject())
                    .Single(node => node["properties"]?["type"]?["const"]?.GetValue<string>() == discriminator);
                JsonObject definition = member.DeepClone().AsObject();
                // Code generators need the discriminator to be a required string to tell the members apart.
                definition["properties"]!["type"]!.AsObject().Insert(0, "type", "string");
                var required = definition["required"]?.AsArray() ?? [];
                definition.Remove("required");
                definition["required"] = new JsonArray([JsonValue.Create("type"), .. required.Select(node => node!.DeepClone())]);
                definition.Insert(0, "type", "object");
                if (Description(derived) is { } text) definition.Insert(0, "description", text);
                definitions[derived.Name] = definition;
                members.Add(new JsonObject { ["$ref"] = $"#/$defs/{derived.Name}" });
            }
            var root = new JsonObject();
            if (Description(union) is { } summary) root["description"] = summary;
            root["oneOf"] = members;
            definitions[union.Name] = root;
        }

        var document = new JsonObject
        {
            ["$schema"] = "https://json-schema.org/draft/2020-12/schema",
            ["$id"] = "https://github.com/b-editor/beutl/blob/main/docs/remote-control/protocol.schema.json",
            ["title"] = "Beutl remote control protocol",
            ["description"] = $"Wire version {RemoteProtocol.WireVersion}, protocol version {RemoteProtocol.ProtocolVersion}. "
                + "Generated from src/Beutl.RemoteControl; see docs/remote-control/README.md.",
            ["$defs"] = new JsonObject(definitions.Select(pair => KeyValuePair.Create(pair.Key, (JsonNode?)pair.Value)))
        };
        var output = new JsonSerializerOptions
        {
            WriteIndented = true,
            IndentSize = 2,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        };
        return document.ToJsonString(output).ReplaceLineEndings("\n") + "\n";
    }

    private static JsonNode Export(Type type)
    {
        var exporter = new JsonSchemaExporterOptions
        {
            TreatNullObliviousAsNonNullable = true,
            TransformSchemaNode = (context, node) =>
            {
                // Refer to named types instead of repeating them, except at the root of their own definition.
                if (context.Path.Length > 0 && context.PropertyInfo is { } property
                    && Array.IndexOf(s_types, Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType) >= 0)
                {
                    Type target = Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType;
                    var reference = new JsonObject();
                    if (Description(property.AttributeProvider) is { } propertyText) reference["description"] = propertyText;
                    reference["$ref"] = $"#/$defs/{target.Name}";
                    return reference;
                }

                string? text = context.PropertyInfo is { } info ? Description(info.AttributeProvider)
                    : context.Path.Length == 0 ? Description(context.TypeInfo.Type) : null;
                if (text is not null && node is JsonObject obj && !obj.ContainsKey("description"))
                    obj.Insert(0, "description", text);
                return node;
            }
        };
        return RemoteJson.Options.GetJsonSchemaAsNode(type, exporter);
    }

    private static IEnumerable<(Type Type, string Discriminator)> DerivedTypes(Type union)
        => union.GetCustomAttributes<JsonDerivedTypeAttribute>()
            .Select(attribute => (attribute.DerivedType, (string)attribute.TypeDiscriminator!));

    private static string? Description(ICustomAttributeProvider? provider)
        => provider?.GetCustomAttributes(typeof(DescriptionAttribute), false).OfType<DescriptionAttribute>().FirstOrDefault()?.Description;
}

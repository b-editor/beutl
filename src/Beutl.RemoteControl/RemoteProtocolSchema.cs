using System.Collections.Immutable;
using System.ComponentModel;
using System.Globalization;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Schema;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Beutl.Agents;

namespace Beutl.RemoteControl;

// Generates docs/remote-control/protocol.schema.json from the C# message types. The mobile apps generate their Swift
// and Kotlin types from that file, so every type a peer reads or writes is a named definition there.
public static class RemoteProtocolSchema
{
    public const string FileName = "protocol.schema.json";

    // Polymorphic bases: each derived type becomes its own definition, with its "type" constant. Each is written with
    // the options its messages are: agent events in the form threads store them.
    private static readonly (Type Type, JsonSerializerOptions Options)[] s_unions =
    [
        (typeof(RemoteFrame), RemoteJson.Options),
        (typeof(RemoteSessionMessage), RemoteJson.Options),
        (typeof(AgentTimelineEvent), AgentTimelineJson.Options),
    ];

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
        typeof(RemoteProjectTemplate),
        typeof(RemoteProjectTemplates),
        typeof(RemoteProjectCreateParams),
        typeof(RemoteProjectCreated),
        typeof(RemoteHostedRepository),
        typeof(RemoteHostedRepositories),
        typeof(RemoteHostedRepositoryOpenParams),
        typeof(RemoteFileUploadParams),
        typeof(RemoteFileTransferMode),
        typeof(RemoteFileDownloadParams),
        typeof(RemoteFileTransfer),
        typeof(RemoteFileChunkParams),
        typeof(RemoteFileFinishParams),
        typeof(RemoteFileReceived),
        typeof(RemoteFileDownloadChunkParams),
        typeof(RemoteFileDownloadChunk),
        typeof(RemoteImportMaterialParams),
        typeof(RemoteMaterial),
        typeof(RemoteExportState),
        typeof(RemoteExportStartParams),
        typeof(RemoteExportParams),
        typeof(RemoteExport),
        typeof(RemoteTimelineEntry),
        typeof(RemoteThreadListParams),
        typeof(RemoteThreadList),
        typeof(RemoteThreadParams),
        typeof(RemoteThreadHistoryParams),
        typeof(RemoteThreadHistory),
        typeof(RemoteThreadSubscribed),
        typeof(RemoteThreadEvents),
        typeof(RemoteThreadRewound),
        typeof(RemoteToolOutputParams),
        typeof(RemoteToolOutput),
        typeof(RemoteToolOutputPart),
        typeof(RemotePermissionDecision),
        typeof(RemotePermissionMode),
        typeof(RemoteAgentProviders),
        typeof(RemoteAgentProvider),
        typeof(RemoteAgentModel),
        typeof(RemoteThreadCreateParams),
        typeof(RemoteThreadCreated),
        typeof(RemoteThreadSendParams),
        typeof(RemoteThreadFileAttachment),
        typeof(RemoteFrameRectangle),
        typeof(RemoteFrameAttachment),
        typeof(RemoteThreadSent),
        typeof(RemoteThreadBackgroundStopParams),
        typeof(RemoteBackgroundStopResult),
        typeof(RemoteThreadEditParams),
        typeof(RemoteProjectEnded),
        typeof(RemotePermissionResponseParams),
        typeof(RemoteQuestionAnswerParams),
        typeof(RemoteSurfaceResponseParams),
        typeof(RemotePlaybackResolution),
        typeof(RemotePreviewQuality),
        typeof(RemotePreviewSignalType),
        typeof(RemotePlaybackParams),
        typeof(RemotePlaybackSeekParams),
        typeof(RemotePlaybackStepParams),
        typeof(RemotePlaybackResolutionParams),
        typeof(RemotePlaybackResolutionChoice),
        typeof(RemotePlaybackState),
        typeof(RemoteIceServer),
        typeof(RemotePreviewOfferParams),
        typeof(RemotePreviewCandidateParams),
        typeof(RemotePreviewQualityParams),
        typeof(RemotePreviewSignal),
        typeof(RemoteTimelineElementKind),
        typeof(RemoteTimelineParams),
        typeof(RemoteTimelineElement),
        typeof(RemoteTimelineTrack),
        typeof(RemoteSceneFormat),
        typeof(RemoteTimelineOverview),
        typeof(RemoteComputerLinkParams),
        typeof(RemoteContent),
        typeof(RemoteContentList),
        typeof(RemoteContentNeeds),
        typeof(RemoteContentConnectParams),
        typeof(RemoteContentConnectResult),
        typeof(RemoteContentReceiveParams),
        typeof(RemoteContentsChanged),
        typeof(RemoteStorageShortage),
        typeof(RemoteComputerExportNeeds),
        typeof(RemoteComputerExportRange),
        typeof(RemoteComputerExportScene),
        typeof(RemoteComputerExportProblems),
        typeof(RemoteComputerExportProblemKind),
        typeof(RemoteComputerExportProblem),
        typeof(RemoteComputerExportInstallParams),
        typeof(RemoteComputerExportInstallState),
        typeof(RemoteComputerExportInstallResult),
        typeof(RemoteComputerExportFormat),
        typeof(RemoteComputerExportVideo),
        typeof(RemoteComputerExportAudio),
        typeof(RemoteComputerExportFile),
        typeof(RemoteComputerExportFontFace),
        typeof(RemoteComputerExportFonts),
        typeof(RemoteComputerExportJob),
        typeof(RemoteComputerExportStartParams),
        typeof(RemoteComputerExportSceneParams),
        typeof(RemoteComputerExportParams),
        typeof(RemoteComputerExportState),
        typeof(RemoteComputerExport),
        typeof(RemoteComputerExportResults),
        typeof(RemoteComputerProjectState),
        typeof(RemoteComputerProjectNews),
        typeof(RemoteComputerProjectParams),
        typeof(RemoteComputerProjectGetParams),
        typeof(RemoteComputerProjectJoinParams),
        typeof(RemoteComputerProjectOffer),
        typeof(RemoteComputerProjectVersion),
        typeof(RemoteComputerProjectHistory),
        typeof(RemoteComputerProjectThreads),
        typeof(RemoteComputerProjectThread),
        typeof(RemoteComputerProjectDocument),
        typeof(RemoteComputerProjectFile),
        typeof(RemoteComputerProjectSource),
        typeof(RemoteComputerProjectFont),
    ];

    public static string Generate()
    {
        var definitions = new SortedDictionary<string, JsonNode>(StringComparer.Ordinal);
        foreach (Type type in s_types)
            definitions[type.Name] = Export(type);

        foreach (var (union, options) in s_unions)
        {
            var schema = (JsonObject)Export(union, options);
            var members = new JsonArray();
            foreach (var (derived, discriminator) in DerivedTypes(union))
            {
                // The exporter lists derived types in attribute order, each with its discriminator as a constant.
                JsonObject member = schema["anyOf"]!.AsArray()
                    .Select(node => node!.AsObject())
                    .Single(node => node["properties"]?["type"]?["const"]?.GetValue<string>() == discriminator);
                JsonObject definition = member.DeepClone().AsObject();
                if (options.DefaultIgnoreCondition == JsonIgnoreCondition.WhenWritingNull)
                    OmitNullsFromRequired(definition);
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

    private static JsonNode Export(Type type) => Export(type, RemoteJson.Options);

    private static JsonNode Export(Type type, JsonSerializerOptions options)
    {
        var exporter = new JsonSchemaExporterOptions
        {
            TreatNullObliviousAsNonNullable = true,
            TransformSchemaNode = (context, node) =>
            {
                // Content written with other options names its schema; a JsonElement says nothing by itself.
                if (context.PropertyInfo?.AttributeProvider?.GetCustomAttributes(typeof(RemoteSchemaTypeAttribute), false)
                        .OfType<RemoteSchemaTypeAttribute>().FirstOrDefault() is { } named)
                {
                    var reference = new JsonObject();
                    if (Description(context.PropertyInfo.AttributeProvider) is { } namedText) reference["description"] = namedText;
                    reference["$ref"] = $"#/$defs/{named.Type.Name}";
                    return reference;
                }

                // Refer to named types instead of repeating them, except at the root of their own definition.
                if (context.Path.Length > 0 && context.PropertyInfo is { } property
                    && Array.IndexOf(s_types, Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType) >= 0)
                {
                    Type target = Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType;
                    var reference = new JsonObject();
                    if (Description(property.AttributeProvider) is { } propertyText) reference["description"] = propertyText;
                    // A nullable value, such as an optional enum, also takes null.
                    if (target != property.PropertyType)
                        reference["anyOf"] = new JsonArray(new JsonObject { ["$ref"] = $"#/$defs/{target.Name}" },
                            new JsonObject { ["type"] = "null" });
                    else
                        reference["$ref"] = $"#/$defs/{target.Name}";
                    return reference;
                }

                // Agent events write enums through a converter the exporter cannot see into: camelCase names. The
                // protocol's own options have no converters; their enums name their members themselves.
                if (options.Converters.Count > 0)
                {
                    Type valueType = Nullable.GetUnderlyingType(context.TypeInfo.Type) ?? context.TypeInfo.Type;
                    if (valueType.IsEnum && node is not JsonObject { Count: > 0 })
                        node = EnumSchema(valueType, nullable: valueType != context.TypeInfo.Type);

                    // A nullable enum member gets no call of its own, only its default: name its values here.
                    if (node is JsonObject { } holder && holder["properties"] is JsonObject members)
                    {
                        foreach (JsonPropertyInfo member in context.TypeInfo.Properties)
                        {
                            if (Nullable.GetUnderlyingType(member.PropertyType) is { IsEnum: true } enumType
                                && members[member.Name] is JsonObject unnamed && !unnamed.ContainsKey("type") && !unnamed.ContainsKey("enum"))
                            {
                                JsonObject constrained = EnumSchema(enumType, nullable: true);
                                foreach (var (key, value) in unnamed.ToArray())
                                {
                                    unnamed.Remove(key);
                                    constrained[key] = value;
                                }
                                members[member.Name] = constrained;
                            }
                        }
                    }
                }

                // A null these options leave unwritten is an absent member, so the member is not required.
                if (options.DefaultIgnoreCondition == JsonIgnoreCondition.WhenWritingNull && node is JsonObject written)
                    OmitNullsFromRequired(written);

                string? text = context.PropertyInfo is { } info ? Description(info.AttributeProvider)
                    : context.Path.Length == 0 ? Description(context.TypeInfo.Type) : null;
                if (text is not null && node is JsonObject obj && !obj.ContainsKey("description"))
                    obj.Insert(0, "description", text);
                return node;
            }
        };
        if (options.TypeInfoResolver is null)
        {
            // Options used for serializing only get their resolver on first use; the exporter needs one up front.
            options = new JsonSerializerOptions(options) { TypeInfoResolver = new DefaultJsonTypeInfoResolver() };
            options.MakeReadOnly();
        }
        JsonNode schema = options.GetJsonSchemaAsNode(type, exporter);
        return Repeat(schema, schema, []);
    }

    // The exporter writes a type that comes up again as a reference to where it came first, such as
    // #/anyOf/28/properties/scenes. That place moves, and the code generators only follow references to definitions.
    private static JsonNode Repeat(JsonNode node, JsonNode root, ImmutableHashSet<string> within)
    {
        if (node is JsonObject schema)
        {
            if (schema["$ref"]?.GetValue<string>() is { } reference && !reference.StartsWith("#/$defs/", StringComparison.Ordinal))
            {
                if (within.Contains(reference))
                    throw new NotSupportedException($"{reference} is a recursive type, which needs a definition of its own.");
                JsonNode target = root;
                foreach (string key in reference.Split('/').Skip(1).Select(key => key.Replace("~1", "/").Replace("~0", "~")))
                    target = (target is JsonArray items ? items[int.Parse(key, CultureInfo.InvariantCulture)] : target[key])!;
                return Repeat(target.DeepClone(), root, within.Add(reference));
            }
            foreach (var (key, value) in schema.ToArray())
            {
                if (value is not null && Repeat(value, root, within) is var repeated && !ReferenceEquals(repeated, value))
                    schema[key] = repeated;
            }
        }
        else if (node is JsonArray array)
        {
            for (int i = 0; i < array.Count; i++)
            {
                if (array[i] is { } value && Repeat(value, root, within) is var repeated && !ReferenceEquals(repeated, value))
                    array[i] = repeated;
            }
        }
        return node;
    }

    // Enums written through a converter as camelCase names.
    private static JsonObject EnumSchema(Type enumType, bool nullable)
    {
        var names = new JsonArray([.. Enum.GetNames(enumType).Select(name => (JsonNode?)JsonNamingPolicy.CamelCase.ConvertName(name))]);
        if (nullable) names.Add(null);
        return new JsonObject
        {
            ["type"] = nullable ? new JsonArray("string", "null") : "string",
            ["enum"] = names,
        };
    }

    private static void OmitNullsFromRequired(JsonObject schema)
    {
        if (schema["required"] is not JsonArray required || schema["properties"] is not JsonObject properties)
            return;
        foreach (JsonNode? name in required.ToArray())
        {
            if (properties[name!.GetValue<string>()] is JsonObject property && AllowsNull(property))
                required.Remove(name);
        }
    }

    private static bool AllowsNull(JsonObject property)
        => property["type"] switch
        {
            JsonArray types => types.Any(type => type?.GetValue<string>() == "null"),
            JsonValue type => type.GetValue<string>() == "null",
            _ => (property["anyOf"] ?? property["oneOf"]) is JsonArray members
                 && members.Any(member => member is JsonObject choice && AllowsNull(choice)),
        };

    private static IEnumerable<(Type Type, string Discriminator)> DerivedTypes(Type union)
        => union.GetCustomAttributes<JsonDerivedTypeAttribute>()
            .Select(attribute => (attribute.DerivedType, (string)attribute.TypeDiscriminator!));

    private static string? Description(ICustomAttributeProvider? provider)
        => provider?.GetCustomAttributes(typeof(DescriptionAttribute), false).OfType<DescriptionAttribute>().FirstOrDefault()?.Description;
}

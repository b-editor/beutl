using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Beutl.Api.Clients;

internal sealed class SettingsSyncDocumentResponse
{
    [JsonPropertyName("name")]
    public string? Name { get; init; }

    [JsonPropertyName("revision")]
    public long Revision { get; init; }

    [JsonPropertyName("content")]
    public JsonObject? Content { get; init; }

    [JsonPropertyName("size")]
    public long Size { get; init; }

    [JsonPropertyName("updatedAt")]
    public DateTimeOffset? UpdatedAt { get; init; }

    [JsonPropertyName("deviceName")]
    public string? DeviceName { get; init; }

    [JsonPropertyName("clientVersion")]
    public string? ClientVersion { get; init; }
}

// A null base revision is written out, because it is what asks the server to create the document.
internal sealed record SettingsSyncPutRequest(
    [property: JsonPropertyName("baseRevision"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] long? BaseRevision,
    [property: JsonPropertyName("content")] JsonObject Content,
    [property: JsonPropertyName("deviceName")] string DeviceName,
    [property: JsonPropertyName("clientVersion")] string ClientVersion
);

internal sealed class SettingsSyncPutResponse
{
    [JsonPropertyName("name")]
    public string? Name { get; init; }

    [JsonPropertyName("revision")]
    public long Revision { get; init; }

    [JsonPropertyName("updatedAt")]
    public DateTimeOffset? UpdatedAt { get; init; }
}

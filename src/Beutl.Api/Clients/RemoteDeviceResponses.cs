using System.Text.Json.Serialization;

namespace Beutl.Api.Clients;

internal sealed class RemoteDeviceListResponse
{
    [JsonPropertyName("devices")]
    public required RemoteDeviceResponse[] Devices { get; init; }
}

internal sealed class RemoteDeviceResponse
{
    // "host" for a computer, "client" for a phone.
    [JsonPropertyName("role")]
    public required string Role { get; init; }

    [JsonPropertyName("key")]
    public required string Key { get; init; }

    [JsonPropertyName("fingerprint")]
    public required string Fingerprint { get; init; }

    // The name its user gave it, or else the one it connects with.
    [JsonPropertyName("name")]
    public required string Name { get; init; }

    [JsonPropertyName("platform")]
    public string Platform { get; init; } = "";

    [JsonPropertyName("version")]
    public string Version { get; init; } = "";

    [JsonPropertyName("createdAt")]
    public DateTimeOffset CreatedAt { get; init; }

    // When it last connected.
    [JsonPropertyName("lastSeenAt")]
    public DateTimeOffset LastSeenAt { get; init; }
}

internal sealed record RenameRemoteDeviceRequest([property: JsonPropertyName("name")] string Name);

internal sealed class RenameRemoteDeviceResponse
{
    [JsonPropertyName("device")]
    public required RemoteDeviceResponse Device { get; init; }
}

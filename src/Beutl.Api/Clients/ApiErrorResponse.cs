using System.Text.Json.Serialization;

namespace Beutl.Api.Clients;

public class ApiErrorResponse
{
    [JsonPropertyName("error_code")]
    [JsonConverter(typeof(ApiErrorCodeConverter))]
    public required ApiErrorCode ErrorCode { get; init; }

    [JsonPropertyName("message")]
    public required string? Message { get; init; }

    [JsonPropertyName("documentation_url")]
    public required string? DocumentationUrl { get; init; }

    /// <summary>The request field a validation failure is about, when the server names one.</summary>
    [JsonPropertyName("field")]
    public string? Field { get; init; }
}

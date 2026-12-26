using System.Text.Json.Serialization;

namespace Beutl.Api.Clients;

public class AuthResponse
{
    [JsonPropertyName("token")]
    public required string Token { get; init; }

    [JsonPropertyName("refresh_token")]
    public required string RefreshToken { get; init; }

    [JsonPropertyName("expiration")]
    public required DateTime Expiration { get; init; }

    // The key that the tokens are bound to, as NativeProofKey takes it. When this computer's chip holds the key, this is not
    // the private key itself.
    [JsonIgnore]
    public string? DpopPrivateKey { get; init; }

    [JsonIgnore]
    public string AuthorizationScheme => DpopPrivateKey is null ? "Bearer" : "DPoP";
}

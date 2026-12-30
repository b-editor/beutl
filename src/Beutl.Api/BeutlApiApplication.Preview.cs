using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Serialization;

namespace Beutl.Api;

public partial class BeutlApiApplication
{
    public async Task<PreviewSessionResponse> CreatePreviewSessionAsync(CancellationToken cancellationToken)
    {
        var result = await SendAuthenticatedAsync(async (authorization, token) =>
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v3/preview/sessions");
            request.Headers.Authorization = AuthenticationHeaderValue.Parse(authorization);
            using var response = await HttpClient.SendAsync(request, token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadFromJsonAsync<PreviewSessionResponse>(token).ConfigureAwait(false)
                ?? throw new InvalidOperationException("The preview service returned an empty session.");
        }, cancellationToken).ConfigureAwait(false);
        return result.Value;
    }

    // The servers that carry a stream between two devices of the account that do not reach each other. They are good for some hours.
    public async Task<PreviewIceServer[]> CreateRelayServersAsync(CancellationToken cancellationToken)
    {
        var result = await SendAuthenticatedAsync(async (authorization, token) =>
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v3/remote/ice-servers");
            request.Headers.Authorization = AuthenticationHeaderValue.Parse(authorization);
            using var response = await HttpClient.SendAsync(request, token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadFromJsonAsync<RelayServersResponse>(token).ConfigureAwait(false)
                ?? throw new InvalidOperationException("The relay service returned no servers.");
        }, cancellationToken).ConfigureAwait(false);
        return result.Value.IceServers;
    }

    private sealed record RelayServersResponse(PreviewIceServer[] IceServers);
}

public sealed record PreviewSessionResponse(
    Uri ViewerUrl, Uri PublisherUrl, string PublisherToken, string PairingCode, DateTimeOffset CodeExpires);

public sealed record PreviewIceServer(
    [property: JsonPropertyName("urls")] string[] Urls,
    [property: JsonPropertyName("username")] string? Username = null,
    [property: JsonPropertyName("credential")] string? Credential = null)
{
    // Tell a computer what its address looks like from outside, which is all that two of them need on most networks.
    public static IReadOnlyList<PreviewIceServer> Direct { get; } = [new(["stun:stun.cloudflare.com:3478", "stun:stun.l.google.com:19302"])];
}

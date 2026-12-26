using System.Net.WebSockets;

namespace Beutl.Api;

// The device a remote control relay socket speaks for. Key is the device's P-256 public key in unpadded base64url.
public sealed record RemoteRelayDevice(string Role, string Key, string Name, string Platform, string Version);

public partial class BeutlApiApplication
{
    // Opens this device's socket to the account's remote control relay (Beutl Web, /api/v3/remote/relay). Frames on it
    // are encrypted end to end by Beutl.RemoteControl; the relay only routes them between the account's devices.
    public async Task<WebSocket> ConnectRemoteRelayAsync(RemoteRelayDevice device, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(device);
        var result = await SendAuthenticatedAsync(
                async (authorization, token) =>
                {
                    (string Name, string Value)[] parameters =
                    [
                        ("role", device.Role),
                        ("key", device.Key),
                        ("name", Label(device.Name)),
                        ("platform", Label(device.Platform)),
                        ("version", Label(device.Version)),
                    ];
                    string query = string.Join(
                        '&',
                        parameters.Select(p => $"{p.Name}={Uri.EscapeDataString(p.Value)}")
                    );
                    // The proof names the https form of the URL, which is what the Worker sees for the upgrade request.
                    var https = new Uri(new Uri(BaseUrl), $"/api/v3/remote/relay?{query}");
                    var socketUri = new UriBuilder(https)
                    {
                        Scheme = https.Scheme == Uri.UriSchemeHttps ? "wss" : "ws",
                    }.Uri;
                    var socket = new ClientWebSocket();
                    try
                    {
                        socket.Options.SetRequestHeader("Authorization", authorization);
                        if (
                            NativeProofHandler.CurrentAuthentication is
                            { DpopPrivateKey: { } privateKey } authentication
                        )
                        {
                            socket.Options.SetRequestHeader(
                                "DPoP",
                                await NativeProofKey
                                    .SignAsync(privateKey, HttpMethod.Get, https, authentication.Token, token)
                                    .ConfigureAwait(false)
                            );
                        }
                        socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(15);
                        socket.Options.KeepAliveTimeout = TimeSpan.FromSeconds(15);
                        await socket.ConnectAsync(socketUri, token).ConfigureAwait(false);
                        return (WebSocket)socket;
                    }
                    catch
                    {
                        socket.Dispose();
                        throw;
                    }
                },
                cancellationToken
            )
            .ConfigureAwait(false);
        return result.Value;
    }

    // The relay takes labels of at most 100 characters; a long machine name or OS description is shortened, never
    // refused on every retry.
    private static string Label(string value)
    {
        value = value.Trim();
        if (value.Length <= 100)
            return value;
        int length = char.IsHighSurrogate(value[99]) ? 99 : 100;
        return value[..length];
    }
}

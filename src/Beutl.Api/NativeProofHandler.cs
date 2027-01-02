using System.Net.Http.Headers;
using Beutl.Api.Clients;

namespace Beutl.Api;

// Wrap the supplied client so existing transports, test handlers and streaming behavior are retained.
internal sealed class NativeProofHandler(HttpClient transport, Func<AuthResponse?> currentAuthentication, Uri origin) : HttpMessageHandler
{
    private readonly string _originAuthority = origin.GetLeftPart(UriPartial.Authority);

    internal static readonly HttpRequestOptionsKey<string> ProofKey = new("Beutl.DPoP.PrivateKey");
    internal static readonly HttpRequestOptionsKey<bool> TokenRequest = new("Beutl.OAuth.TokenRequest");
    private static readonly AsyncLocal<AuthResponse?> s_requestAuthentication = new();

    // The authentication SendAuthenticatedAsync is running with, for requests that do not go through this handler.
    internal static AuthResponse? CurrentAuthentication => s_requestAuthentication.Value;

    internal static IDisposable EnterAuthenticationScope(AuthResponse authentication)
    {
        AuthResponse? previous = s_requestAuthentication.Value;
        s_requestAuthentication.Value = authentication;
        return new AuthenticationScope(previous);
    }

    private sealed class AuthenticationScope(AuthResponse? previous) : IDisposable
    {
        private AuthResponse? _previous = previous;
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                s_requestAuthentication.Value = _previous;
                _previous = null;
            }
        }
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        using var forwarded = new HttpRequestMessage(request.Method, request.RequestUri)
        {
            Content = request.Content,
            Version = request.Version,
            VersionPolicy = request.VersionPolicy,
        };
        foreach (var header in request.Headers) forwarded.Headers.TryAddWithoutValidation(header.Key, header.Value);
        foreach (var option in request.Options) forwarded.Options.Set(new HttpRequestOptionsKey<object?>(option.Key), option.Value);
        try
        {
            bool tokenRequest = request.Options.TryGetValue(TokenRequest, out bool value) && value;
            request.Options.TryGetValue(ProofKey, out string? privateKey);
            if (tokenRequest)
            {
                forwarded.Headers.Authorization = null;
            }
            else if (forwarded.Headers.Authorization is null
                     && request.RequestUri is { IsAbsoluteUri: true } requestUri
                     && string.Equals(requestUri.GetLeftPart(UriPartial.Authority), _originAuthority, StringComparison.Ordinal))
            {
                AuthResponse? auth = s_requestAuthentication.Value ?? currentAuthentication();
                if (auth is not null)
                {
                    forwarded.Headers.Authorization = new AuthenticationHeaderValue(auth.AuthorizationScheme, auth.Token);
                    privateKey ??= auth.DpopPrivateKey;
                }
            }

            var authorization = forwarded.Headers.Authorization;
            if (!tokenRequest && authorization?.Scheme.Equals("DPoP", StringComparison.OrdinalIgnoreCase) == true)
            {
                if (privateKey is null)
                {
                    // Keep the key captured with the request's token across a concurrent refresh.
                    AuthResponse? auth = s_requestAuthentication.Value;
                    if (auth?.Token != authorization.Parameter) auth = currentAuthentication();
                    if (auth is not null && auth.Token == authorization.Parameter)
                        privateKey = auth.DpopPrivateKey;
                }

                if (privateKey is null) throw new InvalidOperationException("The device key for this token is unavailable.");
            }
            if (privateKey is not null)
            {
                Uri uri = request.RequestUri ?? throw new InvalidOperationException("Missing request URI.");
                if (!uri.IsAbsoluteUri
                    || !string.Equals(uri.GetLeftPart(UriPartial.Authority), _originAuthority, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException("Device credentials cannot be sent to another server.");
                }

                forwarded.Headers.Remove("DPoP");
                string proof = await NativeProofKey.SignAsync(privateKey, request.Method, uri,
                    tokenRequest ? null : authorization?.Parameter, cancellationToken).ConfigureAwait(false);
                forwarded.Headers.TryAddWithoutValidation("DPoP", proof);
            }
            return await transport.SendAsync(forwarded, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            // The original request owns its content, including an upload stream.
            forwarded.Content = null;
        }
    }
}

using System.Net;
using System.Reflection;
using System.Text;
using Beutl.Api;
using Beutl.Api.Clients;
using Beutl.Api.Objects;
using Beutl.Api.Services;
using Reactive.Bindings;

namespace Beutl.HeadlessUITests;

// An account signed in to API clients that reach no server.
internal static class AccountTestSupport
{
    public static HttpResponseMessage JsonResponse(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    public static void SetAuthenticatedUser(BeutlApiApplication clients, string? id = "test-user")
    {
        FieldInfo field = typeof(BeutlApiApplication).GetField(
            "_authenticatedUser",
            BindingFlags.NonPublic | BindingFlags.Instance
        )!;
        var state = (ReactivePropertySlim<AuthenticatedUser?>)field.GetValue(clients)!;
        state.Value = id is null ? null : CreateUser(clients, id);
    }

    // A user of the clients whose names and tokens come from id, signed in for the next hour.
    public static AuthenticatedUser CreateUser(BeutlApiApplication clients, string id = "test-user")
    {
        var profile = new Profile(
            new ProfileResponse
            {
                Id = id,
                Name = id,
                DisplayName = id,
                Bio = null,
                IconId = null,
                IconUrl = null,
            },
            clients
        );
        return new AuthenticatedUser(
            profile,
            new AuthResponse
            {
                Token = $"token-{id}",
                RefreshToken = $"refresh-{id}",
                Expiration = DateTime.UtcNow.AddHours(1),
            },
            clients,
            DateTime.UtcNow
        );
    }

    // The clients and their HttpClient, signed in unless signIn is false. Every request is answered with 404.
    public sealed class ApiScope : IAsyncDisposable
    {
        private readonly HttpClient _http = new(new NotFoundHandler());

        public ApiScope(bool signIn = true)
        {
            Clients = new BeutlApiApplication(
                _http,
                new ExtensionProvider(new Beutl.Configuration.ExtensionConfig()),
                new Beutl.Configuration.ViewConfig(),
                new Beutl.Configuration.UpdateConfig()
            );
            if (signIn)
                SetAuthenticatedUser(Clients);
        }

        public BeutlApiApplication Clients { get; }

        public async ValueTask DisposeAsync()
        {
            await Clients.DisposeAsync();
            _http.Dispose();
        }

        private sealed class NotFoundHandler : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(
                HttpRequestMessage request,
                CancellationToken cancellationToken
            ) => Task.FromResult(JsonResponse(HttpStatusCode.NotFound, "{}"));
        }
    }
}

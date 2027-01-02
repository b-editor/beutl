using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Beutl.Api;
using Beutl.Api.Clients;
using Beutl.Api.Objects;
using Beutl.Api.Services;
using Beutl.UnitTests.TestInfrastructure;
using Reactive.Bindings;
using Refit;

namespace Beutl.UnitTests.Api;

[TestFixture]
[NonParallelizable]
public sealed class BeutlApiApplicationTests
{
    [Test]
    public async Task Resource_admission_keeps_the_application_cancellation_token_with_the_resource()
    {
        using var http = new HttpClient();
        var app = new BeutlApiApplication(http, new ExtensionProvider(new Beutl.Configuration.ExtensionConfig()), new Beutl.Configuration.ViewConfig(), new Beutl.Configuration.UpdateConfig());
        var (resource, lifetime) = app.GetResourceWithLifetime<DiscoverService>(CancellationToken.None);
        using (lifetime)
        {
            Assert.That(resource, Is.SameAs(app.GetResource<DiscoverService>()));
            await app.DisposeAsync();
            Assert.That(lifetime.IsCancellationRequested, Is.True);
            Assert.Throws<ObjectDisposedException>(() =>
                app.GetResourceWithLifetime<DiscoverService>(CancellationToken.None));
        }
    }

    [Test]
    public async Task Constructor_RegistersProvidedExtensionProvider()
    {
        using var httpClient = new HttpClient();
        var extensionProvider = new ExtensionProvider(new Beutl.Configuration.ExtensionConfig());
        await using var app = new BeutlApiApplication(httpClient, extensionProvider, new Beutl.Configuration.ViewConfig(), new Beutl.Configuration.UpdateConfig());

        ExtensionProvider registeredProvider = app.GetResource<ExtensionProvider>();
        PackageManager packageManager = app.GetResource<PackageManager>();

        Assert.That(registeredProvider, Is.SameAs(extensionProvider));
        Assert.That(packageManager.ExtensionRegistry, Is.SameAs(extensionProvider));
        Assert.That(
            app.AuthenticatedUser,
            Is.Not.InstanceOf<global::Reactive.Bindings.ReactivePropertySlim<
                Beutl.Api.Objects.AuthenticatedUser?>>());
    }

    [Test]
    public async Task DisposeAsync_DisposesPackageInstallerOwnedHttpClient()
    {
        using var apiHttpClient = new HttpClient();
        var packageHandler = new DisposalTrackingHandler();
        var app = new BeutlApiApplication(
            apiHttpClient,
            new ExtensionProvider(new Beutl.Configuration.ExtensionConfig()), new Beutl.Configuration.ViewConfig(), new Beutl.Configuration.UpdateConfig(),
            () => new HttpClient(packageHandler));
        _ = app.GetResource<PackageInstaller>();

        await app.DisposeAsync();

        Assert.That(packageHandler.IsDisposed, Is.True);
    }

    [Test]
    public async Task Constructor_UsesProductionApiOriginByDefault()
    {
        // BEUTL_API_BASE_URL is read once per process, so only its absence can be checked here.
        Assume.That(Environment.GetEnvironmentVariable("BEUTL_API_BASE_URL"), Is.Null);
        using var httpClient = new HttpClient();

        await using var app = new BeutlApiApplication(httpClient, new ExtensionProvider(new Beutl.Configuration.ExtensionConfig()), new Beutl.Configuration.ViewConfig(), new Beutl.Configuration.UpdateConfig());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(httpClient.BaseAddress, Is.EqualTo(new Uri("https://beutl.beditor.net/")));
            Assert.That(BeutlApiApplication.UserFileName, Is.EqualTo("user.json"));
        }
    }

    [Test]
    public async Task CheckForUpdatesAsync_WithFlatpakMetadata_RequestsFlatpakAndReturnsRegisteredUrl()
    {
        string metadataPath = Path.Combine(AppContext.BaseDirectory, "asset_metadata.json");
        try
        {
            await File.WriteAllTextAsync(metadataPath, """
                {
                  "id": "test-id",
                  "os": "linux",
                  "arch": "x64",
                  "version": "2.0.0-preview.6",
                  "standalone": "true",
                  "type": "flatpak"
                }
                """);
            var handler = new CapturingHandler();
            using var httpClient = new HttpClient(handler);
            await using var app = new BeutlApiApplication(httpClient, new ExtensionProvider(new Beutl.Configuration.ExtensionConfig()), new Beutl.Configuration.ViewConfig(), new Beutl.Configuration.UpdateConfig());

            var (v1, v3) = await app.CheckForUpdatesAsync("2.0.0-preview.6", CancellationToken.None);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(handler.LastRequestUri, Is.Not.Null);
                Assert.That(handler.LastRequestUri!.AbsolutePath, Is.EqualTo("/api/v3/app/updates/2.0.0-preview.6"));
                Assert.That(handler.LastRequestUri.Query, Does.Contain("type=flatpak"));
                Assert.That(handler.LastRequestUri.Query, Does.Not.Contain("type=zip"));
                Assert.That(handler.LastRequestUri.Query, Does.Contain("os=linux"));
                Assert.That(handler.LastRequestUri.Query, Does.Contain("arch=x64"));
                Assert.That(handler.LastRequestUri.Query, Does.Contain("standalone=true"));
                Assert.That(v1, Is.Null);
                Assert.That(v3?.DownloadUrl, Is.EqualTo("https://downloads.example.test/assets/registered-build?token=opaque"));
                Assert.That(v3?.Sha256, Is.EqualTo("0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef"));
            }
        }
        finally
        {
            File.Delete(metadataPath);
        }
    }

    [Test]
    public async Task RefitSettings_ReadsAndWritesJsonAsRefit16Did()
    {
        // Refit 17 no longer does these by default.
        IHttpContentSerializer serializer = BeutlApiApplication.RefitSettings.ContentSerializer;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(await serializer.FromHttpContentAsync<int>(new StringContent("\"42\"")), Is.EqualTo(42));
            Assert.That(await serializer.FromHttpContentAsync<object>(new StringContent("42")), Is.EqualTo(42L));
            Assert.That(await serializer.ToHttpContent(DayOfWeek.Monday).ReadAsStringAsync(), Is.EqualTo("\"monday\""));
        }
    }

    [Test]
    public async Task ReadUserAsync_PreCanceledRequestStopsBeforeFileAccess()
    {
        using var httpClient = new HttpClient();
        await using var app = new BeutlApiApplication(httpClient, new ExtensionProvider(new Beutl.Configuration.ExtensionConfig()), new Beutl.Configuration.ViewConfig(), new Beutl.Configuration.UpdateConfig());
        using var cancellationTokenSource = new CancellationTokenSource();
        cancellationTokenSource.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await app.ReadUserAsync(cancellationTokenSource.Token));
    }

    [Test]
    public async Task Dispose_IsIdempotentAndRejectsFurtherResourceResolution()
    {
        using var httpClient = new HttpClient();
        await using var app = new BeutlApiApplication(httpClient, new ExtensionProvider(new Beutl.Configuration.ExtensionConfig()), new Beutl.Configuration.ViewConfig(), new Beutl.Configuration.UpdateConfig());
        _ = app.GetResource<DiscoverService>();

        await Assert.DoesNotThrowAsync(async () => await app.DisposeAsync());
        await Assert.DoesNotThrowAsync(async () => await app.DisposeAsync());
        Assert.Throws<ObjectDisposedException>(() => app.GetResource<LibraryService>());
    }

    [Test]
    public async Task DisposeAsync_PublishesOneTaskBeforeLifetimeCancellationCanReenter()
    {
        using var httpClient = new HttpClient();
        var app = new BeutlApiApplication(httpClient, new ExtensionProvider(new Beutl.Configuration.ExtensionConfig()), new Beutl.Configuration.ViewConfig(), new Beutl.Configuration.UpdateConfig());
        var resource = new ProbeResource();
        RegisterResource(app, resource);
        using CancellationTokenSource lifetime =
            app.CreateLifetimeLinkedTokenSource(CancellationToken.None);
        Task? reentrantDisposal = null;
        using CancellationTokenRegistration registration = lifetime.Token.Register(() =>
            reentrantDisposal = app.DisposeAsync().AsTask());

        Task disposal = app.DisposeAsync().AsTask();
        await disposal.WaitAsync(TestLimits.Hang);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(reentrantDisposal, Is.SameAs(disposal));
            Assert.That(resource.DisposeCount, Is.EqualTo(1));
        }
    }

    [Test]
    public async Task DisposeAsync_SynchronousLifetimeCallbackWaitCompletesAtTheSharedDeadline()
    {
        using var httpClient = new HttpClient();
        var app = new BeutlApiApplication(httpClient, new ExtensionProvider(new Beutl.Configuration.ExtensionConfig()), new Beutl.Configuration.ViewConfig(), new Beutl.Configuration.UpdateConfig())
        {
            DisposalDeadline = TimeSpan.FromMilliseconds(100),
        };
        var resource = new ProbeResource();
        RegisterResource(app, resource);
        using CancellationTokenSource lifetime =
            app.CreateLifetimeLinkedTokenSource(CancellationToken.None);
        var callbackReturned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using CancellationTokenRegistration registration = lifetime.Token.Register(() =>
        {
            app.DisposeAsync().AsTask().GetAwaiter().GetResult();
            callbackReturned.TrySetResult();
        });

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        await app.DisposeAsync().AsTask().WaitAsync(TestLimits.Hang);
        stopwatch.Stop();
        await callbackReturned.Task.WaitAsync(TestLimits.Hang);
        await TestWait.UntilAsync(() => resource.DisposeCount == 1, TestLimits.Hang);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(stopwatch.Elapsed, Is.LessThan(TestLimits.Hang));
            Assert.That(resource.DisposeCount, Is.EqualTo(1));
        }
    }

    [Test]
    public async Task DisposeAsync_CancellationCallbackFailureCannotSkipResources()
    {
        using var httpClient = new HttpClient();
        var app = new BeutlApiApplication(httpClient, new ExtensionProvider(new Beutl.Configuration.ExtensionConfig()), new Beutl.Configuration.ViewConfig(), new Beutl.Configuration.UpdateConfig());
        var resource = new ProbeResource();
        RegisterResource(app, resource);
        using CancellationTokenSource lifetime =
            app.CreateLifetimeLinkedTokenSource(CancellationToken.None);
        using CancellationTokenRegistration registration = lifetime.Token.Register(static () =>
            throw new InvalidOperationException("callback failed"));

        await Assert.CatchAsync<Exception>(async () =>
            await app.DisposeAsync().AsTask().WaitAsync(TestLimits.Hang));

        Assert.That(resource.DisposeCount, Is.EqualTo(1));
    }

    [Test]
    public async Task DisposeAsync_DeadlineLeavesAnActiveResourceAliveUntilItsLeaseDrains()
    {
        using var httpClient = new HttpClient();
        var app = new BeutlApiApplication(httpClient, new ExtensionProvider(new Beutl.Configuration.ExtensionConfig()), new Beutl.Configuration.ViewConfig(), new Beutl.Configuration.UpdateConfig())
        {
            DisposalDeadline = TimeSpan.FromMilliseconds(100),
        };
        var resource = new BlockingResource();
        RegisterResource(app, resource);

        Task disposal = app.DisposeAsync().AsTask();
        await resource.DisposeStarted.Task.WaitAsync(TestLimits.Hang);
        await disposal.WaitAsync(TestLimits.Hang);

        Assert.That(resource.DisposeCompleted, Is.False,
            "The shutdown deadline must not tear down a resource while its lease is active.");

        resource.Release.TrySetResult();
        await resource.Disposed.Task.WaitAsync(TestLimits.Hang);
        Assert.That(resource.DisposeCompleted, Is.True);
    }

    [Test]
    public async Task AuthenticatedRequest_KeepsCapturedBearerAndEndsWithItsSession()
    {
        using var httpClient = new HttpClient();
        await using var app = new BeutlApiApplication(httpClient, new ExtensionProvider(new Beutl.Configuration.ExtensionConfig()), new Beutl.Configuration.ViewConfig(), new Beutl.Configuration.UpdateConfig());
        ApiTestAuthentication.SignIn(app, "first-user", "first-token");
        var requestStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string? authorization = null;

        Task operation = app.SendAuthenticatedAsync(
            async (capturedAuthorization, cancellationToken) =>
            {
                authorization = capturedAuthorization;
                requestStarted.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                return 1;
            },
            CancellationToken.None);
        await requestStarted.Task.WaitAsync(TestLimits.Hang);

        ApiTestAuthentication.SignIn(app, "second-user", "second-token");

        await Assert.ThrowsAsync<AuthenticationRequiredException>(async () => await operation);
        Assert.That(authorization, Is.EqualTo("Bearer first-token"));
    }

    [Test]
    public async Task AuthenticatedRequest_ForASwitchedAwayAccountIsNotDispatched()
    {
        using var httpClient = new HttpClient();
        await using var app = new BeutlApiApplication(httpClient, new ExtensionProvider(new Beutl.Configuration.ExtensionConfig()), new Beutl.Configuration.ViewConfig(), new Beutl.Configuration.UpdateConfig());
        AuthenticatedUser first = ApiTestAuthentication.SignIn(app, "first-user", "first-token");
        ApiTestAuthentication.SignIn(app, "second-user", "second-token");
        bool invoked = false;

        await Assert.ThrowsAsync<AuthenticationRequiredException>(() =>
            app.SendAuthenticatedAsync(
                (_, _) =>
                {
                    invoked = true;
                    return Task.FromResult(1);
                },
                CancellationToken.None,
                first));
        Assert.That(invoked, Is.False);
    }

    [Test]
    public async Task AuthenticatedRequest_AccountSwitchAfterSendDiscardsTheResult()
    {
        using var httpClient = new HttpClient();
        await using var app = new BeutlApiApplication(httpClient, new ExtensionProvider(new Beutl.Configuration.ExtensionConfig()), new Beutl.Configuration.ViewConfig(), new Beutl.Configuration.UpdateConfig());
        ApiTestAuthentication.SignIn(app, "first-user", "first-token");

        await Assert.ThrowsAsync<AuthenticationRequiredException>(() =>
            app.SendAuthenticatedAsync(
                (_, _) =>
                {
                    ApiTestAuthentication.SignIn(app, "second-user", "second-token");
                    return Task.FromResult(1);
                },
                CancellationToken.None));
    }

    [Test]
    public async Task Dispose_CancelsActiveAuthenticatedRequest()
    {
        using var httpClient = new HttpClient();
        await using var app = new BeutlApiApplication(httpClient, new ExtensionProvider(new Beutl.Configuration.ExtensionConfig()), new Beutl.Configuration.ViewConfig(), new Beutl.Configuration.UpdateConfig());
        ApiTestAuthentication.SignIn(app, "test-user", "token");
        var requestStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        Task operation = app.SendAuthenticatedAsync(
            async (_, cancellationToken) =>
            {
                requestStarted.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                return 1;
            },
            CancellationToken.None);
        await requestStarted.Task.WaitAsync(TestLimits.Hang);

        await app.DisposeAsync();

        await Assert.CatchAsync<OperationCanceledException>(async () => await operation);
    }

    [Test]
    public async Task SignOut_ForgetsTheUserAndDeletesTheSavedSignIn()
    {
        var handler = new CapturingHandler();
        using var httpClient = new HttpClient(handler);
        await using var app = new BeutlApiApplication(httpClient, new ExtensionProvider(new Beutl.Configuration.ExtensionConfig()), new Beutl.Configuration.ViewConfig(), new Beutl.Configuration.UpdateConfig());
        ApiTestAuthentication.SignIn(app, "test-user", "token");
        string userFile = IsolatedUserFile();
        try
        {
            File.WriteAllText(userFile, """{"token":"token"}""");
            using (HttpResponseMessage signedInResponse = await app.HttpClient.GetAsync("/api/v3/account/library"))
            {
                Assert.That(signedInResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            }

            using (Assert.EnterMultipleScope())
            {
                Assert.That(app.HttpClient.DefaultRequestHeaders.Authorization, Is.Null);
                Assert.That(handler.LastAuthorization?.ToString(), Is.EqualTo("Bearer token"));
            }

            app.SignOut();

            using (HttpResponseMessage signedOutResponse = await app.HttpClient.GetAsync("/api/v3/account/library"))
            {
                Assert.That(signedOutResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            }

            using (Assert.EnterMultipleScope())
            {
                Assert.That(app.AuthenticatedUser.Value, Is.Null);
                Assert.That(app.HttpClient.DefaultRequestHeaders.Authorization, Is.Null);
                Assert.That(handler.LastAuthorization, Is.Null);
                Assert.That(File.Exists(userFile), Is.False);
            }
        }
        finally
        {
            File.Delete(userFile);
        }
    }

    [Test]
    public async Task SignOut_KeepingTheFile_ForgetsTheUserAndLeavesTheSavedSignInAsItWas()
    {
        var handler = new CapturingHandler();
        using var httpClient = new HttpClient(handler);
        await using var app = new BeutlApiApplication(httpClient, new ExtensionProvider(new Beutl.Configuration.ExtensionConfig()), new Beutl.Configuration.ViewConfig(), new Beutl.Configuration.UpdateConfig());
        ApiTestAuthentication.SignIn(app, "test-user", "token");
        string userFile = IsolatedUserFile();
        const string saved = """{"token":"token","refresh_token":"token-refresh"}""";
        try
        {
            File.WriteAllText(userFile, saved);
            using (HttpResponseMessage signedInResponse = await app.HttpClient.GetAsync("/api/v3/account/library"))
            {
                Assert.That(signedInResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            }

            using (Assert.EnterMultipleScope())
            {
                Assert.That(app.HttpClient.DefaultRequestHeaders.Authorization, Is.Null);
                Assert.That(handler.LastAuthorization?.ToString(), Is.EqualTo("Bearer token"));
            }

            app.SignOut(deleteFile: false);

            using (HttpResponseMessage signedOutResponse = await app.HttpClient.GetAsync("/api/v3/account/library"))
            {
                Assert.That(signedOutResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            }

            using (Assert.EnterMultipleScope())
            {
                Assert.That(app.AuthenticatedUser.Value, Is.Null);
                Assert.That(app.HttpClient.DefaultRequestHeaders.Authorization, Is.Null);
                Assert.That(handler.LastAuthorization, Is.Null);
                Assert.That(File.Exists(userFile), Is.True);
            }

            Assert.That(File.ReadAllText(userFile), Is.EqualTo(saved));
        }
        finally
        {
            File.Delete(userFile);
        }
    }

    [Test]
    public async Task HttpClient_AttachesAuthorizationPerRequestWithoutMutatingDefaultsOrLeakingCrossOrigin()
    {
        var handler = new CapturingHandler();
        using var httpClient = new HttpClient(handler);
        await using var app = new BeutlApiApplication(
            httpClient,
            new ExtensionProvider(new Beutl.Configuration.ExtensionConfig()),
            new Beutl.Configuration.ViewConfig(),
            new Beutl.Configuration.UpdateConfig());

        string dpopKey = NativeProofKey.Create();
        var dpopAuth = new AuthResponse
        {
            Token = "dpop-token",
            RefreshToken = "dpop-refresh",
            Expiration = DateTime.UtcNow.AddHours(1),
            DpopPrivateKey = dpopKey,
        };
        ApiTestAuthentication.SignIn(app, new AuthenticatedUser(
            new Profile(ApiTestAuthentication.CreateProfileResponse("dpop-user"), app),
            dpopAuth,
            app,
            DateTime.UtcNow));

        // Same-origin implicit authorization attaches DPoP header and proof without mutating DefaultRequestHeaders.
        using (await app.HttpClient.GetAsync("/api/v3/account/library"))
        {
        }

        AuthenticationHeaderValue? sameOriginAuth = handler.LastAuthorization;
        string? sameOriginProof = handler.LastDpopProof;

        // Foreign-origin request receives neither Authorization nor DPoP proof.
        using (await app.HttpClient.GetAsync("https://other.test/private"))
        {
        }

        AuthenticationHeaderValue? foreignOriginAuth = handler.LastAuthorization;
        string? foreignOriginProof = handler.LastDpopProof;

        // Explicit Authorization header takes precedence over active user authentication.
        using (var explicitRequest = new HttpRequestMessage(HttpMethod.Get, "/api/v3/account/library"))
        {
            explicitRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "explicit-token");
            using (await app.HttpClient.SendAsync(explicitRequest))
            {
            }
        }

        AuthenticationHeaderValue? explicitAuth = handler.LastAuthorization;
        string? explicitProof = handler.LastDpopProof;

        // Request-scoped authentication takes precedence over current user when the request has no explicit header.
        var scopedAuth = new AuthResponse
        {
            Token = "scoped-token",
            RefreshToken = "scoped-refresh",
            Expiration = DateTime.UtcNow.AddHours(1),
        };
        using (NativeProofHandler.EnterAuthenticationScope(scopedAuth))
        {
            using (await app.HttpClient.GetAsync("/api/v3/account/library"))
            {
            }
        }

        AuthenticationHeaderValue? scopedRequestAuth = handler.LastAuthorization;
        string? scopedRequestProof = handler.LastDpopProof;

        // Token requests strip any explicit Authorization header and do not attach current authentication.
        using (var tokenRequest = new HttpRequestMessage(HttpMethod.Post, "/api/auth/oauth2/token"))
        {
            tokenRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "stale-token");
            tokenRequest.Options.Set(NativeProofHandler.TokenRequest, true);
            using (await app.HttpClient.SendAsync(tokenRequest))
            {
            }
        }

        AuthenticationHeaderValue? tokenRequestAuth = handler.LastAuthorization;
        string? tokenRequestProof = handler.LastDpopProof;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(app.HttpClient.DefaultRequestHeaders.Authorization, Is.Null);
            Assert.That(sameOriginAuth?.ToString(), Is.EqualTo("DPoP dpop-token"));
            Assert.That(sameOriginProof, Is.Not.Null.And.Not.Empty);
            Assert.That(foreignOriginAuth, Is.Null);
            Assert.That(foreignOriginProof, Is.Null);
            Assert.That(explicitAuth?.ToString(), Is.EqualTo("Bearer explicit-token"));
            Assert.That(explicitProof, Is.Null);
            Assert.That(scopedRequestAuth?.ToString(), Is.EqualTo("Bearer scoped-token"));
            Assert.That(scopedRequestProof, Is.Null);
            Assert.That(tokenRequestAuth, Is.Null);
            Assert.That(tokenRequestProof, Is.Null);
        }
    }

    [Test]
    public async Task ConcurrentAuthenticationUpdatesAndHttpRequests_AreThreadSafeAndNeverLeakCrossOrigin()
    {
        var tokenThumbprints = new ConcurrentDictionary<string, string>();
        var errors = new ConcurrentQueue<string>();
        int sameOriginBearerCount = 0;
        int sameOriginDpopCount = 0;
        int sameOriginAnonymousCount = 0;
        int foreignOriginCount = 0;
        int tokenRefreshCount = 0;
        string apiAuthority = new Uri(BeutlApiApplication.BaseUrl).GetLeftPart(UriPartial.Authority);
        string keyA = NativeProofKey.Create();
        string keyB = NativeProofKey.Create();
        string thumbprintA = NativeProofKey.Thumbprint(keyA);
        string thumbprintB = NativeProofKey.Thumbprint(keyB);

        var handler = new DelegateHandler(request =>
        {
            Uri uri = request.RequestUri!;
            AuthenticationHeaderValue? auth = request.Headers.Authorization;
            bool hasDpop = request.Headers.TryGetValues("DPoP", out IEnumerable<string>? proofs);

            if (!string.Equals(uri.GetLeftPart(UriPartial.Authority), apiAuthority, StringComparison.Ordinal))
            {
                Interlocked.Increment(ref foreignOriginCount);
                if (auth is not null || hasDpop)
                    errors.Enqueue($"Leaked credentials to foreign origin {uri}: auth={auth}, hasDpop={hasDpop}");
            }
            else if (uri.AbsolutePath == "/api/auth/oauth2/token")
            {
                if (auth is not null)
                    errors.Enqueue($"Token endpoint received unexpected Authorization header: {auth}");
                int seq = Interlocked.Increment(ref tokenRefreshCount);
                string refreshedToken = $"dpop-server-refreshed-{seq}";
                tokenThumbprints[refreshedToken] = thumbprintA;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        JsonSerializer.Serialize(new
                        {
                            access_token = refreshedToken,
                            refresh_token = $"dpop-server-refresh-{seq}",
                            token_type = "DPoP",
                            expires_in = 900,
                        }),
                        Encoding.UTF8,
                        "application/json"),
                });
            }
            else if (auth is null)
            {
                Interlocked.Increment(ref sameOriginAnonymousCount);
                if (hasDpop)
                    errors.Enqueue($"Unexpected DPoP header on unauthenticated request to {uri}");
            }
            else if (string.Equals(auth.Scheme, "DPoP", StringComparison.OrdinalIgnoreCase))
            {
                Interlocked.Increment(ref sameOriginDpopCount);
                string[] proofList = hasDpop ? proofs!.ToArray() : [];
                if (proofList.Length != 1)
                {
                    errors.Enqueue($"Expected single DPoP proof for token {auth.Parameter}, got {proofList.Length}");
                }
                else
                {
                    string[] parts = proofList[0].Split('.');
                    using var header = JsonDocument.Parse(DecodeBase64Url(parts[0]));
                    using var claims = JsonDocument.Parse(DecodeBase64Url(parts[1]));
                    string actualThumbprint = NativeProofKey.Hash(header.RootElement.GetProperty("jwk").GetRawText());
                    string? actualAth = claims.RootElement.GetProperty("ath").GetString();
                    string expectedAth = NativeProofKey.Hash(auth.Parameter!);
                    if (actualAth != expectedAth)
                        errors.Enqueue($"DPoP ath mismatch for token {auth.Parameter}");
                    if (!tokenThumbprints.TryGetValue(auth.Parameter!, out string? expectedThumbprint)
                        || actualThumbprint != expectedThumbprint)
                    {
                        errors.Enqueue($"DPoP key mismatch for token {auth.Parameter}");
                    }
                }
            }
            else if (string.Equals(auth.Scheme, "Bearer", StringComparison.OrdinalIgnoreCase))
            {
                Interlocked.Increment(ref sameOriginBearerCount);
                if (hasDpop)
                    errors.Enqueue($"Unexpected DPoP header for Bearer token {auth.Parameter}");
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        });

        using var httpClient = new HttpClient(handler);
        await using var app = new BeutlApiApplication(
            httpClient,
            new ExtensionProvider(new Beutl.Configuration.ExtensionConfig()),
            new Beutl.Configuration.ViewConfig(),
            new Beutl.Configuration.UpdateConfig(),
            static () => new HttpClient(),
            persistAuthenticatedUser: static _ => { });

        const int writerCycles = 25;
        const int readerCount = 6;
        for (int i = 0; i < writerCycles; i++)
        {
            tokenThumbprints[$"dpop-initial-{i}"] = thumbprintA;
            tokenThumbprints[$"dpop-rotated-{i}"] = thumbprintB;
        }

        int startedReaders = 0;
        var allReadersStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var writerDone = new CancellationTokenSource();

        Task[] readers = Enumerable.Range(0, readerCount).Select(_ => Task.Run(async () =>
        {
            bool signaled = false;
            int iteration = 0;
            while (!writerDone.IsCancellationRequested || iteration < 30)
            {
                iteration++;
                if (app.HttpClient.DefaultRequestHeaders.Authorization is not null)
                    errors.Enqueue("DefaultRequestHeaders.Authorization was unexpectedly non-null.");

                if (iteration % 3 == 0)
                {
                    using HttpResponseMessage foreign = await app.HttpClient.GetAsync("https://other.test/public");
                    if (foreign.StatusCode != HttpStatusCode.OK)
                        errors.Enqueue($"Unexpected foreign status {foreign.StatusCode}");
                }
                else if (iteration % 3 == 1)
                {
                    using HttpResponseMessage local = await app.HttpClient.GetAsync("/api/v3/account/library");
                    if (local.StatusCode != HttpStatusCode.OK)
                        errors.Enqueue($"Unexpected local status {local.StatusCode}");
                }
                else
                {
                    try
                    {
                        await app.SendAuthenticatedAsync(async (authorization, token) =>
                        {
                            using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v3/user");
                            request.Headers.Authorization = AuthenticationHeaderValue.Parse(authorization);
                            using HttpResponseMessage response = await app.HttpClient.SendAsync(request, token);
                            return response.StatusCode;
                        }, CancellationToken.None);
                    }
                    catch (AuthenticationRequiredException)
                    {
                        // Expected when writer signs out or switches accounts mid-request.
                    }
                }

                if (!signaled)
                {
                    signaled = true;
                    if (Interlocked.Increment(ref startedReaders) == readerCount)
                        allReadersStarted.TrySetResult();
                }
            }
        })).ToArray();

        await allReadersStarted.Task.WaitAsync(TestLimits.Hang);

        Task writer = Task.Run(async () =>
        {
            try
            {
                for (int i = 0; i < writerCycles; i++)
                {
                    // Sign in with DPoP-bound user, refresh via the token endpoint, then rotate key.
                    var dpopUser = new AuthenticatedUser(
                        new Profile(ApiTestAuthentication.CreateProfileResponse($"dpop-{i}"), app),
                        new AuthResponse
                        {
                            Token = $"dpop-initial-{i}",
                            RefreshToken = $"dpop-refresh-{i}",
                            Expiration = DateTime.UtcNow.AddHours(1),
                            DpopPrivateKey = keyA,
                        },
                        app,
                        DateTime.UtcNow);
                    ApiTestAuthentication.SignIn(app, dpopUser);
                    if (i == 0)
                    {
                        bool sawDpop = await TestLimits.UntilAsync(() => Volatile.Read(ref sameOriginDpopCount) > 0);
                        if (!sawDpop)
                            errors.Enqueue("Readers did not observe DPoP auth during DPoP phase.");
                    }

                    await dpopUser.RefreshAsync(CancellationToken.None, force: true);
                    dpopUser.CommitAuthenticationState(
                        new AuthResponse
                        {
                            Token = $"dpop-rotated-{i}",
                            RefreshToken = $"dpop-refresh-2-{i}",
                            Expiration = DateTime.UtcNow.AddHours(1),
                            DpopPrivateKey = keyB,
                        },
                        DateTime.UtcNow);

                    // Switch to a Bearer user, then sign out.
                    ApiTestAuthentication.SignIn(app, $"bearer-{i}", $"bearer-token-{i}");
                    if (i == 0)
                    {
                        bool sawBearer = await TestLimits.UntilAsync(() => Volatile.Read(ref sameOriginBearerCount) > 0);
                        if (!sawBearer)
                            errors.Enqueue("Readers did not observe Bearer auth during Bearer phase.");
                    }

                    app.SignOut(deleteFile: false);
                }
            }
            finally
            {
                writerDone.Cancel();
            }
        });

        await writer.WaitAsync(TestLimits.Hang);
        await Task.WhenAll(readers).WaitAsync(TestLimits.Hang);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(errors, Is.Empty);
            Assert.That(app.HttpClient.DefaultRequestHeaders.Authorization, Is.Null);
            Assert.That(tokenRefreshCount, Is.EqualTo(writerCycles));
            Assert.That(foreignOriginCount, Is.GreaterThanOrEqualTo(readerCount * 10));
            Assert.That(Volatile.Read(ref sameOriginDpopCount), Is.GreaterThan(0));
            Assert.That(Volatile.Read(ref sameOriginBearerCount), Is.GreaterThan(0));
            Assert.That(sameOriginBearerCount + sameOriginDpopCount + sameOriginAnonymousCount, Is.GreaterThanOrEqualTo(readerCount * 10));
        }
    }

    [Test]
    public async Task Constructor_IgnoresSuppliedHttpClientAuthorizationHeader()
    {
        var seenAuthorizations = new List<AuthenticationHeaderValue?>();
        using var httpClient = new HttpClient(new DelegateHandler(request =>
        {
            seenAuthorizations.Add(request.Headers.Authorization);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }));
        httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "stale-supplied-token");

        await using var app = new BeutlApiApplication(
            httpClient,
            new ExtensionProvider(new Beutl.Configuration.ExtensionConfig()),
            new Beutl.Configuration.ViewConfig(),
            new Beutl.Configuration.UpdateConfig(),
            static () => new HttpClient(),
            persistAuthenticatedUser: static _ => { });

        using (await app.HttpClient.GetAsync("/api/v3/account/library"))
        {
        }

        ApiTestAuthentication.SignIn(app, "user-1", "active-user-token");
        using (await app.HttpClient.GetAsync("/api/v3/account/library"))
        {
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(app.HttpClient.DefaultRequestHeaders.Authorization, Is.Null);
            Assert.That(seenAuthorizations, Has.Count.EqualTo(2));
            Assert.That(seenAuthorizations[0], Is.Null);
            Assert.That(seenAuthorizations[1]?.Scheme, Is.EqualTo("Bearer"));
            Assert.That(seenAuthorizations[1]?.Parameter, Is.EqualTo("active-user-token"));
        }
    }

    [Test]
    public async Task SignOut_WithoutASavedSignIn_LeavesTheApplicationReadyToSignInAgain()
    {
        using var httpClient = new HttpClient();
        await using var app = new BeutlApiApplication(httpClient, new ExtensionProvider(new Beutl.Configuration.ExtensionConfig()), new Beutl.Configuration.ViewConfig(), new Beutl.Configuration.UpdateConfig());
        ApiTestAuthentication.SignIn(app, "first-user", "first-token");
        string userFile = IsolatedUserFile();
        try
        {
            File.Delete(userFile);

            Assert.That(() => app.SignOut(), Throws.Nothing);

            AuthenticatedUser second = ApiTestAuthentication.SignIn(app, "second-user", "second-token");
            var request = await app.SendAuthenticatedAsync(
                (authorization, _) => Task.FromResult(authorization),
                CancellationToken.None);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(app.AuthenticatedUser.Value, Is.SameAs(second));
                Assert.That(request.Value, Is.EqualTo("Bearer second-token"));
            }
        }
        finally
        {
            File.Delete(userFile);
        }
    }

    [Test]
    public async Task GetResource_FindsAResourceByAnInterfaceItImplements()
    {
        using var httpClient = new HttpClient();
        await using var app = new BeutlApiApplication(httpClient, new ExtensionProvider(new Beutl.Configuration.ExtensionConfig()), new Beutl.Configuration.ViewConfig(), new Beutl.Configuration.UpdateConfig());

        IExtensionRegistry registry = app.GetResource<IExtensionRegistry>();

        Assert.That(registry, Is.SameAs(app.GetResource<ExtensionProvider>()));
    }

    [Test]
    public async Task GetResource_ThrowsForATypeThatNothingImplements()
    {
        using var httpClient = new HttpClient();
        await using var app = new BeutlApiApplication(httpClient, new ExtensionProvider(new Beutl.Configuration.ExtensionConfig()), new Beutl.Configuration.ViewConfig(), new Beutl.Configuration.UpdateConfig());

        Assert.That(() => app.GetResource<IUnimplementedResource>(), Throws.Exception);
    }

    [Test]
    public async Task DisposeAsync_DisposesEachResourceOnceAndGoesOnPastOneThatThrows()
    {
        using var httpClient = new HttpClient();
        var app = new BeutlApiApplication(httpClient, new ExtensionProvider(new Beutl.Configuration.ExtensionConfig()), new Beutl.Configuration.ViewConfig(), new Beutl.Configuration.UpdateConfig());
        var synchronous = new SynchronousResource();
        var throwing = new ThrowingResource();
        var asynchronous = new ProbeResource();
        var both = new SynchronousAndAsynchronousResource();
        // The thrower goes in between, so that some come after it in whichever order they are disposed.
        RegisterResource(app, synchronous);
        RegisterResource(app, throwing);
        RegisterResource(app, asynchronous);
        RegisterResource(app, both);

        await app.DisposeAsync().AsTask().WaitAsync(TestLimits.Hang);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(synchronous.DisposeCount, Is.EqualTo(1));
            Assert.That(throwing.DisposeCount, Is.EqualTo(1));
            Assert.That(asynchronous.DisposeCount, Is.EqualTo(1));
            Assert.That(both.DisposeAsyncCount, Is.EqualTo(1));
            Assert.That(both.DisposeCount, Is.Zero);
        }
    }

    [Test]
    public async Task DisposeAsync_DoesNotCreateAResourceThatNobodyAskedFor()
    {
        using var httpClient = new HttpClient();
        var app = new BeutlApiApplication(httpClient, new ExtensionProvider(new Beutl.Configuration.ExtensionConfig()), new Beutl.Configuration.ViewConfig(), new Beutl.Configuration.UpdateConfig());
        bool created = false;
        RegisterUnrequestedResource(app, () =>
        {
            created = true;
            return new SynchronousResource();
        });

        await app.DisposeAsync().AsTask().WaitAsync(TestLimits.Hang);

        Assert.That(created, Is.False);
    }

    // The saved sign-in in the temporary home of the run. The assert keeps a test from ever writing or deleting the
    // sign-in of this computer.
    private static string IsolatedUserFile()
    {
        Assert.That(Helper.AppRoot, Is.EqualTo(Environment.GetEnvironmentVariable(BeutlEnvironment.HomeVariable)));
        return Path.Combine(Helper.AppRoot, BeutlApiApplication.UserFileName);
    }

    // As RegisterResource, but nothing asks for the resource, so it is not made.
    private static void RegisterUnrequestedResource<T>(BeutlApiApplication app, Func<T> factory)
        where T : class, IBeutlApiResource
    {
        FieldInfo field = typeof(BeutlApiApplication).GetField(
            "_services",
            BindingFlags.NonPublic | BindingFlags.Instance)!;
        var services = (Dictionary<Type, Lazy<object>>)field.GetValue(app)!;
        services.Add(typeof(T), new Lazy<object>(factory));
    }

    private static void RegisterResource<T>(BeutlApiApplication app, T resource)
        where T : class, IBeutlApiResource
    {
        FieldInfo field = typeof(BeutlApiApplication).GetField(
            "_services",
            BindingFlags.NonPublic | BindingFlags.Instance)!;
        var services = (Dictionary<Type, Lazy<object>>)field.GetValue(app)!;
        services.Add(typeof(T), new Lazy<object>(() => resource));
        _ = app.GetResource<T>();
    }

    private static byte[] DecodeBase64Url(string value)
        => Convert.FromBase64String(value.Replace('-', '+').Replace('_', '/')
            .PadRight((value.Length + 3) / 4 * 4, '='));

    private sealed class DelegateHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> callback) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
            => callback(request);
    }

    private sealed class CapturingHandler : HttpMessageHandler
    {
        public Uri? LastRequestUri { get; private set; }

        public AuthenticationHeaderValue? LastAuthorization { get; private set; }

        public string? LastDpopProof { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            LastRequestUri = request.RequestUri;
            LastAuthorization = request.Headers.Authorization;
            LastDpopProof = request.Headers.TryGetValues("DPoP", out IEnumerable<string>? values)
                ? values.SingleOrDefault()
                : null;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """
                    {"latestVersion":"2.0.0-preview.7","url":"https://example.test/release","downloadUrl":"https://downloads.example.test/assets/registered-build?token=opaque","sha256":"0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef","isLatest":false,"mustLatest":false}
                    """,
                    Encoding.UTF8,
                    "application/json"),
            });
        }
    }

    private sealed class DisposalTrackingHandler : HttpMessageHandler
    {
        public bool IsDisposed { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
            => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            IsDisposed = disposing;
            base.Dispose(disposing);
        }
    }

    private sealed class ProbeResource : IBeutlApiResource, IAsyncDisposable
    {
        public int DisposeCount { get; private set; }

        public ValueTask DisposeAsync()
        {
            DisposeCount++;
            return ValueTask.CompletedTask;
        }
    }

    private interface IUnimplementedResource : IBeutlApiResource;

    private sealed class SynchronousResource : IBeutlApiResource, IDisposable
    {
        public int DisposeCount { get; private set; }

        public void Dispose() => DisposeCount++;
    }

    private sealed class ThrowingResource : IBeutlApiResource, IDisposable
    {
        public int DisposeCount { get; private set; }

        public void Dispose()
        {
            DisposeCount++;
            throw new InvalidOperationException("dispose failed");
        }
    }

    private sealed class SynchronousAndAsynchronousResource : IBeutlApiResource, IDisposable, IAsyncDisposable
    {
        public int DisposeCount { get; private set; }

        public int DisposeAsyncCount { get; private set; }

        public void Dispose() => DisposeCount++;

        public ValueTask DisposeAsync()
        {
            DisposeAsyncCount++;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class BlockingResource : IBeutlApiResource, IAsyncDisposable
    {
        public TaskCompletionSource DisposeStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Disposed { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool DisposeCompleted { get; private set; }

        public async ValueTask DisposeAsync()
        {
            DisposeStarted.TrySetResult();
            await Release.Task;
            DisposeCompleted = true;
            Disposed.TrySetResult();
        }
    }
}

using System.Net;
using System.Reflection;
using System.Text;
using Beutl.Api;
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
        var app = new BeutlApiApplication(
            http,
            new ExtensionProvider(new Beutl.Configuration.ExtensionConfig()),
            new Beutl.Configuration.ViewConfig(),
            new Beutl.Configuration.UpdateConfig()
        );
        var (resource, lifetime) = app.GetResourceWithLifetime<DiscoverService>(CancellationToken.None);
        using (lifetime)
        {
            Assert.That(resource, Is.SameAs(app.GetResource<DiscoverService>()));
            await app.DisposeAsync();
            Assert.That(lifetime.IsCancellationRequested, Is.True);
            Assert.Throws<ObjectDisposedException>(() =>
                app.GetResourceWithLifetime<DiscoverService>(CancellationToken.None)
            );
        }
    }

    [Test]
    public async Task Constructor_RegistersProvidedExtensionProvider()
    {
        using var httpClient = new HttpClient();
        var extensionProvider = new ExtensionProvider(new Beutl.Configuration.ExtensionConfig());
        await using var app = new BeutlApiApplication(
            httpClient,
            extensionProvider,
            new Beutl.Configuration.ViewConfig(),
            new Beutl.Configuration.UpdateConfig()
        );

        ExtensionProvider registeredProvider = app.GetResource<ExtensionProvider>();
        PackageManager packageManager = app.GetResource<PackageManager>();

        Assert.That(registeredProvider, Is.SameAs(extensionProvider));
        Assert.That(packageManager.ExtensionRegistry, Is.SameAs(extensionProvider));
        Assert.That(
            app.AuthenticatedUser,
            Is.Not.InstanceOf<global::Reactive.Bindings.ReactivePropertySlim<Beutl.Api.Objects.AuthenticatedUser?>>()
        );
    }

    [Test]
    public async Task DisposeAsync_DisposesPackageInstallerOwnedHttpClient()
    {
        using var apiHttpClient = new HttpClient();
        var packageHandler = new DisposalTrackingHandler();
        var app = new BeutlApiApplication(
            apiHttpClient,
            new ExtensionProvider(new Beutl.Configuration.ExtensionConfig()),
            new Beutl.Configuration.ViewConfig(),
            new Beutl.Configuration.UpdateConfig(),
            () => new HttpClient(packageHandler)
        );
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

        await using var app = new BeutlApiApplication(
            httpClient,
            new ExtensionProvider(new Beutl.Configuration.ExtensionConfig()),
            new Beutl.Configuration.ViewConfig(),
            new Beutl.Configuration.UpdateConfig()
        );

        using (Assert.EnterMultipleScope())
        {
            Assert.That(httpClient.BaseAddress, Is.EqualTo(new Uri("https://beutl.beditor.net/")));
            Assert.That(BeutlApiApplication.UserFileName, Is.EqualTo("user.json"));
        }
    }

    [Test]
    public void Constructor_NullHttpClient_Throws()
    {
        var extensionProvider = new ExtensionProvider(new Beutl.Configuration.ExtensionConfig());

        Assert.Throws<ArgumentNullException>(() =>
            _ = new BeutlApiApplication(
                null!,
                extensionProvider,
                new Beutl.Configuration.ViewConfig(),
                new Beutl.Configuration.UpdateConfig()
            )
        );
    }

    [Test]
    public void Constructor_NullExtensionProvider_Throws()
    {
        using var httpClient = new HttpClient();

        Assert.Throws<ArgumentNullException>(() =>
            _ = new BeutlApiApplication(
                httpClient,
                null!,
                new Beutl.Configuration.ViewConfig(),
                new Beutl.Configuration.UpdateConfig()
            )
        );
    }

    [Test]
    public async Task CheckForUpdatesAsync_WithFlatpakMetadata_RequestsFlatpakAndReturnsRegisteredUrl()
    {
        string metadataPath = Path.Combine(AppContext.BaseDirectory, "asset_metadata.json");
        try
        {
            await File.WriteAllTextAsync(
                metadataPath,
                """
                {
                  "id": "test-id",
                  "os": "linux",
                  "arch": "x64",
                  "version": "2.0.0-preview.6",
                  "standalone": "true",
                  "type": "flatpak"
                }
                """
            );
            var handler = new CapturingHandler();
            using var httpClient = new HttpClient(handler);
            await using var app = new BeutlApiApplication(
                httpClient,
                new ExtensionProvider(new Beutl.Configuration.ExtensionConfig()),
                new Beutl.Configuration.ViewConfig(),
                new Beutl.Configuration.UpdateConfig()
            );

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
                Assert.That(
                    v3?.DownloadUrl,
                    Is.EqualTo("https://downloads.example.test/assets/registered-build?token=opaque")
                );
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
        await using var app = new BeutlApiApplication(
            httpClient,
            new ExtensionProvider(new Beutl.Configuration.ExtensionConfig()),
            new Beutl.Configuration.ViewConfig(),
            new Beutl.Configuration.UpdateConfig()
        );
        using var cancellationTokenSource = new CancellationTokenSource();
        cancellationTokenSource.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await app.ReadUserAsync(cancellationTokenSource.Token)
        );
    }

    [Test]
    public async Task Dispose_IsIdempotentAndRejectsFurtherResourceResolution()
    {
        using var httpClient = new HttpClient();
        await using var app = new BeutlApiApplication(
            httpClient,
            new ExtensionProvider(new Beutl.Configuration.ExtensionConfig()),
            new Beutl.Configuration.ViewConfig(),
            new Beutl.Configuration.UpdateConfig()
        );
        _ = app.GetResource<DiscoverService>();

        await Assert.DoesNotThrowAsync(async () => await app.DisposeAsync());
        await Assert.DoesNotThrowAsync(async () => await app.DisposeAsync());
        Assert.Throws<ObjectDisposedException>(() => app.GetResource<LibraryService>());
    }

    [Test]
    public async Task DisposeAsync_PublishesOneTaskBeforeLifetimeCancellationCanReenter()
    {
        using var httpClient = new HttpClient();
        var app = new BeutlApiApplication(
            httpClient,
            new ExtensionProvider(new Beutl.Configuration.ExtensionConfig()),
            new Beutl.Configuration.ViewConfig(),
            new Beutl.Configuration.UpdateConfig()
        );
        var resource = new ProbeResource();
        RegisterResource(app, resource);
        using CancellationTokenSource lifetime = app.CreateLifetimeLinkedTokenSource(CancellationToken.None);
        Task? reentrantDisposal = null;
        using CancellationTokenRegistration registration = lifetime.Token.Register(() =>
            reentrantDisposal = app.DisposeAsync().AsTask()
        );

        Task disposal = app.DisposeAsync().AsTask();
        await disposal.WaitAsync(TimeSpan.FromSeconds(5));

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
        var app = new BeutlApiApplication(
            httpClient,
            new ExtensionProvider(new Beutl.Configuration.ExtensionConfig()),
            new Beutl.Configuration.ViewConfig(),
            new Beutl.Configuration.UpdateConfig()
        )
        {
            DisposalDeadline = TimeSpan.FromMilliseconds(100),
        };
        var resource = new ProbeResource();
        RegisterResource(app, resource);
        using CancellationTokenSource lifetime = app.CreateLifetimeLinkedTokenSource(CancellationToken.None);
        var callbackReturned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using CancellationTokenRegistration registration = lifetime.Token.Register(() =>
        {
            app.DisposeAsync().AsTask().GetAwaiter().GetResult();
            callbackReturned.TrySetResult();
        });

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        await app.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        stopwatch.Stop();
        await callbackReturned.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await TestWait.UntilAsync(() => resource.DisposeCount == 1, TimeSpan.FromSeconds(5));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(stopwatch.Elapsed, Is.LessThan(TimeSpan.FromSeconds(2)));
            Assert.That(resource.DisposeCount, Is.EqualTo(1));
        }
    }

    [Test]
    public async Task DisposeAsync_CancellationCallbackFailureCannotSkipResources()
    {
        using var httpClient = new HttpClient();
        var app = new BeutlApiApplication(
            httpClient,
            new ExtensionProvider(new Beutl.Configuration.ExtensionConfig()),
            new Beutl.Configuration.ViewConfig(),
            new Beutl.Configuration.UpdateConfig()
        );
        var resource = new ProbeResource();
        RegisterResource(app, resource);
        using CancellationTokenSource lifetime = app.CreateLifetimeLinkedTokenSource(CancellationToken.None);
        using CancellationTokenRegistration registration = lifetime.Token.Register(static () =>
            throw new InvalidOperationException("callback failed")
        );

        await Assert.CatchAsync<Exception>(async () =>
            await app.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5))
        );

        Assert.That(resource.DisposeCount, Is.EqualTo(1));
    }

    [Test]
    public async Task DisposeAsync_DeadlineLeavesAnActiveResourceAliveUntilItsLeaseDrains()
    {
        using var httpClient = new HttpClient();
        var app = new BeutlApiApplication(
            httpClient,
            new ExtensionProvider(new Beutl.Configuration.ExtensionConfig()),
            new Beutl.Configuration.ViewConfig(),
            new Beutl.Configuration.UpdateConfig()
        )
        {
            DisposalDeadline = TimeSpan.FromMilliseconds(100),
        };
        var resource = new BlockingResource();
        RegisterResource(app, resource);

        Task disposal = app.DisposeAsync().AsTask();
        await resource.DisposeStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await disposal.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.That(
            resource.DisposeCompleted,
            Is.False,
            "The shutdown deadline must not tear down a resource while its lease is active."
        );

        resource.Release.TrySetResult();
        await resource.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.That(resource.DisposeCompleted, Is.True);
    }

    [Test]
    public async Task AuthenticatedRequest_KeepsCapturedBearerAndEndsWithItsSession()
    {
        using var httpClient = new HttpClient();
        await using var app = new BeutlApiApplication(
            httpClient,
            new ExtensionProvider(new Beutl.Configuration.ExtensionConfig()),
            new Beutl.Configuration.ViewConfig(),
            new Beutl.Configuration.UpdateConfig()
        );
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
            CancellationToken.None
        );
        await requestStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        ApiTestAuthentication.SignIn(app, "second-user", "second-token");

        await Assert.ThrowsAsync<AuthenticationRequiredException>(async () => await operation);
        Assert.That(authorization, Is.EqualTo("Bearer first-token"));
    }

    [Test]
    public async Task AuthenticatedRequest_ForASwitchedAwayAccountIsNotDispatched()
    {
        using var httpClient = new HttpClient();
        await using var app = new BeutlApiApplication(
            httpClient,
            new ExtensionProvider(new Beutl.Configuration.ExtensionConfig()),
            new Beutl.Configuration.ViewConfig(),
            new Beutl.Configuration.UpdateConfig()
        );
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
                first
            )
        );
        Assert.That(invoked, Is.False);
    }

    [Test]
    public async Task AuthenticatedRequest_AccountSwitchAfterSendDiscardsTheResult()
    {
        using var httpClient = new HttpClient();
        await using var app = new BeutlApiApplication(
            httpClient,
            new ExtensionProvider(new Beutl.Configuration.ExtensionConfig()),
            new Beutl.Configuration.ViewConfig(),
            new Beutl.Configuration.UpdateConfig()
        );
        ApiTestAuthentication.SignIn(app, "first-user", "first-token");

        await Assert.ThrowsAsync<AuthenticationRequiredException>(() =>
            app.SendAuthenticatedAsync(
                (_, _) =>
                {
                    ApiTestAuthentication.SignIn(app, "second-user", "second-token");
                    return Task.FromResult(1);
                },
                CancellationToken.None
            )
        );
    }

    [Test]
    public async Task Dispose_CancelsActiveAuthenticatedRequest()
    {
        using var httpClient = new HttpClient();
        await using var app = new BeutlApiApplication(
            httpClient,
            new ExtensionProvider(new Beutl.Configuration.ExtensionConfig()),
            new Beutl.Configuration.ViewConfig(),
            new Beutl.Configuration.UpdateConfig()
        );
        ApiTestAuthentication.SignIn(app, "test-user", "token");
        var requestStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        Task operation = app.SendAuthenticatedAsync(
            async (_, cancellationToken) =>
            {
                requestStarted.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                return 1;
            },
            CancellationToken.None
        );
        await requestStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await app.DisposeAsync();

        await Assert.CatchAsync<OperationCanceledException>(async () => await operation);
    }

    [Test]
    public async Task SignOut_ForgetsTheUserAndDeletesTheSavedSignIn()
    {
        using var httpClient = new HttpClient();
        await using var app = new BeutlApiApplication(
            httpClient,
            new ExtensionProvider(new Beutl.Configuration.ExtensionConfig()),
            new Beutl.Configuration.ViewConfig(),
            new Beutl.Configuration.UpdateConfig()
        );
        ApiTestAuthentication.SignIn(app, "test-user", "token");
        string userFile = IsolatedUserFile();
        try
        {
            File.WriteAllText(userFile, """{"token":"token"}""");
            Assert.That(app.HttpClient.DefaultRequestHeaders.Authorization, Is.Not.Null);

            app.SignOut();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(app.AuthenticatedUser.Value, Is.Null);
                Assert.That(app.HttpClient.DefaultRequestHeaders.Authorization, Is.Null);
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
        using var httpClient = new HttpClient();
        await using var app = new BeutlApiApplication(
            httpClient,
            new ExtensionProvider(new Beutl.Configuration.ExtensionConfig()),
            new Beutl.Configuration.ViewConfig(),
            new Beutl.Configuration.UpdateConfig()
        );
        ApiTestAuthentication.SignIn(app, "test-user", "token");
        string userFile = IsolatedUserFile();
        const string saved = """{"token":"token","refresh_token":"token-refresh"}""";
        try
        {
            File.WriteAllText(userFile, saved);
            Assert.That(app.HttpClient.DefaultRequestHeaders.Authorization, Is.Not.Null);

            app.SignOut(deleteFile: false);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(app.AuthenticatedUser.Value, Is.Null);
                Assert.That(app.HttpClient.DefaultRequestHeaders.Authorization, Is.Null);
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
    public async Task SignOut_WithoutASavedSignIn_LeavesTheApplicationReadyToSignInAgain()
    {
        using var httpClient = new HttpClient();
        await using var app = new BeutlApiApplication(
            httpClient,
            new ExtensionProvider(new Beutl.Configuration.ExtensionConfig()),
            new Beutl.Configuration.ViewConfig(),
            new Beutl.Configuration.UpdateConfig()
        );
        ApiTestAuthentication.SignIn(app, "first-user", "first-token");
        string userFile = IsolatedUserFile();
        try
        {
            File.Delete(userFile);

            Assert.That(() => app.SignOut(), Throws.Nothing);

            AuthenticatedUser second = ApiTestAuthentication.SignIn(app, "second-user", "second-token");
            var request = await app.SendAuthenticatedAsync(
                (authorization, _) => Task.FromResult(authorization),
                CancellationToken.None
            );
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
        await using var app = new BeutlApiApplication(
            httpClient,
            new ExtensionProvider(new Beutl.Configuration.ExtensionConfig()),
            new Beutl.Configuration.ViewConfig(),
            new Beutl.Configuration.UpdateConfig()
        );

        IExtensionRegistry registry = app.GetResource<IExtensionRegistry>();

        Assert.That(registry, Is.SameAs(app.GetResource<ExtensionProvider>()));
    }

    [Test]
    public async Task GetResource_ThrowsForATypeThatNothingImplements()
    {
        using var httpClient = new HttpClient();
        await using var app = new BeutlApiApplication(
            httpClient,
            new ExtensionProvider(new Beutl.Configuration.ExtensionConfig()),
            new Beutl.Configuration.ViewConfig(),
            new Beutl.Configuration.UpdateConfig()
        );

        Assert.That(() => app.GetResource<IUnimplementedResource>(), Throws.Exception);
    }

    [Test]
    public async Task DisposeAsync_DisposesEachResourceOnceAndGoesOnPastOneThatThrows()
    {
        using var httpClient = new HttpClient();
        var app = new BeutlApiApplication(
            httpClient,
            new ExtensionProvider(new Beutl.Configuration.ExtensionConfig()),
            new Beutl.Configuration.ViewConfig(),
            new Beutl.Configuration.UpdateConfig()
        );
        var synchronous = new SynchronousResource();
        var throwing = new ThrowingResource();
        var asynchronous = new ProbeResource();
        var both = new SynchronousAndAsynchronousResource();
        // The thrower goes in between, so that some come after it in whichever order they are disposed.
        RegisterResource(app, synchronous);
        RegisterResource(app, throwing);
        RegisterResource(app, asynchronous);
        RegisterResource(app, both);

        await app.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));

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
        var app = new BeutlApiApplication(
            httpClient,
            new ExtensionProvider(new Beutl.Configuration.ExtensionConfig()),
            new Beutl.Configuration.ViewConfig(),
            new Beutl.Configuration.UpdateConfig()
        );
        bool created = false;
        RegisterUnrequestedResource(app, () =>
        {
            created = true;
            return new SynchronousResource();
        });

        await app.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));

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
            BindingFlags.NonPublic | BindingFlags.Instance
        )!;
        var services = (Dictionary<Type, Lazy<object>>)field.GetValue(app)!;
        services.Add(typeof(T), new Lazy<object>(factory));
    }

    private static void RegisterResource<T>(BeutlApiApplication app, T resource)
        where T : class, IBeutlApiResource
    {
        FieldInfo field = typeof(BeutlApiApplication).GetField(
            "_services",
            BindingFlags.NonPublic | BindingFlags.Instance
        )!;
        var services = (Dictionary<Type, Lazy<object>>)field.GetValue(app)!;
        services.Add(typeof(T), new Lazy<object>(() => resource));
        _ = app.GetResource<T>();
    }

    private sealed class CapturingHandler : HttpMessageHandler
    {
        public Uri? LastRequestUri { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            LastRequestUri = request.RequestUri;
            return Task.FromResult(
                new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """
                        {"latestVersion":"2.0.0-preview.7","url":"https://example.test/release","downloadUrl":"https://downloads.example.test/assets/registered-build?token=opaque","sha256":"0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef","isLatest":false,"mustLatest":false}
                        """,
                        Encoding.UTF8,
                        "application/json"
                    ),
                }
            );
        }
    }

    private sealed class DisposalTrackingHandler : HttpMessageHandler
    {
        public bool IsDisposed { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        ) => throw new NotSupportedException();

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
        public TaskCompletionSource DisposeStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Disposed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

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

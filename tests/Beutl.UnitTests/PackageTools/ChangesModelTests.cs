using System.Net;
using System.Net.Http.Json;
using Beutl.Api;
using Beutl.Api.Clients;
using Beutl.Api.Services;
using Beutl.PackageTools.UI.Models;
using Beutl.UnitTests.TestInfrastructure;

namespace Beutl.UnitTests.PackageTools;

[TestFixture]
public sealed class ChangesModelTests
{
    [Test]
    public async Task Load_ClassifiesActionsAndDeduplicatesIdsWithinEachAction()
    {
        using var handler = new DelegateHttpHandler((request, _) => Task.FromResult(CreatePackageResponse(request)));
        using var httpClient = new HttpClient(handler);
        await using var app = new BeutlApiApplication(
            httpClient,
            new ExtensionProvider(new Beutl.Configuration.ExtensionConfig()),
            new Beutl.Configuration.ViewConfig(),
            new Beutl.Configuration.UpdateConfig()
        );
        var model = new ChangesModel();

        await model.Load(
            app,
            ["shared-package/1.0.0", "install-package/1.0.0", "install-package/2.0.0"],
            ["shared-package/3.0.0", "uninstall-package/1.0.0", "uninstall-package/2.0.0"],
            ["shared-package/2.0.0", "update-package/1.0.0", "update-package/2.0.0"],
            CancellationToken.None
        );

        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                model.InstallItems.Select(item => (item.Id, item.Version.ToString(), item.Action)),
                Is.EqualTo(
                    new[]
                    {
                        ("shared-package", "1.0.0", PackageChangeAction.Install),
                        ("install-package", "1.0.0", PackageChangeAction.Install),
                    }
                )
            );
            Assert.That(
                model.UpdateItems.Select(item => (item.Id, item.Version.ToString(), item.Action)),
                Is.EqualTo(
                    new[]
                    {
                        ("shared-package", "2.0.0", PackageChangeAction.Update),
                        ("update-package", "1.0.0", PackageChangeAction.Update),
                    }
                )
            );
            Assert.That(
                model.UninstallItems.Select(item => (item.Id, item.Version.ToString(), item.Action)),
                Is.EqualTo(
                    new[]
                    {
                        ("shared-package", "3.0.0", PackageChangeAction.Uninstall),
                        ("uninstall-package", "1.0.0", PackageChangeAction.Uninstall),
                    }
                )
            );
            Assert.That(
                model.InstallItems.Concat(model.UpdateItems).Concat(model.UninstallItems),
                Is.All.Matches<PackageChangeModel>(item => item is { IsRemote: true })
            );
        }
    }

    [Test]
    public async Task Load_CancellationAfterRequestPropagatesWithoutAddingAnItem()
    {
        var requestStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseResponse = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int requestCount = 0;
        using var handler = new DelegateHttpHandler(
            async (request, cancellationToken) =>
            {
                Interlocked.Increment(ref requestCount);
                requestStarted.TrySetResult();
                await releaseResponse.Task.WaitAsync(cancellationToken);
                return CreatePackageResponse(request);
            }
        );
        using var httpClient = new HttpClient(handler);
        await using var app = new BeutlApiApplication(
            httpClient,
            new ExtensionProvider(new Beutl.Configuration.ExtensionConfig()),
            new Beutl.Configuration.ViewConfig(),
            new Beutl.Configuration.UpdateConfig()
        );
        using var cancellation = new CancellationTokenSource();
        var model = new ChangesModel();

        Task load = model.Load(
            app,
            ["cancel-package/1.0.0"],
            ["not-reached-uninstall/1.0.0"],
            ["not-reached-update/1.0.0"],
            cancellation.Token
        );
        await requestStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        cancellation.Cancel();

        await Assert.CatchAsync<OperationCanceledException>(async () => await load.WaitAsync(TimeSpan.FromSeconds(5)));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(requestCount, Is.EqualTo(1));
            Assert.That(model.InstallItems, Is.Empty);
            Assert.That(model.UpdateItems, Is.Empty);
            Assert.That(model.UninstallItems, Is.Empty);
        }
    }

    [Test]
    public async Task Load_CancellationAfterFirstItemLeavesCollectionsEmpty()
    {
        var secondRequestStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseResponse = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int requestCount = 0;
        using var handler = new DelegateHttpHandler(
            async (request, cancellationToken) =>
            {
                int count = Interlocked.Increment(ref requestCount);
                if (count > 1)
                {
                    secondRequestStarted.TrySetResult();
                    await releaseResponse.Task.WaitAsync(cancellationToken);
                }

                return CreatePackageResponse(request);
            }
        );
        using var httpClient = new HttpClient(handler);
        await using var app = new BeutlApiApplication(
            httpClient,
            new ExtensionProvider(new Beutl.Configuration.ExtensionConfig()),
            new Beutl.Configuration.ViewConfig(),
            new Beutl.Configuration.UpdateConfig()
        );
        using var cancellation = new CancellationTokenSource();
        var model = new ChangesModel();

        Task load = model.Load(app, ["first-package/1.0.0", "second-package/1.0.0"], [], [], cancellation.Token);
        await secondRequestStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        cancellation.Cancel();

        await Assert.CatchAsync<OperationCanceledException>(async () => await load.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.That(model.InstallItems, Is.Empty, "partially parsed items must not be published");
    }

    [Test]
    public async Task Load_CancellationAfterParsingLeavesCollectionsEmpty()
    {
        var requestCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancellation = new CancellationTokenSource();
        using var handler = new DelegateHttpHandler(
            (request, cancellationToken) =>
            {
                HttpResponseMessage response = CreatePackageResponse(request);
                // Cancel while the response is being processed, before the publish loops run.
                cancellation.Cancel();
                requestCompleted.TrySetResult();
                return Task.FromResult(response);
            }
        );
        using var httpClient = new HttpClient(handler);
        await using var app = new BeutlApiApplication(
            httpClient,
            new ExtensionProvider(new Beutl.Configuration.ExtensionConfig()),
            new Beutl.Configuration.ViewConfig(),
            new Beutl.Configuration.UpdateConfig()
        );
        var model = new ChangesModel();

        Task load = model.Load(app, ["parsed-package/1.0.0"], [], [], cancellation.Token);
        await requestCompleted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await Assert.CatchAsync<OperationCanceledException>(async () => await load.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.That(model.InstallItems, Is.Empty, "items must not be published after cancellation");
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task OnlyManualArgumentsCanForceAnUnsupportedVersion(bool fromEditor)
    {
        using var directory = new TemporaryDirectory();
        var queue = new PackageChangesQueue(Path.Combine(directory.Path, "queue.json"));
        queue.InstallQueue(new("queued", new(2, 0, 0)));
        using var handler = new DelegateHttpHandler((request, _) => Task.FromResult(CreatePackageResponse(request)));
        using var http = new HttpClient(handler);
        await using var app = new BeutlApiApplication(
            http,
            new ExtensionProvider(new Beutl.Configuration.ExtensionConfig()),
            new Beutl.Configuration.ViewConfig(),
            new Beutl.Configuration.UpdateConfig()
        );
        var model = new ChangesModel();

        await model.Load(app, ["argument/2.0.0"], [], [], queue, fromEditor, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(model.InstallItems.Single(item => item.Id == "queued").AllowUnsupportedVersion, Is.False);
            Assert.That(
                model.InstallItems.Single(item => item.Id == "argument").AllowUnsupportedVersion,
                Is.EqualTo(!fromEditor)
            );
        });
    }

    private static HttpResponseMessage CreatePackageResponse(HttpRequestMessage request)
    {
        string name = request.RequestUri!.Segments[^1];
        var response = new PackageResponse
        {
            Id = $"id-{name}",
            Owner = new ProfileResponse
            {
                Id = "owner-id",
                Name = "owner",
                DisplayName = "Owner",
                Bio = null,
                IconId = null,
                IconUrl = null,
            },
            Name = name,
            DisplayName = $"Display {name}",
            Description = $"Description {name}",
            ShortDescription = $"Short description {name}",
            WebSite = "https://example.com",
            Tags = [],
            LogoId = null,
            LogoUrl = null,
            Screenshots = [],
            Currency = null,
            Price = null,
            Paid = false,
            Owned = false,
        };

        return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(response) };
    }
}

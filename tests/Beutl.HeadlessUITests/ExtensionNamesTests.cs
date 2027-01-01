using System.Net;
using System.Text;
using System.Text.Json;
using Beutl.Api;
using Beutl.Api.Clients;
using Beutl.Api.Services;
using Beutl.Configuration;
using Beutl.Services;
using NuGet.Packaging.Core;
using NuGet.Versioning;
using Refit;

namespace Beutl.HeadlessUITests;

// A project names the assembly of what it misses. The user reads the name of the extension.
[TestFixture]
public sealed class ExtensionNamesTests
{
    private string _id = null!;
    private Store _store = null!;
    private HttpClient _http = null!;
    private BeutlApiApplication _api = null!;

    [SetUp]
    public void SetUp()
    {
        // A name that the store gave once is remembered.
        _id = $"Sparkle.Extension.{Guid.NewGuid():N}";
        _store = new Store(_id);
        _http = new HttpClient(_store);
        _api = new BeutlApiApplication(_http, new ExtensionProvider(new ExtensionConfig()), new ViewConfig(), new UpdateConfig());
    }

    [TearDown]
    public async Task TearDown()
    {
        await _api.DisposeAsync();
        _http.Dispose();
    }

    [Test]
    public async Task Several_that_ask_for_one_extension_share_the_answer()
    {
        var answer = new TaskCompletionSource();
        _store.Answer = answer.Task;
        var names = new ExtensionNames(_api);
        using var closed = new CancellationTokenSource();
        Task<string?> first = names.AskStoreAsync(_id, closed.Token), second = names.AskStoreAsync(_id, CancellationToken.None);
        closed.Cancel();
        Assert.That(async () => await first, Throws.InstanceOf<OperationCanceledException>());
        Assert.That(names.FindAnswer(_id), Is.Null, "Not yet.");

        answer.SetResult();
        Assert.That(await second.WaitAsync(TestLimits.Hang), Is.EqualTo("Sparkle Titles"));
        Assert.That((_store.Requests, names.FindAnswer(_id)?.Name), Is.EqualTo((1, _id)));
    }

    [Test]
    public async Task The_store_is_asked_again_after_a_failure_but_not_for_what_it_does_not_have()
    {
        var names = new ExtensionNames(_api);
        string other = $"{_id}.Other";
        _store.Status = HttpStatusCode.NotFound;
        Assert.That(await names.AskStoreAsync(other, CancellationToken.None), Is.Null);
        Assert.That(await names.AskStoreAsync(other, CancellationToken.None), Is.Null);
        Assert.That(_store.Requests, Is.EqualTo(1));

        _store.Status = HttpStatusCode.ServiceUnavailable;
        Assert.That(async () => await names.AskStoreAsync(_id, CancellationToken.None), Throws.InstanceOf<ApiException>());
        _store.Status = HttpStatusCode.OK;
        Assert.That(await names.AskStoreAsync(_id, CancellationToken.None), Is.EqualTo("Sparkle Titles"));
    }

    [Test]
    public void An_installed_package_is_found_by_an_assembly_with_another_name()
    {
        var package = new PackageIdentity(_id, NuGetVersion.Parse("1.0.0"));
        var names = new ExtensionNames(_api);
        string folder = Helper.PackagePathResolver.GetInstallPath(package), assembly = $"SparkleCode{Guid.NewGuid():N}";
        Assert.That(names.FindInstalled(assembly), Is.Null);
        try
        {
            string lib = Directory.CreateDirectory(Path.Combine(folder, "lib", "net11.0")).FullName;
            File.WriteAllBytes(Path.Combine(folder, Helper.PackagePathResolver.GetPackageFileName(package)), []);
            File.WriteAllBytes(Path.Combine(lib, $"{assembly}.dll"), []);
            _api.GetResource<InstalledPackageRepository>().UpgradePackagesAndDeferNotifications(package)();

            Assert.That((names.FindInstalled(assembly), names.FindInstalled(_id)), Is.EqualTo((_id, _id)));
        }
        finally
        {
            _api.GetResource<InstalledPackageRepository>().RemovePackage(package);
            Directory.Delete(folder, recursive: true);
        }

        Assert.That(names.FindInstalled(assembly), Is.Null, "It was removed.");
    }

    private sealed class Store(string id) : HttpMessageHandler
    {
        public Task Answer { get; set; } = Task.CompletedTask;

        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;

        public int Requests { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            await Answer.WaitAsync(cancellationToken);
            var package = new PackageResponse
            {
                Id = "sparkle",
                Owner = new ProfileResponse { Id = "owner", Name = "owner", DisplayName = "Owner", Bio = null, IconId = null, IconUrl = null },
                Name = id,
                DisplayName = "Sparkle Titles",
                Description = "",
                ShortDescription = "",
                WebSite = "",
                Tags = [],
                LogoId = null,
                LogoUrl = null,
                Screenshots = [],
                Currency = null,
                Price = null,
                Paid = false,
                Owned = false,
            };
            string json = Status == HttpStatusCode.OK ? JsonSerializer.Serialize(package, new JsonSerializerOptions(JsonSerializerDefaults.Web)) : "{}";
            return new HttpResponseMessage(Status) { Content = new StringContent(json, Encoding.UTF8, "application/json"), RequestMessage = request };
        }
    }
}

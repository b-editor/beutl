using System.Web;
using Beutl.Api;
using Beutl.Api.Services;
using Beutl.Api.Services.SettingsSync;
using Beutl.Testing.Headless;
using Beutl.UnitTests.TestInfrastructure;

namespace Beutl.UnitTests.Api.SettingsSync;

// The app's source of the packages settings sync lists and suggests (#5195): the home's installedPackages.json and the
// account's library, through HTTP.
[TestFixture]
[NonParallelizable]
public sealed class SettingsSyncPackageSourceTests
{
    private static string InstalledPackagesFile => Path.Combine(Helper.AppRoot, "installedPackages.json");

    [SetUp]
    public void SetUp()
    {
        Assert.That(Helper.AppRoot, Is.EqualTo(BeutlHomeIsolation.CurrentHome));
        DeleteFiles();
    }

    [TearDown]
    public void TearDown() => DeleteFiles();

    [Test]
    public async Task The_library_is_read_page_by_page_until_a_short_page()
    {
        const int Total = ApiSettingsSyncPackageSource.PageSize + 5;
        var starts = new List<int>();
        using var http = new HttpClient(
            new DelegateHttpHandler(request =>
            {
                Assert.That(request.RequestUri!.AbsolutePath, Is.EqualTo("/api/v3/account/library"));
                var query = HttpUtility.ParseQueryString(request.RequestUri.Query);
                int start = int.Parse(query["start"]!);
                int count = int.Parse(query["count"]!);
                starts.Add(start);
                return HostedGitRepositoryServiceTests.Json(
                    Enumerable.Range(start, Math.Clamp(Total - start, 0, count)).Select(LibraryItem).ToArray()
                );
            })
        );
        await using BeutlApiApplication app = HostedGitRepositoryServiceTests.CreateApp(http);
        ApiTestAuthentication.SignIn(app, id: "user-1");
        var source = new ApiSettingsSyncPackageSource(app);

        IReadOnlyCollection<string> library = await source.GetLibraryAsync("user-1", CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(starts, Is.EqualTo(new[] { 0, ApiSettingsSyncPackageSource.PageSize }));
            Assert.That(library, Is.EquivalentTo(Enumerable.Range(0, Total).Select(index => $"Package.{index}")));
        });
    }

    [Test]
    public async Task A_library_that_ends_on_a_full_page_ends_with_an_empty_one()
    {
        int requests = 0;
        using var http = new HttpClient(
            new DelegateHttpHandler(request =>
            {
                int start = int.Parse(HttpUtility.ParseQueryString(request.RequestUri!.Query)["start"]!);
                requests++;
                return HostedGitRepositoryServiceTests.Json(
                    start == 0
                        ? Enumerable.Range(0, ApiSettingsSyncPackageSource.PageSize).Select(LibraryItem).ToArray()
                        : []
                );
            })
        );
        await using BeutlApiApplication app = HostedGitRepositoryServiceTests.CreateApp(http);
        ApiTestAuthentication.SignIn(app, id: "user-1");

        IReadOnlyCollection<string> library = await new ApiSettingsSyncPackageSource(app).GetLibraryAsync(
            "user-1",
            CancellationToken.None
        );

        Assert.Multiple(() =>
        {
            Assert.That(library, Has.Count.EqualTo(ApiSettingsSyncPackageSource.PageSize));
            Assert.That(requests, Is.EqualTo(2));
        });
    }

    // The library is the signed-in account's, so it is not asked for as another one.
    [Test]
    public async Task The_library_of_an_account_that_is_not_signed_in_is_not_asked_for()
    {
        int requests = 0;
        using var http = new HttpClient(
            new DelegateHttpHandler(_ =>
            {
                requests++;
                return HostedGitRepositoryServiceTests.Json(Array.Empty<object>());
            })
        );
        await using BeutlApiApplication app = HostedGitRepositoryServiceTests.CreateApp(http);
        var source = new ApiSettingsSyncPackageSource(app);

        SettingsSyncException? signedOut = await Assert.ThrowsAsync<SettingsSyncException>(() =>
            source.GetLibraryAsync("user-1", CancellationToken.None)
        );
        ApiTestAuthentication.SignIn(app, id: "user-2");
        SettingsSyncException? another = await Assert.ThrowsAsync<SettingsSyncException>(() =>
            source.GetLibraryAsync("user-1", CancellationToken.None)
        );

        Assert.Multiple(() =>
        {
            Assert.That(signedOut!.Kind, Is.EqualTo(SettingsSyncErrorKind.SignedOut));
            Assert.That(another!.Kind, Is.EqualTo(SettingsSyncErrorKind.SignedOut));
            Assert.That(requests, Is.Zero);
        });
    }

    // Another Beutl on the home, or the package tool, changes the file after this process read it.
    [Test]
    public async Task The_installed_packages_are_the_ones_the_file_records_now()
    {
        File.WriteAllText(InstalledPackagesFile, """[ { "Name": "Sync.One", "Version": "1.0.0" } ]""");
        using var http = new HttpClient(new DelegateHttpHandler(_ => HostedGitRepositoryServiceTests.Json(new { })));
        await using BeutlApiApplication app = HostedGitRepositoryServiceTests.CreateApp(http);
        var source = new ApiSettingsSyncPackageSource(app);
        Assert.That(
            source.GetInstalled(),
            Is.EqualTo(new[] { new SettingsSyncEnvironmentPackage("Sync.One", "1.0.0") })
        );

        // Two versions of one package count once, as the newest.
        File.WriteAllText(
            InstalledPackagesFile,
            """
            [
              { "Name": "Sync.One", "Version": "1.0.0" },
              { "Name": "sync.one", "Version": "1.10.0" },
              { "Name": "Sync.Two", "Version": "2.0" }
            ]
            """
        );

        Assert.That(
            source.GetInstalled(),
            Is.EquivalentTo(
                new[]
                {
                    new SettingsSyncEnvironmentPackage("sync.one", "1.10.0"),
                    new SettingsSyncEnvironmentPackage("Sync.Two", "2.0.0"),
                }
            )
        );
    }

    [Test]
    public async Task A_file_that_cannot_be_read_in_full_leaves_the_installed_packages_unknown()
    {
        File.WriteAllText(InstalledPackagesFile, """[ { "Name": "Sync.One", "Version": "1.0.0" } ]""");
        using var http = new HttpClient(new DelegateHttpHandler(_ => HostedGitRepositoryServiceTests.Json(new { })));
        await using BeutlApiApplication app = HostedGitRepositoryServiceTests.CreateApp(http);
        var source = new ApiSettingsSyncPackageSource(app);
        Assert.That(source.GetInstalled(), Is.Not.Null);

        File.WriteAllText(InstalledPackagesFile, """[ { "Name": "Sync.One", "Version": "not-a-version" } ]""");

        Assert.That(source.GetInstalled(), Is.Null);
    }

    private static void DeleteFiles()
    {
        File.Delete(InstalledPackagesFile);
        File.Delete(InstalledPackagesFile + ".bak");
    }

    // An entry of the library as the server answers it.
    private static object LibraryItem(int index) =>
        new
        {
            package = new
            {
                id = $"id-{index}",
                owner = new
                {
                    id = "owner",
                    name = "owner",
                    displayName = "Owner",
                    bio = (string?)null,
                    iconId = (string?)null,
                    iconUrl = (string?)null,
                },
                name = $"Package.{index}",
                displayName = $"Package {index}",
                shortDescription = "",
                tags = Array.Empty<string>(),
                logoId = (string?)null,
                logoUrl = (string?)null,
                currency = (string?)null,
                price = (int?)null,
                paid = false,
                owned = true,
            },
            latestRelease = (object?)null,
        };
}

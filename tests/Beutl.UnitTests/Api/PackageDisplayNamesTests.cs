using System.Net;
using System.Text;
using System.Text.Json;
using Beutl.Api;
using Beutl.Api.Clients;
using Beutl.Api.Objects;
using Beutl.Api.Services;
using Beutl.UnitTests.TestInfrastructure;

namespace Beutl.UnitTests.Api;

// The names live in a file so that a start without the store still knows them. A second instance over
// the same file stands for the next start.
[TestFixture]
public class PackageDisplayNamesTests
{
    private readonly List<string> _paths = [];
    private string _file = null!;
    private string _installed = null!;

    [SetUp]
    public void SetUp()
    {
        _file = Path.Combine(Path.GetTempPath(), $"beutl-package-names-{Guid.NewGuid():N}.json");
        _paths.Add(_file);

        // Only a package with data installed is saved; this one has templates.
        _installed = $"Beutl.Package.NamesTest.{Guid.NewGuid():N}";
        string directory = Path.Combine(BeutlEnvironment.GetTemplatesDirectoryPath(), _installed);
        Directory.CreateDirectory(directory);
        _paths.Add(directory);
    }

    [TearDown]
    public void TearDown()
    {
        foreach (string path in _paths)
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
            else
                File.Delete(path);
        }

        _paths.Clear();
    }

    [Test]
    public void A_name_is_still_known_at_the_next_start()
    {
        new PackageDisplayNames(_file).Remember(_installed, "  Neon Titles ");

        var next = new PackageDisplayNames(_file);

        Assert.Multiple(() =>
        {
            Assert.That(next.Find(_installed), Is.EqualTo("Neon Titles"));
            Assert.That(next.Find(_installed.ToUpperInvariant()), Is.EqualTo("Neon Titles"));
        });
    }

    [Test]
    public void A_package_without_installed_data_is_known_for_the_session_only()
    {
        string listed = $"Beutl.Package.NamesTest.{Guid.NewGuid():N}";
        var names = new PackageDisplayNames(_file);
        int changes = 0;
        names.Changed += () => changes++;

        names.Remember(listed, "Only Listed");

        Assert.Multiple(() =>
        {
            // Installing it later in the session finds the name without asking the store again.
            Assert.That(names.Find(listed), Is.EqualTo("Only Listed"));
            Assert.That(new PackageDisplayNames(_file).Find(listed), Is.Null);
            Assert.That(File.Exists(_file), Is.False);
            Assert.That(changes, Is.Zero);
        });
    }

    [Test]
    public void Changed_is_raised_when_the_name_of_an_installed_package_changes()
    {
        var names = new PackageDisplayNames(_file);
        int changes = 0;
        names.Changed += () => changes++;

        names.Remember(_installed, "Neon Titles");
        Assert.That(changes, Is.EqualTo(1));

        // The update check asks about every package at every start; the same answer is no news.
        names.Remember(_installed, "Neon Titles");
        Assert.That(changes, Is.EqualTo(1));

        names.Remember(_installed, "Zebra Titles");
        Assert.Multiple(() =>
        {
            Assert.That(changes, Is.EqualTo(2));
            Assert.That(new PackageDisplayNames(_file).Find(_installed), Is.EqualTo("Zebra Titles"));
        });
    }

    // A second Beutl learns of a rename first and saves it. This one still shows the old name until the
    // store answers it too, and has to be told then, although the file already holds the new name.
    [Test]
    public void Changed_is_raised_when_another_process_saved_the_new_name_first()
    {
        var names = new PackageDisplayNames(_file);
        names.Remember(_installed, "Neon Titles");
        int changes = 0;
        names.Changed += () => changes++;

        new PackageDisplayNames(_file).Remember(_installed, "Zebra Titles");
        Assert.That(names.Find(_installed), Is.EqualTo("Neon Titles"));
        names.Remember(_installed, "Zebra Titles");

        Assert.Multiple(() =>
        {
            Assert.That(changes, Is.EqualTo(1));
            Assert.That(names.Find(_installed), Is.EqualTo("Zebra Titles"));
        });
    }

    [Test]
    public void A_name_the_store_no_longer_has_is_forgotten()
    {
        var names = new PackageDisplayNames(_file);
        names.Remember(_installed, "Neon Titles");

        names.Remember(_installed, " ");

        Assert.Multiple(() =>
        {
            Assert.That(names.Find(_installed), Is.Null);
            Assert.That(new PackageDisplayNames(_file).Find(_installed), Is.Null);
        });
    }

    [Test]
    public void A_name_saved_by_another_process_is_kept()
    {
        string other = $"Beutl.Package.NamesTest.{Guid.NewGuid():N}";
        string directory = Path.Combine(BeutlEnvironment.GetMaterialsDirectoryPath(), other);
        Directory.CreateDirectory(directory);
        _paths.Add(directory);
        var names = new PackageDisplayNames(_file);
        Assert.That(names.Find(_installed), Is.Null);

        new PackageDisplayNames(_file).Remember(other, "Sound Pack");
        names.Remember(_installed, "Neon Titles");

        var next = new PackageDisplayNames(_file);
        Assert.Multiple(() =>
        {
            Assert.That(next.Find(other), Is.EqualTo("Sound Pack"));
            Assert.That(next.Find(_installed), Is.EqualTo("Neon Titles"));
        });
    }

    [Test]
    public void An_unreadable_file_costs_only_the_saved_names()
    {
        File.WriteAllText(_file, "{ not json");
        var names = new PackageDisplayNames(_file);

        Assert.That(names.Find(_installed), Is.Null);

        names.Remember(_installed, "Neon Titles");
        Assert.That(new PackageDisplayNames(_file).Find(_installed), Is.EqualTo("Neon Titles"));
    }

    // The way a name arrives in the app: in the store's answer about a package, which the update check asks
    // for at every start, and again when a package is refreshed.
    [Test]
    public async Task The_stores_answer_about_a_package_is_remembered()
    {
        string displayName = "Neon Titles";
        using var handler = new StoreHandler(() => new PackageResponse
        {
            Id = "package-id",
            Owner = ApiTestAuthentication.CreateProfileResponse(),
            Name = _installed,
            DisplayName = displayName,
            Description = "",
            ShortDescription = "",
            WebSite = "",
            Tags = [PackageKinds.TemplateTag],
            LogoId = null,
            LogoUrl = null,
            Screenshots = [],
            Currency = null,
            Price = null,
            Paid = false,
            Owned = false,
        });
        using var httpClient = new HttpClient(handler);
        await using var app = new BeutlApiApplication(httpClient, new ExtensionProvider(new Beutl.Configuration.ExtensionConfig()), new Beutl.Configuration.ViewConfig(), new Beutl.Configuration.UpdateConfig());
        Assert.That(PackageDisplayNames.Default.Find(_installed), Is.Null);

        Package package = await new DiscoverService(app).GetPackage(_installed, CancellationToken.None);
        Assert.That(PackageDisplayNames.Default.Find(_installed), Is.EqualTo("Neon Titles"));

        displayName = "Zebra Titles";
        await package.RefreshAsync(CancellationToken.None);
        Assert.That(PackageDisplayNames.Default.Find(_installed), Is.EqualTo("Zebra Titles"));
    }

    private sealed class StoreHandler(Func<PackageResponse> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(answer()), Encoding.UTF8, "application/json"),
            });
        }
    }
}

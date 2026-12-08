using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.AgentHost;
using Beutl.Api;
using Beutl.Api.Clients;
using Beutl.Api.Objects;
using Beutl.Api.Services;
using Beutl.Services;
using Beutl.Testing.Headless;
using FluentAvalonia.UI.Controls;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using static Beutl.HeadlessUITests.AgentHostTestHelpers;

namespace Beutl.HeadlessUITests;

// An agent publishes the extension it packed with publish_extension, and Beutl sends it only once the user approves
// it (b-editor/beutl#5388).
[TestFixture, NonParallelizable]
public sealed class AgentHostExtensionPublishTests
{
    private const string PackageId = "Agent.Publish.Probe";
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(10);
    private string _directory = null!;

    [SetUp]
    public void SetUp() => _directory = CreateDirectory("beutl-mcp-publish-");

    [TearDown]
    public void TearDown()
    {
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [AvaloniaTest]
    [TestCase(true)]
    [TestCase(false)]
    public async Task The_user_approves_what_is_sent(bool approve)
    {
        await TestReset.ResetShellAsync();
        string path = WritePackage("1.2.0");
        byte[] packed = await File.ReadAllBytesAsync(path);
        var store = new PublishStore { Projects = { PackageId } };
        var window = new Window { Width = 720, Height = 560, RequestedThemeVariant = ThemeVariant.Dark };
        window.Show();
        await using BeutlApiApplication app = CreateApplication(store, window, out EditorService editor);
        await using var host = CreateHost(editor, _directory, "extension-publish-token");
        await host.StartAsync();
        await using McpClient client = await ConnectAsync(host);
        try
        {
            Task<CallToolResult> call = client.CallToolAsync("publish_extension",
                new Dictionary<string, object?> { ["path"] = path }).AsTask();
            FAContentDialog dialog = await FindDialogAsync(window);
            // The file changes after the question; the release the user sees is the one sent.
            await File.WriteAllBytesAsync(path, CreatePackage("9.9.9"));
            string shown = string.Join("\n", dialog.GetVisualDescendants().OfType<TextBlock>().Select(text => text.Text));
            if (HeadlessCapture.IsRequested)
            {
                // After the dialog's opening animation.
                await Task.Delay(550);
                HeadlessTestHelpers.Render(4);
                HeadlessCapture.SaveIfRequested(window, nameof(AgentHostExtensionPublishTests), "publish-dialog");
            }

            Assert.That(store.Puts, Is.Zero, "Nothing is sent before the user answers.");
            Click(dialog, approve ? "PrimaryButton" : "CloseButton");
            CallToolResult result = await call.WaitAsync(s_timeout);

            Assert.Multiple(() =>
            {
                Assert.That(shown, Does.Contain(PackageId).And.Contain("1.2.0").And.Contain("Probe effects")
                    .And.Contain("First release.").And.Contain("test-user"));
                if (approve)
                {
                    JsonObject published = Success(result);
                    Assert.That(published["status"]!.GetValue<string>(), Is.EqualTo("published"));
                    Assert.That(published["version"]!.GetValue<string>(), Is.EqualTo("1.2.0"));
                    Assert.That(published["dashboardUrl"]!.GetValue<string>(), Does.EndWith($"/dashboard/developer/projects/{PackageId}"));
                    Assert.That(store.Published, Is.EqualTo(packed));
                    Assert.That(store.ContentType, Is.EqualTo("application/octet-stream"));
                }
                else
                {
                    AssertError(result, "publish_declined");
                    Assert.That(store.Puts, Is.Zero);
                }
            });
        }
        finally
        {
            foreach (FAContentDialog dialog in window.GetVisualDescendants().OfType<FAContentDialog>().ToArray())
                dialog.Hide();
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    [TestCase("unknown", "extension_not_in_store")]
    [TestCase("other-owner", "extension_not_owned")]
    [TestCase("version", "version_exists")]
    [TestCase("signed-out", "sign_in_required")]
    [TestCase("expired", "sign_in_required")]
    [TestCase("corrupt", "invalid_package")]
    [TestCase("two-manifests", "invalid_package")]
    [TestCase("relative", null)]
    public async Task What_the_store_would_refuse_is_refused_before_asking(string problem, string? code)
    {
        await TestReset.ResetShellAsync();
        var store = new PublishStore
        {
            Owner = problem == "other-owner" ? "someone-else" : "test-user",
        };
        if (problem != "unknown") store.Projects.Add(PackageId);
        if (problem == "version") store.Releases.Add($"{PackageId}/1.2.0");
        string path = problem switch
        {
            "corrupt" => WriteFile("broken.nupkg", Encoding.UTF8.GetBytes("not a zip")),
            // The Store would read neither, so Beutl must not show one of them.
            "two-manifests" => WriteFile("two.nupkg", CreatePackage("1.2.0", secondManifest: "Other.Package")),
            "relative" => "bin/Release/probe.nupkg",
            _ => WritePackage("1.2.0"),
        };
        var window = new Window { Width = 720, Height = 560 };
        window.Show();
        await using BeutlApiApplication app = CreateApplication(store, window, out EditorService editor);
        if (problem == "signed-out") AiTestSupport.SetAuthenticatedUser(app, null);
        // The Store refuses the refresh token, which ends the sign-in.
        if (problem == "expired") SignInExpired(app);
        var tools = new AgentHostExtensionTools(editor, TestShell.Project);
        try
        {
            var result = await tools.PublishExtension(path).WaitAsync(s_timeout);

            Assert.Multiple(() =>
            {
                if (code is null) Assert.That(result.Error?.Target, Is.EqualTo("path"));
                else Assert.That(result.Error?.Code, Is.EqualTo(code), result.Error?.Message);
                if (problem == "unknown") Assert.That(result.Error?.Hint, Does.Contain("/dashboard/developer/new/project"));
                Assert.That(window.GetVisualDescendants().OfType<FAContentDialog>(), Is.Empty, "The user is not asked.");
                Assert.That(store.Puts, Is.Zero);
            });
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    // Another window signs in as someone else while the user is asked: nothing goes under the account they did not see.
    [AvaloniaTest]
    public async Task A_release_approved_for_one_account_is_not_sent_as_another()
    {
        await TestReset.ResetShellAsync();
        var store = new PublishStore { Projects = { PackageId } };
        var window = new Window { Width = 720, Height = 560 };
        window.Show();
        await using BeutlApiApplication app = CreateApplication(store, window, out EditorService editor);
        var tools = new AgentHostExtensionTools(editor, TestShell.Project);
        try
        {
            var call = tools.PublishExtension(WritePackage("1.2.0"));
            FAContentDialog dialog = await FindDialogAsync(window);
            AiTestSupport.SetAuthenticatedUser(app, "someone-else");
            Click(dialog, "PrimaryButton");
            var result = await call.WaitAsync(s_timeout);

            Assert.Multiple(() =>
            {
                Assert.That(result.Error?.Code, Is.EqualTo("account_changed"));
                Assert.That(store.Puts, Is.Zero);
            });
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    [TestCase(HttpStatusCode.Conflict, "releaseVersionAlreadyExists", "version_exists")]
    [TestCase(HttpStatusCode.RequestEntityTooLarge, "storageQuotaExceeded", "storage_quota_exceeded")]
    [TestCase(HttpStatusCode.BadRequest, "invalidPackageFile", "invalid_package")]
    [TestCase(HttpStatusCode.InternalServerError, "unknown", "publish_failed")]
    public async Task A_release_the_store_refuses_after_approval_is_reported(HttpStatusCode status, string error, string code)
    {
        await TestReset.ResetShellAsync();
        var store = new PublishStore { Projects = { PackageId }, PutError = (status, error) };
        var window = new Window { Width = 720, Height = 560 };
        window.Show();
        await using BeutlApiApplication app = CreateApplication(store, window, out EditorService editor);
        var tools = new AgentHostExtensionTools(editor, TestShell.Project);
        try
        {
            var call = tools.PublishExtension(WritePackage("1.2.0"));
            Click(await FindDialogAsync(window), "PrimaryButton");
            var result = await call.WaitAsync(s_timeout);

            Assert.Multiple(() =>
            {
                Assert.That(result.Error?.Code, Is.EqualTo(code));
                Assert.That(store.Puts, Is.EqualTo(1));
                Assert.That(window.GetVisualDescendants().OfType<FAContentDialog>(), Is.Empty);
            });
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    private static BeutlApiApplication CreateApplication(PublishStore store, Window window, out EditorService editor)
    {
        var provider = new ExtensionProvider(TestShell.Configuration.ExtensionConfig);
        var app = new BeutlApiApplication(new HttpClient(store, disposeHandler: false), provider,
            TestShell.Configuration.ViewConfig, TestShell.Configuration.UpdateConfig, () => new HttpClient(store, disposeHandler: false));
        AiTestSupport.SetAuthenticatedUser(app);
        editor = new EditorService(provider, TestShell.MainViewModel.AppServices) { ApiApplication = app, Window = window };
        return app;
    }

    // Signs in a user whose token has expired, so that the next request refreshes it first.
    private static void SignInExpired(BeutlApiApplication app)
    {
        var profile = new Profile(new ProfileResponse
        {
            Id = "test-user",
            Name = "test-user",
            DisplayName = "test-user",
            Bio = null,
            IconId = null,
            IconUrl = null,
        }, app);
        var user = new AuthenticatedUser(profile, new AuthResponse
        {
            Token = "token-test-user",
            RefreshToken = "refresh-test-user",
            Expiration = DateTime.UtcNow.AddHours(-1),
        }, app, DateTime.UtcNow);
        var state = (global::Reactive.Bindings.ReactivePropertySlim<AuthenticatedUser?>)typeof(BeutlApiApplication)
            .GetField("_authenticatedUser", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .GetValue(app)!;
        state.Value = user;
    }

    private static async Task<FAContentDialog> FindDialogAsync(Window window)
    {
        FAContentDialog? dialog = null;
        await HeadlessTestHelpers.WaitUntilAsync(() =>
        {
            HeadlessTestHelpers.Render();
            dialog = window.GetVisualDescendants().OfType<FAContentDialog>().FirstOrDefault();
            return dialog?.GetVisualDescendants().OfType<Button>().Any(button => button.Name == "PrimaryButton") == true;
        }, s_timeout, "The user is not asked.");
        HeadlessTestHelpers.Render(4);
        return dialog!;
    }

    private static void Click(FAContentDialog dialog, string name)
        => HeadlessTestHelpers.Click(dialog.GetVisualDescendants().OfType<Button>().Single(button => button.Name == name),
            move: true, ticks: 5);

    private string WritePackage(string version) => WriteFile($"{PackageId}.{version}.nupkg", CreatePackage(version));

    private string WriteFile(string name, byte[] bytes)
    {
        string path = Path.Combine(_directory, name);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    // A package as `dotnet pack` makes it from a project on Beutl.Extensibility.Sdk, with another manifest when asked.
    private static byte[] CreatePackage(string version, string? secondManifest = null)
    {
        using var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            if (secondManifest is not null)
            {
                using var other = new StreamWriter(archive.CreateEntry($"{secondManifest}.NUSPEC").Open(), new UTF8Encoding(false));
                other.Write($"""<package><metadata><id>{secondManifest}</id><version>{version}</version></metadata></package>""");
            }

            using var writer = new StreamWriter(archive.CreateEntry($"{PackageId}.nuspec").Open(), new UTF8Encoding(false));
            writer.Write($"""
                <?xml version="1.0" encoding="utf-8"?>
                <package xmlns="http://schemas.microsoft.com/packaging/2013/05/nuspec.xsd">
                  <metadata>
                    <id>{PackageId}</id>
                    <version>{version}</version>
                    <title>Probe effects</title>
                    <authors>tester</authors>
                    <description>Effects an agent made.</description>
                    <releaseNotes>First release.</releaseNotes>
                    <tags>beutl-extension</tags>
                    <dependencies><group targetFramework="net11.0"><dependency id="Beutl.Extensibility" version="1.0.0" /></group></dependencies>
                  </metadata>
                </package>
                """);
        }
        return stream.ToArray();
    }

    private sealed class PublishStore : HttpMessageHandler
    {
        public HashSet<string> Projects { get; } = [];

        public HashSet<string> Releases { get; } = [];

        public string Owner { get; init; } = "test-user";

        public (HttpStatusCode Status, string Code)? PutError { get; init; }

        public int Puts { get; private set; }

        public byte[]? Published { get; private set; }

        public string? ContentType { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            // Refit reads the request of a failed response when it makes its exception.
            HttpResponseMessage response = await RespondAsync(request, cancellationToken);
            response.RequestMessage = request;
            return response;
        }

        private async Task<HttpResponseMessage> RespondAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string[] path = request.RequestUri!.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries)
                .Select(Uri.UnescapeDataString).ToArray();
            if (request.Method == HttpMethod.Put && path is ["api", "v3", "packages"])
            {
                Puts++;
                Published = await request.Content!.ReadAsByteArrayAsync(cancellationToken);
                ContentType = request.Content.Headers.ContentType?.MediaType;
                return PutError is { } error ? Error(error.Status, error.Code) : new HttpResponseMessage(HttpStatusCode.Created);
            }

            if (request.Method == HttpMethod.Post && path is ["api", "v1", "account", "refresh"])
                return Error(HttpStatusCode.BadRequest, "invalidRefreshToken");

            if (request.Method == HttpMethod.Get && path is ["api", "v3", "packages", var name])
            {
                return Projects.Contains(name)
                    ? new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(Project(name)) }
                    : Error(HttpStatusCode.NotFound, "packageNotFound");
            }

            if (request.Method == HttpMethod.Get && path is ["api", "v3", "packages", var package, "releases", var version])
            {
                return Releases.Contains($"{package}/{version}")
                    ? new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(Release(version)) }
                    : Error(HttpStatusCode.NotFound, "releaseNotFound");
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        private PackageResponse Project(string name) => new()
        {
            Id = "project-id",
            Owner = new ProfileResponse
            {
                Id = Owner,
                Name = Owner,
                DisplayName = Owner,
                Bio = null,
                IconId = null,
                IconUrl = null,
            },
            Name = name,
            DisplayName = "Probe effects",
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
            Owned = true,
        };

        private static ReleaseResponse Release(string version) => new()
        {
            Id = "release-id",
            Version = version,
            Title = "",
            Description = "",
            TargetVersion = null,
            FileId = null,
            FileUrl = null,
        };

        private static HttpResponseMessage Error(HttpStatusCode status, string code) => new(status)
        {
            Content = JsonContent.Create(new JsonObject
            {
                ["error_code"] = code,
                ["message"] = code,
                ["documentation_url"] = null,
            }),
        };
    }
}

using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Styling;
using Beutl.AgentHost;
using Beutl.Api;
using Beutl.Api.Clients;
using Beutl.Api.Objects;
using Beutl.Language;
using Beutl.Services;
using Beutl.Testing.Headless;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using static Beutl.HeadlessUITests.AgentHostTestHelpers;

namespace Beutl.HeadlessUITests;

// An agent publishes the extension it packed with publish_extension, and Beutl sends it with the signed-in session
// without asking the user. A missing project is created first, hidden (b-editor/beutl#5388, b-editor/beutl#5496).
[TestFixture, NonParallelizable]
public sealed class AgentHostExtensionPublishTests
{
    private const string PackageId = "Agent.Publish.Probe";
    private const string Upload = "PUT /api/v3/packages";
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
        catch (IOException) { }
    }

    [AvaloniaTest]
    public async Task A_release_is_published_without_asking()
    {
        await TestReset.ResetShellAsync();
        string path = WritePackage("1.2.0");
        byte[] packed = await File.ReadAllBytesAsync(path);
        var store = new FakeDeveloperStore
        {
            // The file changes once the Store was asked about the project: the release that was checked is the one sent.
            ProjectRead = () => File.WriteAllBytes(path, CreatePackage("9.9.9")),
        };
        store.Add(PackageId, project => project.Published = true);
        var window = new Window { Width = 720, Height = 560 };
        window.Show();
        await using BeutlApiApplication app = store.CreateApplication(window, out EditorService editor);
        await using var host = CreateHost(editor, _directory, "extension-publish-token");
        await host.StartAsync();
        await using McpClient client = await ConnectAsync(host);
        try
        {
            // Nothing in the window is answered: the call finishes on its own.
            CallToolResult result = await client
                .CallToolAsync("publish_extension", new Dictionary<string, object?> { ["path"] = path })
                .AsTask()
                .WaitAsync(s_timeout);

            JsonObject published = Success(result);
            Assert.Multiple(() =>
            {
                Assert.That(published["status"]!.GetValue<string>(), Is.EqualTo("published"));
                Assert.That(published["version"]!.GetValue<string>(), Is.EqualTo("1.2.0"));
                Assert.That(
                    published["dashboardUrl"]!.GetValue<string>(),
                    Does.EndWith($"/dashboard/developer/projects/{PackageId}")
                );
                // The user's own project gets the release and nothing else.
                Assert.That(published["projectCreated"]!.GetValue<bool>(), Is.False);
                Assert.That(published["listed"]!.GetValue<bool>(), Is.True);
                Assert.That(
                    published["project"]!["releases"]!
                        .AsArray()
                        .Select(release => release!["version"]!.GetValue<string>()),
                    Is.EqualTo(new[] { "1.2.0" })
                );
                Assert.That(store.Changes.Select(change => change.ToString()), Is.EqualTo(new[] { Upload }));
                Assert.That(store.Changes[0].Body, Is.EqualTo(packed));
                Assert.That(store.Changes[0].ContentType, Is.EqualTo("application/octet-stream"));
            });
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public async Task A_missing_project_is_created_hidden_before_the_release()
    {
        await TestReset.ResetShellAsync();
        var store = new FakeDeveloperStore();
        using var notifications = new NotificationCapture(TestShell.Notifications);
        await using BeutlApiApplication app = store.CreateApplication(null, out EditorService editor);
        var tools = new AgentHostExtensionTools(editor, TestShell.Project);

        var result = await tools.PublishExtension(WritePackage("1.2.0")).WaitAsync(s_timeout);

        Assert.Multiple(() =>
        {
            Assert.That(result.Error, Is.Null, result.Error?.Message);
            Assert.That(
                store.Changes.Select(change => change.ToString()),
                Is.EqualTo(new[] { "POST /api/v3/developer/packages", Upload })
            );
            Assert.That(
                store.Changes[0].Json.ToJsonString(),
                Is.EqualTo($$"""{"name":"{{PackageId}}","audience":"USER"}""")
            );

            AgentHostExtensionTools.PublishResponse published = result.Value!;
            Assert.That(published.ProjectCreated, Is.True);
            // Neither the project nor its listing is public yet.
            Assert.That(published.Listed, Is.False);
            Assert.That(published.Project.Public, Is.False);
            Assert.That(published.Project.Kind, Is.EqualTo("store"));
            Assert.That(
                published.Project.Missing,
                Is.EqualTo(new[] { "displayName", "shortDescription", "description", "icon", "screenshots" })
            );
            Assert.That(published.Project.Releases.Single().Version, Is.EqualTo("1.2.0"));

            Notification notice = notifications.Single();
            Assert.That(notice.Title, Is.EqualTo(ExtensionsStrings.Publish_Title));
            Assert.That(
                notice.Message,
                Is.EqualTo(
                    string.Join(
                        Environment.NewLine,
                        string.Format(ExtensionsStrings.StoreProject_Created, PackageId),
                        string.Format(ExtensionsStrings.Publish_Published, PackageId, "1.2.0")
                    )
                )
            );
        });
    }

    // For design review: the notifications an agent's Store changes show, drawn as the editor draws them. Run it alone
    // with BEUTL_HEADLESS_CAPTURE_DIR set.
    [AvaloniaTest, Explicit]
    [TestCase("en-US")]
    [TestCase("ja-JP")]
    public async Task Capture_store_notifications(string culture)
    {
        CultureInfo previous = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(culture);
        try
        {
            await CaptureStoreNotificationsAsync($"store-notifications-{culture}");
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
        }
    }

    private async Task CaptureStoreNotificationsAsync(string name)
    {
        await TestReset.ResetShellAsync();
        var store = new FakeDeveloperStore();
        using var notifications = new NotificationCapture(TestShell.Notifications);
        await using BeutlApiApplication app = store.CreateApplication(null, out EditorService editor);
        var extensions = new AgentHostExtensionTools(editor, TestShell.Project);
        var projects = new AgentHostStoreTools(editor);
        Assert.That((await extensions.PublishExtension(WritePackage("1.2.0")).WaitAsync(s_timeout)).Error, Is.Null);
        Assert.That(
            (
                await projects
                    .UpdateStoreProject(PackageId, displayName: "Probe effects", @public: true)
                    .WaitAsync(s_timeout)
            ).Error,
            Is.Null
        );

        var handler = new NotificationServiceHandler();
        var panel = new StackPanel { Spacing = 8, Margin = new Thickness(16) };
        foreach (Notification notice in notifications.All)
            panel.Children.Add(handler.BuildInfoBar(notice, new TaskCompletionSource(), () => { }));
        var window = new Window
        {
            Width = 382,
            SizeToContent = SizeToContent.Height,
            RequestedThemeVariant = ThemeVariant.Dark,
            Content = panel,
        };
        window.Show();
        try
        {
            HeadlessTestHelpers.Render(4);
            HeadlessCapture.SaveIfRequested(window, nameof(AgentHostExtensionPublishTests), name);
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    [TestCase("other-owner", "extension_not_owned")]
    [TestCase("version", "version_exists")]
    [TestCase("taken", "package_id_unavailable")]
    [TestCase("invalid-id", "invalid_package_id")]
    [TestCase("signed-out", "sign_in_required")]
    [TestCase("expired", "sign_in_required")]
    [TestCase("corrupt", "invalid_package")]
    [TestCase("two-manifests", "invalid_package")]
    [TestCase("relative", null)]
    public async Task What_the_store_would_refuse_is_refused_before_sending(string problem, string? code)
    {
        await TestReset.ResetShellAsync();
        var store = new FakeDeveloperStore
        {
            // The Store's own rule refuses the ID, which this package does not break.
            Intercept =
                problem == "invalid-id"
                    ? request =>
                        request.Method == HttpMethod.Post && request.Path == "/api/v3/developer/packages"
                            ? FakeDeveloperStore.Error(HttpStatusCode.BadRequest, "invalidPackageName")
                            : null
                    : null,
        };
        if (problem == "taken")
            store.Reserved.Add(PackageId);
        else if (problem is not "invalid-id")
            store.Add(PackageId, project =>
            {
                if (problem == "other-owner")
                    project.Owner = "someone-else";
                if (problem == "version")
                    project.Releases.Add(new FakeDeveloperStore.Release { Version = "1.2.0" });
            });
        string path = problem switch
        {
            "corrupt" => WriteFile("broken.nupkg", Encoding.UTF8.GetBytes("not a zip")),
            // The Store would read neither, so Beutl must not pick one of them.
            "two-manifests" => WriteFile("two.nupkg", CreatePackage("1.2.0", secondManifest: "Other.Package")),
            "relative" => "bin/Release/probe.nupkg",
            _ => WritePackage("1.2.0"),
        };
        await using BeutlApiApplication app = store.CreateApplication(null, out EditorService editor);
        if (problem == "signed-out")
            AccountTestSupport.SetAuthenticatedUser(app, null);
        // The Store refuses the refresh token, which ends the sign-in.
        if (problem == "expired")
            SignInExpired(app);
        var tools = new AgentHostExtensionTools(editor, TestShell.Project);

        var result = await tools.PublishExtension(path).WaitAsync(s_timeout);

        Assert.Multiple(() =>
        {
            if (code is null)
                Assert.That(result.Error?.Target, Is.EqualTo("path"));
            else
                Assert.That(result.Error?.Code, Is.EqualTo(code), result.Error?.Message);
            if (problem is "taken" or "invalid-id")
            {
                Assert.That(result.Error?.Target, Is.EqualTo("path"));
                Assert.That(result.Error?.Hint, Does.Contain("PackageId"));
            }

            Assert.That(store.Requests.Select(request => request.ToString()), Does.Not.Contain(Upload));
        });
    }

    [AvaloniaTest]
    [TestCase(HttpStatusCode.Conflict, "releaseVersionAlreadyExists", "version_exists")]
    [TestCase(HttpStatusCode.RequestEntityTooLarge, "storageQuotaExceeded", "storage_quota_exceeded")]
    [TestCase(HttpStatusCode.BadRequest, "invalidPackageFile", "invalid_package")]
    [TestCase(HttpStatusCode.NotFound, "packageNotFound", "store_project_not_found")]
    [TestCase(HttpStatusCode.InternalServerError, "unknown", "publish_failed")]
    public async Task A_release_the_store_refuses_is_reported(HttpStatusCode status, string error, string code)
    {
        await TestReset.ResetShellAsync();
        var store = new FakeDeveloperStore
        {
            Intercept = request => request.ToString() == Upload ? FakeDeveloperStore.Error(status, error) : null,
        };
        store.Add(PackageId);
        await using BeutlApiApplication app = store.CreateApplication(null, out EditorService editor);
        var tools = new AgentHostExtensionTools(editor, TestShell.Project);

        var result = await tools.PublishExtension(WritePackage("1.2.0")).WaitAsync(s_timeout);

        Assert.Multiple(() =>
        {
            Assert.That(result.Error?.Code, Is.EqualTo(code));
            Assert.That(store.Changes.Select(change => change.ToString()), Is.EqualTo(new[] { Upload }));
        });
    }

    // A project made for the release stays when the release is then refused, and the agent is told so.
    [AvaloniaTest]
    public async Task A_project_created_for_a_refused_release_is_reported()
    {
        await TestReset.ResetShellAsync();
        var store = new FakeDeveloperStore
        {
            Intercept = request =>
                request.ToString() == Upload
                    ? FakeDeveloperStore.Error(HttpStatusCode.RequestEntityTooLarge, "storageQuotaExceeded")
                    : null,
        };
        using var notifications = new NotificationCapture(TestShell.Notifications);
        await using BeutlApiApplication app = store.CreateApplication(null, out EditorService editor);
        var tools = new AgentHostExtensionTools(editor, TestShell.Project);

        var result = await tools.PublishExtension(WritePackage("1.2.0")).WaitAsync(s_timeout);

        Assert.Multiple(() =>
        {
            Assert.That(result.Error?.Code, Is.EqualTo("storage_quota_exceeded"));
            Assert.That(result.Error?.Hint, Does.Contain("project").And.Contain("created"));
            Assert.That(store.Find(PackageId), Is.Not.Null);
            Assert.That(
                notifications.Single().Message,
                Is.EqualTo(string.Format(ExtensionsStrings.StoreProject_Created, PackageId))
            );
        });
    }

    // Signs in a user whose token has expired, so that the next request refreshes it first.
    private static void SignInExpired(BeutlApiApplication app)
    {
        var profile = new Profile(
            new ProfileResponse
            {
                Id = FakeDeveloperStore.User,
                Name = FakeDeveloperStore.User,
                DisplayName = FakeDeveloperStore.User,
                Bio = null,
                IconId = null,
                IconUrl = null,
            },
            app
        );
        var user = new AuthenticatedUser(
            profile,
            new AuthResponse
            {
                Token = "token-test-user",
                RefreshToken = "refresh-test-user",
                Expiration = DateTime.UtcNow.AddHours(-1),
            },
            app,
            DateTime.UtcNow
        );
        var state = (global::Reactive.Bindings.ReactivePropertySlim<AuthenticatedUser?>)
            typeof(BeutlApiApplication)
                .GetField(
                    "_authenticatedUser",
                    System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance
                )!
                .GetValue(app)!;
        state.Value = user;
    }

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
                using var other = new StreamWriter(
                    archive.CreateEntry($"{secondManifest}.NUSPEC").Open(),
                    new UTF8Encoding(false)
                );
                other.Write(
                    $"""<package><metadata><id>{secondManifest}</id><version>{version}</version></metadata></package>"""
                );
            }

            using var writer = new StreamWriter(
                archive.CreateEntry($"{PackageId}.nuspec").Open(),
                new UTF8Encoding(false)
            );
            writer.Write(
                $"""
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
                """
            );
        }
        return stream.ToArray();
    }
}

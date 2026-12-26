using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Beutl.Api;
using Beutl.Api.Objects;
using Beutl.Api.Services.SettingsSync;
using Beutl.UnitTests.TestInfrastructure;

namespace Beutl.UnitTests.Api.SettingsSync;

// The client against the contract of b-editor/beutl-web#357, through HTTP.
[TestFixture]
public sealed class SettingsSyncClientTests
{
    [Test]
    public async Task A_write_sends_its_base_revision_the_device_and_the_text_as_it_is()
    {
        var bodies = new List<JsonElement>();
        var raw = new List<string>();
        using var http = new HttpClient(
            new DelegateHttpHandler(async request =>
            {
                Assert.That(request.Method, Is.EqualTo(HttpMethod.Put));
                Assert.That(request.RequestUri!.AbsolutePath, Is.EqualTo("/api/v3/settings-sync/settings"));
                string text = await request.Content!.ReadAsStringAsync();
                raw.Add(text);
                bodies.Add(JsonDocument.Parse(text).RootElement.Clone());
                // A new document starts at a random revision.
                return Json(
                    new
                    {
                        name = "settings",
                        revision = bodies.Count == 1 ? 912345678 : 912345679,
                        updatedAt = "2026-12-01T00:00:00Z",
                    }
                );
            })
        );
        await using BeutlApiApplication app = CreateApp(http);
        var server = new ApiSettingsSyncServer(app, ApiTestAuthentication.SignIn(app), "PC-1", new string('9', 80));
        var content = new JsonObject
        {
            ["schema"] = 1,
            ["values"] = new JsonObject { ["name"] = "日本語" },
        };

        long created = await server.PutAsync("settings", null, content, CancellationToken.None);
        long updated = await server.PutAsync("settings", created, content, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That((created, updated), Is.EqualTo((912345678L, 912345679L)));
            // A null base revision is what asks the server to create the document, so it is sent, not left out.
            Assert.That(bodies[0].GetProperty("baseRevision").ValueKind, Is.EqualTo(JsonValueKind.Null));
            Assert.That(bodies[1].GetProperty("baseRevision").GetInt64(), Is.EqualTo(912345678));
            Assert.That(bodies[0].GetProperty("deviceName").GetString(), Is.EqualTo("PC-1"));
            Assert.That(bodies[0].GetProperty("clientVersion").GetString(), Has.Length.EqualTo(64));
            Assert.That(
                bodies[0].GetProperty("content").GetProperty("values").GetProperty("name").GetString(),
                Is.EqualTo("日本語")
            );
            // The server counts the size of the text, so non-ASCII is not escaped six bytes a character.
            Assert.That(raw[0], Does.Contain("日本語"));
            // Its schema is strict: nothing else goes in the body.
            Assert.That(
                bodies[0].EnumerateObject().Select(property => property.Name),
                Is.EquivalentTo(new[] { "baseRevision", "content", "deviceName", "clientVersion" })
            );
        });
    }

    // The kinds are named, because a public test cannot take the internal enum.
    [TestCase(HttpStatusCode.Conflict, "settingsSyncConflict", nameof(SettingsSyncErrorKind.Conflict))]
    [TestCase(
        HttpStatusCode.Conflict,
        "settingsSyncDocumentLimitReached",
        nameof(SettingsSyncErrorKind.DocumentLimitReached)
    )]
    [TestCase(
        HttpStatusCode.RequestEntityTooLarge,
        "settingsSyncDocumentTooLarge",
        nameof(SettingsSyncErrorKind.TooLarge)
    )]
    // A body over the request limit is refused before the route runs, with the generic code.
    [TestCase(HttpStatusCode.RequestEntityTooLarge, "fileIsTooLarge", nameof(SettingsSyncErrorKind.TooLarge))]
    [TestCase(HttpStatusCode.Unauthorized, "authenticationIsRequired", nameof(SettingsSyncErrorKind.SignedOut))]
    [TestCase(HttpStatusCode.InternalServerError, null, nameof(SettingsSyncErrorKind.ServerError))]
    public async Task A_refused_write_is_told_by_its_status_and_error_code(
        HttpStatusCode status,
        string? code,
        string kind
    )
    {
        SettingsSyncErrorKind expected = Enum.Parse<SettingsSyncErrorKind>(kind);
        using var http = new HttpClient(new DelegateHttpHandler(_ => Error(status, code)));
        await using BeutlApiApplication app = CreateApp(http);
        var server = new ApiSettingsSyncServer(app, ApiTestAuthentication.SignIn(app), "PC-1", "1.0.0");

        SettingsSyncException? failure = await Assert.ThrowsAsync<SettingsSyncException>(() =>
            server.PutAsync("settings", 3, new JsonObject(), CancellationToken.None)
        );

        Assert.Multiple(() =>
        {
            Assert.That(failure!.Kind, Is.EqualTo(expected));
            Assert.That(failure.Document, Is.EqualTo("settings"));
        });
    }

    [Test]
    public async Task A_document_over_the_limit_is_not_sent()
    {
        int requests = 0;
        using var http = new HttpClient(
            new DelegateHttpHandler(_ =>
            {
                requests++;
                return Json(new { name = "settings", revision = 1 });
            })
        );
        await using BeutlApiApplication app = CreateApp(http);
        var server = new ApiSettingsSyncServer(app, ApiTestAuthentication.SignIn(app), "PC-1", "1.0.0");
        var content = new JsonObject { ["text"] = new string('a', SettingsSyncJson.MaxContentBytes) };

        SettingsSyncException? failure = await Assert.ThrowsAsync<SettingsSyncException>(() =>
            server.PutAsync("settings", 1, content, CancellationToken.None)
        );

        Assert.Multiple(() =>
        {
            Assert.That(failure!.Kind, Is.EqualTo(SettingsSyncErrorKind.TooLarge));
            Assert.That(requests, Is.Zero);
        });
    }

    [Test]
    public async Task A_missing_document_reads_as_none_only_when_the_store_says_so()
    {
        using var http = new HttpClient(
            new DelegateHttpHandler(request =>
                request.RequestUri!.AbsolutePath switch
                {
                    "/api/v3/settings-sync/keymap" => Error(HttpStatusCode.NotFound, "settingsSyncDocumentNotFound"),
                    "/api/v3/settings-sync/settings" => Json(
                        new
                        {
                            name = "settings",
                            revision = 7,
                            size = 20,
                            updatedAt = "2026-12-01T00:00:00Z",
                            content = new { schema = 1, values = new { } },
                        }
                    ),
                    // A server without settings sync.
                    _ => new HttpResponseMessage(HttpStatusCode.NotFound)
                    {
                        Content = new StringContent("<html></html>"),
                    },
                }
            )
        );
        await using BeutlApiApplication app = CreateApp(http);
        var server = new ApiSettingsSyncServer(app, ApiTestAuthentication.SignIn(app), "PC-1", "1.0.0");

        SettingsSyncRemoteDocument? settings = await server.GetAsync("settings", CancellationToken.None);
        SettingsSyncRemoteDocument? keymap = await server.GetAsync("keymap", CancellationToken.None);
        SettingsSyncException? unknown = await Assert.ThrowsAsync<SettingsSyncException>(() =>
            server.GetAsync("environments", CancellationToken.None)
        );

        Assert.Multiple(() =>
        {
            Assert.That(settings!.Revision, Is.EqualTo(7));
            Assert.That(settings.Content["schema"]!.GetValue<int>(), Is.EqualTo(1));
            Assert.That(keymap, Is.Null);
            Assert.That(unknown!.Kind, Is.EqualTo(SettingsSyncErrorKind.ServerError));
        });
    }

    // One document is deleted by its name (b-editor/beutl-web#360). A document that is gone answers 404 with the store's
    // code. A server from before the route answers 404 without it and keeps the document: the client can do no more
    // there, so it takes that for done too.
    [TestCase(HttpStatusCode.NoContent, null)]
    [TestCase(HttpStatusCode.NotFound, "settingsSyncDocumentNotFound")]
    [TestCase(HttpStatusCode.NotFound, null)]
    public async Task A_delete_of_one_document_names_it_and_takes_a_missing_one_for_gone(
        HttpStatusCode status,
        string? code
    )
    {
        var requests = new List<string>();
        using var http = new HttpClient(
            new DelegateHttpHandler(request =>
            {
                requests.Add($"{request.Method} {request.RequestUri!.AbsolutePath}");
                return status == HttpStatusCode.NoContent ? new HttpResponseMessage(status) : Error(status, code);
            })
        );
        await using BeutlApiApplication app = CreateApp(http);
        var server = new ApiSettingsSyncServer(app, ApiTestAuthentication.SignIn(app), "PC-1", "1.0.0");

        await server.DeleteAsync("tpl-abc", CancellationToken.None);

        Assert.That(requests, Is.EqualTo(new[] { "DELETE /api/v3/settings-sync/tpl-abc" }));
    }

    [Test]
    public async Task A_delete_the_server_fails_is_an_error()
    {
        using var http = new HttpClient(new DelegateHttpHandler(_ => Error(HttpStatusCode.InternalServerError, null)));
        await using BeutlApiApplication app = CreateApp(http);
        var server = new ApiSettingsSyncServer(app, ApiTestAuthentication.SignIn(app), "PC-1", "1.0.0");

        SettingsSyncException? failure = await Assert.ThrowsAsync<SettingsSyncException>(() =>
            server.DeleteAsync("tpl-abc", CancellationToken.None)
        );

        Assert.Multiple(() =>
        {
            Assert.That(failure!.Kind, Is.EqualTo(SettingsSyncErrorKind.ServerError));
            Assert.That(failure.Document, Is.EqualTo("tpl-abc"));
        });
    }

    [TestCase("{\"documents\":[{0}]}")]
    [TestCase("[{0}]")]
    public async Task The_list_is_read(string shape)
    {
        const string Document =
            "{\"name\":\"settings\",\"revision\":3,\"size\":42,\"updatedAt\":\"2026-12-01T00:00:00Z\","
            + "\"deviceName\":\"PC-1\",\"clientVersion\":\"1.0.0\"}";
        using var http = new HttpClient(
            new DelegateHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(shape.Replace("{0}", Document), Encoding.UTF8, "application/json"),
            })
        );
        await using BeutlApiApplication app = CreateApp(http);
        var server = new ApiSettingsSyncServer(app, ApiTestAuthentication.SignIn(app), "PC-1", "1.0.0");

        IReadOnlyList<SettingsSyncDocumentInfo> documents = await server.ListAsync(CancellationToken.None);

        Assert.That(
            documents,
            Is.EqualTo(
                new[]
                {
                    new SettingsSyncDocumentInfo(
                        "settings",
                        3,
                        42,
                        DateTimeOffset.Parse("2026-12-01T00:00:00Z"),
                        "PC-1",
                        "1.0.0"
                    ),
                }
            )
        );
    }

    [Test]
    public void Numbers_compare_by_value_and_objects_whatever_their_key_order()
    {
        Assert.Multiple(() =>
        {
            Assert.That(SettingsSyncJson.DeepEquals(JsonNode.Parse("1.0"), JsonNode.Parse("1")), Is.True);
            Assert.That(
                SettingsSyncJson.DeepEquals(JsonNode.Parse("1E+20"), JsonNode.Parse("100000000000000000000")),
                Is.True
            );
            Assert.That(SettingsSyncJson.DeepEquals(JsonNode.Parse("0.35"), JsonValue.Create(0.35f)), Is.True);
            Assert.That(
                SettingsSyncJson.DeepEquals(
                    JsonNode.Parse("{\"a\":1,\"b\":[true,null]}"),
                    JsonNode.Parse("{\"b\":[true,null],\"a\":1.0}")
                ),
                Is.True
            );
            Assert.That(SettingsSyncJson.DeepEquals(JsonNode.Parse("1"), JsonNode.Parse("\"1\"")), Is.False);
            Assert.That(
                SettingsSyncJson.DeepEquals(JsonNode.Parse("{\"a\":1}"), JsonNode.Parse("{\"a\":1,\"b\":2}")),
                Is.False
            );
        });
    }

    private static BeutlApiApplication CreateApp(HttpClient http) => HostedGitRepositoryServiceTests.CreateApp(http);

    private static HttpResponseMessage Json(object data) => HostedGitRepositoryServiceTests.Json(data);

    private static HttpResponseMessage Error(HttpStatusCode status, string? code) =>
        new(status)
        {
            Content = new StringContent(
                code is null
                    ? "{}"
                    : JsonSerializer.Serialize(
                        new Dictionary<string, string?>
                        {
                            ["error_code"] = code,
                            ["message"] = "refused",
                            ["documentation_url"] = null,
                        }
                    ),
                Encoding.UTF8,
                "application/json"
            ),
        };
}

using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Live;
using Beutl.AgentToolkit.Tests.Helpers;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Beutl.AgentToolkit.Tests.Live;

// The installed server with no editor running: headless tools work, live targeting is described and
// validated, and nothing falls back silently. Routing to real editors is covered by the headless UI tests.
[TestFixture]
public sealed class LiveMcpBrokerTests
{
    private string _root = null!;

    private string Projects => Path.Combine(_root, "projects");

    private string Registry => Path.Combine(_root, "agent-hosts");

    [SetUp]
    public void SetUp()
    {
        _root = Path.Combine(
            TestContext.CurrentContext.WorkDirectory,
            "beutl-agent-server-" + Guid.NewGuid().ToString("N")
        );
        Directory.CreateDirectory(Projects);
        Directory.CreateDirectory(Registry);
    }

    [TearDown]
    public void TearDown() => Directory.Delete(_root, true);

    [Test]
    public async Task Tools_list_adds_live_targeting_to_headless_tools_and_offers_discovery()
    {
        await using InProcessAgentToolkitServer server = await StartServerAsync(Registry, () => "test-token");

        IList<McpClientTool> tools = await server.Client.ListToolsAsync();
        string[] names = tools.Select(tool => tool.Name).ToArray();
        McpClientTool applyEdit = tools.Single(tool => tool.Name == "apply_edit");
        JsonElement applyEditProperties = applyEdit.JsonSchema.GetProperty("properties");
        JsonElement getSchemaProperties = tools
            .Single(tool => tool.Name == "get_schema")
            .JsonSchema.GetProperty("properties");
        // add_scene is the headless tool whose file session handle is required.
        McpClientTool addScene = tools.Single(tool => tool.Name == "add_scene");
        JsonElement addSceneProperties = addScene.JsonSchema.GetProperty("properties");
        string?[] addSceneRequired = addScene.JsonSchema.TryGetProperty("required", out JsonElement requiredElement)
            ? requiredElement.EnumerateArray().Select(item => item.GetString()).ToArray()
            : [];
        Assert.Multiple(() =>
        {
            Assert.That(
                names,
                Does.Contain(LiveMcpBroker.ListInstancesToolName)
                    .And.Contain("create_project")
                    .And.Contain("read_document")
                    .And.Contain("apply_edit")
            );
            Assert.That(names.Count(name => name == LiveMcpBroker.ListInstancesToolName), Is.EqualTo(1));
            // Editor-only tools are described only while an editor runs.
            Assert.That(names, Does.Not.Contain("list_scenes"));
            // Every headless tool also accepts a live target; the file session is then optional.
            Assert.That(applyEditProperties.TryGetProperty("instanceId", out _), Is.True);
            Assert.That(applyEditProperties.TryGetProperty("sceneId", out _), Is.True);
            // sceneId is advertised only where the editor's scene router accepts it.
            Assert.That(getSchemaProperties.TryGetProperty("instanceId", out _), Is.True);
            Assert.That(getSchemaProperties.TryGetProperty("sceneId", out _), Is.False);
            Assert.That(addSceneProperties.TryGetProperty("instanceId", out _), Is.True);
            Assert.That(
                addSceneProperties.GetProperty("session").GetProperty("description").GetString(),
                Does.Contain("Headless only")
            );
            Assert.That(addSceneRequired, Does.Not.Contain("session"));
            Assert.That(
                tools
                    .Single(tool => tool.Name == LiveMcpBroker.ListInstancesToolName)
                    .JsonSchema.GetProperty("properties")
                    .TryGetProperty("instanceId", out _),
                Is.False
            );
        });
    }

    [Test]
    public async Task Calls_without_instanceId_edit_project_files_like_the_former_stdio_server()
    {
        await using InProcessAgentToolkitServer server = await StartServerAsync(Registry, () => "test-token");

        // No directory resolves a relative path, so the agent names the file absolutely.
        AssertError(
            await server.Client.CallToolAsync("create_project", CreateProjectArguments("headless.bep")),
            ErrorCode.ValidationRejected
        );
        AssertSuccess(
            await server.Client.CallToolAsync(
                "create_project",
                CreateProjectArguments(Path.Combine(Projects, "headless.bep"))
            )
        );
        JsonObject status = Payload(await server.Client.CallToolAsync("read_operation_status"));

        Assert.Multiple(() =>
        {
            Assert.That(File.Exists(Path.Combine(Projects, "headless.bep")), Is.True);
            Assert.That(status["isSuccess"]!.GetValue<bool>(), Is.True, status.ToJsonString());
            Assert.That(status["value"]!["hasActiveSession"]!.GetValue<bool>(), Is.True);
        });
    }

    // A tool's returned value is written by the MCP SDK, whose default encoder would escape the path as \uXXXX.
    [Test]
    public async Task Tool_results_keep_non_ASCII_text_unescaped()
    {
        await using InProcessAgentToolkitServer server = await StartServerAsync(Registry, () => "test-token");

        CallToolResult result = await server.Client.CallToolAsync(
            "create_project",
            CreateProjectArguments(Path.Combine(Projects, "日本語　全角😀.bep"))
        );

        AssertSuccess(result);
        string text = result.Content.OfType<TextContentBlock>().First().Text;
        Assert.That(text, Does.Contain("日本語　全角😀.bep"));
    }

    private static Dictionary<string, object?> CreateProjectArguments(string path) =>
        new()
        {
            ["path"] = path,
            ["width"] = 32,
            ["height"] = 18,
            ["frameRate"] = 30,
            ["duration"] = "00:00:01",
        };

    [Test]
    public async Task Live_calls_are_validated_and_never_fall_back_to_the_headless_editor()
    {
        await using InProcessAgentToolkitServer server = await StartServerAsync(Registry, () => "test-token");
        McpClient client = server.Client;
        string unknown = Guid.NewGuid().ToString("N");

        AssertError(
            await client.CallToolAsync(
                "apply_edit",
                new Dictionary<string, object?>
                {
                    ["instanceId"] = unknown,
                    ["sceneId"] = Guid.NewGuid().ToString(),
                    ["schemaVersion"] = "1",
                    ["patch"] = new JsonObject { ["Name"] = "never applied" },
                }
            ),
            ErrorCode.InstanceUnavailable
        );
        AssertError(
            await client.CallToolAsync(
                "read_document",
                new Dictionary<string, object?> { ["instanceId"] = "not-an-id" }
            ),
            ErrorCode.ValidationRejected
        );
        AssertError(
            await client.CallToolAsync("read_document", new Dictionary<string, object?> { ["instanceId"] = 42 }),
            ErrorCode.ValidationRejected
        );
        // A scene belongs to a running editor; without an instance the call is neither live nor headless.
        AssertError(
            await client.CallToolAsync(
                "read_document",
                new Dictionary<string, object?> { ["sceneId"] = Guid.NewGuid().ToString() }
            ),
            ErrorCode.ValidationRejected
        );
        // A scene-bound tool needs its scene in any editor, so the answer does not depend on that editor running.
        AssertError(
            await client.CallToolAsync(
                "apply_edit",
                new Dictionary<string, object?>
                {
                    ["instanceId"] = unknown,
                    ["schemaVersion"] = "1",
                    ["patch"] = new JsonObject { ["Name"] = "never applied" },
                }
            ),
            ErrorCode.ValidationRejected
        );
        AssertError(
            await client.CallToolAsync(
                "read_operation_status",
                new Dictionary<string, object?> { ["instanceId"] = unknown }
            ),
            ErrorCode.InstanceUnavailable
        );
        // get_started recommends the skills of this server wherever it runs, yet it runs in the instance it names.
        AssertError(
            await client.CallToolAsync("get_started", new Dictionary<string, object?> { ["instanceId"] = unknown }),
            ErrorCode.InstanceUnavailable
        );
        // The schema leaves the session optional for live calls; a headless call still has to name one.
        CallToolResult noTarget = await client.CallToolAsync(
            "add_scene",
            new Dictionary<string, object?>
            {
                ["width"] = 1920,
                ["height"] = 1080,
                ["start"] = "00:00:00",
                ["duration"] = "00:00:01",
            }
        );
        AssertError(noTarget, ErrorCode.ValidationRejected);
        Assert.That(Payload(noTarget)["error"]?["target"]?.GetValue<string>(), Is.EqualTo("session"));
        // Editor-only tools are rejected headlessly instead of surfacing an unknown-tool error.
        AssertError(await client.CallToolAsync("list_scenes"), ErrorCode.ValidationRejected);
        AssertError(
            await client.CallToolAsync(
                LiveMcpBroker.ListInstancesToolName,
                new Dictionary<string, object?> { ["instanceId"] = unknown }
            ),
            ErrorCode.ValidationRejected
        );

        JsonObject discovery = Payload(await client.CallToolAsync(LiveMcpBroker.ListInstancesToolName));
        Assert.Multiple(() =>
        {
            Assert.That(discovery["isSuccess"]!.GetValue<bool>(), Is.True, discovery.ToJsonString());
            Assert.That(discovery["value"]!["connectedInstanceId"], Is.Null);
            Assert.That(discovery["value"]!["instances"]!.AsArray(), Is.Empty);
            Assert.That(
                Directory.EnumerateFiles(Projects),
                Is.Empty,
                "A rejected live call must not write project files."
            );
        });
    }

    [Test]
    public async Task An_unreadable_token_store_only_affects_live_calls()
    {
        await using InProcessAgentToolkitServer server = await StartServerAsync(Registry, () =>
            throw new InvalidDataException("corrupt token store")
        );
        McpClient client = server.Client;

        JsonObject discovery = Payload(await client.CallToolAsync(LiveMcpBroker.ListInstancesToolName));
        Assert.Multiple(() =>
        {
            Assert.That(discovery["error"]!["code"]!.GetValue<string>(), Is.EqualTo(ErrorCode.LiveUnavailable));
            Assert.That(discovery["error"]!["message"]!.GetValue<string>(), Does.Contain("corrupt token store"));
        });
        AssertError(
            await client.CallToolAsync(
                "read_document",
                new Dictionary<string, object?>
                {
                    ["sceneId"] = Guid.NewGuid().ToString(),
                    ["instanceId"] = Guid.NewGuid().ToString("N"),
                }
            ),
            ErrorCode.LiveUnavailable
        );
        AssertSuccess(await client.CallToolAsync("read_operation_status"));
    }

    [Test]
    public async Task Watcher_announces_editors_that_start_change_their_tools_and_exit()
    {
        await using InProcessAgentToolkitServer server = await StartServerAsync(Registry, () => "test-token");
        using var changes = new SemaphoreSlim(0);
        await using IAsyncDisposable subscription = server.Client.RegisterNotificationHandler(
            NotificationMethods.ToolListChangedNotification,
            (_, _) =>
            {
                changes.Release();
                return default;
            }
        );
        await server.Client.ListToolsAsync();
        using var stop = new CancellationTokenSource();
        Task watcher = server
            .Services.GetRequiredService<LiveMcpBroker>()
            .WatchAsync(TimeSpan.FromMilliseconds(50), stop.Token);
        try
        {
            // This process stands in for an editor; the watcher only reads the registry.
            var registry = new AgentHostInstanceRegistry(Registry);
            AgentHostInstanceLease lease = registry.Register(
                Guid.NewGuid().ToString("N"),
                new Uri("http://127.0.0.1:59737/mcp")
            );
            Assert.That(await changes.WaitAsync(TimeSpan.FromSeconds(10)), Is.True, "A starting editor is announced.");
            lease.UpdateTools(1);
            Assert.That(await changes.WaitAsync(TimeSpan.FromSeconds(10)), Is.True, "A changed tool set is announced.");
            lease.Dispose();
            Assert.That(await changes.WaitAsync(TimeSpan.FromSeconds(10)), Is.True, "An exiting editor is announced.");
            Assert.That(
                await changes.WaitAsync(TimeSpan.FromMilliseconds(300)),
                Is.False,
                "Nothing else is announced."
            );
        }
        finally
        {
            stop.Cancel();
            await watcher;
        }
    }

    [Test]
    public async Task Watcher_does_not_announce_an_editor_that_does_not_answer_again()
    {
        await using InProcessAgentToolkitServer server = await StartServerAsync(Registry, () => "test-token");
        using var changes = new SemaphoreSlim(0);
        await using IAsyncDisposable subscription = server.Client.RegisterNotificationHandler(
            NotificationMethods.ToolListChangedNotification,
            (_, _) =>
            {
                changes.Release();
                return default;
            }
        );
        await server.Client.ListToolsAsync();
        // An editor whose port accepts connections but closes them at once: alive, yet not answering.
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        Task closing = Task.Run(async () =>
        {
            try
            {
                while (true)
                    (await listener.AcceptTcpClientAsync()).Dispose();
            }
            catch (ObjectDisposedException) { }
            catch (SocketException) { }
        });
        using var stop = new CancellationTokenSource();
        Task watcher = server
            .Services.GetRequiredService<LiveMcpBroker>()
            .WatchAsync(TimeSpan.FromMilliseconds(50), stop.Token);
        try
        {
            var registry = new AgentHostInstanceRegistry(Registry);
            using AgentHostInstanceLease lease = registry.Register(
                Guid.NewGuid().ToString("N"),
                new Uri($"http://127.0.0.1:{port}/mcp")
            );
            Assert.That(await changes.WaitAsync(TimeSpan.FromSeconds(10)), Is.True, "A starting editor is announced.");
            Assert.That(
                (await server.Client.ListToolsAsync()).Select(tool => tool.Name),
                Does.Not.Contain("list_scenes")
            );
            // Its tools come back only when the registry changes or the client lists again.
            Assert.That(
                await changes.WaitAsync(TimeSpan.FromMilliseconds(300)),
                Is.False,
                "Nothing else is announced."
            );
        }
        finally
        {
            stop.Cancel();
            await watcher;
            listener.Stop();
            await closing;
        }
    }

    private static JsonObject Payload(CallToolResult result) =>
        JsonNode.Parse(result.Content.OfType<TextContentBlock>().First().Text)!.AsObject();

    private static void AssertSuccess(CallToolResult result) =>
        Assert.That(Payload(result)["isSuccess"]!.GetValue<bool>(), Is.True, Payload(result).ToJsonString());

    private static void AssertError(CallToolResult result, string code) =>
        Assert.That(
            Payload(result)["error"]?["code"]?.GetValue<string>(),
            Is.EqualTo(code),
            Payload(result).ToJsonString()
        );

    // Live routing points at a test registry and token instead of the user's profile.
    private static Task<InProcessAgentToolkitServer> StartServerAsync(
        string registryDirectory,
        Func<string> tokenProvider
    ) =>
        InProcessAgentToolkitServer.StartAsync(registryDirectory, services =>
            services.AddSingleton(new LiveMcpBroker(new AgentHostInstanceRegistry(registryDirectory), tokenProvider))
        );
}

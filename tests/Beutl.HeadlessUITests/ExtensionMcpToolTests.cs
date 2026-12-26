using System.IO.Pipelines;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia.Headless.NUnit;
using Avalonia.Threading;
using Beutl.AgentHost;
using Beutl.AgentToolkit;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Extensions;
using Beutl.AgentToolkit.Live;
using Beutl.Api.Services;
using Beutl.Extensibility;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.Services;
using Beutl.Testing.Headless;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using static Beutl.HeadlessUITests.AgentHostTestHelpers;

namespace Beutl.HeadlessUITests;

[TestFixture, NonParallelizable]
public sealed class ExtensionMcpToolTests
{
    private const string Token = "extension-tool-token";

    [AvaloniaTest]
    public async Task Extension_tool_is_listed_and_runs_on_the_ui_thread_with_the_selected_editor()
    {
        await TestReset.ResetShellAsync();
        string directory = CreateDirectory("beutl-extension-mcp-tests-");
        // The shared provider carries the scene editor extension that opening a tab needs.
        ExtensionProvider provider = TestShell.Extensions;
        var editor = new EditorService(provider, TestShell.MainViewModel.AppServices, TestShell.Sessions);
        Scene scene = OpenScene(editor, directory, "extension-scene");
        bool? ranOnUIThread = null;
        object? editedObject = null;
        provider.AddExtensions(
            -45001,
            [
                Packaged(
                    "Test.Echo",
                    new ToolExtension(
                        [
                            new McpToolDefinition(
                                "echo",
                                "Echoes a message.",
                                Schema(
                                    """{"type":"object","properties":{"message":{"type":"string"}},"required":["message"]}"""
                                )
                            )
                            {
                                Title = "Echo",
                                ReadOnlyHint = true,
                            },
                        ],
                        call =>
                        {
                            ranOnUIThread = Dispatcher.UIThread.CheckAccess();
                            editedObject = call.EditorContext?.Object;
                            var value = new JsonObject
                            {
                                ["tool"] = call.Name,
                                ["echo"] = call.Arguments.GetProperty("message").GetString(),
                            };
                            return new(McpToolResult.Json(JsonSerializer.SerializeToElement(value)));
                        }
                    )
                ),
            ]
        );
        await using AgentHostEndpoint host = CreateHost(editor, directory, Token);
        try
        {
            await host.StartAsync();
            await using McpClient client = await ConnectAsync(host);

            IList<McpClientTool> listed = await client.ListToolsAsync();
            McpClientTool tool = listed.Single(tool => tool.Name == "Test.Echo.echo");
            CallToolResult result = await client.CallToolAsync(
                "Test.Echo.echo",
                new Dictionary<string, object?> { ["message"] = "hello" }
            );
            CallToolResult routed = await client.CallToolAsync(
                "Test.Echo.echo",
                new Dictionary<string, object?> { ["message"] = "routed", ["instanceId"] = host.InstanceId }
            );
            CallToolResult rejected = await client.CallToolAsync(
                "Test.Echo.echo",
                new Dictionary<string, object?> { ["message"] = "hello", ["unknown"] = 1 }
            );

            Assert.Multiple(() =>
            {
                Assert.That(tool.Description, Is.EqualTo("Echoes a message."));
                Assert.That(tool.ProtocolTool.Title, Is.EqualTo("Echo"));
                Assert.That(tool.ProtocolTool.Annotations?.ReadOnlyHint, Is.True);
                Assert.That(tool.ProtocolTool.Annotations?.DestructiveHint, Is.Null);
                Assert.That(tool.JsonSchema.GetProperty("properties").TryGetProperty("instanceId", out _), Is.True);
                Assert.That(result.IsError, Is.False);
                Assert.That(result.StructuredContent?.GetProperty("echo").GetString(), Is.EqualTo("hello"));
                // The extension is called by the name it declared; the agent calls it with the prefix of its package.
                Assert.That(result.StructuredContent?.GetProperty("tool").GetString(), Is.EqualTo("echo"));
                Assert.That(listed.Select(item => item.Name), Does.Not.Contain("echo"));
                Assert.That(Text(result), Does.Contain("\"echo\":\"hello\""));
                Assert.That(routed.StructuredContent?.GetProperty("echo").GetString(), Is.EqualTo("routed"));
                Assert.That(ErrorCodeOf(rejected), Is.EqualTo(ErrorCode.ValidationRejected));
                Assert.That(ranOnUIThread, Is.True);
                Assert.That(editedObject, Is.SameAs(scene));
            });
        }
        finally
        {
            await host.StopAsync();
            await provider.RemoveExtensions(-45001).DrainAsync();
            await editor.CloseTabItem(editor.SelectedTabItem.Value!, saveChanges: false);
            Directory.Delete(directory, true);
        }
    }

    // An Agent tab thread's call gets the editor of the thread's own tab, though its project is kept in the background, and
    // another client's call the tab the user selected (#5489).
    [AvaloniaTest]
    public async Task Extension_tool_called_by_an_agent_thread_gets_the_threads_own_editor()
    {
        await TestReset.ResetShellAsync();
        string directory = CreateDirectory("beutl-extension-mcp-tests-");
        ExtensionProvider provider = TestShell.Extensions;
        Project own = (await TestShell.Project.CreateProject(640, 360, new Rational(30), 44100, "Own", directory))!;
        Scene ownScene = own.Items.OfType<Scene>().Single();
        TestShell.Editor.ActivateTabItem(ownScene);
        HeadlessTestHelpers.Settle();
        var ownEditor = (Beutl.ViewModels.EditViewModel)TestShell.Editor.SelectedTabItem.Value!.Context.Value;
        Project shown = (await TestShell.Project.CreateProject(640, 360, new Rational(30), 44100, "Shown", directory))!;
        Scene shownScene = shown.Items.OfType<Scene>().Single();
        TestShell.Editor.ActivateTabItem(shownScene);
        HeadlessTestHelpers.Settle();
        var objects = new List<object?>();
        provider.AddExtensions(
            -45003,
            [
                Packaged(
                    "Test.Where",
                    new ToolExtension(
                        [
                            new McpToolDefinition(
                                "where",
                                "Names the edited object.",
                                Schema("{\"type\":\"object\",\"properties\":{}}")
                            ),
                        ],
                        call =>
                        {
                            objects.Add(call.EditorContext?.Object);
                            return new(McpToolResult.Json(JsonSerializer.SerializeToElement(new JsonObject())));
                        }
                    )
                ),
            ]
        );
        await using var host = new AgentHostEndpoint(
            TestShell.Project,
            TestShell.Editor,
            new Beutl.Configuration.AiAgentConfig()
        );
        try
        {
            await host.StartAsync();
            Guid thread = Guid.NewGuid();
            Assert.That(
                host.TurnHistory.TryBegin(
                    thread,
                    Guid.NewGuid(),
                    ownEditor.HistoryManager,
                    own.Uri!.LocalPath,
                    ownEditor
                ),
                Is.Not.Null
            );
            await using McpClient threadClient = await ConnectAsync(host, thread);
            await using McpClient otherClient = await ConnectAsync(host);

            await threadClient.CallToolAsync("Test.Where.where");
            await otherClient.CallToolAsync("Test.Where.where");

            Assert.That(objects, Is.EqualTo(new object?[] { ownScene, shownScene }));
        }
        finally
        {
            await host.StopAsync();
            await provider.RemoveExtensions(-45003).DrainAsync();
            await TestReset.ResetShellAsync();
            Directory.Delete(directory, true);
        }
    }

    [AvaloniaTest]
    public async Task Extension_tools_follow_package_registration_without_restarting_the_endpoint()
    {
        await TestReset.ResetShellAsync();
        string directory = CreateDirectory("beutl-extension-mcp-tests-");
        var provider = new ExtensionProvider(TestShell.Configuration.ExtensionConfig);
        await using AgentHostEndpoint host = CreateHost(
            new EditorService(provider, TestShell.MainViewModel.AppServices, TestShell.Sessions),
            directory,
            Token
        );
        try
        {
            await host.StartAsync();
            await using McpClient client = await ConnectAsync(host);
            Assert.That(
                (await client.ListToolsAsync()).Select(tool => tool.Name),
                Does.Not.Contain("Test.Dynamic.dynamic")
            );
            // The installed server learns about tool changes from the registry's tools version.
            var registry = new AgentHostInstanceRegistry(directory);
            Assert.That(registry.Read().Single().ToolsVersion, Is.EqualTo(0));

            provider.AddExtensions(
                -45002,
                [
                    Packaged(
                        "Test.Dynamic",
                        new ToolExtension([new McpToolDefinition("dynamic", "Appears at runtime.")], _ =>
                            new(McpToolResult.Text("dynamic"))
                        )
                    ),
                ]
            );
            IList<McpClientTool> added = await client.ListToolsAsync();
            CallToolResult result = await client.CallToolAsync("Test.Dynamic.dynamic");
            Assert.Multiple(() =>
            {
                Assert.That(added.Select(tool => tool.Name), Does.Contain("Test.Dynamic.dynamic"));
                Assert.That(Text(result), Is.EqualTo("dynamic"));
                Assert.That(registry.Read().Single().ToolsVersion, Is.EqualTo(1));
            });

            await provider.RemoveExtensions(-45002).DrainAsync();
            IList<McpClientTool> removed = await client.ListToolsAsync();
            CallToolResult stale = await client.CallToolAsync("Test.Dynamic.dynamic");
            Assert.Multiple(() =>
            {
                Assert.That(removed.Select(tool => tool.Name), Does.Not.Contain("Test.Dynamic.dynamic"));
                Assert.That(stale.IsError, Is.True);
                Assert.That(ErrorCodeOf(stale), Is.EqualTo(ErrorCode.ExtensionToolUnavailable));
                Assert.That(registry.Read().Single().ToolsVersion, Is.EqualTo(2));
            });
        }
        finally
        {
            await host.StopAsync();
            Directory.Delete(directory, true);
        }
    }

    [AvaloniaTest]
    public async Task Package_removal_waits_for_a_running_extension_tool_call()
    {
        await TestReset.ResetShellAsync();
        string directory = CreateDirectory("beutl-extension-mcp-tests-");
        var provider = new ExtensionProvider(TestShell.Configuration.ExtensionConfig);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        provider.AddExtensions(
            -45003,
            [
                Packaged(
                    "Test.Slow",
                    new ToolExtension([new McpToolDefinition("slow", "Waits until released.")], async _ =>
                    {
                        entered.TrySetResult();
                        await release.Task;
                        return McpToolResult.Text("finished");
                    })
                ),
            ]
        );
        await using AgentHostEndpoint host = CreateHost(
            new EditorService(provider, TestShell.MainViewModel.AppServices, TestShell.Sessions),
            directory,
            Token
        );
        try
        {
            await host.StartAsync();
            await using McpClient client = await ConnectAsync(host);
            Task<CallToolResult> call = client.CallToolAsync("Test.Slow.slow").AsTask();
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));

            Task drain = provider.RemoveExtensions(-45003).DrainAsync().AsTask();
            await Task.Delay(100);
            Assert.That(drain.IsCompleted, Is.False);

            release.TrySetResult();
            Assert.That(Text(await call.WaitAsync(TimeSpan.FromSeconds(10))), Is.EqualTo("finished"));
            await drain.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            release.TrySetResult();
            await host.StopAsync();
            Directory.Delete(directory, true);
        }
    }

    [AvaloniaTest]
    public async Task Built_in_tools_keep_closed_argument_schemas()
    {
        await TestReset.ResetShellAsync();
        string directory = CreateDirectory("beutl-extension-mcp-tests-");
        await using AgentHostEndpoint host = CreateHost(
            new EditorService(
                new ExtensionProvider(TestShell.Configuration.ExtensionConfig),
                TestShell.MainViewModel.AppServices,
                TestShell.Sessions
            ),
            directory,
            Token
        );
        try
        {
            await host.StartAsync();
            await using McpClient client = await ConnectAsync(host);
            IList<McpClientTool> tools = await client.ListToolsAsync();

            Assert.Multiple(() =>
            {
                Assert.That(tools, Is.Not.Empty);
                foreach (McpClientTool tool in tools)
                {
                    foreach (
                        string keyword in new[]
                        {
                            "patternProperties",
                            "allOf",
                            "anyOf",
                            "oneOf",
                            "if",
                            "then",
                            "else",
                            "dependentSchemas",
                            "$ref",
                            "$dynamicRef",
                        }
                    )
                        Assert.That(
                            tool.JsonSchema.TryGetProperty(keyword, out _),
                            Is.False,
                            $"{tool.Name}: {keyword}"
                        );
                    if (tool.JsonSchema.TryGetProperty("additionalProperties", out JsonElement additional))
                        Assert.That(additional.ValueKind, Is.EqualTo(JsonValueKind.False), tool.Name);
                }
            });
        }
        finally
        {
            await host.StopAsync();
            Directory.Delete(directory, true);
        }
    }

    [AvaloniaTest]
    public async Task An_extension_whose_tool_list_throws_does_not_hide_other_tools()
    {
        await TestReset.ResetShellAsync();
        string directory = CreateDirectory("beutl-extension-mcp-tests-");
        var provider = new ExtensionProvider(TestShell.Configuration.ExtensionConfig);
        provider.AddExtensions(
            -45008,
            [new ToolExtension(new ThrowingToolList(), _ => new(McpToolResult.Text("never")))]
        );
        provider.AddExtensions(
            -45009,
            [
                Packaged(
                    "Test.Healthy",
                    new ToolExtension([new McpToolDefinition("healthy", "Still listed.")], _ =>
                        new(McpToolResult.Text("healthy"))
                    )
                ),
            ]
        );
        await using AgentHostEndpoint host = CreateHost(
            new EditorService(provider, TestShell.MainViewModel.AppServices, TestShell.Sessions),
            directory,
            Token
        );
        try
        {
            await host.StartAsync();
            await using McpClient client = await ConnectAsync(host);

            Assert.That(
                (await client.ListToolsAsync()).Select(tool => tool.Name),
                Does.Contain("Test.Healthy.healthy")
            );
        }
        finally
        {
            await host.StopAsync();
            Directory.Delete(directory, true);
        }
    }

    // A tool is listed under the prefix of its package, so a built-in tool, and a tool of another package, keep their names.
    // Only tools of one package can still share a name, and the one registered first keeps it.
    [AvaloniaTest]
    public async Task Tools_of_other_packages_and_built_in_tools_do_not_collide_and_reserved_ones_are_skipped()
    {
        await TestReset.ResetShellAsync();
        string directory = CreateDirectory("beutl-extension-mcp-tests-");
        var provider = new ExtensionProvider(TestShell.Configuration.ExtensionConfig);
        provider.AddExtensions(
            -45004,
            [
                Packaged(
                    "Test.Shared",
                    new ToolExtension(
                        [
                            new McpToolDefinition("undo", "Looks like a built-in tool."),
                            new McpToolDefinition("shared", "First provider."),
                        ],
                        _ => new(McpToolResult.Text("first"))
                    )
                ),
            ]
        );
        provider.AddExtensions(
            -45005,
            [
                Packaged(
                    "Test.Shared",
                    new ToolExtension(
                        [
                            new McpToolDefinition("shared", "Second provider."),
                            new McpToolDefinition(
                                "reserved",
                                "Declares the routing argument.",
                                Schema("""{"type":"object","properties":{"instanceId":{"type":"string"}}}""")
                            ),
                        ],
                        _ => new(McpToolResult.Text("second"))
                    )
                ),
            ]
        );
        provider.AddExtensions(
            -45010,
            [
                Packaged(
                    "Test.Other",
                    new ToolExtension(
                        [new McpToolDefinition("shared", "Another package's tool of the same name.")],
                        _ => new(McpToolResult.Text("other"))
                    )
                ),
            ]
        );
        await using AgentHostEndpoint host = CreateHost(
            new EditorService(provider, TestShell.MainViewModel.AppServices, TestShell.Sessions),
            directory,
            Token
        );
        try
        {
            await host.StartAsync();
            await using McpClient client = await ConnectAsync(host);
            IList<McpClientTool> tools = await client.ListToolsAsync();
            CallToolResult shared = await client.CallToolAsync("Test.Shared.shared");
            CallToolResult other = await client.CallToolAsync("Test.Other.shared");
            CallToolResult undo = await client.CallToolAsync("undo");
            CallToolResult prefixedUndo = await client.CallToolAsync("Test.Shared.undo");

            Assert.Multiple(() =>
            {
                Assert.That(tools.Count(tool => tool.Name == "undo"), Is.EqualTo(1));
                Assert.That(
                    tools.Single(tool => tool.Name == "undo").Description,
                    Is.Not.EqualTo("Looks like a built-in tool.")
                );
                Assert.That(
                    tools.Single(tool => tool.Name == "Test.Shared.undo").Description,
                    Is.EqualTo("Looks like a built-in tool.")
                );
                Assert.That(
                    tools.Single(tool => tool.Name == "Test.Shared.shared").Description,
                    Is.EqualTo("First provider.")
                );
                Assert.That(tools.Select(tool => tool.Name), Does.Not.Contain("Test.Shared.reserved"));
                Assert.That(Text(shared), Is.EqualTo("first"));
                Assert.That(Text(other), Is.EqualTo("other"));
                Assert.That(Text(undo), Does.Not.Contain("first"));
                Assert.That(Text(prefixedUndo), Is.EqualTo("first"));
            });

            // Unloading the winner hands "Test.Shared.shared" to the other provider: same name, new
            // definition, so the registry's tools version must still advance.
            var registry = new AgentHostInstanceRegistry(directory);
            long before = registry.Read().Single().ToolsVersion;
            await provider.RemoveExtensions(-45004).DrainAsync();
            IList<McpClientTool> replaced = await client.ListToolsAsync();
            Assert.Multiple(() =>
            {
                Assert.That(
                    replaced.Single(tool => tool.Name == "Test.Shared.shared").Description,
                    Is.EqualTo("Second provider.")
                );
                Assert.That(registry.Read().Single().ToolsVersion, Is.EqualTo(before + 1));
            });
        }
        finally
        {
            await host.StopAsync();
            Directory.Delete(directory, true);
        }
    }

    [AvaloniaTest]
    public async Task Get_started_describes_the_extensions_that_offer_tools()
    {
        await TestReset.ResetShellAsync();
        string directory = CreateDirectory("beutl-extension-mcp-tests-");
        var provider = new ExtensionProvider(TestShell.Configuration.ExtensionConfig);
        provider.AddExtensions(
            -45011,
            [
                Packaged(
                    "Test.Voice",
                    new ToolExtension(
                        [
                            new McpToolDefinition("speak", "Speaks the text."),
                            new McpToolDefinition("list_voices", "Lists voices."),
                        ],
                        _ => new(McpToolResult.Text("ok")),
                        "Synthesizes speech and writes WAV audio and WebVTT cue timings."
                    )
                ),
            ]
        );
        await using AgentHostEndpoint host = CreateHost(
            new EditorService(provider, TestShell.MainViewModel.AppServices, TestShell.Sessions),
            directory,
            Token
        );
        try
        {
            await host.StartAsync();
            await using McpClient client = await ConnectAsync(host);

            JsonNode guide = JsonNode.Parse(Text(await client.CallToolAsync("get_started")))!["value"]!;
            JsonNode extension = guide["extensions"]!.AsArray().Single()!;
            Assert.Multiple(() =>
            {
                Assert.That(extension["extension"]!.GetValue<string>(), Is.EqualTo("Test.Voice"));
                Assert.That(
                    extension["capabilities"]!.GetValue<string>(),
                    Is.EqualTo("Synthesizes speech and writes WAV audio and WebVTT cue timings.")
                );
                Assert.That(
                    extension["tools"]!.AsArray().Select(tool => tool!.GetValue<string>()),
                    Is.EqualTo(new[] { "Test.Voice.speak", "Test.Voice.list_voices" })
                );
            });

            // The answer follows packages that come and go.
            await provider.RemoveExtensions(-45011).DrainAsync();
            Assert.That(
                JsonNode.Parse(Text(await client.CallToolAsync("get_started")))!["value"]!
                    .AsObject()
                    .ContainsKey("extensions"),
                Is.False
            );
        }
        finally
        {
            await host.StopAsync();
            Directory.Delete(directory, true);
        }
    }

    // The installed server runs a tool of an extension itself, with no editor, and sends it to a running Beutl, which has the
    // same tool with its editor, when the call names the instance. Both list it under the prefix, so it is listed once.
    [AvaloniaTest]
    public async Task The_installed_server_runs_a_tool_headlessly_and_hands_a_call_that_names_an_instance_to_the_editor()
    {
        await TestReset.ResetShellAsync();
        string directory = CreateDirectory("beutl-extension-mcp-tests-");
        ExtensionProvider provider = TestShell.Extensions;
        var editor = new EditorService(provider, TestShell.MainViewModel.AppServices, TestShell.Sessions);
        Scene scene = OpenScene(editor, directory, "headless-scene");
        var calls = new List<(string Name, object? Editor, bool UiThread)>();
        ToolExtension Create() =>
            new(
                [new McpToolDefinition("where", "Names the edited object.")],
                call =>
                {
                    calls.Add((call.Name, call.EditorContext?.Object, Dispatcher.UIThread.CheckAccess()));
                    return new(McpToolResult.Text(call.EditorContext is null ? "headless" : "editor"));
                },
                "Tells where it runs."
            );
        provider.AddExtensions(-45012, [Packaged("Test.Where", Create())]);
        await using AgentHostEndpoint host = CreateHost(editor, directory, Token);
        var headlessProvider = new ExtensionProvider(TestShell.Configuration.ExtensionConfig);
        headlessProvider.AddExtensions(-45013, [Packaged("Test.Where", Create())]);
        var headlessTools = new HeadlessExtensionTools(
            new ExtensionToolCatalog(
                headlessProvider,
                new HeadlessExtensionToolRunner(new HeadlessExtensionServices(headlessProvider, TestShell.Components)),
                Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance
            )
        );
        HostApplicationBuilder builder = Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders();
        builder.Services.AddAgentToolkitServer(directory);
        builder.Services.AddSingleton(headlessTools);
        builder.Services.AddSingleton(new LiveMcpBroker(new AgentHostInstanceRegistry(directory), () => Token));
        var clientToServer = new Pipe();
        var serverToClient = new Pipe();
        builder
            .Services.AddMcpServer()
            .WithStreamServerTransport(clientToServer.Reader.AsStream(), serverToClient.Writer.AsStream())
            .WithAgentToolkitTools();
        using IHost server = builder.Build();
        try
        {
            await host.StartAsync();
            await server.StartAsync();
            await using McpClient client = await McpClient.CreateAsync(
                new StreamClientTransport(clientToServer.Writer.AsStream(), serverToClient.Reader.AsStream())
            );

            IList<McpClientTool> tools = await client.ListToolsAsync();
            CallToolResult headless = await client.CallToolAsync("Test.Where.where");
            CallToolResult live = await client.CallToolAsync(
                "Test.Where.where",
                new Dictionary<string, object?> { ["instanceId"] = host.InstanceId }
            );

            Assert.Multiple(() =>
            {
                McpClientTool listed = tools.Single(tool => tool.Name == "Test.Where.where");
                // Neither host lists the bare name, and the one tool is not listed twice or as live only.
                Assert.That(tools.Select(tool => tool.Name), Does.Not.Contain("where"));
                Assert.That(listed.Description, Does.Not.StartWith("Live only"));
                Assert.That(listed.JsonSchema.GetProperty("properties").TryGetProperty("instanceId", out _), Is.True);
                Assert.That(Text(headless), Is.EqualTo("headless"));
                Assert.That(Text(live), Is.EqualTo("editor"));
                Assert.That(calls, Has.Count.EqualTo(2));
                Assert.That(calls[0], Is.EqualTo(("where", (object?)null, false)));
                Assert.That(calls[1], Is.EqualTo(("where", (object?)scene, true)));
            });
        }
        finally
        {
            await host.StopAsync();
            await server.StopAsync();
            await headlessTools.DisposeAsync();
            await provider.RemoveExtensions(-45012).DrainAsync();
            await editor.CloseTabItem(editor.SelectedTabItem.Value!, saveChanges: false);
            Directory.Delete(directory, true);
        }
    }

    [AvaloniaTest]
    public async Task Extension_results_and_failures_reach_the_agent()
    {
        await TestReset.ResetShellAsync();
        string directory = CreateDirectory("beutl-extension-mcp-tests-");
        var provider = new ExtensionProvider(TestShell.Configuration.ExtensionConfig);
        byte[] png = [0x89, 0x50, 0x4E, 0x47];
        provider.AddExtensions(
            -45006,
            [
                Packaged(
                    "Test.Results",
                    new ToolExtension(
                        [
                            new McpToolDefinition("image", "Returns an image."),
                            new McpToolDefinition("reject", "Reports an error."),
                            new McpToolDefinition("throw", "Throws."),
                        ],
                        call =>
                            call.Name switch
                            {
                                "image" => new(McpToolResult.Image(png, "image/png")),
                                "reject" => new(McpToolResult.Error("bad input")),
                                _ => throw new InvalidOperationException("boom"),
                            }
                    )
                ),
            ]
        );
        await using AgentHostEndpoint host = CreateHost(
            new EditorService(provider, TestShell.MainViewModel.AppServices, TestShell.Sessions),
            directory,
            Token
        );
        try
        {
            await host.StartAsync();
            await using McpClient client = await ConnectAsync(host);
            CallToolResult image = await client.CallToolAsync("Test.Results.image");
            CallToolResult rejected = await client.CallToolAsync("Test.Results.reject");
            CallToolResult thrown = await client.CallToolAsync("Test.Results.throw");

            Assert.Multiple(() =>
            {
                ImageContentBlock block = image.Content.OfType<ImageContentBlock>().Single();
                Assert.That(block.MimeType, Is.EqualTo("image/png"));
                Assert.That(block.DecodedData.ToArray(), Is.EqualTo(png));
                Assert.That(rejected.IsError, Is.True);
                Assert.That(Text(rejected), Is.EqualTo("bad input"));
                Assert.That(thrown.IsError, Is.True);
                Assert.That(ErrorCodeOf(thrown), Is.EqualTo(ErrorCode.ExtensionToolFailed));
                Assert.That(Text(thrown), Does.Contain("boom"));
            });
        }
        finally
        {
            await host.StopAsync();
            Directory.Delete(directory, true);
        }
    }

    [AvaloniaTest]
    public async Task Removed_extension_can_unload_while_its_tool_snapshot_is_retained()
    {
        var (catalog, tool, assembly) = CreateRetiredCollectibleCatalog();
        for (int i = 0; i < 20 && assembly.IsAlive; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            await Task.Delay(10);
        }

        Assert.Multiple(() =>
        {
            Assert.That(assembly.IsAlive, Is.False);
            Assert.That(catalog.Tools, Is.Empty);
            // Not from a package, so the extension's own name is the prefix.
            Assert.That(tool.ProtocolTool.Name, Is.EqualTo("CollectibleTool.test.collectible"));
        });
        catalog.Dispose();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (
        ExtensionToolCatalog Catalog,
        ExtensionTool Tool,
        WeakReference Assembly
    ) CreateRetiredCollectibleCatalog()
    {
        AssemblyBuilder assembly = AssemblyBuilder.DefineDynamicAssembly(
            new AssemblyName("McpToolCollectible" + Guid.NewGuid().ToString("N")),
            AssemblyBuilderAccess.RunAndCollect
        );
        Type type = assembly
            .DefineDynamicModule("McpTool")
            .DefineType("CollectibleTool", TypeAttributes.Public, typeof(CollectibleToolExtensionBase))
            .CreateType()!;
        var provider = new ExtensionProvider(TestShell.Configuration.ExtensionConfig);
        provider.AddExtensions(-45007, [(Extension)Activator.CreateInstance(type)!]);
        var catalog = CreateCatalog(
            new EditorService(provider, TestShell.MainViewModel.AppServices, TestShell.Sessions)
        );
        ExtensionTool tool = catalog.Tools.Single();
        provider.RemoveExtensions(-45007).DrainAsync().AsTask().GetAwaiter().GetResult();
        return (catalog, tool, new WeakReference(type.Assembly));
    }

    public class CollectibleToolExtensionBase : McpToolExtension
    {
        public override IReadOnlyList<McpToolDefinition> Tools =>
            [new McpToolDefinition("test.collectible", "Lives in a collectible assembly.")];

        public override ValueTask<McpToolResult> InvokeAsync(McpToolCall call, CancellationToken cancellationToken) =>
            new(McpToolResult.Text("collectible"));
    }

    // The extension as if a package with the ID held it, whose prefix its tool names then get.
    private static ToolExtension Packaged(string packageId, ToolExtension extension)
    {
        ExtensionGuard.SetPackage(extension, new LocalPackage { Name = packageId });
        return extension;
    }

    private static ExtensionToolCatalog CreateCatalog(EditorService editor) =>
        new(
            editor.ExtensionProvider,
            new EditorExtensionToolRunner(editor, new EditorContextServices(editor, editor.ExtensionProvider)),
            Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance
        );

    private sealed class ToolExtension(
        IReadOnlyList<McpToolDefinition> tools,
        Func<McpToolCall, ValueTask<McpToolResult>> invoke,
        string? capabilities = null
    ) : McpToolExtension
    {
        public override IReadOnlyList<McpToolDefinition> Tools => tools;

        public override string? Capabilities => capabilities;

        public override ValueTask<McpToolResult> InvokeAsync(McpToolCall call, CancellationToken cancellationToken) =>
            invoke(call);
    }

    private sealed class ThrowingToolList : IReadOnlyList<McpToolDefinition>
    {
        public int Count => 1;

        public McpToolDefinition this[int index] => throw new InvalidOperationException("broken list");

        public IEnumerator<McpToolDefinition> GetEnumerator() => throw new InvalidOperationException("broken list");

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private static JsonElement Schema(string json) => JsonDocument.Parse(json).RootElement;

    private static string Text(CallToolResult result) =>
        string.Join("\n", result.Content.OfType<TextContentBlock>().Select(block => block.Text));

    private static string? ErrorCodeOf(CallToolResult result) =>
        JsonNode.Parse(Text(result))?["error"]?["code"]?.GetValue<string>();
}

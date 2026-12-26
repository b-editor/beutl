using System.Text.Json;
using System.Text.Json.Nodes;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Extensions;
using Beutl.AgentToolkit.Tests.Helpers;
using Beutl.AgentToolkit.Tools;
using Beutl.Api.Services;
using Beutl.Extensibility;
using Beutl.RuntimeComponents;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Beutl.AgentToolkit.Tests.Extensions;

// The tools of extensions in the installed server, with the extensions given to it directly. HeadlessExtensionLoaderTests
// load them from installed packages.
[TestFixture]
public sealed class HeadlessExtensionToolsTests
{
    private const string EchoSchema =
        """{"type":"object","properties":{"text":{"type":"string"}},"required":["text"]}""";

    private readonly List<IDisposable> _disposables = [];
    private string _profile = null!;

    [SetUp]
    public void SetUp() => _profile = TestWorkspace.CreateDirectory();

    [TearDown]
    public void TearDown()
    {
        foreach (IDisposable disposable in _disposables)
            disposable.Dispose();
        _disposables.Clear();
    }

    [Test]
    public async Task A_tool_is_listed_under_its_package_and_a_call_reaches_the_extension_without_an_editor()
    {
        var calls = new List<(string Name, string? Text, bool NoEditor, bool OnlyProvider)>();
        var voice = new TestToolExtension(
            [
                new McpToolDefinition("speak", "Speaks the text.", Schema(EchoSchema))
                {
                    Title = "Speak",
                    ReadOnlyHint = false,
                },
            ],
            call =>
            {
                calls.Add(
                    (
                        call.Name,
                        call.Arguments.GetProperty("text").GetString(),
                        call.EditorContext is null,
                        call.Services.TryGetService(out IExtensionProvider? provider)
                            && ReferenceEquals(provider, call.Services.ExtensionProvider)
                            && !call.Services.TryGetService(out string? _)
                    )
                );
                return new(
                    McpToolResult.Json(
                        JsonSerializer.SerializeToElement(
                            new { echoed = call.Arguments.GetProperty("text").GetString() }
                        )
                    )
                );
            }
        );
        await using InProcessAgentToolkitServer server = await StartAsync(
            TestExtensionProviders.Create(("Test.Voice", voice))
        );

        IList<McpClientTool> tools = await server.Client.ListToolsAsync();
        McpClientTool tool = tools.Single(item => item.Name == "Test.Voice.speak");
        CallToolResult result = await server.Client.CallToolAsync(
            "Test.Voice.speak",
            new Dictionary<string, object?> { ["text"] = "hello" }
        );
        CallToolResult unprefixed = await server.Client.CallToolAsync(
            "speak",
            new Dictionary<string, object?> { ["text"] = "hello" }
        );

        Assert.Multiple(() =>
        {
            Assert.That(tools.Select(item => item.Name), Does.Not.Contain("speak"));
            Assert.That(tool.Description, Is.EqualTo("Speaks the text."));
            Assert.That(tool.ProtocolTool.Title, Is.EqualTo("Speak"));
            Assert.That(tool.ProtocolTool.Annotations?.ReadOnlyHint, Is.False);
            // As every tool of the installed server, it can also be aimed at a running Beutl, which has it with its editor.
            Assert.That(tool.JsonSchema.GetProperty("properties").TryGetProperty("instanceId", out _), Is.True);
            Assert.That(result.IsError, Is.Not.True);
            Assert.That(result.StructuredContent?.GetProperty("echoed").GetString(), Is.EqualTo("hello"));
            // The extension is called by the name it declared, whatever the agent calls it by.
            Assert.That(calls, Is.EqualTo(new[] { ("speak", (string?)"hello", true, true) }));
            Assert.That(ErrorCodeOf(unprefixed), Is.EqualTo(ErrorCode.ValidationRejected));
        });
    }

    [Test]
    public async Task A_failure_of_a_tool_comes_back_as_a_tool_error()
    {
        var extension = new TestToolExtension(
            [
                new McpToolDefinition("reject", "Reports an error."),
                new McpToolDefinition("throw", "Throws."),
                new McpToolDefinition("nothing", "Returns nothing."),
            ],
            call =>
                call.Name switch
                {
                    "reject" => new(McpToolResult.Error("no such voice")),
                    "nothing" => new((McpToolResult)null!),
                    _ => throw new InvalidOperationException("engine is not ready"),
                }
        );
        await using InProcessAgentToolkitServer server = await StartAsync(
            TestExtensionProviders.Create(("Test.Voice", extension))
        );

        CallToolResult rejected = await server.Client.CallToolAsync("Test.Voice.reject");
        CallToolResult thrown = await server.Client.CallToolAsync("Test.Voice.throw");
        CallToolResult nothing = await server.Client.CallToolAsync("Test.Voice.nothing");

        Assert.Multiple(() =>
        {
            Assert.That(rejected.IsError, Is.True);
            Assert.That(Text(rejected), Is.EqualTo("no such voice"));
            Assert.That(thrown.IsError, Is.True);
            Assert.That(ErrorCodeOf(thrown), Is.EqualTo(ErrorCode.ExtensionToolFailed));
            Assert.That(Text(thrown), Does.Contain("engine is not ready"));
            Assert.That(nothing.IsError, Is.True);
            Assert.That(ErrorCodeOf(nothing), Is.EqualTo(ErrorCode.ExtensionToolFailed));
        });
    }

    [Test]
    public async Task An_argument_the_schema_does_not_list_is_rejected_before_the_tool_runs()
    {
        int calls = 0;
        var extension = new TestToolExtension(
            [new McpToolDefinition("speak", "Speaks the text.", Schema(EchoSchema))],
            _ =>
            {
                calls++;
                return new(McpToolResult.Text("spoken"));
            }
        );
        await using InProcessAgentToolkitServer server = await StartAsync(
            TestExtensionProviders.Create(("Test.Voice", extension))
        );

        CallToolResult rejected = await server.Client.CallToolAsync(
            "Test.Voice.speak",
            new Dictionary<string, object?> { ["text"] = "hello", ["volume"] = 3 }
        );

        Assert.Multiple(() =>
        {
            Assert.That(ErrorCodeOf(rejected), Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(calls, Is.Zero);
        });
    }

    [Test]
    public async Task Extensions_of_different_packages_may_share_a_name_and_one_that_cannot_list_hides_nothing()
    {
        var first = new TestToolExtension([new McpToolDefinition("speak", "First voice.")], _ =>
            new(McpToolResult.Text("first"))
        );
        var second = new TestToolExtension([new McpToolDefinition("speak", "Second voice.")], _ =>
            new(McpToolResult.Text("second"))
        );
        // The same package again: the same name composes to the same listed name, which the first extension keeps.
        var sibling = new TestToolExtension(
            [new McpToolDefinition("speak", "Sibling voice."), new McpToolDefinition("sing", "Sings.")],
            _ => new(McpToolResult.Text("sibling"))
        );
        ExtensionProvider provider = TestExtensionProviders.Create(
            ("Test.First", first),
            ("Test.Broken", new BrokenToolListExtension()),
            ("Test.Second", second),
            ("Test.First", sibling)
        );
        await using InProcessAgentToolkitServer server = await StartAsync(provider);

        IList<McpClientTool> tools = await server.Client.ListToolsAsync();
        string[] extensionTools =
        [
            .. tools.Select(tool => tool.Name).Where(name => name.StartsWith("Test.", StringComparison.Ordinal)),
        ];
        CallToolResult firstSpeak = await server.Client.CallToolAsync("Test.First.speak");
        CallToolResult secondSpeak = await server.Client.CallToolAsync("Test.Second.speak");

        Assert.Multiple(() =>
        {
            Assert.That(
                extensionTools,
                Is.EquivalentTo(new[] { "Test.First.speak", "Test.First.sing", "Test.Second.speak" })
            );
            Assert.That(tools.Single(tool => tool.Name == "Test.First.speak").Description, Is.EqualTo("First voice."));
            Assert.That(Text(firstSpeak), Is.EqualTo("first"));
            Assert.That(Text(secondSpeak), Is.EqualTo("second"));
        });
    }

    [Test]
    public async Task A_name_that_starts_with_the_prefix_and_an_extension_without_a_package_are_listed_by_the_rule()
    {
        var carries = new TestToolExtension(
            [
                new McpToolDefinition("Test.Voice.speak", "Carries its prefix."),
                new McpToolDefinition("list_voices", "Lists voices."),
            ],
            _ => new(McpToolResult.Text("ok"))
        );
        var builtIn = new TestToolExtension(
            [new McpToolDefinition("undo", "Looks like a built-in tool.")],
            _ => new(McpToolResult.Text("extension undo")),
            name: "Local Tools"
        );
        await using InProcessAgentToolkitServer server = await StartAsync(
            TestExtensionProviders.Create(("Test.Voice", carries), (null, builtIn))
        );

        IList<McpClientTool> tools = await server.Client.ListToolsAsync();
        CallToolResult undo = await server.Client.CallToolAsync(
            "undo",
            new Dictionary<string, object?> { ["session"] = "none" }
        );

        Assert.Multiple(() =>
        {
            Assert.That(
                tools.Select(tool => tool.Name),
                Does.Contain("Test.Voice.speak").And.Contain("Test.Voice.list_voices").And.Contain("Local_Tools.undo")
            );
            Assert.That(tools.Select(tool => tool.Name), Does.Not.Contain("Test.Voice.Test.Voice.speak"));
            // The built-in tool of the same name is not shadowed: it still asks for a session.
            Assert.That(tools.Count(tool => tool.Name == "undo"), Is.EqualTo(1));
            Assert.That(Text(undo), Does.Not.Contain("extension undo"));
        });
    }

    [Test]
    public async Task A_name_that_is_too_long_with_its_prefix_is_skipped_and_logged()
    {
        var logger = new ListLogger();
        string prefix = new('p', 100);
        var extension = new TestToolExtension(
            [
                new McpToolDefinition(new string('n', 28), "Too long once prefixed."),
                new McpToolDefinition(new string('m', 27), "Just fits."),
            ],
            _ => new(McpToolResult.Text("ok"))
        );
        await using InProcessAgentToolkitServer server = await StartAsync(
            TestExtensionProviders.Create((prefix, extension)),
            logger
        );

        string[] names =
        [
            .. (await server.Client.ListToolsAsync())
                .Select(tool => tool.Name)
                .Where(name => name.StartsWith(prefix, StringComparison.Ordinal)),
        ];

        Assert.Multiple(() =>
        {
            Assert.That(names, Is.EqualTo(new[] { prefix + "." + new string('m', 27) }));
            Assert.That(logger.Messages, Has.Some.Contain("longer than 128"));
        });
    }

    [Test]
    public async Task Get_started_lists_the_extensions_that_offer_tools_with_their_line_and_tool_names()
    {
        var voice = new TestToolExtension(
            [new McpToolDefinition("speak", "Speaks the text."), new McpToolDefinition("list_voices", "Lists voices.")],
            _ => new(McpToolResult.Text("ok")),
            capabilities: "Synthesizes speech\nwith the installed voices and writes WAV audio and WebVTT cue timings."
        );
        var sprite = new TestToolExtension([new McpToolDefinition("pose", "Poses a sprite.")], _ =>
            new(McpToolResult.Text("ok"))
        );
        var nothing = new TestToolExtension(
            [],
            _ => new(McpToolResult.Text("ok")),
            capabilities: "Offers no tool, so it is not listed."
        );
        await using InProcessAgentToolkitServer baseline = await StartAsync(TestExtensionProviders.Create());
        await using InProcessAgentToolkitServer server = await StartAsync(
            TestExtensionProviders.Create(("Test.Voice", voice), ("Test.Sprite", sprite), ("Test.Nothing", nothing))
        );

        CallToolResult withoutExtensions = await baseline.Client.CallToolAsync("get_started");
        CallToolResult answer = await server.Client.CallToolAsync("get_started");
        GettingStartedResponse none = ToolResultReader.Read<GettingStartedResponse>(withoutExtensions).Value!;
        GettingStartedResponse guide = ToolResultReader.Read<GettingStartedResponse>(answer).Value!;
        JsonArray listed = JsonNode.Parse(Text(answer))!["value"]!["extensions"]!.AsArray();

        Assert.Multiple(() =>
        {
            // A server without extension tools answers as it did before: no extensions, and no extra sentence.
            Assert.That(
                JsonNode.Parse(Text(withoutExtensions))!["value"]!.AsObject().ContainsKey("extensions"),
                Is.False
            );
            Assert.That(none.Extensions, Is.Null);
            Assert.That(guide.Essentials, Has.Count.EqualTo(none.Essentials.Count + 1));
            Assert.That(guide.Essentials[^1], Does.Contain("extensions field"));
            Assert.That(
                guide.Extensions!.Select(extension => extension.Extension),
                Is.EqualTo(new[] { "Test.Voice", "Test.Sprite" })
            );
            Assert.That(
                guide.Extensions![0].Capabilities,
                Is.EqualTo("Synthesizes speech with the installed voices and writes WAV audio and WebVTT cue timings.")
            );
            Assert.That(guide.Extensions![0].Tools, Is.EqualTo(new[] { "Test.Voice.speak", "Test.Voice.list_voices" }));
            Assert.That(guide.Extensions![1].Capabilities, Is.Null);
            Assert.That(guide.Extensions![1].Tools, Is.EqualTo(new[] { "Test.Sprite.pose" }));
            // An extension without a line is listed by its tool names alone.
            Assert.That(listed[1]!.AsObject().ContainsKey("capabilities"), Is.False);
        });
    }

    private Task<InProcessAgentToolkitServer> StartAsync(ExtensionProvider provider, ILogger? logger = null)
    {
        var catalog = new ExtensionToolCatalog(
            provider,
            new HeadlessExtensionToolRunner(new HeadlessExtensionServices(provider, new RuntimeComponentManager())),
            logger ?? NullLogger.Instance
        );
        _disposables.Add(catalog);
        return InProcessAgentToolkitServer.StartAsync(_profile, services =>
            services.AddSingleton(new HeadlessExtensionTools(catalog))
        );
    }

    private static JsonElement Schema(string json) => JsonDocument.Parse(json).RootElement;

    private static string Text(CallToolResult result) =>
        string.Join("\n", result.Content.OfType<TextContentBlock>().Select(block => block.Text));

    private static string? ErrorCodeOf(CallToolResult result) =>
        JsonNode.Parse(Text(result))?["error"]?["code"]?.GetValue<string>();

    private sealed class BrokenToolListExtension : McpToolExtension
    {
        public override IReadOnlyList<McpToolDefinition> Tools => throw new InvalidOperationException("broken list");

        public override ValueTask<McpToolResult> InvokeAsync(McpToolCall call, CancellationToken cancellationToken) =>
            new(McpToolResult.Text("never"));
    }
}

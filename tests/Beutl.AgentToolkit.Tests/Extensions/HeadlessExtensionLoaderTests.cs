using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.Loader;
using Beutl.AgentToolkit.Tests.Helpers;
using Beutl.AgentToolkit.Tools;
using Beutl.RuntimeComponents;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Beutl.AgentToolkit.Tests.Extensions;

// The installed server loads the tool extensions of the packages a profile has installed, as Program.cs starts it, from
// real assemblies in a package folder.
[TestFixture]
public sealed class HeadlessExtensionLoaderTests
{
    private string _profile = null!;

    private string Markers => Path.Combine(_profile, "markers.txt");

    [SetUp]
    public void SetUp() => _profile = TestWorkspace.CreateDirectory();

    // A package whose exported tool inherits McpToolExtension through a base class in another of its assemblies. The tool's
    // own assembly need not name McpToolExtension, and the tool is offered all the same.
    [Test]
    public async Task A_tool_whose_base_class_is_in_another_assembly_of_its_package_is_offered()
    {
        string toolBase = TestExtensionPackages.Install(
            _profile,
            "Test.SplitTools",
            "SplitToolBase",
            """
            using System.Collections.Generic;
            using System.Threading;
            using System.Threading.Tasks;
            using Beutl.Extensibility;

            public abstract class SplitToolBase : McpToolExtension
            {
                public override IReadOnlyList<McpToolDefinition> Tools { get; } = new McpToolDefinition[] { new("split", "Inherited from another assembly.") };

                public override ValueTask<McpToolResult> InvokeAsync(McpToolCall call, CancellationToken cancellationToken)
                    => new(McpToolResult.Text("split"));
            }
            """
        );
        string tool = TestExtensionPackages.Compile(
            Path.GetDirectoryName(toolBase)!,
            "SplitTools",
            """
            using Beutl.Extensibility;

            [Export]
            public sealed class SplitTool : SplitToolBase
            {
            }
            """,
            toolBase
        );
        Assert.That(
            NamesType(tool, "McpToolExtension"),
            Is.False,
            "the tool's own assembly must not name McpToolExtension"
        );

        string[] listed;
        await using (InProcessAgentToolkitServer server = await InProcessAgentToolkitServer.StartAsync(_profile))
        {
            listed = [.. (await server.Client.ListToolsAsync()).Select(listedTool => listedTool.Name)];
        }

        Assert.That(listed, Does.Contain("Test.SplitTools.split"));
    }

    // The software that a tool needs comes from another extension of its package, as in the editor.
    [Test]
    public async Task A_tool_finds_the_software_that_its_package_registers()
    {
        TestExtensionPackages.Install(
            _profile,
            "Test.Software",
            "SoftwareTools",
            """
            using System.Collections.Generic;
            using System.Threading;
            using System.Threading.Tasks;
            using Beutl.Extensibility;
            using Beutl.RuntimeComponents;

            [Export]
            public sealed class ATool : McpToolExtension
            {
                private string _found = "nothing";

                public override void Load(IExtensionContext context)
                    => _found = ((RuntimeComponentManager)context.Services.GetService(typeof(RuntimeComponentManager))!).Find("software")!.Component.DisplayName;

                public override IReadOnlyList<McpToolDefinition> Tools { get; } = new McpToolDefinition[] { new("find", "Says what it found.") };

                public override ValueTask<McpToolResult> InvokeAsync(McpToolCall call, CancellationToken cancellationToken)
                    => new(McpToolResult.Text(_found + ":" + call.Services.TryGetService<RuntimeComponentManager>(out _)));
            }

            [Export]
            public sealed class SoftwareExtension : RuntimeComponentExtension
            {
                public override RuntimeComponent GetComponent() => new Software();
            }

            public sealed class Software : RuntimeComponent
            {
                public override string Id => "software";

                public override string DisplayName => "Some software";

                public override Task<RuntimeComponentInfo?> FindInstalledAsync(CancellationToken cancellationToken)
                    => Task.FromResult<RuntimeComponentInfo?>(null);

                public override Task InstallAsync(RuntimeComponentInstallContext context, CancellationToken cancellationToken)
                    => Task.CompletedTask;
            }
            """,
            typeof(RuntimeComponent).Assembly.Location
        );

        await using InProcessAgentToolkitServer server = await InProcessAgentToolkitServer.StartAsync(_profile);
        CallToolResult result = await server.Client.CallToolAsync("Test.Software.find");

        Assert.That(result.Content.OfType<TextContentBlock>().Single().Text, Is.EqualTo("Some software:True"));
    }

    private static bool NamesType(string assemblyPath, string typeName)
    {
        using FileStream stream = File.OpenRead(assemblyPath);
        using var peReader = new PEReader(stream);
        MetadataReader reader = peReader.GetMetadataReader();
        return reader.TypeReferences.Any(handle => reader.GetString(reader.GetTypeReference(handle).Name) == typeName);
    }

    [Test]
    public async Task Installed_packages_offer_their_tools_and_one_that_cannot_load_does_not_stop_the_others()
    {
        // A voice package, as an extension author ships it.
        TestExtensionPackages.Install(
            _profile,
            "Test.Voice",
            "VoiceExtension",
            $$"""
            using System.Collections.Generic;
            using System.IO;
            using System.Text.Json;
            using System.Threading;
            using System.Threading.Tasks;
            using Beutl.Extensibility;

            [Export]
            public sealed class VoiceToolExtension : McpToolExtension
            {
                public override string? Capabilities => "Synthesizes speech and writes WAV audio and WebVTT cue timings.";

                public override IReadOnlyList<McpToolDefinition> Tools { get; } = new McpToolDefinition[]
                {
                    new("speak", "Speaks the text.", JsonDocument.Parse("{\"type\":\"object\",\"properties\":{\"text\":{\"type\":\"string\"} } }").RootElement),
                    new("fail", "Reports an error.")
                };

                public override void Load(IExtensionContext context)
                    => File.AppendAllText({{Literal(
                Markers
            )}}, "load " + (context.Services.GetService(typeof(IExtensionProvider)) is not null) + "\n");

                public override void Unload(IExtensionContext context)
                    => File.AppendAllText({{Literal(Markers)}}, "unload\n");

                public override ValueTask<McpToolResult> InvokeAsync(McpToolCall call, CancellationToken cancellationToken)
                    => call.Name == "fail"
                        ? new(McpToolResult.Error("no voice"))
                        : new(McpToolResult.Text(call.Name + ":" + (call.EditorContext is null) + ":" + call.Arguments.GetProperty("text").GetString()));
            }

            // Offers tools too, but Beutl is not told to create it.
            public sealed class NotExported : McpToolExtension
            {
                public override IReadOnlyList<McpToolDefinition> Tools { get; } = new McpToolDefinition[] { new("hidden", "Never listed.") };

                public override ValueTask<McpToolResult> InvokeAsync(McpToolCall call, CancellationToken cancellationToken)
                    => new(McpToolResult.Text("hidden"));
            }
            """
        );

        // One extension of a package needs a type of the editor that this host does not have; its sibling does not.
        string missing = TestExtensionPackages.Compile(
            Path.Combine(_profile, "stubs"),
            "EditorOnly",
            "public interface IEditorOnly { }"
        );
        TestExtensionPackages.Install(
            _profile,
            "Test.NeedsEditor",
            "NeedsEditorExtension",
            """
            using System.Collections.Generic;
            using System.Threading;
            using System.Threading.Tasks;
            using Beutl.Extensibility;

            [Export]
            public sealed class UiBoundExtension : McpToolExtension, IEditorOnly
            {
                public override IReadOnlyList<McpToolDefinition> Tools { get; } = new McpToolDefinition[] { new("ui_bound", "Needs the editor's types.") };

                public override ValueTask<McpToolResult> InvokeAsync(McpToolCall call, CancellationToken cancellationToken)
                    => new(McpToolResult.Text("ui"));
            }

            [Export]
            public sealed class SiblingExtension : McpToolExtension
            {
                public override IReadOnlyList<McpToolDefinition> Tools { get; } = new McpToolDefinition[] { new("sibling", "Needs nothing of the editor.") };

                public override ValueTask<McpToolResult> InvokeAsync(McpToolCall call, CancellationToken cancellationToken)
                    => new(McpToolResult.Text("sibling"));
            }
            """,
            missing
        );

        // Extensions that throw as they are created or loaded, beside one that works.
        TestExtensionPackages.Install(
            _profile,
            "Test.Throws",
            "ThrowsExtension",
            $$"""
            using System;
            using System.Collections.Generic;
            using System.IO;
            using System.Threading;
            using System.Threading.Tasks;
            using Beutl.Extensibility;

            [Export]
            public sealed class ThrowsOnCreate : McpToolExtension
            {
                public ThrowsOnCreate() => throw new InvalidOperationException("cannot create");

                public override IReadOnlyList<McpToolDefinition> Tools { get; } = new McpToolDefinition[] { new("on_create", "Never listed.") };

                public override ValueTask<McpToolResult> InvokeAsync(McpToolCall call, CancellationToken cancellationToken)
                    => new(McpToolResult.Text("no"));
            }

            [Export]
            public sealed class ThrowsOnLoad : McpToolExtension
            {
                public override IReadOnlyList<McpToolDefinition> Tools { get; } = new McpToolDefinition[] { new("on_load", "Never listed.") };

                public override void Load(IExtensionContext context) => throw new InvalidOperationException("cannot load");

                public override void Unload(IExtensionContext context)
                    => File.AppendAllText({{Literal(Markers)}}, "rolled back\n");

                public override ValueTask<McpToolResult> InvokeAsync(McpToolCall call, CancellationToken cancellationToken)
                    => new(McpToolResult.Text("no"));
            }

            [Export]
            public sealed class Works : McpToolExtension
            {
                public override IReadOnlyList<McpToolDefinition> Tools { get; } = new McpToolDefinition[] { new("works", "Is listed.") };

                public override ValueTask<McpToolResult> InvokeAsync(McpToolCall call, CancellationToken cancellationToken)
                    => new(McpToolResult.Text("works"));
            }
            """
        );

        // A package for the editor alone, which never mentions McpToolExtension: its assembly loads, so that the types of a
        // project it adds resolve (HeadlessExtensionTypesTests), and nothing of it is created.
        TestExtensionPackages.Install(
            _profile,
            "Test.EditorOnly",
            "EditorOnlyPackage",
            $$"""
            using System.IO;
            using Beutl.Extensibility;

            [Export]
            public sealed class PlainExtension : Extension
            {
                public PlainExtension() => File.AppendAllText({{Literal(Markers)}}, "plain created\n");

                public override void Load(IExtensionContext context)
                    => File.AppendAllText({{Literal(Markers)}}, "plain load\n");
            }
            """
        );
        TestExtensionPackages.InstallCorrupt(_profile, "Test.Corrupt", "CorruptExtension");
        TestExtensionPackages.RegisterOnly(_profile, "Test.Gone");

        var logs = new ListLoggerProvider();
        string[] extensionTools;
        CallToolResult speak,
            fail;
        GettingStartedResponse guide;
        await using (
            InProcessAgentToolkitServer server = await InProcessAgentToolkitServer.StartAsync(_profile, services =>
                services.AddLogging(builder => builder.AddProvider(logs))
            )
        )
        {
            IList<McpClientTool> tools = await server.Client.ListToolsAsync();
            extensionTools =
            [
                .. tools
                    .Select(tool => tool.Name)
                    .Where(name => name.StartsWith("Test.", StringComparison.Ordinal))
                    .Order(StringComparer.Ordinal),
            ];
            speak = await server.Client.CallToolAsync(
                "Test.Voice.speak",
                new Dictionary<string, object?> { ["text"] = "hello" }
            );
            fail = await server.Client.CallToolAsync("Test.Voice.fail");
            guide = ToolResultReader
                .Read<GettingStartedResponse>(await server.Client.CallToolAsync("get_started"))
                .Value!;
        }

        string[] markers = File.Exists(Markers) ? File.ReadAllLines(Markers) : [];
        Assert.Multiple(() =>
        {
            Assert.That(
                extensionTools,
                Is.EqualTo(
                    new[] { "Test.NeedsEditor.sibling", "Test.Throws.works", "Test.Voice.fail", "Test.Voice.speak" }
                ),
                () => string.Join(Environment.NewLine, logs.Messages)
            );
            // The call reaches the extension in the package, with its arguments and without an editor.
            Assert.That(Text(speak), Is.EqualTo("speak:True:hello"));
            Assert.That(fail.IsError, Is.True);
            Assert.That(Text(fail), Is.EqualTo("no voice"));
            Assert.That(
                guide.Extensions!.Select(extension => extension.Extension),
                Is.EqualTo(new[] { "Test.NeedsEditor", "Test.Throws", "Test.Voice" })
            );
            Beutl.AgentToolkit.Extensions.ExtensionCapability voice = guide.Extensions!.Single(extension =>
                extension.Extension == "Test.Voice"
            );
            Assert.That(
                voice.Capabilities,
                Is.EqualTo("Synthesizes speech and writes WAV audio and WebVTT cue timings.")
            );
            Assert.That(voice.Tools, Is.EqualTo(new[] { "Test.Voice.speak", "Test.Voice.fail" }));
            // Loaded in the order of the package names, with the host's extensions to look up, and unloaded when the server
            // ends; an extension whose load failed is rolled back.
            Assert.That(markers, Is.EqualTo(new[] { "rolled back", "load True", "unload" }));
            // Each skipped package or extension is logged. A package that cannot hold a tool is loaded for its types, and none
            // of its extensions is created or loaded: that is for the editor.
            Assert.That(logs.Messages, Has.Some.Contain("Test.NeedsEditor").And.Contain("cannot load here"));
            Assert.That(logs.Messages, Has.Some.Contain("ThrowsOnCreate"));
            Assert.That(logs.Messages, Has.Some.Contain("ThrowsOnLoad").And.Contain("cannot load"));
            Assert.That(logs.Messages, Has.Some.Contain("Test.Corrupt"));
            Assert.That(
                AssemblyLoadContext
                    .All.SelectMany(context => context.Assemblies)
                    .Select(assembly => assembly.GetName().Name),
                Does.Contain("EditorOnlyPackage")
            );
        });
    }

    [Test]
    public async Task A_profile_without_packages_adds_no_tool_and_get_started_stays_as_it_was()
    {
        await using InProcessAgentToolkitServer server = await InProcessAgentToolkitServer.StartAsync(_profile);

        IList<McpClientTool> tools = await server.Client.ListToolsAsync();
        GettingStartedResponse guide = ToolResultReader
            .Read<GettingStartedResponse>(await server.Client.CallToolAsync("get_started"))
            .Value!;

        Assert.Multiple(() =>
        {
            Assert.That(tools.Select(tool => tool.Name), Has.None.Contain('.'));
            Assert.That(guide.Extensions, Is.Null);
        });
    }

    private static string Literal(string value) => System.Text.Json.JsonSerializer.Serialize(value);

    private static string Text(CallToolResult result) =>
        string.Join("\n", result.Content.OfType<TextContentBlock>().Select(block => block.Text));
}

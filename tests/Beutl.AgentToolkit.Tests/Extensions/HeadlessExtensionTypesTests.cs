using System.Runtime.Loader;
using System.Text.Json.Nodes;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Extensions;
using Beutl.AgentToolkit.Rendering;
using Beutl.AgentToolkit.Schema;
using Beutl.AgentToolkit.Sessions;
using Beutl.AgentToolkit.Tests.Helpers;
using Beutl.AgentToolkit.Tools;
using Beutl.Api.Services;
using Beutl.Graphics.Shapes;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Beutl.AgentToolkit.Tests.Extensions;

// The installed server loads the assemblies of every installed extension package, with tools or not, so that the objects a
// project holds of one are read as what they are: a drawable of an extension that adds no tool is no longer a fallback that
// draws nothing. A package that cannot load here is named by open_project instead of being called not installed.
[TestFixture]
public sealed class HeadlessExtensionTypesTests
{
    private const string Text = "Hello";

    private string _profile = null!;

    [SetUp]
    public void SetUp() => _profile = TestWorkspace.CreateDirectory();

    [Test]
    public void Library_formats_map_each_library_base_type()
    {
        System.Reflection.MethodInfo findFormats = typeof(HeadlessExtensionLoader).GetMethod(
            "FindLibraryFormats",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static
        )!;

        Assert.Multiple(() =>
        {
            Assert.That(findFormats, Is.Not.Null);
            Assert.That(
                findFormats.Invoke(null, [typeof(Beutl.Graphics.Drawable)]),
                Is.EqualTo(new[] { KnownLibraryItemFormats.Drawable, KnownLibraryItemFormats.EngineObject })
            );
            Assert.That(
                findFormats.Invoke(null, [typeof(Beutl.Audio.Sound)]),
                Is.EqualTo(new[] { KnownLibraryItemFormats.Sound, KnownLibraryItemFormats.EngineObject })
            );
            Assert.That(
                findFormats.Invoke(null, [typeof(Beutl.Graphics.Effects.FilterEffect)]),
                Is.EqualTo(new[] { KnownLibraryItemFormats.FilterEffect })
            );
            Assert.That(
                findFormats.Invoke(null, [typeof(Beutl.Audio.Effects.AudioEffect)]),
                Is.EqualTo(new[] { KnownLibraryItemFormats.AudioEffect })
            );
            Assert.That(
                findFormats.Invoke(null, [typeof(Beutl.Graphics.Transformation.Transform)]),
                Is.EqualTo(new[] { KnownLibraryItemFormats.Transform })
            );
            Assert.That(
                findFormats.Invoke(null, [typeof(Beutl.Media.Brush)]),
                Is.EqualTo(new[] { KnownLibraryItemFormats.Brush })
            );
            Assert.That(
                findFormats.Invoke(null, [typeof(Beutl.Media.Geometry)]),
                Is.EqualTo(new[] { KnownLibraryItemFormats.Geometry })
            );
            Assert.That(
                findFormats.Invoke(null, [typeof(Beutl.Graphics.Transitions.ClipTransition)]),
                Is.EqualTo(new[] { KnownLibraryItemFormats.ClipTransition })
            );
            Assert.That(
                findFormats.Invoke(null, [typeof(Beutl.Animation.Easings.Easing)]),
                Is.EqualTo(new[] { KnownLibraryItemFormats.Easing })
            );
            Assert.That(
                findFormats.Invoke(null, [typeof(Beutl.Media.Pen)]),
                Is.EqualTo(new[] { KnownLibraryItemFormats.Pen })
            );
            Assert.That(
                findFormats.Invoke(null, [typeof(Beutl.Engine.EngineObject)]),
                Is.EqualTo(new[] { KnownLibraryItemFormats.EngineObject })
            );
            Assert.That(findFormats.Invoke(null, [typeof(string)]), Is.Empty);
        });
    }

    [Test]
    public async Task A_package_without_library_types_loads_without_registering_items()
    {
        const string assembly = "TypesTestPlain";
        TestExtensionPackages.Install(
            _profile,
            "Test.Plain",
            assembly,
            "public sealed class PlainType { }",
            BeutlReferences()
        );

        await using InProcessAgentToolkitServer server = await InProcessAgentToolkitServer.StartAsync(_profile);
        IInstalledExtensionPackages packages = server.Services.GetRequiredService<IInstalledExtensionPackages>();

        Assert.That(packages.Packages.Single().LoadFailure, Is.Null);
    }

    [Test]
    public async Task Throwing_constructors_and_internal_helpers_do_not_break_schema_or_effect_discovery()
    {
        const string assembly = "TypesTestDescribeFailures";
        InstallCharacterPackage(
            "Test.DescribeFailures",
            assembly,
            """
            public sealed class ThrowingDrawable : TextBlock
            {
                public ThrowingDrawable() => throw new System.InvalidOperationException("needs the editor");
            }

            public sealed class ThrowingEffect : Beutl.Graphics.Effects.FilterEffect
            {
                public ThrowingEffect() => throw new System.InvalidOperationException("needs the editor");

                public override Resource ToResource(Beutl.Composition.CompositionContext context) => new Resource();

                public new sealed class Resource : Beutl.Graphics.Effects.FilterEffect.Resource
                {
                    protected override void ApplyTo(Beutl.Graphics.Effects.FilterEffectContext context) { }
                }
            }

            internal sealed class HiddenDrawable : TextBlock
            {
                public HiddenDrawable() => ScanProperties<HiddenDrawable>();
            }
            """
        );

        await using InProcessAgentToolkitServer server = await InProcessAgentToolkitServer.StartAsync(_profile);
        CapabilitySchema schema = (await CallAsync<CapabilitySchema>(server, "get_schema", new())).Value!;
        ListEffectsResponse effects = (await CallAsync<ListEffectsResponse>(server, "list_effects", new())).Value!;
        IInstalledExtensionPackages packages = server.Services.GetRequiredService<IInstalledExtensionPackages>();
        TypeDescriptor drawable = schema.Types.Single(type => type.Type == "FakeCharacters.ThrowingDrawable");
        TypeDescriptor effect = schema.Types.Single(type => type.Type == "FakeCharacters.ThrowingEffect");

        Assert.Multiple(() =>
        {
            Assert.That(packages.Packages.Single().LoadFailure, Is.Null);
            Assert.That(drawable.Properties, Is.Empty);
            Assert.That(drawable.BaseFields, Is.Empty);
            Assert.That(effect.Properties, Is.Empty);
            Assert.That(effects.Effects.Select(item => item.Discriminator), Does.Contain(effect.Discriminator));
            Assert.That(schema.Types.Select(type => type.Type), Has.None.EqualTo("FakeCharacters.HiddenDrawable"));
        });
    }

    [Test]
    public async Task A_drawable_of_a_package_without_tools_opens_without_incidents_draws_and_round_trips()
    {
        // An extension that only adds a drawable, as PSD characters and focus lines do: no McpToolExtension in it.
        const string assembly = "TypesTestCharacters";
        InstallCharacterPackage("Test.Characters", assembly);
        string typeName = $"[{assembly}]FakeCharacters:CharacterDrawable";
        (string projectPath, string[] elementPaths) = CreateProject(typeName);

        await using InProcessAgentToolkitServer server = await InProcessAgentToolkitServer.StartAsync(_profile);
        CollectGarbage();
        OpenProjectResponse opened = (
            await CallAsync<OpenProjectResponse>(server, "open_project", new() { ["path"] = projectPath })
        ).Value!;
        string still = Path.Combine(Path.GetDirectoryName(projectPath)!, "still.png");
        RenderStillResponse rendered = (
            await CallAsync<RenderStillResponse>(
                server,
                "render_still",
                new() { ["outputPath"] = still, ["timeSeconds"] = 0.0 }
            )
        ).Value!;
        await CallAsync<SaveProjectResponse>(server, "save_project", new());
        InstalledExtensionPackage package = server
            .Services.GetRequiredService<IInstalledExtensionPackages>()
            .Packages.Single();

        JsonObject saved = JsonNode.Parse(File.ReadAllText(elementPaths[0]))!.AsObject()["Objects"]!.AsArray()[
            0
        ]!.AsObject();
        Assert.Multiple(() =>
        {
            // Neither a TypeNotFound incident nor the warning that an extension is missing.
            Assert.That(opened.RecoveryIncidents, Is.Empty);
            Assert.That(opened.Warnings, Is.Empty);
            // The object is its own type and draws its text; a fallback would draw nothing.
            Assert.That(rendered.VisibilityAnalysis!.VisiblePixels, Is.GreaterThan(0));
            // It is written back as what it is, with the member that only that type has.
            Assert.That(saved["$type"]!.GetValue<string>(), Is.EqualTo(typeName));
            Assert.That(saved["Pose"]?.GetValue<int>(), Is.EqualTo(3));
            Assert.That(
                AssemblyLoadContext
                    .All.SelectMany(context => context.Assemblies)
                    .Select(loaded => loaded.GetName().Name),
                Does.Contain(assembly)
            );
            // The host lists the package as loaded, with the assembly its types are written with.
            Assert.That(package.Name, Is.EqualTo("Test.Characters"));
            Assert.That(package.LoadFailure, Is.Null);
            Assert.That(package.Assemblies, Is.EqualTo(new[] { assembly }));
        });
    }

    [Test]
    public async Task A_package_without_tools_has_its_library_types_described_by_get_schema_without_running_its_extensions()
    {
        // An extension that only adds library types, as extensions without agent tools do. Its Load needs the editor,
        // which the host does not have, so it must not run there.
        const string assembly = "TypesTestSchema";
        string markers = Path.Combine(_profile, "markers.txt");
        TestExtensionPackages.Install(
            _profile,
            "Test.Schema",
            assembly,
            $$"""
            using System.IO;
            using Beutl;
            using Beutl.Animation.Easings;
            using Beutl.Composition;
            using Beutl.Engine;
            using Beutl.Extensibility;
            using Beutl.Graphics.Effects;
            using Beutl.Graphics.Shapes;

            namespace FakeCharacters;

            public sealed class CharacterDrawable : TextBlock
            {
                public CharacterDrawable() => ScanProperties<CharacterDrawable>();

                public IProperty<int> Pose { get; } = Property.CreateValue(0);
            }

            public sealed class CharacterEffect : FilterEffect
            {
                public CharacterEffect() => ScanProperties<CharacterEffect>();

                public override Resource ToResource(CompositionContext context) => new Resource();

                public new sealed class Resource : FilterEffect.Resource
                {
                    protected override void ApplyTo(FilterEffectContext context) { }
                }
            }

            public sealed class CharacterEasing : Easing
            {
                public override float Ease(float progress) => progress;
            }

            public abstract class HelperDrawable : TextBlock
            {
            }

            [Export]
            public sealed class EditorOnlyExtension : Extension
            {
                public override void Load(IExtensionContext context)
                {
                    File.AppendAllText({{Literal(markers)}}, "load\n");
                    throw new System.InvalidOperationException("needs the editor");
                }
            }
            """,
            BeutlReferences()
        );

        await using InProcessAgentToolkitServer server = await InProcessAgentToolkitServer.StartAsync(_profile);
        CapabilitySchema schema = (
            await CallAsync<CapabilitySchema>(server, "get_schema", new() { ["includeProperties"] = false })
        ).Value!;
        CapabilitySchema detailedSchema = (
            await CallAsync<CapabilitySchema>(server, "get_schema", new() { ["includeProperties"] = true })
        ).Value!;
        ListEffectsResponse effects = (
            await CallAsync<ListEffectsResponse>(server, "list_effects", new() { ["includePropertyNames"] = false })
        ).Value!;

        TypeDescriptor drawable = schema.Types.Single(type => type.Type == "FakeCharacters.CharacterDrawable");
        TypeDescriptor detailedDrawable = detailedSchema.Types.Single(type =>
            type.Type == "FakeCharacters.CharacterDrawable"
        );
        TypeDescriptor effect = schema.Types.Single(type => type.Type == "FakeCharacters.CharacterEffect");
        TypeDescriptor easing = schema.Types.Single(type => type.Type == "FakeCharacters.CharacterEasing");
        IInstalledExtensionPackages packages = server.Services.GetRequiredService<IInstalledExtensionPackages>();

        Assert.Multiple(() =>
        {
            Assert.That(
                File.Exists(markers),
                Is.False,
                "the extension's Load is for the editor and does not run in the host"
            );
            Assert.That(packages.Packages.Single().LoadFailure, Is.Null);
            Assert.That(drawable.Discriminator, Is.EqualTo($"[{assembly}]FakeCharacters:CharacterDrawable"));
            Assert.That(drawable.Category, Is.EqualTo(KnownLibraryItemFormats.Drawable));
            Assert.That(detailedDrawable.Properties.Select(property => property.Name), Does.Contain("Pose"));
            Assert.That(effect.Discriminator, Is.EqualTo($"[{assembly}]FakeCharacters:CharacterEffect"));
            Assert.That(effect.Category, Is.EqualTo(KnownLibraryItemFormats.FilterEffect));
            Assert.That(easing.Category, Is.EqualTo(KnownLibraryItemFormats.Easing));
            Assert.That(schema.Types.Select(type => type.Type), Has.None.EqualTo("FakeCharacters.HelperDrawable"));
            Assert.That(effects.Effects.Select(item => item.Discriminator), Does.Contain(effect.Discriminator));
        });
    }

    [Test]
    public async Task A_tool_that_cannot_be_created_costs_the_tool_and_not_the_types_of_its_package()
    {
        const string assembly = "TypesTestToolFails";
        InstallCharacterPackage(
            "Test.ToolFails",
            assembly,
            """

            [Export]
            public sealed class ThrowsOnCreate : McpToolExtension
            {
                public ThrowsOnCreate() => throw new System.InvalidOperationException("cannot create");

                public override System.Collections.Generic.IReadOnlyList<McpToolDefinition> Tools { get; } = new McpToolDefinition[] { new("never", "Never listed.") };

                public override System.Threading.Tasks.ValueTask<McpToolResult> InvokeAsync(McpToolCall call, System.Threading.CancellationToken cancellationToken)
                    => new(McpToolResult.Text("no"));
            }
            """
        );
        (string projectPath, _) = CreateProject($"[{assembly}]FakeCharacters:CharacterDrawable");

        await using InProcessAgentToolkitServer server = await InProcessAgentToolkitServer.StartAsync(_profile);
        IList<McpClientTool> tools = await server.Client.ListToolsAsync();
        CollectGarbage();
        OpenProjectResponse opened = (
            await CallAsync<OpenProjectResponse>(server, "open_project", new() { ["path"] = projectPath })
        ).Value!;

        Assert.Multiple(() =>
        {
            Assert.That(tools.Select(tool => tool.Name), Has.None.StartWith("Test.ToolFails."));
            Assert.That(opened.RecoveryIncidents, Is.Empty);
            Assert.That(opened.Warnings, Is.Empty);
        });
    }

    [Test]
    public async Task A_package_that_cannot_load_is_named_instead_of_being_called_not_installed()
    {
        // One built for a Beutl that has an API this one lacks, which the installer would not have left in the editor
        // either, and one whose assembly is damaged.
        string stubs = Path.Combine(_profile, "stubs");
        string newer = TestExtensionPackages.Compile(
            stubs,
            "Beutl.Utilities",
            "namespace Beutl.Utilities { public class NotInHost { } }"
        );
        TestExtensionPackages.Install(
            _profile,
            "Test.Newer",
            "TypesTestNewer",
            "public class Uses { public System.Type Type = typeof(Beutl.Utilities.NotInHost); }",
            newer
        );
        TestExtensionPackages.InstallCorrupt(_profile, "Test.Damaged", "TypesTestDamaged");
        // A third package that loads and holds none of the project's types.
        InstallCharacterPackage("Test.Fine", "TypesTestFine");
        (string onlyUnloaded, _) = CreateProject(
            "[TypesTestNewer]TypesTestNewer:Thing",
            "[TypesTestDamaged]Damaged:Thing",
            "[TypesTestNewer]TypesTestNewer:Other"
        );
        (string mixed, _) = CreateProject(
            "[TypesTestNewer]TypesTestNewer:Thing",
            "[Missing.Assembly]Missing.Namespace:Thing"
        );
        (string missingOnly, _) = CreateProject("[Missing.Assembly]Missing.Namespace:Thing");

        await using InProcessAgentToolkitServer server = await InProcessAgentToolkitServer.StartAsync(_profile);
        OpenProjectResponse failedOnly = (
            await CallAsync<OpenProjectResponse>(server, "open_project", new() { ["path"] = onlyUnloaded })
        ).Value!;
        OpenProjectResponse both = (
            await CallAsync<OpenProjectResponse>(server, "open_project", new() { ["path"] = mixed })
        ).Value!;
        OpenProjectResponse absent = (
            await CallAsync<OpenProjectResponse>(server, "open_project", new() { ["path"] = missingOnly })
        ).Value!;
        IReadOnlyList<InstalledExtensionPackage> packages = server
            .Services.GetRequiredService<IInstalledExtensionPackages>()
            .Packages;

        Assert.Multiple(() =>
        {
            Assert.That(
                packages.Where(package => package.LoadFailure is not null).Select(package => package.Name),
                Is.EquivalentTo(new[] { "Test.Newer", "Test.Damaged" })
            );
            Assert.That(
                packages.Single(package => package.Name == "Test.Newer").Assemblies,
                Is.EqualTo(new[] { "TypesTestNewer" })
            );
            Assert.That(packages.Single(package => package.Name == "Test.Fine").LoadFailure, Is.Null);

            // Every object is of an installed package that did not load: the warning names each package, with how many
            // objects are its, and does not say that an extension is not installed.
            Assert.That(failedOnly.RecoveryIncidents, Has.Count.EqualTo(3));
            Assert.That(failedOnly.Warnings, Has.Count.EqualTo(1));
            Assert.That(
                failedOnly.Warnings[0],
                Does.Contain("Test.Newer 1.0.0 (2 object(s);")
                    .And.Contain("Test.Damaged 1.0.0 (1 object(s);")
                    .And.Contain("Beutl.Utilities.NotInHost")
                    .And.Not.Contain("not installed")
                    .And.Not.Contain("Test.Fine")
            );

            // Some are of a package that did not load and some of none installed: the old warning stays for those, and a
            // second one names the package.
            Assert.That(both.RecoveryIncidents, Has.Count.EqualTo(2));
            Assert.That(both.Warnings, Has.Count.EqualTo(2));
            Assert.That(
                both.Warnings[0],
                Does.Contain("an extension that is not installed").And.Not.Contain("Test.Newer")
            );
            Assert.That(
                both.Warnings[1],
                Does.Contain("Test.Newer 1.0.0 (1 object(s);").And.Not.Contain("Test.Damaged")
            );

            // A package that did not load, which holds none of the types, is not named.
            Assert.That(absent.Warnings, Has.Count.EqualTo(1));
            Assert.That(
                absent.Warnings[0],
                Does.Contain("an extension that is not installed").And.Not.Contain("Test.")
            );
        });
    }

    // The project of one scene with an element for each type name, which holds a TextBlock written as that type, which is how a
    // project made with the editor holds a drawable of an extension. The test process never loads those types itself.
    private static (string ProjectPath, string[] ElementPaths) CreateProject(params string[] typeNames)
    {
        string projectPath = Path.Combine(TestWorkspace.CreateDirectory(), "types.bep");
        Project project = ProjectOperations.CreateProject(
            new ProjectCreateOptions(projectPath, 320, 180, new Rational(30), TimeSpan.FromSeconds(1))
        );
        Scene scene = project.Items.OfType<Scene>().Single();
        var elements = new List<Element>();
        for (int i = 0; i < typeNames.Length; i++)
        {
            var element = new Element
            {
                Name = { Value = $"Character {i}" },
                Length = { Value = MediaTime.FromSeconds(1) },
                Uri = new Uri(Path.Combine(Path.GetDirectoryName(scene.Uri!.LocalPath)!, $"character{i}.belm")),
            };
            element.AddObject(new TextBlock { Text = { Value = Text }, Size = { Value = 80 } });
            scene.Children.Add(element);
            elements.Add(element);
        }

        ProjectOperations.Save(project);

        string[] elementPaths = [.. elements.Select(element => element.Uri!.LocalPath)];
        for (int i = 0; i < typeNames.Length; i++)
        {
            JsonObject elementJson = JsonNode.Parse(File.ReadAllText(elementPaths[i]))!.AsObject();
            JsonObject objectJson = elementJson["Objects"]!.AsArray()[0]!.AsObject();
            objectJson["$type"] = typeNames[i];
            objectJson["Pose"] = 3;
            File.WriteAllText(elementPaths[i], elementJson.ToJsonString());
        }

        return (projectPath, elementPaths);
    }

    // A package whose one drawable is a text block with a member of its own, and no extension of any kind.
    // extras is more source of the same namespace, such as a tool that cannot be created.
    private void InstallCharacterPackage(string id, string assembly, string extras = "")
    {
        TestExtensionPackages.Install(
            _profile,
            id,
            assembly,
            $$"""
            using Beutl;
            using Beutl.Engine;
            using Beutl.Extensibility;
            using Beutl.Graphics.Shapes;

            namespace FakeCharacters;

            public sealed class CharacterDrawable : TextBlock
            {
                public CharacterDrawable() => ScanProperties<CharacterDrawable>();

                public IProperty<int> Pose { get; } = Property.CreateValue(0);
            }
            {{extras}}
            """,
            BeutlReferences()
        );
    }

    // The profile lists a package whose folder is gone: the warning names it and says so.
    [Test]
    public async Task A_package_whose_folder_is_gone_is_named_with_why()
    {
        TestExtensionPackages.RegisterOnly(_profile, "Test.Gone");
        (string projectPath, _) = CreateProject("[Test.Gone]Test.Gone:Thing");

        await using InProcessAgentToolkitServer server = await InProcessAgentToolkitServer.StartAsync(_profile);
        OpenProjectResponse opened = (
            await CallAsync<OpenProjectResponse>(server, "open_project", new() { ["path"] = projectPath })
        ).Value!;

        Assert.Multiple(() =>
        {
            Assert.That(opened.RecoveryIncidents, Has.Count.EqualTo(1));
            Assert.That(opened.Warnings, Has.Count.EqualTo(1));
            Assert.That(
                opened.Warnings[0],
                Does.Contain("Test.Gone 1.0.0 (1 object(s); its files are not in the profile's packages folder)")
                    .And.Not.Contain("not installed")
            );
        });
    }

    // Every incident is of a package that did not load, but a newer Beutl saved the project and may have left members this
    // one does not know, which make no incident: the warning that says so stays, beside the one that names the package.
    [Test]
    public async Task A_project_a_newer_Beutl_saved_keeps_its_warning_beside_the_package_it_names()
    {
        string stubs = Path.Combine(_profile, "stubs");
        string newer = TestExtensionPackages.Compile(
            stubs,
            "Beutl.Utilities",
            "namespace Beutl.Utilities { public class NotInHost { } }"
        );
        TestExtensionPackages.Install(
            _profile,
            "Test.Newer",
            "TypesTestNewer",
            "public class Uses { public System.Type Type = typeof(Beutl.Utilities.NotInHost); }",
            newer
        );
        (string projectPath, _) = CreateProject("[TypesTestNewer]TypesTestNewer:Thing");
        JsonObject root = JsonNode.Parse(File.ReadAllText(projectPath))!.AsObject();
        root["appVersion"] = "99.0.0";
        File.WriteAllText(projectPath, root.ToJsonString());

        await using InProcessAgentToolkitServer server = await InProcessAgentToolkitServer.StartAsync(_profile);
        OpenProjectResponse opened = (
            await CallAsync<OpenProjectResponse>(server, "open_project", new() { ["path"] = projectPath })
        ).Value!;

        Assert.Multiple(() =>
        {
            Assert.That(opened.LastSavedWith, Is.EqualTo("99.0.0"));
            Assert.That(opened.RecoveryIncidents, Has.Count.EqualTo(1));
            Assert.That(opened.Warnings, Has.Some.Contain("newer version of Beutl"));
            Assert.That(opened.Warnings, Has.Some.Contain("Test.Newer 1.0.0 (1 object(s);"));
        });
    }

    [Test]
    public async Task A_type_that_cannot_load_here_is_recovered_as_before_and_its_package_is_named()
    {
        // One drawable of a package needs a type of the editor that this host does not have; its sibling does not.
        const string assembly = "TypesTestUiBound";
        string stubs = TestExtensionPackages.Compile(
            Path.Combine(_profile, "stubs"),
            "EditorOnly",
            "public interface IEditorOnly { }"
        );
        TestExtensionPackages.Install(
            _profile,
            "Test.UiBound",
            assembly,
            $$"""
            using Beutl;
            using Beutl.Engine;
            using Beutl.Graphics.Shapes;

            namespace FakeCharacters;

            public sealed class UiBoundDrawable : TextBlock, IEditorOnly
            {
                public UiBoundDrawable() => ScanProperties<UiBoundDrawable>();
            }

            public sealed class CharacterDrawable : TextBlock
            {
                public CharacterDrawable() => ScanProperties<CharacterDrawable>();

                public IProperty<int> Pose { get; } = Property.CreateValue(0);
            }
            """,
            [.. BeutlReferences(), stubs]
        );
        (string projectPath, _) = CreateProject(
            $"[{assembly}]FakeCharacters:UiBoundDrawable",
            $"[{assembly}]FakeCharacters:CharacterDrawable"
        );

        await using InProcessAgentToolkitServer server = await InProcessAgentToolkitServer.StartAsync(_profile);
        OpenProjectResponse opened = (
            await CallAsync<OpenProjectResponse>(server, "open_project", new() { ["path"] = projectPath })
        ).Value!;
        RenderStillResponse rendered = (
            await CallAsync<RenderStillResponse>(
                server,
                "render_still",
                new()
                {
                    ["outputPath"] = Path.Combine(Path.GetDirectoryName(projectPath)!, "still.png"),
                    ["timeSeconds"] = 0.5,
                }
            )
        ).Value!;

        Assert.Multiple(() =>
        {
            // The type that needs the editor is kept as data, as it was, and its sibling is its own type. The package is
            // installed and loaded, so the warning names it and does not say that it is not installed.
            Assert.That(opened.RecoveryIncidents, Has.Count.EqualTo(1));
            Assert.That(opened.RecoveryIncidents[0].ElementFile, Is.EqualTo("character0.belm"));
            Assert.That(opened.RecoveryIncidents[0].Reason, Is.EqualTo("TypeNotFound"));
            Assert.That(opened.Warnings, Has.Count.EqualTo(1));
            Assert.That(
                opened.Warnings[0],
                Does.Contain("Test.UiBound 1.0.0 (1 object(s);").And.Not.Contain("not installed")
            );
            // The render of the active element reports once that it left that object out, naming the package.
            Assert.That(
                rendered.Warnings.Where(static warning => warning.StartsWith("The render left out")),
                Has.Exactly(1).Contains("Test.UiBound 1.0.0 (1 object(s);")
            );
            Assert.That(
                rendered.Warnings.Where(static warning => warning.StartsWith("The render left out")),
                Has.None.Contains("not installed")
            );
        });
    }

    [Test]
    public async Task A_host_that_does_not_report_its_packages_says_what_it_always_did()
    {
        // The editor's host registers the shared tools without the installed server's loader, so it has no packages to report.
        (string projectPath, _) = CreateProject("[Missing.Assembly]Missing.Namespace:Thing");

        await using InProcessAgentToolkitServer server = await InProcessAgentToolkitServer.StartAsync(
            _profile,
            services => services.RemoveAll<IInstalledExtensionPackages>()
        );
        OpenProjectResponse opened = (
            await CallAsync<OpenProjectResponse>(server, "open_project", new() { ["path"] = projectPath })
        ).Value!;

        Assert.Multiple(() =>
        {
            Assert.That(server.Services.GetService<IInstalledExtensionPackages>(), Is.Null);
            Assert.That(opened.RecoveryIncidents, Has.Count.EqualTo(1));
            Assert.That(opened.Warnings, Has.Count.EqualTo(1));
            Assert.That(opened.Warnings[0], Does.Contain("an extension that is not installed"));
        });
    }

    // A collectible load context that nothing refers to is unloaded, and the types of its assemblies stop resolving. The
    // server keeps the contexts of its packages, which this proves by collecting before a project is opened.
    private static void CollectGarbage()
    {
        for (int i = 0; i < 3; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
    }

    // What a drawable of an extension is compiled against: the assemblies of Beutl that this process runs.
    private static string[] BeutlReferences()
    {
        return
        [
            .. AppDomain
                .CurrentDomain.GetAssemblies()
                .Where(assembly =>
                    !assembly.IsDynamic
                    && assembly.Location.Length > 0
                    && AssemblyLoadContext.GetLoadContext(assembly) == AssemblyLoadContext.Default
                )
                .Select(assembly => assembly.Location),
        ];
    }

    private static async Task<ToolResult<T>> CallAsync<T>(
        InProcessAgentToolkitServer server,
        string tool,
        Dictionary<string, object?> arguments
    )
    {
        CallToolResult result = await server.Client.CallToolAsync(tool, arguments);
        ToolResult<T> read = ToolResultReader.Read<T>(result);
        Assert.That(read.IsSuccess, Is.True, () => $"{tool}: {read.Error?.Message}");
        return read;
    }

    private static string Literal(string value) => System.Text.Json.JsonSerializer.Serialize(value);
}

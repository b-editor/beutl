using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Extensions;
using Beutl.AgentToolkit.Installation;
using Beutl.AgentToolkit.Live;
using Beutl.AgentToolkit.Schema;
using Beutl.AgentToolkit.Sessions;
using Beutl.AgentToolkit.Tests.Helpers;
using Beutl.AgentToolkit.Tools;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.Shapes;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using ModelContextProtocol.Server;

namespace Beutl.AgentToolkit.Tests.Tools;

// get_started describes the ways of making visuals (HTML clips, Beutl elements, extensions) without ranking them, and what comes
// first follows the project: the HTML clip workflow for an empty one, the Elements it holds for one that has some.
public sealed class GetStartedGuideTests
{
    // Clients refuse answers of tens of thousands of characters; the answer with a project of hundreds of Elements stays below this.
    private const int MaxAnswerCharacters = 26_000;

    private Beutl.Services.LibraryService _library = null!;

    [SetUp]
    public void SetUpLibrary() => _library = TypeRegistration.CreateLibraryService();

    [TearDown]
    public void DisposeLibrary() => _library.Dispose();

    [Test]
    public void An_empty_project_starts_with_the_options_and_the_html_clip_workflow()
    {
        using var session = new AgentToolkitTestSession(new Scene(1280, 720, "Brand teaser"));

        GettingStartedResponse response = GetStarted(session);

        string[] opening = [GettingStartedGuide.Options, .. GettingStartedGuide.HtmlClips];
        Assert.Multiple(() =>
        {
            Assert.That(response.Project, Is.Not.Null);
            Assert.That(response.Project!.ElementCount, Is.Zero);
            Assert.That(response.Project.Elements, Is.Empty);
            Assert.That(response.Project.Size, Is.EqualTo("1280x720"));
            Assert.That(response.Essentials.Take(opening.Length), Is.EqualTo(opening));
            Assert.That(response.Essentials, Does.Not.Contain(GettingStartedGuide.NoProject));
        });
    }

    [Test]
    public void A_project_with_elements_starts_with_how_to_edit_them_and_lists_them()
    {
        var scene = new Scene(1920, 1080, "Brand teaser");
        Element title = AddElement(scene, "Title", 1, 3, 4, new TextBlock { Text = { Value = "Arkor\nteaser" } });
        Element backdrop = AddElement(scene, "Backdrop", 0, 8, 0,
            new HtmlClip { Source = { Value = HtmlSource.Open("/tmp/intro.html") }, ClipId = { Value = "intro" } });
        scene.Inputs.Add(new SceneInput { Name = { Value = "Accent" } });
        using var session = new AgentToolkitTestSession(scene);

        GettingStartedResponse response = GetStarted(session);

        List<string> essentials = [.. response.Essentials];
        int mechanics = essentials.FindIndex(item => item.Contains("list_instances", StringComparison.Ordinal));
        string[] opening = [GettingStartedGuide.Options, .. GettingStartedGuide.ExistingElements];
        Assert.Multiple(() =>
        {
            Assert.That(response.Project!.ElementCount, Is.EqualTo(2));
            Assert.That(response.Project.OmittedElements, Is.Zero);
            Assert.That(response.Project.SceneInputs, Is.EqualTo(new[] { "Accent" }));
            // By start time, with what each holds and the Id an Id-based patch needs.
            Assert.That(response.Project.Elements[0], Does.StartWith("Backdrop | 0-8 s | row 0 | HtmlClip intro.html#intro | Id " + backdrop.Id.Value));
            Assert.That(response.Project.Elements[1], Is.EqualTo($"Title | 1-4 s | row 4 | TextBlock \"Arkor teaser\" | Id {title.Id.Value}"));
            Assert.That(essentials.Take(opening.Length), Is.EqualTo(opening));
            Assert.That(mechanics, Is.GreaterThan(1));
            Assert.That(essentials.IndexOf(GettingStartedGuide.HtmlClips[0]), Is.GreaterThan(mechanics),
                "the HTML clip workflow is still there, after the mechanics");
        });
    }

    // Nothing is hidden or ranked: whichever comes first, an agent is told everything the other order tells.
    [Test]
    public void The_same_guidance_is_there_whether_the_project_is_empty_or_not()
    {
        using var empty = new AgentToolkitTestSession(new Scene(1280, 720, "Empty"));
        var scene = new Scene(1280, 720, "Filled");
        AddElement(scene, "Title", 0, 2, 0, new TextBlock());
        using var filled = new AgentToolkitTestSession(scene);

        string[] inEmpty = [.. GetStarted(empty).Essentials];
        string[] inFilled = [.. GetStarted(filled).Essentials];

        Assert.That(inFilled, Is.EquivalentTo(inEmpty));
        Assert.That(inFilled, Is.Not.EqualTo(inEmpty));
    }

    [Test]
    public void Without_a_scene_the_answer_has_no_project_and_says_where_it_will_appear()
    {
        var query = new QueryTools(new AgentSessionManager(), new SchemaGenerator(_library), TestFonts.Manager);

        ToolResult<GettingStartedResponse> result = query.GetStarted();
        JsonObject json = JsonSerializer.SerializeToNode(result, ToolResultExtensions.ToolSerializerOptions)!["value"]!.AsObject();

        List<string> essentials = [.. result.Value!.Essentials];
        Assert.Multiple(() =>
        {
            Assert.That(result.Value.Project, Is.Null);
            Assert.That(json.ContainsKey("project"), Is.False);
            Assert.That(essentials[0], Is.EqualTo(GettingStartedGuide.Options));
            Assert.That(essentials[1], Is.EqualTo(GettingStartedGuide.HtmlClips[0]));
            Assert.That(essentials, Does.Contain(GettingStartedGuide.NoProject));
        });
    }

    [Test]
    public void A_scene_that_cannot_be_read_does_not_fail_the_answer()
    {
        var manager = new AgentSessionManager();
        manager.UseRequestTarget(() => throw new InvalidOperationException("No such scene."));
        var query = new QueryTools(manager, new SchemaGenerator(_library), TestFonts.Manager);

        ToolResult<GettingStartedResponse> result = query.GetStarted();

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        Assert.That(result.Value!.Project, Is.Null);
    }

    [Test]
    public void A_project_of_hundreds_of_elements_keeps_the_answer_a_size_clients_show()
    {
        var scene = new Scene(1920, 1080, "Big");
        for (int i = 0; i < 500; i++)
        {
            AddElement(scene, $"Element number {i} with a name of some length", i * 0.01, 1, i % 40,
                new TextBlock { Text = { Value = $"A caption of some length, number {i}, for the line" } });
        }

        using var session = new AgentToolkitTestSession(scene);
        ToolResult<GettingStartedResponse> result = CreateQuery(session).GetStarted();
        string json = JsonSerializer.Serialize(result, ToolResultExtensions.ToolSerializerOptions);

        Assert.Multiple(() =>
        {
            Assert.That(result.Value!.Project!.ElementCount, Is.EqualTo(500));
            Assert.That(result.Value.Project.Elements, Has.Count.EqualTo(GettingStartedGuide.MaxElements));
            Assert.That(result.Value.Project.OmittedElements, Is.EqualTo(500 - GettingStartedGuide.MaxElements));
            Assert.That(json.Length, Is.LessThan(MaxAnswerCharacters), $"the answer is {json.Length} characters");
        });
    }

    [Test]
    public void Installed_extensions_are_listed_one_entry_each_and_one_sentence_says_what_they_are_for()
    {
        ExtensionCapability[] installed =
        [
            new("Test.Voice", "Synthesizes speech and writes WAV audio and WebVTT cue timings.", ["Test.Voice.speak"]),
            new("Test.Sprite", null, ["Test.Sprite.pose"])
        ];
        var with = new QueryTools(new AgentSessionManager(), new SchemaGenerator(_library), TestFonts.Manager,
            extensionCapabilities: new FixedCapabilities(installed));
        var without = new QueryTools(new AgentSessionManager(), new SchemaGenerator(_library), TestFonts.Manager);

        GettingStartedResponse listed = with.GetStarted().Value!;
        GettingStartedResponse none = without.GetStarted().Value!;

        Assert.Multiple(() =>
        {
            Assert.That(listed.Extensions!.Select(extension => extension.Extension), Is.EqualTo(new[] { "Test.Voice", "Test.Sprite" }));
            Assert.That(listed.Extensions![0].Capabilities, Does.Contain("WebVTT"));
            Assert.That(listed.Essentials[^1], Is.EqualTo(GettingStartedGuide.ExtensionsPresent));
            Assert.That(none.Extensions, Is.Null);
            Assert.That(none.Essentials, Does.Not.Contain(GettingStartedGuide.ExtensionsPresent));
            // The options name the extensions among the ways, and the sentence says where their lines are.
            Assert.That(GettingStartedGuide.Options, Does.Contain("extensions"));
            Assert.That(GettingStartedGuide.ExtensionsPresent, Does.Contain("extensions field"));
        });
    }

    // The text shows an Id-based patch for editing in place; it has to be one that works.
    [Test]
    public void The_patch_the_text_shows_for_editing_in_place_moves_an_element()
    {
        var scene = new Scene(1280, 720, "Scene");
        Element title = AddElement(scene, "Title", 1, 3, 4, new TextBlock { Text = { Value = "Hello" } });
        using var session = new AgentToolkitTestSession(scene);
        string text = GettingStartedGuide.ExistingElements[0];
        int start = text.IndexOf("{\"Elements\"", StringComparison.Ordinal);
        int end = text.IndexOf(" to start it at 3.5 seconds", StringComparison.Ordinal);
        Assert.That(start, Is.GreaterThanOrEqualTo(0));
        Assert.That(end, Is.GreaterThan(start));
        var patch = (JsonObject)JsonNode.Parse(text[start..end].Replace("<element id>", title.Id.Value.ToString()))!;

        ToolResult<ApplyEditResponse> result = session.CreateEditTools().ApplyEdit(patch: patch, schemaVersion: SchemaVersion.Current);

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        Assert.That(title.Start.Value.ToSeconds(), Is.EqualTo(3.5).Within(1e-6));
    }

    // The guidance says what a person keeps editing and what each way leaves them, as facts. The text on the ways of making visuals
    // orders none of them, and names none as the one to use (the text on how a tool works is not what is meant: it has to say what a
    // call needs).
    [Test]
    public void The_guidance_says_what_a_person_can_edit_as_facts_and_orders_no_way()
    {
        using var session = new AgentToolkitTestSession(new Scene(1280, 720, "Brand teaser"));
        string essentials = string.Join('\n', GetStarted(session).Essentials);
        string ways = string.Join('\n', [GettingStartedGuide.Options, .. GettingStartedGuide.HtmlClips]);

        Assert.Multiple(() =>
        {
            Assert.That(essentials, Does.Contain("A Beutl project is what a person keeps editing after the export"));
            Assert.That(essentials, Does.Contain("move, trim, restack and adjust Elements on the timeline"));
            Assert.That(essentials, Does.Contain("What a person can edit there is what is an Element"));
            Assert.That(essentials, Does.Contain("A page is one Element, so what it draws inside changes only when someone edits the HTML or its variables"));
            Assert.That(essentials, Does.Contain("can be moved, trimmed and restacked only as a whole"));
            Assert.That(essentials, Does.Contain("such as a title, a logo, a caption or a diagram, can be edited on the timeline when it is a clip of its own"));
            Assert.That(essentials, Does.Contain("moves, trims, layer changes and variable values back into the HTML"));
            Assert.That(essentials, Does.Contain("get_examples(name: \"insert-html-composition\")"), "and where the single step is shown");
            // The old routine is not described any more.
            Assert.That(essentials, Does.Not.Contain("empty ClipId"));
            // Facts, not rules: no word that orders, and no way named as the one to use.
            Assert.That(Regex.IsMatch(ways, @"\b(must|should|always|never|prefer|ought)\b", RegexOptions.IgnoreCase), Is.False);
            Assert.That(ways, Does.Not.Contain("use compositions").IgnoreCase);
            Assert.That(ways, Does.Not.Contain("use a composition").IgnoreCase);
        });
    }

    [Test]
    public void The_html_clip_example_adds_an_element_that_draws_the_page()
    {
        var example = new SchemaGenerator(_library).GenerateExamples(nameFilter: "insert-html-clip").Single();
        string page = Path.Combine(TestWorkspace.CreateDirectory(), "page.html");
        File.WriteAllText(page, "<!doctype html><title>page</title>");
        var patch = (JsonObject)example.Patch.DeepClone();
        patch["Elements"]![0]!["Objects"]![0]![nameof(HtmlClip.Source)] = page;
        var scene = new Scene(1280, 720, "Scene");
        using var session = new AgentToolkitTestSession(scene);

        ToolResult<ApplyEditResponse> result = session.CreateEditTools().ApplyEdit(patch: patch, schemaVersion: SchemaVersion.Current);

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        Element added = scene.Children.Single();
        HtmlClip clip = added.Objects.OfType<HtmlClip>().Single();
        Assert.Multiple(() =>
        {
            Assert.That(clip.Source.Value!.Uri.LocalPath, Is.EqualTo(page));
            Assert.That(clip.ClipId.Value, Is.Null);
            Assert.That(added.Length.Value.ToSeconds(), Is.EqualTo(4));
            Assert.That(new SchemaGenerator(_library).ListExamples(typeFilter: nameof(HtmlClip)).Select(summary => summary.Name),
                Does.Contain("insert-html-clip"));
        });
    }

    // A long name is cut at its limit, and the cut never keeps the space before it, wherever the limit falls between words.
    [TestCase(39)]
    [TestCase(40)]
    public void A_long_name_is_cut_at_its_limit_without_the_space_before_the_cut(int letters)
    {
        var scene = new Scene(1280, 720, "Cut");
        string word = new('a', letters);
        AddElement(scene, word + " tail", 0, 2, 0, new TextBlock());
        using var session = new AgentToolkitTestSession(scene);

        string line = GetStarted(session).Project!.Elements.Single();

        Assert.That(line, Does.StartWith(word + "... | 0-2 s |"));
    }

    [Test]
    public void A_live_call_can_name_the_scene_get_started_summarizes()
    {
        Assert.Multiple(() =>
        {
            Assert.That(AgentHostSceneRouting.SceneOptional, Does.Contain("get_started"));
            Assert.That(AgentHostSceneRouting.SceneRequired, Does.Not.Contain("get_started"));
        });
    }

    [Test]
    public void The_server_instructions_name_the_ways_and_point_to_get_started()
    {
        var options = new McpServerOptions();

        LiveMcpBroker.CreateForProfile(TestWorkspace.CreateDirectory()).ConfigureServer(options);

        Assert.That(options.ServerInstructions, Does.Contain("HTML clips").And.Contain("get_started"));
    }

    // The ways are described, never ranked: no bundled skill or agent tells an agent not to write HTML. The references of
    // film-craft are HyperFrames' own words and are left as they were.
    [Test]
    public void No_bundled_skill_or_agent_tells_an_agent_not_to_write_html()
    {
        var forbids = new Regex(@"(?i)\b(never|do not|don't|must not|avoid)\b[^.\n]*\b(HTML|GSAP)\b");

        AgentToolkitAsset[] guidance = BundledAgentToolkitAssets.Load()
            .Where(asset => asset.RelativePath.EndsWith("SKILL.md", StringComparison.Ordinal) || asset.Kind == AgentToolkitAssetKind.Subagent)
            .ToArray();

        Assert.That(guidance, Is.Not.Empty);
        Assert.Multiple(() =>
        {
            foreach (AgentToolkitAsset asset in guidance)
            {
                Assert.That(forbids.Match(asset.Content).Value, Is.Empty, asset.RelativePath);
            }
        });
    }

    private static Element AddElement(Scene scene, string name, double start, double length, int row, params EngineObject[] objects)
    {
        var element = new Element
        {
            Name = { Value = name },
            Start = { Value = MediaTime.FromSeconds(start) },
            Length = { Value = MediaTime.FromSeconds(length) },
            ZIndex = { Value = row }
        };
        foreach (EngineObject obj in objects)
        {
            element.AddObject(obj);
        }

        scene.Children.Add(element);
        return element;
    }

    private QueryTools CreateQuery(AgentToolkitTestSession session)
        => new(session.CreateManager(), new SchemaGenerator(_library), TestFonts.Manager);

    private GettingStartedResponse GetStarted(AgentToolkitTestSession session)
    {
        ToolResult<GettingStartedResponse> result = CreateQuery(session).GetStarted();
        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        return result.Value!;
    }

    private sealed class FixedCapabilities(IReadOnlyList<ExtensionCapability> capabilities) : IExtensionCapabilitySource
    {
        public IReadOnlyList<ExtensionCapability> GetCapabilities() => capabilities;
    }
}

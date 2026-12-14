using System.Reflection;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Schema;
using Beutl.AgentToolkit.Tests.Helpers;
using Beutl.AgentToolkit.Tools;
using Beutl.Audio;
using Beutl.Audio.Effects;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Shapes;
using Beutl.Media;
using Beutl.ProjectSystem;
using ModelContextProtocol.Server;

namespace Beutl.AgentToolkit.Tests.Tools;

public sealed class SearchElementsTests
{
    private Beutl.Services.LibraryService _library = null!;

    [SetUp]
    public void SetUpLibrary() => _library = TypeRegistration.CreateLibraryService();

    [TearDown]
    public void DisposeLibrary() => _library.Dispose();

    [Test]
    public void Search_elements_tool_is_registered_read_only()
    {
        McpServerToolAttribute attribute = typeof(QueryTools)
            .GetMethod(nameof(QueryTools.SearchElements))!
            .GetCustomAttribute<McpServerToolAttribute>()!;

        Assert.Multiple(() =>
        {
            Assert.That(attribute.Name, Is.EqualTo("search_elements"));
            Assert.That(attribute.ReadOnly, Is.True);
        });
    }

    [Test]
    public void No_filters_returns_every_element_in_scene_order()
    {
        using var session = new AgentToolkitTestSession(CreateStandardScene());
        QueryTools tools = CreateTools(session);

        ToolResult<SearchElementsResponse> result = tools.SearchElements();

        AssertSuccess(result);
        Assert.Multiple(() =>
        {
            Assert.That(result.Value!.SchemaVersion, Is.EqualTo(SchemaVersion.Current));
            Assert.That(result.Value.TotalMatches, Is.EqualTo(6));
            Assert.That(result.Value.Limit, Is.EqualTo(50));
            Assert.That(result.Value.Offset, Is.EqualTo(0));
            Assert.That(result.Value.Truncated, Is.False);
            Assert.That(Names(result), Is.EqualTo(new[]
            {
                "Title Intro", "Lower Caption", "Backdrop", "Voice Over", "Nested Group", "Outro Card"
            }));
            // Search annotations stay out of an unfiltered result.
            Assert.That(result.Value.Elements.All(element => element.MatchedTexts is null), Is.True);
            Assert.That(result.Value.Elements.All(element => element.MatchedEffectTypes is null), Is.True);
        });
    }

    [Test]
    public void Name_contains_is_a_case_insensitive_substring_of_the_element_name()
    {
        using var session = new AgentToolkitTestSession(CreateStandardScene());
        QueryTools tools = CreateTools(session);

        AssertNames(tools.SearchElements(nameContains: "caption"), "Lower Caption");
        AssertNames(tools.SearchElements(nameContains: "INTRO"), "Title Intro");
        AssertNames(tools.SearchElements(nameContains: "oUtRo"), "Outro Card");
        AssertNames(tools.SearchElements(nameContains: "  "),
            "Title Intro", "Lower Caption", "Backdrop", "Voice Over", "Nested Group", "Outro Card");
    }

    [Test]
    public void Text_contains_matches_direct_and_nested_text_blocks_case_insensitively()
    {
        using var session = new AgentToolkitTestSession(CreateStandardScene());
        QueryTools tools = CreateTools(session);

        ToolResult<SearchElementsResponse> hello = tools.SearchElements(textContains: "hello");
        AssertNames(hello, "Title Intro", "Lower Caption", "Nested Group");
        Assert.Multiple(() =>
        {
            Assert.That(hello.Value!.Elements[0].MatchedTexts, Is.EqualTo(new[] { "Hello World" }));
            Assert.That(hello.Value.Elements[1].MatchedTexts, Is.EqualTo(new[] { "hello again caption" }));
            Assert.That(hello.Value.Elements[2].MatchedTexts, Is.EqualTo(new[] { "Nested HELLO deep" }));
        });

        AssertNames(tools.SearchElements(textContains: "HELLO WORLD"), "Title Intro");
        AssertNames(tools.SearchElements(textContains: "goodbye"), "Outro Card");
    }

    [Test]
    public void Matched_text_snippets_are_truncated()
    {
        var scene = new Scene(640, 360, "Search");
        Element element = CreateElement("Long Text", 0, 5, 0,
            new TextBlock { Text = { Value = new string('a', 200) } });
        scene.Children.Add(element);
        using var session = new AgentToolkitTestSession(scene);
        QueryTools tools = CreateTools(session);

        ToolResult<SearchElementsResponse> result = tools.SearchElements(textContains: "aaa");

        AssertSuccess(result);
        string snippet = result.Value!.Elements.Single().MatchedTexts!.Single();
        Assert.Multiple(() =>
        {
            Assert.That(snippet, Has.Length.EqualTo(161));
            Assert.That(snippet, Does.EndWith("…"));
            Assert.That(snippet[..160], Is.EqualTo(new string('a', 160)));
        });
    }

    [Test]
    public void Object_type_matches_simple_name_case_insensitively_including_nested_drawables()
    {
        using var session = new AgentToolkitTestSession(CreateStandardScene());
        QueryTools tools = CreateTools(session);

        AssertNames(tools.SearchElements(objectType: "textblock"),
            "Title Intro", "Lower Caption", "Nested Group", "Outro Card");
        AssertNames(tools.SearchElements(objectType: "RectShape"), "Backdrop");
        AssertNames(tools.SearchElements(objectType: "SourceSound"), "Voice Over");
    }

    [Test]
    public void Object_type_matches_full_name_and_discriminator()
    {
        using var session = new AgentToolkitTestSession(CreateStandardScene());
        QueryTools tools = CreateTools(session);

        AssertNames(tools.SearchElements(objectType: typeof(RectShape).FullName), "Backdrop");
        AssertNames(tools.SearchElements(objectType: IdentityHelper.WriteDiscriminator(typeof(RectShape))), "Backdrop");
        AssertNames(tools.SearchElements(objectType: IdentityHelper.WriteDiscriminator(typeof(TextBlock)).ToLowerInvariant()),
            "Title Intro", "Lower Caption", "Nested Group", "Outro Card");
    }

    [Test]
    public void Object_type_categories_match_drawables_sounds_and_any_object()
    {
        using var session = new AgentToolkitTestSession(CreateStandardScene());
        QueryTools tools = CreateTools(session);

        AssertNames(tools.SearchElements(objectType: "Drawable"),
            "Title Intro", "Lower Caption", "Backdrop", "Nested Group", "Outro Card");
        AssertNames(tools.SearchElements(objectType: "sound"), "Voice Over");
        AssertNames(tools.SearchElements(objectType: "EngineObject"),
            "Title Intro", "Lower Caption", "Backdrop", "Voice Over", "Nested Group", "Outro Card");
    }

    [Test]
    public void Effect_type_matches_a_filter_effect_inside_the_chain()
    {
        using var session = new AgentToolkitTestSession(CreateStandardScene());
        QueryTools tools = CreateTools(session);

        ToolResult<SearchElementsResponse> blur = tools.SearchElements(effectType: "blur");

        AssertNames(blur, "Title Intro");
        Assert.Multiple(() =>
        {
            Assert.That(blur.Value!.Elements.Single().MatchedEffectTypes, Is.EqualTo(new[] { "Blur" }));
            Assert.That(blur.Value.Elements.Single().MatchedTexts, Is.Null);
        });
        AssertNames(tools.SearchElements(effectType: IdentityHelper.WriteDiscriminator(typeof(Blur))), "Title Intro");
        AssertNames(tools.SearchElements(effectType: typeof(Blur).FullName), "Title Intro");
    }

    [Test]
    public void Effect_type_matches_an_audio_effect_on_a_sound()
    {
        using var session = new AgentToolkitTestSession(CreateStandardScene());
        QueryTools tools = CreateTools(session);

        ToolResult<SearchElementsResponse> equalizer = tools.SearchElements(effectType: "EqualizerEffect");

        AssertNames(equalizer, "Voice Over");
        Assert.That(equalizer.Value!.Elements.Single().MatchedEffectTypes, Is.EqualTo(new[] { "EqualizerEffect" }));
        AssertNames(tools.SearchElements(effectType: IdentityHelper.WriteDiscriminator(typeof(EqualizerEffect))), "Voice Over");
    }

    [Test]
    public void Effect_type_categories_match_filter_and_audio_effects()
    {
        using var session = new AgentToolkitTestSession(CreateStandardScene());
        QueryTools tools = CreateTools(session);

        AssertNames(tools.SearchElements(effectType: "FilterEffect"),
            "Title Intro", "Lower Caption", "Backdrop", "Nested Group", "Outro Card");
        AssertNames(tools.SearchElements(effectType: "AudioEffect"), "Voice Over");
    }

    [Test]
    public void Z_index_exact_and_range_filters_by_layer()
    {
        using var session = new AgentToolkitTestSession(CreateStandardScene());
        QueryTools tools = CreateTools(session);

        AssertNames(tools.SearchElements(zIndex: 3), "Title Intro", "Outro Card");
        AssertNames(tools.SearchElements(minZIndex: 1, maxZIndex: 3),
            "Title Intro", "Lower Caption", "Nested Group", "Outro Card");
        AssertNames(tools.SearchElements(minZIndex: 3), "Title Intro", "Voice Over", "Outro Card");
        AssertNames(tools.SearchElements(maxZIndex: 1), "Lower Caption", "Backdrop");
        // An exact layer outside the range is an intersection, so it matches nothing.
        AssertNames(tools.SearchElements(zIndex: 5, maxZIndex: 3));
    }

    [Test]
    public void At_time_keeps_elements_active_with_inclusive_start_and_exclusive_end()
    {
        using var session = new AgentToolkitTestSession(CreateStandardScene());
        QueryTools tools = CreateTools(session);

        // Title Intro spans [0, 4): active at 0, not at its end 4.
        AssertNames(tools.SearchElements(atTimeSeconds: 0), "Title Intro");
        AssertNames(tools.SearchElements(atTimeSeconds: 2), "Title Intro", "Lower Caption", "Backdrop");
        AssertNames(tools.SearchElements(atTimeSeconds: 4), "Lower Caption", "Backdrop", "Voice Over");
        // Outro Card starts at 6: active at its start instant.
        AssertNames(tools.SearchElements(atTimeSeconds: 6), "Backdrop", "Outro Card");
        AssertNames(tools.SearchElements(atTimeSeconds: 100));
    }

    [Test]
    public void Time_window_keeps_elements_overlapping_the_window()
    {
        using var session = new AgentToolkitTestSession(CreateStandardScene());
        QueryTools tools = CreateTools(session);

        // Voice Over ends exactly at the window start (5), so it only touches the window.
        AssertNames(tools.SearchElements(fromSeconds: 5, toSeconds: 7), "Lower Caption", "Backdrop", "Outro Card");
        AssertNames(tools.SearchElements(fromSeconds: 9), "Nested Group", "Outro Card");
        AssertNames(tools.SearchElements(toSeconds: 1), "Title Intro");
        // A zero-width window overlaps nothing.
        AssertNames(tools.SearchElements(fromSeconds: 2, toSeconds: 2));
    }

    [Test]
    public void Time_filters_use_scene_relative_times_on_trimmed_scenes()
    {
        var scene = new Scene(640, 360, "Search")
        {
            Start = { Value = MediaTime.FromSeconds(30) },
            Duration = { Value = MediaTime.FromSeconds(5) },
        };
        scene.Children.Add(CreateElement("Clip", 32, 2, 0, new TextBlock { Text = { Value = "Hi" } }));
        using var session = new AgentToolkitTestSession(scene);
        QueryTools tools = CreateTools(session);

        // Scene-relative 3s is timeline 33s (inside the clip); relative 1s is 31s (before it).
        AssertNames(tools.SearchElements(atTimeSeconds: 3), "Clip");
        AssertNames(tools.SearchElements(atTimeSeconds: 1));
        AssertNames(tools.SearchElements(fromSeconds: 1, toSeconds: 2.5), "Clip");
    }

    [Test]
    public void Combined_filters_intersect()
    {
        using var session = new AgentToolkitTestSession(CreateStandardScene());
        QueryTools tools = CreateTools(session);

        AssertNames(
            tools.SearchElements(textContains: "hello", minZIndex: 1, maxZIndex: 3, fromSeconds: 0, toSeconds: 5),
            "Title Intro", "Lower Caption");
        AssertNames(
            tools.SearchElements(objectType: "TextBlock", nameContains: "card", zIndex: 3),
            "Outro Card");
        AssertNames(tools.SearchElements(effectType: "Blur", atTimeSeconds: 1), "Title Intro");
        AssertNames(tools.SearchElements(effectType: "Blur", atTimeSeconds: 5));
        AssertNames(tools.SearchElements(nameContains: "caption", objectType: "RectShape"));
    }

    [Test]
    public void Results_match_the_document_summary_shape()
    {
        using var session = new AgentToolkitTestSession(CreateStandardScene());
        QueryTools tools = CreateTools(session);

        ElementSummary summary = tools.ReadDocumentSummary().Value!.Elements[0];
        ElementSummary found = tools.SearchElements(nameContains: "Title").Value!.Elements.Single();

        Assert.Multiple(() =>
        {
            Assert.That(found.Id, Is.EqualTo(summary.Id));
            Assert.That(found.Name, Is.EqualTo("Title Intro"));
            Assert.That(found.Start, Is.EqualTo(summary.Start));
            Assert.That(found.Length, Is.EqualTo(summary.Length));
            Assert.That(found.ZIndex, Is.EqualTo(3));
            Assert.That(found.Objects.Single().Type, Is.EqualTo(typeof(TextBlock).FullName));
            Assert.That(found.Objects.Single().Discriminator,
                Is.EqualTo(IdentityHelper.WriteDiscriminator(typeof(TextBlock))));
            Assert.That(found.Objects.Single().EffectProperties, Does.Contain(nameof(Drawable.FilterEffect)));
        });
    }

    [Test]
    public void Limit_defaults_to_50_and_offset_pages_through_matches()
    {
        using var session = new AgentToolkitTestSession(CreateNumberedScene(60));
        QueryTools tools = CreateTools(session);

        ToolResult<SearchElementsResponse> first = tools.SearchElements();
        AssertSuccess(first);
        Assert.Multiple(() =>
        {
            Assert.That(first.Value!.TotalMatches, Is.EqualTo(60));
            Assert.That(first.Value.Limit, Is.EqualTo(50));
            Assert.That(first.Value.Elements, Has.Count.EqualTo(50));
            Assert.That(first.Value.Truncated, Is.True);
            Assert.That(first.Value.Elements[0].Name, Is.EqualTo("Item00"));
            Assert.That(first.Value.Elements[^1].Name, Is.EqualTo("Item49"));
        });

        ToolResult<SearchElementsResponse> second = tools.SearchElements(limit: 10, offset: 10);
        AssertSuccess(second);
        Assert.Multiple(() =>
        {
            Assert.That(second.Value!.TotalMatches, Is.EqualTo(60));
            Assert.That(second.Value.Elements, Has.Count.EqualTo(10));
            Assert.That(second.Value.Truncated, Is.True);
            Assert.That(second.Value.Elements[0].Name, Is.EqualTo("Item10"));
            Assert.That(second.Value.Elements[^1].Name, Is.EqualTo("Item19"));
        });
    }

    [Test]
    public void Limit_is_capped_at_200_and_total_matches_survives_paging()
    {
        using var session = new AgentToolkitTestSession(CreateNumberedScene(60));
        QueryTools tools = CreateTools(session);

        ToolResult<SearchElementsResponse> tail = tools.SearchElements(limit: 500, offset: 55);
        AssertSuccess(tail);
        Assert.Multiple(() =>
        {
            Assert.That(tail.Value!.Limit, Is.EqualTo(200));
            Assert.That(tail.Value.TotalMatches, Is.EqualTo(60));
            Assert.That(tail.Value.Elements, Has.Count.EqualTo(5));
            Assert.That(tail.Value.Truncated, Is.False);
            Assert.That(Names(tail), Is.EqualTo(new[] { "Item55", "Item56", "Item57", "Item58", "Item59" }));
        });

        ToolResult<SearchElementsResponse> pastEnd = tools.SearchElements(limit: 10, offset: 60);
        AssertSuccess(pastEnd);
        Assert.Multiple(() =>
        {
            Assert.That(pastEnd.Value!.TotalMatches, Is.EqualTo(60));
            Assert.That(pastEnd.Value.Elements, Is.Empty);
            Assert.That(pastEnd.Value.Truncated, Is.False);
        });

        ToolResult<SearchElementsResponse> zero = tools.SearchElements(limit: 0);
        AssertSuccess(zero);
        Assert.Multiple(() =>
        {
            Assert.That(zero.Value!.Limit, Is.EqualTo(0));
            Assert.That(zero.Value.TotalMatches, Is.EqualTo(60));
            Assert.That(zero.Value.Elements, Is.Empty);
            Assert.That(zero.Value.Truncated, Is.True);
        });
    }

    [Test]
    public void Empty_results_are_a_successful_empty_page()
    {
        using var session = new AgentToolkitTestSession(CreateStandardScene());
        QueryTools tools = CreateTools(session);

        ToolResult<SearchElementsResponse> result = tools.SearchElements(nameContains: "no such element");

        AssertSuccess(result);
        Assert.Multiple(() =>
        {
            Assert.That(result.Value!.TotalMatches, Is.EqualTo(0));
            Assert.That(result.Value.Elements, Is.Empty);
            Assert.That(result.Value.Truncated, Is.False);
        });
    }

    [Test]
    public void Empty_scene_returns_no_matches()
    {
        using var session = new AgentToolkitTestSession(new Scene(640, 360, "Search"));
        QueryTools tools = CreateTools(session);

        ToolResult<SearchElementsResponse> result = tools.SearchElements(textContains: "anything");

        AssertSuccess(result);
        Assert.That(result.Value!.TotalMatches, Is.EqualTo(0));
        Assert.That(result.Value.Elements, Is.Empty);
    }

    [TestCase("limit")]
    [TestCase("offset")]
    [TestCase("layerRange")]
    [TestCase("negativeTime")]
    [TestCase("invertedWindow")]
    [TestCase("nanTime")]
    public void Invalid_inputs_are_rejected(string which)
    {
        using var session = new AgentToolkitTestSession(CreateStandardScene());
        QueryTools tools = CreateTools(session);

        ToolResult<SearchElementsResponse> result = which switch
        {
            "limit" => tools.SearchElements(limit: -1),
            "offset" => tools.SearchElements(offset: -1),
            "layerRange" => tools.SearchElements(minZIndex: 5, maxZIndex: 1),
            "negativeTime" => tools.SearchElements(atTimeSeconds: -1),
            "invertedWindow" => tools.SearchElements(fromSeconds: 5, toSeconds: 1),
            "nanTime" => tools.SearchElements(atTimeSeconds: double.NaN),
            _ => throw new ArgumentOutOfRangeException(nameof(which)),
        };

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.False);
            Assert.That(result.Error!.Code, Is.EqualTo(ErrorCode.ValidationRejected));
        });
    }

    private QueryTools CreateTools(AgentToolkitTestSession session)
        => new(session.CreateManager(), new SchemaGenerator(_library), TestFonts.Manager);

    private static void AssertSuccess(ToolResult<SearchElementsResponse> result)
        => Assert.That(result.IsSuccess, Is.True, result.Error?.Message);

    private static void AssertNames(ToolResult<SearchElementsResponse> result, params string[] expectedNames)
    {
        AssertSuccess(result);
        Assert.Multiple(() =>
        {
            Assert.That(Names(result), Is.EqualTo(expectedNames));
            Assert.That(result.Value!.TotalMatches, Is.EqualTo(expectedNames.Length));
        });
    }

    private static string[] Names(ToolResult<SearchElementsResponse> result)
        => result.Value!.Elements.Select(element => element.Name).ToArray();

    // Title Intro [0,4) z3 "Hello World" + Blur; Lower Caption [2,6) z1 "hello again caption";
    // Backdrop [1,7) z0 RectShape; Voice Over [3,5) z5 SourceSound + EqualizerEffect;
    // Nested Group [8,10) z2 group containing "Nested HELLO deep"; Outro Card [6,10) z3 "Goodbye".
    private static Scene CreateStandardScene()
    {
        var scene = new Scene(640, 360, "Search");

        var title = new TextBlock
        {
            Name = { Value = "TitleText" },
            Text = { Value = "Hello World" },
            FilterEffect = { Value = new FilterEffectGroup { Children = { new Blur() } } },
        };
        scene.Children.Add(CreateElement("Title Intro", 0, 4, 3, title));

        var caption = new TextBlock { Name = { Value = "Caption" }, Text = { Value = "hello again caption" } };
        scene.Children.Add(CreateElement("Lower Caption", 2, 4, 1, caption));

        var backdrop = new RectShape { Name = { Value = "BackdropRect" } };
        scene.Children.Add(CreateElement("Backdrop", 1, 6, 0, backdrop));

        var voice = new SourceSound { Name = { Value = "Voice" } };
        voice.Effect.Value = new AudioEffectGroup { Children = { new EqualizerEffect() } };
        scene.Children.Add(CreateElement("Voice Over", 3, 2, 5, voice));

        var nestedGroup = new DrawableGroup { Name = { Value = "Group" } };
        nestedGroup.Children.Add(new TextBlock { Name = { Value = "Nested" }, Text = { Value = "Nested HELLO deep" } });
        scene.Children.Add(CreateElement("Nested Group", 8, 2, 2, nestedGroup));

        var outro = new TextBlock { Name = { Value = "OutroText" }, Text = { Value = "Goodbye" } };
        scene.Children.Add(CreateElement("Outro Card", 6, 4, 3, outro));

        return scene;
    }

    private static Scene CreateNumberedScene(int count)
    {
        var scene = new Scene(640, 360, "Search");
        for (int index = 0; index < count; index++)
        {
            scene.Children.Add(CreateElement($"Item{index:D2}", index, 1, 0, new RectShape()));
        }

        return scene;
    }

    private static Element CreateElement(string name, double startSeconds, double lengthSeconds, int zIndex, params EngineObject[] objects)
    {
        var element = new Element
        {
            Name = { Value = name },
            Start = { Value = MediaTime.FromSeconds(startSeconds) },
            Length = { Value = MediaTime.FromSeconds(lengthSeconds) },
            ZIndex = { Value = zIndex },
            Uri = new Uri(Path.Combine(TestContext.CurrentContext.WorkDirectory, $"{Guid.NewGuid():N}.belm")),
        };
        foreach (EngineObject obj in objects)
        {
            element.AddObject(obj);
        }

        return element;
    }
}

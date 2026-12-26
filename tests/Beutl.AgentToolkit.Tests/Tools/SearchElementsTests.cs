using System.Text.Json;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Schema;
using Beutl.AgentToolkit.Tests.Helpers;
using Beutl.AgentToolkit.Tools;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Shapes;
using Beutl.ProjectSystem;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Beutl.AgentToolkit.Tests.Tools;

public sealed class SearchElementsTests
{
    [Test]
    public void Combines_timeline_filters_with_nested_object_filters()
    {
        using var library = TypeRegistration.CreateLibraryService();
        var scene = new Scene(640, 360, "Scene");
        Element target = AddClip(scene, "Lower third", 5, 3, 2);
        var group = new DrawableGroup();
        var title = new TextBlock { Text = { Value = "Release 42" }, FilterEffect = { Value = new Blur() } };
        group.Children.Add(title);
        group.Children.Add(new TextBlock { Text = { Value = "Release 43" } });
        target.AddObject(group);
        AddClip(scene, "Lower third", 3, 3, 1)
            .AddObject(new TextBlock { Text = { Value = "Release 42" }, FilterEffect = { Value = new Blur() } });
        var query = CreateQuery(scene, library, out var session);
        using var _ = session;

        ToolResult<SearchElementsResponse> result = query.SearchElements(
            name: "LOWER",
            text: @"^release \d+$",
            textIsRegex: true,
            objectType: "TextBlock",
            zIndex: 2,
            startSeconds: 6,
            endSeconds: 9,
            hasEffect: true
        );

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        ElementSearchMatch match = result.Value!.Matches.Single();
        Assert.Multiple(() =>
        {
            Assert.That(match.ElementId, Is.EqualTo(target.Id.Value.ToString()));
            Assert.That(match.ObjectId, Is.EqualTo(title.Id.Value.ToString()));
            Assert.That(match.StartSeconds, Is.EqualTo(5));
            Assert.That(match.DurationSeconds, Is.EqualTo(3));
            Assert.That(match.ZIndex, Is.EqualTo(2));
        });
    }

    [Test]
    public void Half_open_ranges_and_page_cursor_return_only_matching_elements()
    {
        using var library = TypeRegistration.CreateLibraryService();
        var scene = new Scene(640, 360, "Scene");
        AddClip(scene, "Before", 0, 2, 0);
        Element first = AddClip(scene, "First", 2, 1, 0);
        Element second = AddClip(scene, "Second", 3, 1, 0);
        AddClip(scene, "After", 4, 1, 0);
        var query = CreateQuery(scene, library, out var session);
        using var _ = session;

        SearchElementsResponse page1 = query.SearchElements(startSeconds: 2, endSeconds: 4, limit: 1).Value!;
        SearchElementsResponse page2 = query
            .SearchElements(startSeconds: 2, endSeconds: 4, limit: 1, offset: page1.NextOffset!.Value)
            .Value!;
        Assert.Multiple(() =>
        {
            Assert.That(page1.Matches.Single().ElementId, Is.EqualTo(first.Id.Value.ToString()));
            Assert.That(page1.Matches.Single().ObjectId, Is.Null);
            Assert.That(page2.Matches.Single().ElementId, Is.EqualTo(second.Id.Value.ToString()));
            Assert.That(page2.NextOffset, Is.Null);
        });
    }

    [Test]
    public void Plain_text_and_effect_absence_apply_to_the_same_object()
    {
        using var library = TypeRegistration.CreateLibraryService();
        var scene = new Scene(640, 360, "Scene");
        Element clip = AddClip(scene, "Clip", 0, 1, 0);
        clip.AddObject(new TextBlock { Text = { Value = "V2 [title]" }, FilterEffect = { Value = new Blur() } });
        var clean = new TextBlock { Text = { Value = "V3 [TITLE]" } };
        clip.AddObject(clean);
        var query = CreateQuery(scene, library, out var session);
        using var _ = session;

        SearchElementsResponse result = query.SearchElements(text: "[title]", hasEffect: false).Value!;
        Assert.That(result.Matches.Single().ObjectId, Is.EqualTo(clean.Id.Value.ToString()));
    }

    [Test]
    public void Rejects_invalid_filters_before_reading_the_scene()
    {
        using var library = TypeRegistration.CreateLibraryService();
        var query = new QueryTools(new(), new SchemaGenerator(library), TestFonts.Manager);

        Assert.Multiple(() =>
        {
            Assert.That(query.SearchElements(limit: 101).Error?.Code, Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(query.SearchElements(offset: -1).Error?.Code, Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(
                query.SearchElements(startSeconds: double.NaN).Error?.Code,
                Is.EqualTo(ErrorCode.ValidationRejected)
            );
            Assert.That(
                query.SearchElements(startSeconds: 3, endSeconds: 3).Error?.Code,
                Is.EqualTo(ErrorCode.ValidationRejected)
            );
            Assert.That(
                query.SearchElements(text: "[", textIsRegex: true).Error?.Code,
                Is.EqualTo(ErrorCode.ValidationRejected)
            );
            Assert.That(
                query.SearchElements(text: "(?<=a)b", textIsRegex: true).Error?.Code,
                Is.EqualTo(ErrorCode.ValidationRejected)
            );
        });
    }

    [Test]
    public async Task Mcp_lists_search_as_read_only_and_accepts_headless_queries()
    {
        await using var server = await InProcessAgentToolkitServer.StartAsync(TestWorkspace.CreateDirectory());
        McpClient client = server.Client;
        McpClientTool tool = (await client.ListToolsAsync()).Single(candidate => candidate.Name == "search_elements");
        Assert.That(tool.ProtocolTool.Annotations?.ReadOnlyHint, Is.True);
        Assert.That(tool.JsonSchema.GetProperty("properties").TryGetProperty("sceneId", out _), Is.True);

        CallToolResult created = await client.CallToolAsync(
            "create_project",
            new Dictionary<string, object?>
            {
                ["path"] = Path.Combine(TestWorkspace.CreateDirectory(), "search.bep"),
                ["width"] = 32,
                ["height"] = 18,
                ["frameRate"] = 30,
                ["duration"] = "00:00:01",
            }
        );
        Assert.That(created.IsError, Is.Not.True);

        CallToolResult searched = await client.CallToolAsync(
            "search_elements",
            new Dictionary<string, object?> { ["name"] = "caption", ["limit"] = 3 }
        );
        Assert.That(searched.IsError, Is.Not.True);
        using JsonDocument json = JsonDocument.Parse(searched.Content.OfType<TextContentBlock>().Single().Text);
        Assert.That(json.RootElement.GetProperty("isSuccess").GetBoolean(), Is.True);
        Assert.That(json.RootElement.GetProperty("value").GetProperty("matches").GetArrayLength(), Is.Zero);
    }

    private static Element AddClip(Scene scene, string name, int start, int duration, int layer)
    {
        var element = new Element
        {
            Name = { Value = name },
            Start = { Value = MediaTime.FromSeconds(start) },
            Length = { Value = MediaTime.FromSeconds(duration) },
            ZIndex = { Value = layer },
        };
        scene.Children.Add(element);
        return element;
    }

    private static QueryTools CreateQuery(
        Scene scene,
        Beutl.Services.LibraryService library,
        out AgentToolkitTestSession session
    )
    {
        session = new AgentToolkitTestSession(scene);
        return new QueryTools(session.CreateManager(), new SchemaGenerator(library), TestFonts.Manager);
    }
}

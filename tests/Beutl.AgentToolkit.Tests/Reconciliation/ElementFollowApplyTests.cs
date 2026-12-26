using System.Text.Json.Nodes;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Reconciliation;
using Beutl.AgentToolkit.Schema;
using Beutl.AgentToolkit.Tests.Helpers;
using Beutl.AgentToolkit.Tools;
using Beutl.ProjectSystem;

namespace Beutl.AgentToolkit.Tests.Reconciliation;

public sealed class ElementFollowApplyTests
{
    [Test]
    public void SchemaAndDocumentExposeTheFollowFields()
    {
        var scene = new Scene();
        scene.Markers.Add(new SceneMarker(MediaTime.FromSeconds(1), "hit"));
        var element = new Element
        {
            Length = { Value = MediaTime.FromSeconds(1) },
            FollowMarker = { Value = "hit" },
            FollowOffset = { Value = MediaTime.FromSeconds(0.125) },
        };
        scene.Children.Add(element);
        using var session = new AgentToolkitTestSession(scene);
        using var library = TypeRegistration.CreateLibraryService();
        var query = new QueryTools(session.CreateManager(), new SchemaGenerator(library), TestFonts.Manager);

        ToolResult<CapabilitySchema> schema = query.GetSchema(type: "Element");
        ToolResult<ReadDocumentResponse> document = query.ReadDocument(rootId: element.Id.Value.ToString());

        Assert.That(schema.IsSuccess, Is.True, schema.Error?.Message);
        Assert.That(
            schema.Value!.Types.Single().BaseFields.Select(field => field.Name),
            Is.SupersetOf(
                new[] { nameof(Element.FollowMarker), nameof(Element.FollowBeat), nameof(Element.FollowOffset) }
            )
        );
        Assert.That(document.IsSuccess, Is.True, document.Error?.Message);
        JsonObject body = document.Value!.Document!;
        Assert.That(body[nameof(Element.FollowMarker)]!.GetValue<string>(), Is.EqualTo("hit"));
        Assert.That(body.ContainsKey(nameof(Element.FollowBeat)), Is.True);
        Assert.That(body[nameof(Element.FollowBeat)], Is.Null);
        Assert.That(
            TimeSpan.Parse(body[nameof(Element.FollowOffset)]!.GetValue<string>()),
            Is.EqualTo(TimeSpan.FromSeconds(0.125))
        );
    }

    [Test]
    public void ApplyEditSwitchesAnchorsAndKeepsAFollowerOnAChangedTempo()
    {
        var scene = new Scene { Bpm = { Value = 120 } };
        scene.Markers.Add(new SceneMarker(MediaTime.FromSeconds(3), "hit"));
        var element = new Element { Length = { Value = MediaTime.FromSeconds(1) }, FollowMarker = { Value = "hit" } };
        scene.Children.Add(element);
        using var session = new AgentToolkitTestSession(scene);
        EditTools tools = session.CreateEditTools();

        Apply(
            tools,
            ElementPatch(
                element,
                new JsonObject { [nameof(Element.FollowBeat)] = 4.5, [nameof(Element.FollowOffset)] = "00:00:00.125" }
            )
        );
        Assert.That(element.FollowMarker.Value, Is.Null);
        Assert.That(element.FollowBeat.Value, Is.EqualTo(4.5));
        Assert.That(element.Start.Value, Is.EqualTo(MediaTime.FromSeconds(2.375)));

        Apply(tools, new JsonObject { [nameof(Scene.Bpm)] = 60 });
        Assert.That(element.Start.Value, Is.EqualTo(MediaTime.FromSeconds(4.625)));
        Assert.That(element.FollowOffset.Value, Is.EqualTo(MediaTime.FromSeconds(0.125)));

        Apply(tools, ElementPatch(element, new JsonObject { [nameof(Element.Start)] = "00:00:04.75" }));
        Assert.That(element.Start.Value, Is.EqualTo(MediaTime.FromSeconds(4.75)));
        Assert.That(element.FollowOffset.Value, Is.EqualTo(MediaTime.FromSeconds(0.25)));

        Apply(tools, ElementPatch(element, new JsonObject { [nameof(Element.FollowMarker)] = "hit" }));
        Assert.That(element.FollowMarker.Value, Is.EqualTo("hit"));
        Assert.That(element.FollowBeat.Value, Is.Null);
        Assert.That(element.Start.Value, Is.EqualTo(MediaTime.FromSeconds(3.25)));

        Apply(
            tools,
            ElementPatch(
                element,
                new JsonObject { [nameof(Element.FollowMarker)] = null, [nameof(Element.FollowOffset)] = "00:00:00" }
            )
        );
        Assert.That(element.FollowMarker.Value, Is.Null);
        Assert.That(element.FollowOffset.Value, Is.EqualTo(MediaTime.Zero));
        Assert.That(element.Start.Value, Is.EqualTo(MediaTime.FromSeconds(3.25)));
    }

    // A start named with a new anchor is where the Element goes; the offset is measured from the new anchor.
    [Test]
    public void ApplyEditPutsAFollowerAtTheStartNamedWithANewAnchor()
    {
        var scene = new Scene();
        scene.Markers.AddRange([
            new SceneMarker(MediaTime.FromSeconds(1), "hit"),
            new SceneMarker(MediaTime.FromSeconds(2), "drop"),
        ]);
        var element = new Element { Length = { Value = MediaTime.FromSeconds(1) }, FollowMarker = { Value = "hit" } };
        scene.Children.Add(element);
        using var session = new AgentToolkitTestSession(scene);
        EditTools tools = session.CreateEditTools();

        Apply(
            tools,
            ElementPatch(
                element,
                new JsonObject { [nameof(Element.Start)] = "00:00:03", [nameof(Element.FollowMarker)] = "drop" }
            )
        );

        Assert.Multiple(() =>
        {
            Assert.That(element.FollowMarker.Value, Is.EqualTo("drop"));
            Assert.That(element.Start.Value, Is.EqualTo(MediaTime.FromSeconds(3)));
            Assert.That(element.FollowOffset.Value, Is.EqualTo(MediaTime.FromSeconds(1)));
        });
    }

    // A new Element whose edit names a start goes there, as an existing one does; its offset is measured from the anchor.
    [Test]
    public void ApplyEditPutsANewFollowerAtTheStartItNames()
    {
        Scene scene = TestWorkspace.CreateScene();
        scene.Markers.Add(new SceneMarker(MediaTime.FromSeconds(3), "drop"));
        using var session = new AgentToolkitTestSession(scene);
        EditTools tools = session.CreateEditTools();

        Apply(
            tools,
            new JsonObject
            {
                ["Elements"] = new JsonArray(
                    new JsonObject
                    {
                        ["$type"] = IdentityHelper.WriteDiscriminator(typeof(Element)),
                        [nameof(Element.Start)] = "00:00:03.25",
                        [nameof(Element.Length)] = "00:00:01",
                        [nameof(Element.FollowMarker)] = "drop",
                    }
                ),
            }
        );

        Element element = scene.Children.Single();
        Assert.Multiple(() =>
        {
            Assert.That(element.Start.Value, Is.EqualTo(MediaTime.FromSeconds(3.25)));
            Assert.That(element.FollowOffset.Value, Is.EqualTo(MediaTime.FromSeconds(0.25)));
        });
    }

    [Test]
    public void ApplyEditMovesAFollowerRelativeToTheMarkerTimeInTheSamePatch()
    {
        var scene = new Scene();
        var marker = new SceneMarker(MediaTime.FromSeconds(1), "hit");
        scene.Markers.Add(marker);
        var element = new Element { Length = { Value = MediaTime.FromSeconds(1) }, FollowMarker = { Value = "hit" } };
        scene.Children.Add(element);
        using var session = new AgentToolkitTestSession(scene);

        JsonObject patch = ElementPatch(element, new JsonObject { [nameof(Element.Start)] = "00:00:02.5" });
        patch[nameof(Scene.Markers)] = new JsonArray(
            new JsonObject
            {
                [nameof(CoreObject.Id)] = marker.Id.Value.ToString(),
                [nameof(SceneMarker.Time)] = "00:00:02",
            }
        );

        Apply(session.CreateEditTools(), patch);
        Assert.That(marker.Time.Value, Is.EqualTo(MediaTime.FromSeconds(2)));
        Assert.That(element.Start.Value, Is.EqualTo(MediaTime.FromSeconds(2.5)));
        Assert.That(element.FollowOffset.Value, Is.EqualTo(MediaTime.FromSeconds(0.5)));
    }

    private static JsonObject ElementPatch(Element element, JsonObject properties)
    {
        properties[nameof(CoreObject.Id)] = element.Id.Value.ToString();
        return new JsonObject { ["Elements"] = new JsonArray(properties) };
    }

    private static void Apply(EditTools tools, JsonObject patch)
    {
        ToolResult<ApplyEditResponse> result = tools.ApplyEdit(patch: patch, schemaVersion: SchemaVersion.Current);
        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
    }
}

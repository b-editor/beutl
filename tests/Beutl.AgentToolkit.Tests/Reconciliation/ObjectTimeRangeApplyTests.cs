using System.Text.Json.Nodes;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Tests.Helpers;
using Beutl.AgentToolkit.Tools;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.Shapes;
using Beutl.Media;
using Beutl.ProjectSystem;

namespace Beutl.AgentToolkit.Tests.Reconciliation;

// A patch is applied as a whole document, in which the objects in an element still have the Start, Duration and ZIndex
// from before the edit. They follow the element instead.
public sealed class ObjectTimeRangeApplyTests
{
    [TestCase("""{ "Start": "00:00:02" }""", 2, 2, 0, TestName = "Objects follow an element that an edit moves")]
    [TestCase("""{ "Length": "00:00:05" }""", 10, 5, 0, TestName = "Objects follow an element that an edit resizes")]
    [TestCase(
        """{ "ZIndex": 3 }""",
        10,
        2,
        3,
        TestName = "Objects follow an element that an edit puts on another layer"
    )]
    public void Objects_follow_an_edited_element(string change, int start, int length, int zIndex)
    {
        Scene scene = CreateScene();
        Element element = AddGroup(scene, out DrawableGroup group, out RectShape child);
        using var session = new AgentToolkitTestSession(scene);

        ToolResult<ApplyEditResponse> result = Edit(session, element, JsonNode.Parse(change)!.AsObject());

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        AssertTiming(TimeRange.FromSeconds(start, length), zIndex, group, child);
        Assert.That(session.History.PeekUndo()!.Operations, Has.Count.EqualTo(1), "Only the element is edited.");

        Assert.That(session.History.Undo(), Is.True);
        AssertTiming(TimeRange.FromSeconds(10, 2), 0, group, child);
        Assert.That(session.History.Redo(), Is.True);
        AssertTiming(TimeRange.FromSeconds(start, length), zIndex, group, child);
    }

    [TestCase(nameof(EngineObject.Start), "\"00:00:01\"", nameof(Element.Start), false)]
    [TestCase(nameof(EngineObject.Duration), "\"00:00:07\"", nameof(Element.Length), false)]
    [TestCase(nameof(EngineObject.ZIndex), "5", nameof(Element.ZIndex), false)]
    [TestCase(nameof(EngineObject.Start), "\"00:00:01\"", nameof(Element.Start), true)]
    public void An_edit_that_would_take_an_object_off_its_element_is_refused(
        string member,
        string value,
        string elementMember,
        bool locked
    )
    {
        Scene scene = CreateScene();
        Element element = AddGroup(scene, out DrawableGroup group, out RectShape child);
        element.IsLocked.Value = locked;
        using var session = new AgentToolkitTestSession(scene);

        ToolResult<ApplyEditResponse> result = Edit(
            session,
            element,
            EditObject(group, new JsonObject { [member] = JsonNode.Parse(value) })
        );

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.False);
            Assert.That(result.Error?.Code, Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(result.Error?.Message, Does.Contain($"takes its {member} from element"));
            Assert.That(result.Error?.Hint, Does.StartWith($"Set {elementMember} on element {element.Id.Value}"));
            Assert.That(session.History.PeekUndo(), Is.Null);
        });
        AssertTiming(TimeRange.FromSeconds(10, 2), 0, group, child);
    }

    // The frames fall between the ticks a document has.
    [Test]
    public void An_edit_may_also_give_an_object_the_times_and_layer_of_its_element()
    {
        var rate = new Rational(30);
        Scene scene = CreateScene();
        scene.FrameRate.Value = rate;
        Element element = AddGroup(scene, out DrawableGroup group, out RectShape child);
        using var session = new AgentToolkitTestSession(scene);
        JsonObject change = EditObject(
            group,
            new JsonObject
            {
                [nameof(EngineObject.Start)] = "00:00:02.0333333",
                [nameof(EngineObject.Duration)] = "00:00:01.0666667",
                [nameof(EngineObject.ZIndex)] = 3,
            }
        );
        change[nameof(Element.Start)] = "00:00:02.0333333";
        change[nameof(Element.Length)] = "00:00:01.0666667";
        change[nameof(Element.ZIndex)] = 3;

        ToolResult<ApplyEditResponse> result = Edit(session, element, change);

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        AssertTiming(new TimeRange(MediaTime.FromFrames(61, rate), MediaTime.FromFrames(32, rate)), 3, group, child);
    }

    [Test]
    public void A_whole_document_may_leave_out_the_times_and_layers_of_objects()
    {
        Scene scene = CreateScene();
        AddGroup(scene, out DrawableGroup group, out RectShape child);
        using var session = new AgentToolkitTestSession(scene);
        JsonObject desired = session.Documents.Read(scene);
        JsonObject elementJson = desired["Elements"]![0]!.AsObject();
        elementJson[nameof(Element.Start)] = "00:00:02";
        foreach (JsonNode? obj in elementJson[nameof(Element.Objects)]!.AsArray())
        {
            obj!.AsObject().Remove(nameof(EngineObject.Start));
            obj.AsObject().Remove(nameof(EngineObject.Duration));
            obj.AsObject().Remove(nameof(EngineObject.ZIndex));
        }

        ToolResult<ApplyEditResponse> result = session
            .CreateEditTools()
            .ApplyEdit(desired: desired, schemaVersion: SchemaVersion.Current);

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        AssertTiming(TimeRange.FromSeconds(2, 2), 0, group, child);
        Assert.That(session.History.PeekUndo()!.Operations, Has.Count.EqualTo(1), "Only the element is edited.");
    }

    // As one copied from another element does.
    [Test]
    public void A_new_object_may_come_with_times_and_a_layer_from_elsewhere()
    {
        Scene scene = CreateScene();
        Element element = AddGroup(scene, out _, out _);
        using var session = new AgentToolkitTestSession(scene);

        ToolResult<ApplyEditResponse> result = Edit(
            session,
            element,
            new JsonObject
            {
                [nameof(Element.Objects)] = new JsonArray(
                    new JsonObject
                    {
                        ["$type"] = IdentityHelper.WriteDiscriminator(typeof(RectShape)),
                        [nameof(EngineObject.Start)] = "00:00:01",
                        [nameof(EngineObject.Duration)] = "00:00:07",
                        [nameof(EngineObject.ZIndex)] = 5,
                    }
                ),
            }
        );

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        AssertTiming(TimeRange.FromSeconds(10, 2), 0, element.Objects.OfType<RectShape>().Single());
    }

    // A document has whole ticks, so a time of another frame rate, which falls between two, reads back as an earlier one.
    [Test]
    public void An_edit_elsewhere_does_not_touch_objects_at_times_between_ticks()
    {
        var otherRate = new Rational(30);
        Scene scene = CreateScene();
        scene.FrameRate.Value = new Rational(24);
        Element element = AddGroup(scene, out DrawableGroup group, out RectShape child);
        element.Start.Value = MediaTime.FromFrames(1, otherRate);
        element.Length.Value = MediaTime.FromFrames(2, otherRate);
        int edits = 0;
        element.Edited += (_, _) => edits++;
        using var session = new AgentToolkitTestSession(scene);

        ToolResult<ApplyEditResponse> result = session
            .CreateEditTools()
            .ApplyEdit(
                patch: new JsonObject { [nameof(CoreObject.Name)] = "Renamed" },
                schemaVersion: SchemaVersion.Current
            );

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        AssertTiming(element.Range, element.ZIndex.Value, group, child);
        Assert.That(edits, Is.Zero);
    }

    [Test]
    public void A_nested_object_with_a_range_of_its_own_takes_the_one_in_the_document()
    {
        Scene scene = CreateScene();
        Element element = AddGroup(scene, out DrawableGroup group, out RectShape child);
        child.IsTimeAnchor.Value = true;
        child.TimeRange.Value = TimeRange.FromSeconds(10.5, 1);
        using var session = new AgentToolkitTestSession(scene);

        ToolResult<ApplyEditResponse> result = Edit(
            session,
            element,
            EditObject(
                group,
                new JsonObject
                {
                    [nameof(DrawableGroup.Children)] = new JsonArray(
                        new JsonObject
                        {
                            [nameof(CoreObject.Id)] = child.Id.Value.ToString(),
                            [nameof(EngineObject.Start)] = "00:00:11",
                        }
                    ),
                }
            )
        );

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        AssertTiming(TimeRange.FromSeconds(11, 1), 0, child);
        AssertTiming(element.Range, 0, group);
    }

    // A nested object follows the object around it only under a root.
    private static Scene CreateScene()
    {
        Scene scene = TestWorkspace.CreateScene();
        _ = new BeutlApplication { Projects = { new Project { Items = { scene } } } };
        return scene;
    }

    private static Element AddGroup(Scene scene, out DrawableGroup group, out RectShape child)
    {
        Element element = TestWorkspace.AddElement(scene, MediaTime.FromSeconds(10), MediaTime.FromSeconds(2));
        child = new RectShape();
        group = new DrawableGroup { Children = { child } };
        element.AddObject(group);
        return element;
    }

    private static JsonObject EditObject(EngineObject obj, JsonObject change)
    {
        change[nameof(CoreObject.Id)] = obj.Id.Value.ToString();
        return new JsonObject { [nameof(Element.Objects)] = new JsonArray(change) };
    }

    private static ToolResult<ApplyEditResponse> Edit(
        AgentToolkitTestSession session,
        Element element,
        JsonObject change
    )
    {
        change[nameof(CoreObject.Id)] = element.Id.Value.ToString();
        return session
            .CreateEditTools()
            .ApplyEdit(
                patch: new JsonObject { ["Elements"] = new JsonArray(change) },
                schemaVersion: SchemaVersion.Current
            );
    }

    private static void AssertTiming(TimeRange range, int zIndex, params EngineObject[] objects)
    {
        Assert.Multiple(() =>
        {
            foreach (EngineObject obj in objects)
            {
                Assert.That(obj.TimeRange.Value, Is.EqualTo(range), obj.GetType().Name);
                Assert.That(obj.ZIndex.Value, Is.EqualTo(zIndex), obj.GetType().Name);
            }
        });
    }
}

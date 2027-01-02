using System.Collections.Immutable;
using System.Text.Json.Nodes;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Reconciliation;
using Beutl.AgentToolkit.Schema;
using Beutl.AgentToolkit.Sessions;
using Beutl.AgentToolkit.Tests.Helpers;
using Beutl.AgentToolkit.Tools;
using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.Graphics.Transitions;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.Serialization;

namespace Beutl.AgentToolkit.Tests.Reconciliation;

// Clip and layer locks are an editor rule (Scene.IsElementLocked). Agent edits follow it: a locked
// element cannot change, nothing lands on a locked layer, and only the user unlocks.
public sealed class ApplyEditLockTests
{
    private const int LockedLayer = 2;

    // MCP binds tool arguments with the Web serializer defaults, so a JsonObject argument, and every
    // clone of it, finds members whatever their case.
    private static readonly JsonNodeOptions s_mcpArguments = new() { PropertyNameCaseInsensitive = true };

    [TestCase("start")]
    [TestCase("delete")]
    [TestCase("insert")]
    public void Apply_edit_rejects_edits_under_a_locked_element_or_layer(string edit)
    {
        Scene scene = TestWorkspace.CreateScene();
        Element locked = AddElement(scene, "Locked title", zIndex: 0);
        locked.IsLocked.Value = true;
        scene.Layers.Add(new TimelineLayer { ZIndex = { Value = LockedLayer }, IsLocked = { Value = true } });
        using var session = new AgentToolkitTestSession(scene);
        EditTools tools = session.CreateEditTools();
        string before = session.Documents.Read(scene).ToJsonString();

        JsonObject patch = edit switch
        {
            "start" => ElementPatch(locked, new JsonObject { [nameof(Element.Start)] = TimeSpan.FromSeconds(5).ToString("c") }),
            "delete" => ElementPatch(locked, new JsonObject { ["$delete"] = true }),
            _ => InsertPatch("New title", LockedLayer),
        };

        ToolResult<ApplyEditResponse> result = tools.ApplyEdit(patch: patch, schemaVersion: SchemaVersion.Current);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.False);
            Assert.That(result.Error!.Code, Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(result.Error.Message, edit == "insert"
                ? Does.Contain($"Layer {LockedLayer} is locked").And.Contain("'New title'")
                : Does.Contain($"'Locked title' ({locked.Id.Value}) is locked"));
            Assert.That(result.Error.Hint, Does.Contain("ask the user to unlock"));
            Assert.That(session.Documents.Read(scene).ToJsonString(), Is.EqualTo(before));
        });
    }

    [Test]
    public void Apply_edit_rejects_edits_to_an_element_on_a_locked_layer()
    {
        Scene scene = TestWorkspace.CreateScene();
        Element element = AddElement(scene, "Title", LockedLayer);
        scene.Layers.Add(new TimelineLayer { ZIndex = { Value = LockedLayer }, IsLocked = { Value = true } });
        using var session = new AgentToolkitTestSession(scene);
        EditTools tools = session.CreateEditTools();

        ToolResult<ApplyEditResponse> result = tools.ApplyEdit(
            patch: ElementPatch(element, new JsonObject { [nameof(Element.ZIndex)] = 0 }),
            schemaVersion: SchemaVersion.Current);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.False);
            Assert.That(result.Error!.Message, Does.Contain($"is on locked layer {LockedLayer}"));
            Assert.That(result.Error.Target, Is.EqualTo($"$/Elements[Id={element.Id.Value}]"));
            Assert.That(element.ZIndex.Value, Is.EqualTo(LockedLayer));
        });
    }

    [Test]
    public void Apply_edit_rejects_moving_an_element_onto_a_locked_layer()
    {
        Scene scene = TestWorkspace.CreateScene();
        Element element = AddElement(scene, "Title", zIndex: 0);
        scene.Layers.Add(new TimelineLayer { ZIndex = { Value = LockedLayer }, IsLocked = { Value = true } });
        using var session = new AgentToolkitTestSession(scene);
        EditTools tools = session.CreateEditTools();

        ToolResult<ApplyEditResponse> result = tools.ApplyEdit(
            patch: ElementPatch(element, new JsonObject { [nameof(Element.ZIndex)] = LockedLayer }),
            schemaVersion: SchemaVersion.Current);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.False);
            Assert.That(result.Error!.Message, Does.Contain($"Layer {LockedLayer} is locked"));
            Assert.That(element.ZIndex.Value, Is.Zero);
        });
    }

    [TestCase("move")]
    [TestCase("insert")]
    [TestCase("nested")]
    public void Apply_edit_rejects_placing_an_element_in_a_locked_group(string edit)
    {
        Scene scene = TestWorkspace.CreateScene();
        Element group = AddGroup(0);
        if (edit == "nested") AddGroup(1);
        group.IsLocked.Value = true;
        Element other = AddElement(scene, "Other", zIndex: 5);
        other.Start.Value = MediaTime.Zero;
        using var session = new AgentToolkitTestSession(scene);
        EditTools tools = session.CreateEditTools();
        int count = scene.Children.Count;

        ToolResult<ApplyEditResponse> result = tools.ApplyEdit(
            patch: edit == "move"
                ? ElementPatch(other, new JsonObject { [nameof(Element.ZIndex)] = 2 })
                : InsertPatch("New title", zIndex: 2),
            schemaVersion: SchemaVersion.Current);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.False);
            Assert.That(result.Error?.Code, Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(result.Error?.Message, Does.Contain("locked group"));
            Assert.That(scene.Children, Has.Count.EqualTo(count));
            Assert.That(other.ZIndex.Value, Is.EqualTo(5));
        });

        ToolResult<ApplyEditResponse> beside = tools.ApplyEdit(
            patch: InsertPatch("Beside", zIndex: 8), schemaVersion: SchemaVersion.Current);
        Assert.That(beside.IsSuccess, Is.True, beside.Error?.Message);

        Element AddGroup(int zIndex)
        {
            Element added = AddElement(scene, "Group", zIndex);
            added.Start.Value = MediaTime.Zero;
            added.AddObject(new DrawableGroup());
            added.Objects.OfType<PortalObject>().Single().Count.Value = 2;
            return added;
        }
    }

    [Test]
    public void Apply_edit_lets_an_agent_lock_a_group_with_its_contents()
    {
        Scene scene = TestWorkspace.CreateScene();
        Element group = AddElement(scene, "Group", zIndex: 0);
        group.AddObject(new DrawableGroup());
        group.Objects.OfType<PortalObject>().Single().Count.Value = 1;
        Element member = AddElement(scene, "Member", zIndex: 1);
        member.Start.Value = MediaTime.Zero;
        using var session = new AgentToolkitTestSession(scene);

        ToolResult<ApplyEditResponse> result = session.CreateEditTools().ApplyEdit(
            patch: ElementPatch(group, new JsonObject { [nameof(Element.IsLocked)] = true }),
            schemaVersion: SchemaVersion.Current);

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        Assert.That(scene.IsInLockedGroup(member), Is.True);
    }

    [Test]
    public void Apply_edit_lets_an_agent_lock_elements_and_layers()
    {
        Scene scene = TestWorkspace.CreateScene();
        Element element = AddElement(scene, "Title", zIndex: 0);
        Element onLockedLayer = AddElement(scene, "Caption", LockedLayer);
        var layer = new TimelineLayer { ZIndex = { Value = 1 } };
        scene.Layers.Add(layer);
        scene.Layers.Add(new TimelineLayer { ZIndex = { Value = LockedLayer }, IsLocked = { Value = true } });
        using var session = new AgentToolkitTestSession(scene);
        EditTools tools = session.CreateEditTools();

        ToolResult<ApplyEditResponse> result = tools.ApplyEdit(
            patch: new JsonObject
            {
                ["Elements"] = new JsonArray(
                    new JsonObject { ["Id"] = element.Id.Value.ToString(), [nameof(Element.IsLocked)] = true },
                    new JsonObject { ["Id"] = onLockedLayer.Id.Value.ToString(), [nameof(Element.IsLocked)] = true }),
                ["Layers"] = new JsonArray(
                    new JsonObject { ["Id"] = layer.Id.Value.ToString(), [nameof(TimelineLayer.IsLocked)] = true }),
            },
            schemaVersion: SchemaVersion.Current);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
            Assert.That(element.IsLocked.Value, Is.True);
            Assert.That(onLockedLayer.IsLocked.Value, Is.True);
            Assert.That(scene.IsLayerLocked(1), Is.True);
        });
    }

    [TestCase("element")]
    [TestCase("layer")]
    [TestCase("remove-layer")]
    [TestCase("move-layer")]
    public void Apply_edit_refuses_to_unlock_an_element_or_a_layer(string target)
    {
        Scene scene = TestWorkspace.CreateScene();
        Element element = AddElement(scene, "Title", zIndex: 0);
        element.IsLocked.Value = true;
        var layer = new TimelineLayer { ZIndex = { Value = LockedLayer }, IsLocked = { Value = true } };
        scene.Layers.Add(layer);
        using var session = new AgentToolkitTestSession(scene);
        EditTools tools = session.CreateEditTools();
        string before = session.Documents.Read(scene).ToJsonString();

        JsonObject patch = target switch
        {
            "element" => ElementPatch(element, new JsonObject { [nameof(Element.IsLocked)] = false }),
            "layer" => LayerPatch(layer, new JsonObject { [nameof(TimelineLayer.IsLocked)] = false }),
            "remove-layer" => LayerPatch(layer, new JsonObject { ["$delete"] = true }),
            _ => LayerPatch(layer, new JsonObject { [nameof(TimelineLayer.ZIndex)] = 3 }),
        };

        ToolResult<ApplyEditResponse> result = tools.ApplyEdit(patch: patch, schemaVersion: SchemaVersion.Current);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.False);
            Assert.That(result.Error!.Code, Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(result.Error.Message, Does.Contain("cannot").And.Contain("unlock"));
            Assert.That(session.Documents.Read(scene).ToJsonString(), Is.EqualTo(before));
            Assert.That(scene.IsElementLocked(element), Is.True);
            Assert.That(scene.IsLayerLocked(LockedLayer), Is.True);
        });
    }

    [Test]
    public void Apply_edit_keeps_editing_unlocked_content_beside_locks()
    {
        Scene scene = TestWorkspace.CreateScene();
        Element unlocked = AddElement(scene, "Intro", zIndex: 0);
        Element locked = AddElement(scene, "Outro", zIndex: 1);
        locked.IsLocked.Value = true;
        var layer = new TimelineLayer { ZIndex = { Value = LockedLayer }, IsLocked = { Value = true } };
        scene.Layers.Add(layer);
        using var session = new AgentToolkitTestSession(scene);
        EditTools tools = session.CreateEditTools();

        // Deleting the first element shifts the locked one in the Elements array, and a locked layer
        // keeps its name editable, as in the timeline.
        ToolResult<ApplyEditResponse> result = tools.ApplyEdit(
            patch: new JsonObject
            {
                ["Elements"] = new JsonArray(new JsonObject { ["Id"] = unlocked.Id.Value.ToString(), ["$delete"] = true }),
                ["Layers"] = new JsonArray(new JsonObject { ["Id"] = layer.Id.Value.ToString(), ["Name"] = "Music" }),
            },
            schemaVersion: SchemaVersion.Current);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
            Assert.That(scene.Children, Is.EqualTo(new[] { locked }));
            Assert.That(scene.Layers.Single().Name.Value, Is.EqualTo("Music"));
            Assert.That(scene.IsLayerLocked(LockedLayer), Is.True);
        });
    }

    [Test]
    public void Apply_edit_rejects_a_full_document_that_drops_a_locked_element()
    {
        Scene scene = TestWorkspace.CreateScene();
        Element locked = AddElement(scene, "Title", zIndex: 0);
        locked.IsLocked.Value = true;
        using var session = new AgentToolkitTestSession(scene);
        EditTools tools = session.CreateEditTools();
        JsonObject desired = session.Documents.Read(scene);
        desired.Remove("Elements");

        ToolResult<ApplyEditResponse> result = tools.ApplyEdit(desired: desired, schemaVersion: SchemaVersion.Current);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.False);
            Assert.That(result.Error!.Message, Does.Contain($"({locked.Id.Value}) is locked"));
            Assert.That(scene.Children, Is.EqualTo(new[] { locked }));
        });
    }

    // A case-insensitive argument turns Layers into a new "layers" member: the diff sees the whole array
    // replaced while the applier drops the locked layer, so the edit is refused.
    [Test]
    public void Apply_edit_rejects_a_full_document_that_replaces_the_layers_while_one_is_locked()
    {
        Scene scene = TestWorkspace.CreateScene();
        AddElement(scene, "Title", zIndex: 0);
        scene.Layers.Add(new TimelineLayer { ZIndex = { Value = LockedLayer }, IsLocked = { Value = true } });
        using var session = new AgentToolkitTestSession(scene);
        EditTools tools = session.CreateEditTools();
        string before = session.Documents.Read(scene).ToJsonString();
        JsonObject desired = AsMcpArgument(session.Documents.Read(scene));
        desired.Remove("Layers");
        desired["layers"] = new JsonArray();

        ToolResult<ApplyEditResponse> result = tools.ApplyEdit(desired: desired, schemaVersion: SchemaVersion.Current);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.False);
            Assert.That(result.Error!.Message, Does.Contain($"Layer {LockedLayer} is locked, so an agent cannot unlock"));
            Assert.That(session.Documents.Read(scene).ToJsonString(), Is.EqualTo(before));
            Assert.That(scene.IsLayerLocked(LockedLayer), Is.True);
        });
    }

    // The applier writes only the members a desired document has, so omitting Layers leaves them, and
    // their locks, as they are.
    [Test]
    public void Apply_edit_keeps_a_locked_layer_when_a_full_document_omits_the_layers()
    {
        Scene scene = TestWorkspace.CreateScene();
        Element element = AddElement(scene, "Title", zIndex: 0);
        scene.Layers.Add(new TimelineLayer { ZIndex = { Value = LockedLayer }, IsLocked = { Value = true } });
        using var session = new AgentToolkitTestSession(scene);
        EditTools tools = session.CreateEditTools();
        JsonObject desired = session.Documents.Read(scene);
        desired.Remove("Layers");
        desired["Elements"]![0]![nameof(Element.Start)] = TimeSpan.FromSeconds(5).ToString("c");

        ToolResult<ApplyEditResponse> result = tools.ApplyEdit(desired: desired, schemaVersion: SchemaVersion.Current);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
            Assert.That(element.Start.Value, Is.EqualTo(MediaTime.FromSeconds(5)));
            Assert.That(scene.IsLayerLocked(LockedLayer), Is.True);
        });
    }

    // The diff names paths after the desired document's own keys, so "elements" yields $/elements, while
    // the case-insensitive document still applies as Elements.
    [Test]
    public void Apply_edit_rejects_edits_to_a_locked_element_under_a_differently_cased_elements_member()
    {
        Scene scene = TestWorkspace.CreateScene();
        Element locked = AddElement(scene, "Title", zIndex: 0);
        var rect = new RectShape { Name = { Value = "Box" } };
        locked.AddObject(rect);
        locked.IsLocked.Value = true;
        using var session = new AgentToolkitTestSession(scene);
        EditTools tools = session.CreateEditTools();
        string before = session.Documents.Read(scene).ToJsonString();
        JsonObject desired = AsMcpArgument(session.Documents.Read(scene));
        JsonNode elements = desired["Elements"]!.DeepClone();
        desired.Remove("Elements");
        desired["elements"] = elements;
        elements[0]![nameof(CoreObject.Name)] = "Renamed";
        elements[0]![nameof(Element.Objects)] = new JsonArray();

        ToolResult<ApplyEditResponse> result = tools.ApplyEdit(desired: desired, schemaVersion: SchemaVersion.Current);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.False);
            Assert.That(result.Error!.Message, Does.Contain($"({locked.Id.Value}) is locked"));
            Assert.That(session.Documents.Read(scene).ToJsonString(), Is.EqualTo(before));
            Assert.That(locked.Name.Value, Is.EqualTo("Title"));
            Assert.That(locked.Objects, Is.EqualTo(new[] { rect }));
        });
    }

    // Ids are matched as Guids, so another spelling still addresses the locked element.
    [TestCase("upper")]
    [TestCase("braced")]
    public void Apply_edit_rejects_an_edit_that_spells_the_id_of_a_locked_element_differently(string spelling)
    {
        Scene scene = TestWorkspace.CreateScene();
        Element locked = AddElement(scene, "Title", zIndex: 0);
        locked.IsLocked.Value = true;
        using var session = new AgentToolkitTestSession(scene);
        EditTools tools = session.CreateEditTools();
        string before = session.Documents.Read(scene).ToJsonString();
        string id = spelling == "upper" ? locked.Id.Value.ToString().ToUpperInvariant() : locked.Id.Value.ToString("B");

        ToolResult<ApplyEditResponse> result = tools.ApplyEdit(
            patch: new JsonObject
            {
                ["Elements"] = new JsonArray(new JsonObject { ["Id"] = id, [nameof(CoreObject.Name)] = "Renamed" })
            },
            schemaVersion: SchemaVersion.Current);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.False);
            Assert.That(result.Error!.Code, Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(session.Documents.Read(scene).ToJsonString(), Is.EqualTo(before));
            Assert.That(locked.Name.Value, Is.EqualTo("Title"));
        });
    }

    // A copy under a new Id is not the locked element: the user's lock would be gone. A copy written without an Id takes a new
    // one when no sibling has its type and Name, so this one is renamed; one with the locked element's Name is the locked
    // element itself (see the next test).
    [TestCase("Elements")]
    [TestCase("elements")]
    public void Apply_edit_rejects_replacing_a_locked_element_with_a_copy_under_a_new_id(string member)
    {
        Scene scene = TestWorkspace.CreateScene();
        Element locked = AddElement(scene, "Title", zIndex: 0);
        locked.AddObject(new RectShape { Name = { Value = "Box" } });
        locked.IsLocked.Value = true;
        using var session = new AgentToolkitTestSession(scene);
        EditTools tools = session.CreateEditTools();
        string before = session.Documents.Read(scene).ToJsonString();
        JsonObject desired = AsMcpArgument(session.Documents.Read(scene));
        JsonObject copy = desired["Elements"]![0]!.DeepClone().AsObject();
        CollectionReconciler.RemoveIds(copy);
        copy["Name"] = "Title (copy)";
        desired.Remove("Elements");
        desired[member] = new JsonArray(copy);

        ToolResult<ApplyEditResponse> result = tools.ApplyEdit(desired: desired, schemaVersion: SchemaVersion.Current);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.False);
            Assert.That(result.Error!.Message, Does.Contain($"({locked.Id.Value}) is locked"));
            Assert.That(session.Documents.Read(scene).ToJsonString(), Is.EqualTo(before));
            Assert.That(scene.Children, Is.EqualTo(new[] { locked }));
        });
    }

    // A script that rebuilds the scene writes the locked element without Ids too. Matched by its type and Name, with the objects
    // it holds, it is the locked element itself: written as it is, it is left alone; written with a change, it is refused.
    [Test]
    public void A_rebuild_without_ids_leaves_a_locked_element_alone_and_refuses_to_change_it()
    {
        Scene scene = TestWorkspace.CreateScene();
        Element locked = AddElement(scene, "Title", zIndex: 0);
        locked.AddObject(new RectShape { Name = { Value = "Box" } });
        locked.IsLocked.Value = true;
        using var session = new AgentToolkitTestSession(scene);
        EditTools tools = session.CreateEditTools();
        string before = session.Documents.Read(scene).ToJsonString();
        JsonObject desired = AsMcpArgument(session.Documents.Read(scene));
        CollectionReconciler.RemoveIds(desired["Elements"]![0]!.AsObject());
        JsonObject changed = desired.DeepClone().AsObject();
        changed["Elements"]![0]!["Objects"]![0]!["Width"] = 321;

        ToolResult<ApplyEditResponse> unchanged = tools.ApplyEdit(desired: desired, schemaVersion: SchemaVersion.Current);
        string afterUnchanged = session.Documents.Read(scene).ToJsonString();
        ToolResult<ApplyEditResponse> refused = tools.ApplyEdit(desired: changed, schemaVersion: SchemaVersion.Current);

        Assert.Multiple(() =>
        {
            Assert.That(unchanged.IsSuccess, Is.True, unchanged.Error?.Message);
            Assert.That(afterUnchanged, Is.EqualTo(before));
            Assert.That(refused.IsSuccess, Is.False);
            Assert.That(refused.Error?.Message, Does.Contain($"({locked.Id.Value}) is locked"));
            Assert.That(session.Documents.Read(scene).ToJsonString(), Is.EqualTo(before));
            Assert.That(scene.Children, Is.EqualTo(new[] { locked }));
        });
    }

    // The locked element's serialized form must come back the same from the sandbox; transitions,
    // keyframes, brushes, effects and an object of a missing plugin type must not read as edits.
    [Test]
    public void Apply_edit_accepts_edits_beside_a_locked_element_with_rich_content()
    {
        Scene scene = TestWorkspace.CreateScene();
        Element locked = AddElement(scene, "Title", zIndex: 0);
        locked.EnterTransition.Value = new CrossDissolveTransition();
        locked.ExitTransition.Value = new WipeTransition();
        var text = new TextBlock { Name = { Value = "Caption" }, Text = { Value = "Hello" } };
        var opacity = new KeyFrameAnimation<float>();
        opacity.KeyFrames.Add(new KeyFrame<float> { KeyTime = { Value = MediaTime.Zero }, Value = { Value = 0 }, Easing = { Value = new LinearEasing() } }, out _);
        opacity.KeyFrames.Add(new KeyFrame<float> { KeyTime = { Value = MediaTime.FromSeconds(1) }, Value = { Value = 100 }, Easing = { Value = new SineEaseOut() } }, out _);
        text.Opacity.SetKeyFrameAnimation(opacity);
        locked.AddObject(text);
        var group = new TransformGroup();
        group.Children.Add(new RotationTransform { Rotation = { Value = 15 } });
        group.Children.Add((Transform)CoreSerializer.DeserializeFromJsonObject(
            new JsonObject
            {
                ["$type"] = "[Missing.Plugin]Missing.Namespace:MissingTransform",
                ["Id"] = Guid.NewGuid().ToString(),
            },
            typeof(Transform)));
        locked.AddObject(new RectShape
        {
            Name = { Value = "Box" },
            Fill = { Value = new SolidColorBrush(Colors.Orange) },
            Transform = { Value = group },
            FilterEffect = { Value = new Blur { Sigma = { Value = new Size(4, 4) } } },
        });
        locked.IsLocked.Value = true;
        Element other = AddElement(scene, "Other", zIndex: 1);
        using var session = new AgentToolkitTestSession(scene);
        EditTools tools = session.CreateEditTools();

        ToolResult<ApplyEditResponse> result = tools.ApplyEdit(
            patch: ElementPatch(other, new JsonObject { [nameof(CoreObject.Name)] = "Renamed" }),
            schemaVersion: SchemaVersion.Current);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
            Assert.That(other.Name.Value, Is.EqualTo("Renamed"));
        });
    }

    // The diff reports "islocked" or "zindex" under that spelling, while the applier reads the
    // case-insensitive document as IsLocked or ZIndex.
    [TestCase("desired", "islocked")]
    [TestCase("desired", "zindex")]
    [TestCase("replace", "islocked")]
    public void Apply_edit_refuses_to_unlock_a_layer_through_differently_cased_members(string shape, string member)
    {
        Scene scene = TestWorkspace.CreateScene();
        AddElement(scene, "Title", zIndex: 0);
        var layer = new TimelineLayer { ZIndex = { Value = LockedLayer }, IsLocked = { Value = true } };
        scene.Layers.Add(layer);
        using var session = new AgentToolkitTestSession(scene);
        EditTools tools = session.CreateEditTools();
        string before = session.Documents.Read(scene).ToJsonString();

        ToolResult<ApplyEditResponse> result;
        if (shape == "desired")
        {
            JsonObject desired = AsMcpArgument(session.Documents.Read(scene));
            JsonObject layerJson = desired["Layers"]![0]!.AsObject();
            // The object ignores case, so this removes IsLocked or ZIndex before adding the new spelling.
            layerJson.Remove(member);
            layerJson[member] = member == "islocked" ? false : LockedLayer + 1;
            result = tools.ApplyEdit(desired: desired, schemaVersion: SchemaVersion.Current);
        }
        else
        {
            // $replace rebuilds the array from the patch's own objects, so the replacement keeps its
            // spelling and the case-insensitive lookup.
            JsonObject patch = AsMcpArgument(new JsonObject
            {
                ["Layers"] = new JsonArray(
                    new JsonObject { ["$replace"] = true },
                    new JsonObject { ["Id"] = layer.Id.Value.ToString(), ["zindex"] = LockedLayer, [member] = false })
            });
            result = tools.ApplyEdit(patch: patch, schemaVersion: SchemaVersion.Current);
        }

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.False);
            Assert.That(result.Error!.Message, Does.Contain($"Layer {LockedLayer} is locked, so an agent cannot unlock"));
            Assert.That(session.Documents.Read(scene).ToJsonString(), Is.EqualTo(before));
            Assert.That(scene.IsLayerLocked(LockedLayer), Is.True);
        });
    }

    [Test]
    public void Apply_edit_rejects_moving_an_element_onto_a_locked_layer_through_a_differently_cased_member()
    {
        Scene scene = TestWorkspace.CreateScene();
        Element element = AddElement(scene, "Title", zIndex: 0);
        scene.Layers.Add(new TimelineLayer { ZIndex = { Value = LockedLayer }, IsLocked = { Value = true } });
        using var session = new AgentToolkitTestSession(scene);
        EditTools tools = session.CreateEditTools();
        JsonObject desired = AsMcpArgument(session.Documents.Read(scene));
        JsonObject elementJson = desired["Elements"]![0]!.AsObject();
        elementJson.Remove("ZIndex");
        elementJson["zindex"] = LockedLayer;

        ToolResult<ApplyEditResponse> result = tools.ApplyEdit(desired: desired, schemaVersion: SchemaVersion.Current);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.False);
            Assert.That(result.Error!.Message, Does.Contain($"Layer {LockedLayer} is locked"));
            Assert.That(element.ZIndex.Value, Is.Zero);
        });
    }

    // The diff skips $type: an Id-less replacement gets a fresh Id, and LumaColor and PartsSplitEffect
    // have the same members, so the plan has no change while the applier swaps the effect.
    [Test]
    public void Apply_edit_rejects_swapping_the_type_of_an_object_inside_a_locked_element()
    {
        Scene scene = TestWorkspace.CreateScene();
        Element element = AddElement(scene, "Title", zIndex: 0);
        var rect = new RectShape { Name = { Value = "Box" } };
        rect.FilterEffect.Value = new LumaColor();
        element.AddObject(rect);
        element.IsLocked.Value = true;
        using var session = new AgentToolkitTestSession(scene);
        EditTools tools = session.CreateEditTools();
        JsonObject desired = session.Documents.Read(scene);
        JsonObject effect = desired["Elements"]![0]!["Objects"]![0]!["FilterEffect"]!.AsObject();
        effect.Remove("Id");
        effect["$type"] = IdentityHelper.WriteDiscriminator(typeof(PartsSplitEffect));

        ToolResult<ApplyEditResponse> result = tools.ApplyEdit(desired: desired, schemaVersion: SchemaVersion.Current);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.False);
            Assert.That(result.Error!.Message, Does.Contain($"({element.Id.Value}) is locked"));
            Assert.That(rect.FilterEffect.Value, Is.InstanceOf<LumaColor>());
        });
    }

    // As in the editor, a locked element keeps its group: it is not added to one, not taken out of
    // one, not added to a second group beside the one it keeps, and not left behind when a full
    // document drops Groups.
    [TestCase("add")]
    [TestCase("remove")]
    [TestCase("second")]
    [TestCase("drop")]
    public void Apply_edit_refuses_to_regroup_a_locked_element(string edit)
    {
        Scene scene = TestWorkspace.CreateScene();
        Element locked = AddElement(scene, "Title", zIndex: 0);
        locked.IsLocked.Value = true;
        Element first = AddElement(scene, "First", zIndex: 1);
        Element second = AddElement(scene, "Second", zIndex: 2);
        if (edit != "add")
        {
            scene.Groups.Add(ImmutableHashSet.Create(locked.Id.Value, first.Id.Value, second.Id.Value));
        }

        using var session = new AgentToolkitTestSession(scene);
        EditTools tools = session.CreateEditTools();
        string before = session.Documents.Read(scene).ToJsonString();

        ToolResult<ApplyEditResponse> result;
        if (edit == "drop")
        {
            JsonObject desired = session.Documents.Read(scene);
            desired.Remove("Groups");
            result = tools.ApplyEdit(desired: desired, schemaVersion: SchemaVersion.Current);
        }
        else
        {
            JsonArray groups = edit switch
            {
                "add" => new JsonArray($"{locked.Id.Value}:{first.Id.Value}"),
                "remove" => new JsonArray($"{first.Id.Value}:{second.Id.Value}"),
                // Scene.Groups accepts an Id in two groups; the unchanged group stays the first match.
                _ => new JsonArray($"{locked.Id.Value}:{first.Id.Value}:{second.Id.Value}", $"{locked.Id.Value}:{first.Id.Value}"),
            };
            result = tools.ApplyEdit(
                patch: new JsonObject { ["Groups"] = groups },
                schemaVersion: SchemaVersion.Current);
        }

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.False);
            Assert.That(result.Error!.Message, Does.Contain($"({locked.Id.Value}) is locked, so an agent cannot add it to a group"));
            Assert.That(session.Documents.Read(scene).ToJsonString(), Is.EqualTo(before));
        });
    }

    // Only a corrupted project puts an element in two groups, and then the groups before and after the
    // edit cannot be matched: one group could disappear while the other still holds the element.
    [Test]
    public void Apply_edit_refuses_edits_while_a_locked_element_is_in_overlapping_groups()
    {
        Scene scene = TestWorkspace.CreateScene();
        Element locked = AddElement(scene, "Title", zIndex: 0);
        locked.IsLocked.Value = true;
        Element first = AddElement(scene, "First", zIndex: 1);
        Element second = AddElement(scene, "Second", zIndex: 2);
        scene.Groups.Add(ImmutableHashSet.Create(locked.Id.Value, first.Id.Value));
        scene.Groups.Add(ImmutableHashSet.Create(locked.Id.Value, first.Id.Value, second.Id.Value));
        using var session = new AgentToolkitTestSession(scene);
        EditTools tools = session.CreateEditTools();
        string before = session.Documents.Read(scene).ToJsonString();

        ToolResult<ApplyEditResponse> result = tools.ApplyEdit(
            patch: new JsonObject { ["Groups"] = new JsonArray($"{locked.Id.Value}:{first.Id.Value}") },
            schemaVersion: SchemaVersion.Current);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.False);
            Assert.That(result.Error!.Message, Does.Contain("is in more than one group"));
            Assert.That(result.Error.Hint, Does.Contain("overlapping groups"));
            Assert.That(session.Documents.Read(scene).ToJsonString(), Is.EqualTo(before));
        });
    }

    // Other members may leave a locked element's group, and deleting the last of them dissolves it,
    // as in the editor.
    [TestCase("leave")]
    [TestCase("delete")]
    public void Apply_edit_lets_other_members_leave_a_locked_elements_group(string edit)
    {
        Scene scene = TestWorkspace.CreateScene();
        Element locked = AddElement(scene, "Title", zIndex: 0);
        locked.IsLocked.Value = true;
        Element first = AddElement(scene, "First", zIndex: 1);
        Element second = AddElement(scene, "Second", zIndex: 2);
        scene.Groups.Add(edit == "leave"
            ? ImmutableHashSet.Create(locked.Id.Value, first.Id.Value, second.Id.Value)
            : ImmutableHashSet.Create(locked.Id.Value, first.Id.Value));
        using var session = new AgentToolkitTestSession(scene);
        EditTools tools = session.CreateEditTools();

        ToolResult<ApplyEditResponse> result = tools.ApplyEdit(
            patch: edit == "leave"
                ? new JsonObject { ["Groups"] = new JsonArray($"{locked.Id.Value}:{second.Id.Value}") }
                : ElementPatch(first, new JsonObject { ["$delete"] = true }),
            schemaVersion: SchemaVersion.Current);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
            if (edit == "leave")
            {
                Assert.That(scene.Groups.Single(), Is.EquivalentTo(new[] { locked.Id.Value, second.Id.Value }));
            }
            else
            {
                Assert.That(scene.Groups, Is.Empty);
                Assert.That(scene.Children, Does.Not.Contain(first));
            }
        });
    }

    // Locked members of one group share the check of the group they keep, and each of them must still keep it.
    [TestCase(true)]
    [TestCase(false)]
    public void Apply_edit_checks_each_locked_member_of_a_group(bool keepBoth)
    {
        Scene scene = TestWorkspace.CreateScene();
        Element first = AddElement(scene, "First locked", zIndex: 0);
        Element second = AddElement(scene, "Second locked", zIndex: 1);
        Element other = AddElement(scene, "Other", zIndex: 2);
        first.IsLocked.Value = true;
        second.IsLocked.Value = true;
        scene.Groups.Add(ImmutableHashSet.Create(first.Id.Value, second.Id.Value, other.Id.Value));
        using var session = new AgentToolkitTestSession(scene);
        EditTools tools = session.CreateEditTools();

        ToolResult<ApplyEditResponse> result = tools.ApplyEdit(
            patch: new JsonObject
            {
                ["Groups"] = new JsonArray(keepBoth
                    ? $"{first.Id.Value}:{second.Id.Value}"
                    : $"{first.Id.Value}:{other.Id.Value}")
            },
            schemaVersion: SchemaVersion.Current);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.EqualTo(keepBoth), result.Error?.Message);
            if (keepBoth)
            {
                Assert.That(scene.Groups.Single(), Is.EquivalentTo(new[] { first.Id.Value, second.Id.Value }));
            }
            else
            {
                Assert.That(result.Error!.Message, Does.Contain($"({second.Id.Value}) is locked, so an agent cannot add it to a group"));
            }
        });
    }

    // Each locked member's new group can be part of the old one and still part it from another locked member,
    // which the editor cannot do. Together they keep one group, and the other members may form their own.
    [TestCase(true)]
    [TestCase(false)]
    public void Apply_edit_keeps_the_locked_members_of_a_group_together(bool together)
    {
        Scene scene = TestWorkspace.CreateScene();
        Element first = AddElement(scene, "First locked", zIndex: 0);
        Element second = AddElement(scene, "Second locked", zIndex: 1);
        Element firstOther = AddElement(scene, "First other", zIndex: 2);
        Element secondOther = AddElement(scene, "Second other", zIndex: 3);
        first.IsLocked.Value = true;
        second.IsLocked.Value = true;
        scene.Groups.Add(ImmutableHashSet.Create(first.Id.Value, second.Id.Value, firstOther.Id.Value, secondOther.Id.Value));
        using var session = new AgentToolkitTestSession(scene);
        EditTools tools = session.CreateEditTools();
        string before = session.Documents.Read(scene).ToJsonString();

        ToolResult<ApplyEditResponse> result = tools.ApplyEdit(
            patch: new JsonObject
            {
                ["Groups"] = together
                    ? new JsonArray($"{first.Id.Value}:{second.Id.Value}", $"{firstOther.Id.Value}:{secondOther.Id.Value}")
                    : new JsonArray($"{first.Id.Value}:{firstOther.Id.Value}", $"{second.Id.Value}:{secondOther.Id.Value}")
            },
            schemaVersion: SchemaVersion.Current);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.EqualTo(together), result.Error?.Message);
            if (together)
            {
                Assert.That(scene.Groups, Has.Count.EqualTo(2));
                Assert.That(scene.Groups[0], Is.EquivalentTo(new[] { first.Id.Value, second.Id.Value }));
                Assert.That(scene.Groups[1], Is.EquivalentTo(new[] { firstOther.Id.Value, secondOther.Id.Value }));
            }
            else
            {
                Assert.That(result.Error!.Message, Does.Contain($"({second.Id.Value}) is locked, so an agent cannot add it to a group"));
                Assert.That(session.Documents.Read(scene).ToJsonString(), Is.EqualTo(before));
            }
        });
    }

    // Each locked element used to scan every group, so an edit cost locked elements × groups.
    [Test]
    public void Apply_edit_walks_the_groups_once_however_many_elements_are_locked()
    {
        Scene scene = TestWorkspace.CreateScene();
        Element[] locked = [.. Enumerable.Range(0, 64).Select(index => AddElement(scene, $"Locked {index}", zIndex: 0))];
        Element other = AddElement(scene, "Other", zIndex: 1);
        foreach (Element element in locked)
        {
            element.IsLocked.Value = true;
        }

        scene.Groups.Add(ImmutableHashSet.Create(locked[0].Id.Value, locked[1].Id.Value));
        using var session = new AgentToolkitTestSession(scene);
        EditTools tools = session.CreateEditTools();
        int accesses = 0;
        ((ListProperty<ImmutableHashSet<Guid>>)scene.Groups).BeforeAccess = () => accesses++;

        ToolResult<ApplyEditResponse> result = tools.ApplyEdit(
            patch: ElementPatch(other, new JsonObject { [nameof(Element.Name)] = "Renamed" }),
            schemaVersion: SchemaVersion.Current);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
            Assert.That(accesses, Is.LessThan(locked.Length));
        });
    }

    // A corrupted project can repeat an element Id, and the applier edits whichever copy comes first.
    // This edit renames the locked second copy and locks the first one so that the copies look alike.
    [Test]
    public void Apply_edit_refuses_edits_while_a_locked_element_shares_its_id()
    {
        Scene scene = TestWorkspace.CreateScene();
        Element first = AddElement(scene, "A", zIndex: 0);
        Element locked = AddElement(scene, "B", zIndex: 1);
        locked.Id.Value = first.Id.Value;
        locked.IsLocked.Value = true;
        AddElement(scene, "Y", zIndex: 2);
        AddElement(scene, "Z", zIndex: 3);
        using var session = new AgentToolkitTestSession(scene);
        EditTools tools = session.CreateEditTools();
        JsonObject desired = session.Documents.Read(scene);
        JsonArray elements = desired["Elements"]!.AsArray();
        JsonObject original = elements[0]!.DeepClone().AsObject();
        JsonObject renamed = original.DeepClone().AsObject();
        renamed[nameof(CoreObject.Name)] = "C";
        original[nameof(Element.IsLocked)] = true;
        JsonObject lockedCopy = elements[1]!.DeepClone().AsObject();
        lockedCopy[nameof(CoreObject.Name)] = "E";
        // The first two entries with the Id edit the first copy; once it has moved behind the locked
        // copy, the last entry edits the locked one.
        desired["Elements"] = new JsonArray(renamed, elements[2]!.DeepClone(), original, lockedCopy);

        ToolResult<ApplyEditResponse> result = tools.ApplyEdit(desired: desired, schemaVersion: SchemaVersion.Current);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.False);
            Assert.That(result.Error!.Message, Does.Contain("shares its Id with another element"));
            Assert.That(result.Error.Hint, Does.Contain("duplicate element Ids"));
            Assert.That(locked.Name.Value, Is.EqualTo("B"));
            Assert.That(scene.Children, Has.Count.EqualTo(4));
        });
    }

    // A corrupted project can repeat a layer Id; then the copy that stays vouches for the locked copy a
    // full document removes.
    [Test]
    public void Apply_edit_refuses_edits_while_a_locked_layer_shares_its_id()
    {
        Scene scene = TestWorkspace.CreateScene();
        AddElement(scene, "Title", zIndex: 0);
        var kept = new TimelineLayer { ZIndex = { Value = LockedLayer }, IsLocked = { Value = true } };
        var removed = new TimelineLayer { ZIndex = { Value = LockedLayer }, IsLocked = { Value = true }, Name = { Value = "Copy" } };
        removed.Id.Value = kept.Id.Value;
        scene.Layers.Add(kept);
        scene.Layers.Add(removed);
        using var session = new AgentToolkitTestSession(scene);
        EditTools tools = session.CreateEditTools();
        JsonObject desired = session.Documents.Read(scene);
        desired["Layers"]!.AsArray().RemoveAt(1);

        ToolResult<ApplyEditResponse> result = tools.ApplyEdit(desired: desired, schemaVersion: SchemaVersion.Current);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.False);
            Assert.That(result.Error!.Message, Does.Contain("shares its Id with another layer"));
            Assert.That(result.Error.Hint, Does.Contain("duplicate layer Ids"));
            Assert.That(scene.Layers, Has.Count.EqualTo(2));
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public void Duplicate_object_rejects_an_object_in_a_locked_element(bool wrapInGroup)
    {
        Scene scene = TestWorkspace.CreateScene();
        Element element = AddElement(scene, "Title", zIndex: 0);
        var rect = new RectShape { Name = { Value = "Box" } };
        element.AddObject(rect);
        element.IsLocked.Value = true;
        using var session = new AgentToolkitTestSession(scene);
        EditTools tools = session.CreateEditTools();

        ToolResult<DuplicateObjectResponse> result = tools.DuplicateObject(rect.Id.Value.ToString(), wrapInGroup: wrapInGroup);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.False);
            Assert.That(result.Error!.Code, Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(result.Error.Message, Does.Contain($"({element.Id.Value}) is locked"));
            Assert.That(element.Objects, Is.EqualTo(new[] { rect }));
        });
    }

    // Saving would not write an edit that leaves an element that could not be fully loaded unrepaired.
    [TestCase(false)]
    [TestCase(true)]
    public void Apply_edit_rejects_an_edit_that_leaves_a_protected_element_unrepaired(bool unreadable)
    {
        Element element = CreateProtectedElement(out Scene scene, unreadable);
        string name = element.Name.Value;
        using var session = new AgentToolkitTestSession(scene);
        EditTools tools = session.CreateEditTools();

        ToolResult<ApplyEditResponse> result = tools.ApplyEdit(
            patch: ElementPatch(element, new JsonObject { [nameof(CoreObject.Name)] = "Renamed" }),
            schemaVersion: SchemaVersion.Current);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.False);
            Assert.That(result.Error!.Code, Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(result.Error.Message, Does.Contain($"{element.Id.Value}").And.Contain("could not be fully loaded"));
            Assert.That(element.Name.Value, Is.EqualTo(name));
        });
    }

    [TestCase("repair", false)]
    [TestCase("repair", true)]
    [TestCase("delete", false)]
    public void Apply_edit_accepts_repairing_or_deleting_a_protected_element(string edit, bool unreadable)
    {
        Element element = CreateProtectedElement(out Scene scene, unreadable);
        using var session = new AgentToolkitTestSession(scene);
        EditTools tools = session.CreateEditTools();
        JsonObject members = edit == "delete"
            ? new JsonObject { ["$delete"] = true }
            : new JsonObject
            {
                [nameof(Element.Objects)] = new JsonArray(
                    new JsonObject { ["Id"] = element.Objects.Single().Id.Value.ToString(), ["$delete"] = true }),
            };

        ToolResult<ApplyEditResponse> result = tools.ApplyEdit(
            patch: ElementPatch(element, members), schemaVersion: SchemaVersion.Current);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
            if (edit == "delete")
            {
                Assert.That(scene.Children, Is.Empty);
            }
            else
            {
                Assert.That(element.Objects, Is.Empty);
                Assert.That(element.IsRecoveryProtected, Is.False, "The repair completes, so later edits are saved.");
            }
        });
    }

    // Loading dropped the holder's unreadable transform, which the agent's copy of the scene cannot show, so only
    // deleting the holder repairs the element; renaming the element is refused (#2974).
    [TestCase("rename", false)]
    [TestCase("delete-holder", true)]
    public void Apply_edit_repairs_a_dropped_value_only_by_deleting_the_object_that_held_it(string edit, bool accepted)
    {
        Element element = CreateElementWithADroppedValue(out Scene scene);
        EngineObject holder = element.Objects.Single();
        using var session = new AgentToolkitTestSession(scene);
        EditTools tools = session.CreateEditTools();
        JsonObject members = edit == "rename"
            ? new JsonObject { [nameof(CoreObject.Name)] = "Renamed" }
            : new JsonObject
            {
                [nameof(Element.Objects)] = new JsonArray(
                    new JsonObject { ["Id"] = holder.Id.Value.ToString(), ["$delete"] = true }),
            };

        ToolResult<ApplyEditResponse> result = tools.ApplyEdit(
            patch: ElementPatch(element, members), schemaVersion: SchemaVersion.Current);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.EqualTo(accepted), result.Error?.Message);
            Assert.That(element.IsRecoveryProtected, Is.EqualTo(!accepted));
            Assert.That(element.Objects.Contains(holder), Is.EqualTo(!accepted));
        });
    }

    // Reads its transform as any object and keeps it only as a transform, so loading drops the fallback for a missing one.
    [SuppressResourceClassGeneration]
    public sealed class DroppingTransformHolder : EngineObject
    {
        public DroppingTransformHolder() => ScanProperties<DroppingTransformHolder>();

        public IExpressionProperty<DisplacementMapTransform?> Transform { get; } = Property.CreateExpression<DisplacementMapTransform?>();

        public override void Deserialize(ICoreSerializationContext context)
        {
            Id.Value = context.GetValue<Guid>(nameof(Id));
            Transform.Value = context.GetValue<EngineObject>(nameof(Transform)) as DisplacementMapTransform;
        }
    }

    private static Element CreateElementWithADroppedValue(out Scene scene)
    {
        Scene created = TestWorkspace.CreateScene();
        var holder = new DroppingTransformHolder();
        holder.Transform.Value = new DisplacementMapTranslateTransform();
        AddElement(created, "Dropped", zIndex: 0).AddObject(holder);
        CoreSerializer.StoreToUri(created, created.Uri!);
        string elementPath = created.Children.Single().Uri!.LocalPath;
        JsonObject json = JsonNode.Parse(File.ReadAllText(elementPath))!.AsObject();
        json[nameof(Element.Objects)]![0]![nameof(DroppingTransformHolder.Transform)]!["$type"]
            = "[Missing.Plugin]Missing.Namespace:MissingTransform";
        File.WriteAllText(elementPath, json.ToJsonString());

        scene = CoreSerializer.RestoreFromUri<Scene>(created.Uri!);
        Element element = scene.Children.Single();
        Assert.That(element.IsRecoveryProtected, Is.True);
        return element;
    }

    // Protects the element with a keyframe easing from a missing assembly, or with an unreadable file, and reopens it.
    // As in the timeline, the transition a locked element blends with stays, also when the element after it sets it.
    [Test]
    public void Apply_edit_rejects_changing_the_transition_a_locked_element_blends_with()
    {
        Scene scene = TestWorkspace.CreateScene();
        Element locked = AddElement(scene, "Locked", zIndex: 0);
        Element next = AddElement(scene, "Next", zIndex: 0);
        next.Start.Value = locked.Range.End;
        next.EnterTransition.Value = new CrossDissolveTransition { Duration = { Value = MediaTime.FromSeconds(1) } };
        locked.IsLocked.Value = true;
        using var session = new AgentToolkitTestSession(scene);
        JsonObject document = session.Documents.Read(scene);
        FindElement(document, next).Remove(nameof(Element.EnterTransition));

        ToolResult<ApplyEditResponse> result = session.CreateEditTools()
            .ApplyEdit(desired: document, schemaVersion: SchemaVersion.Current);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.False);
            Assert.That(result.Error!.Code, Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(result.Error.Message, Does.Contain($"'Locked' ({locked.Id.Value}) is locked, so the transition at its end"));
            Assert.That(next.EnterTransition.Value, Is.Not.Null);
        });
    }

    // Both sides' durations set the time a boundary blends over, so the other side's stays too.
    [Test]
    public void Apply_edit_rejects_changing_the_duration_on_the_other_side_of_a_locked_element_boundary()
    {
        Scene scene = TestWorkspace.CreateScene();
        Element previous = AddElement(scene, "Previous", zIndex: 0);
        Element locked = AddElement(scene, "Locked", zIndex: 0);
        locked.Start.Value = previous.Range.End;
        previous.ExitTransition.Value = new CrossDissolveTransition { Duration = { Value = MediaTime.FromSeconds(1) } };
        locked.EnterTransition.Value = new CrossDissolveTransition { Duration = { Value = MediaTime.FromSeconds(1) } };
        locked.IsLocked.Value = true;
        using var session = new AgentToolkitTestSession(scene);
        JsonObject document = session.Documents.Read(scene);
        FindElement(document, previous)[nameof(Element.ExitTransition)]![nameof(ClipTransition.Duration)] =
            TimeSpan.FromSeconds(2).ToString("c");

        ToolResult<ApplyEditResponse> result = session.CreateEditTools()
            .ApplyEdit(desired: document, schemaVersion: SchemaVersion.Current);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.False);
            Assert.That(result.Error!.Code, Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(result.Error.Message, Does.Contain($"'Locked' ({locked.Id.Value}) is locked, so the transition at its start"));
            Assert.That(previous.ExitTransition!.Value.Duration.Value, Is.EqualTo(MediaTime.FromSeconds(1)));
        });
    }

    // As placement keeps clips apart, no element comes to overlap a locked element on its layer.
    [TestCase("move")]
    [TestCase("insert")]
    public void Apply_edit_rejects_placing_an_element_over_a_locked_element(string edit)
    {
        Scene scene = TestWorkspace.CreateScene();
        Element locked = AddElement(scene, "Locked", zIndex: 0);
        Element other = AddElement(scene, "Other", zIndex: 0);
        locked.IsLocked.Value = true;
        using var session = new AgentToolkitTestSession(scene);
        JsonObject patch = edit == "move"
            ? ElementPatch(other, new JsonObject { [nameof(Element.Start)] = TimeSpan.FromSeconds(1).ToString("c") })
            : InsertPatch("New title", zIndex: 0);

        ToolResult<ApplyEditResponse> result = session.CreateEditTools()
            .ApplyEdit(patch: patch, schemaVersion: SchemaVersion.Current);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.False);
            Assert.That(result.Error!.Code, Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(result.Error.Message, Does.Contain($"would overlap locked element 'Locked' ({locked.Id.Value})"));
            Assert.That(scene.Children, Has.Count.EqualTo(2));
            Assert.That(other.Start.Value, Is.EqualTo(MediaTime.FromSeconds(3)));
        });
    }

    // Elements on one layer draw in Elements order, so one that overlaps a locked element keeps its side of it.
    [Test]
    public void Apply_edit_rejects_reordering_an_element_that_overlaps_a_locked_element()
    {
        (Scene scene, Element locked, Element above) = CreateOverlappingLockedElement();
        using var session = new AgentToolkitTestSession(scene);
        JsonObject document = session.Documents.Read(scene);
        JsonArray elements = document["Elements"]!.AsArray();
        JsonNode first = elements[0]!;
        elements.RemoveAt(0);
        elements.Add(first);

        ToolResult<ApplyEditResponse> result = session.CreateEditTools()
            .ApplyEdit(desired: document, schemaVersion: SchemaVersion.Current);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.False);
            Assert.That(result.Error!.Code, Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(result.Error.Message, Does.Contain($"'Above' ({above.Id.Value}) overlaps locked element 'Locked'"));
            Assert.That(scene.Children, Is.EqualTo(new[] { locked, above }));
        });
    }

    // Of several elements that come to overlap a locked one, the first in Elements order is named, whatever their times.
    [Test]
    public void Apply_edit_names_the_first_element_placed_over_a_locked_element_in_elements_order()
    {
        Scene scene = TestWorkspace.CreateScene();
        Element locked = AddElement(scene, "Locked", zIndex: 0);
        locked.Length.Value = MediaTime.FromSeconds(10);
        locked.IsLocked.Value = true;
        Element first = AddElement(scene, "First", zIndex: 0);
        first.Start.Value = MediaTime.FromSeconds(20);
        Element second = AddElement(scene, "Second", zIndex: 0);
        second.Start.Value = MediaTime.FromSeconds(30);
        using var session = new AgentToolkitTestSession(scene);

        ToolResult<ApplyEditResponse> result = session.CreateEditTools().ApplyEdit(
            patch: new JsonObject
            {
                ["Elements"] = new JsonArray(
                    new JsonObject { ["Id"] = first.Id.Value.ToString(), [nameof(Element.Start)] = TimeSpan.FromSeconds(5).ToString("c") },
                    new JsonObject { ["Id"] = second.Id.Value.ToString(), [nameof(Element.Start)] = TimeSpan.FromSeconds(1).ToString("c") })
            },
            schemaVersion: SchemaVersion.Current);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.False);
            Assert.That(result.Error!.Message, Does.Contain($"'First' ({first.Id.Value}) would overlap locked element"));
        });
    }

    // Elements below and above a locked element each keep their side of it, and the first of them in Elements
    // order is named, whatever their times.
    [TestCase("reverse", "Below")]
    [TestCase("above to the bottom", "Above")]
    [TestCase("below to the top", "Below")]
    public void Apply_edit_rejects_moving_an_overlapping_element_across_a_locked_element(string edit, string named)
    {
        Scene scene = TestWorkspace.CreateScene();
        Element below = AddElement(scene, "Below", zIndex: 0);
        below.Start.Value = MediaTime.FromSeconds(1);
        Element locked = AddElement(scene, "Locked", zIndex: 0);
        locked.Start.Value = MediaTime.Zero;
        locked.Length.Value = MediaTime.FromSeconds(10);
        locked.IsLocked.Value = true;
        Element above = AddElement(scene, "Above", zIndex: 0);
        above.Start.Value = MediaTime.Zero;
        using var session = new AgentToolkitTestSession(scene);
        JsonObject document = session.Documents.Read(scene);
        JsonArray elements = document["Elements"]!.AsArray();
        JsonNode[] current = [.. elements.Select(item => item!.DeepClone())];
        document["Elements"] = edit switch
        {
            "reverse" => new JsonArray(current[2], current[1], current[0]),
            "above to the bottom" => new JsonArray(current[2], current[0], current[1]),
            _ => new JsonArray(current[1], current[2], current[0]),
        };

        ToolResult<ApplyEditResponse> result = session.CreateEditTools()
            .ApplyEdit(desired: document, schemaVersion: SchemaVersion.Current);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.False);
            Assert.That(result.Error!.Message, Does.Contain($"'{named}' ("));
            Assert.That(result.Error.Message, Does.Contain("overlaps locked element 'Locked'"));
            Assert.That(scene.Children, Is.EqualTo(new[] { below, locked, above }));
        });
    }

    // An element that overlapped a locked element before the edit may stay there and change.
    [Test]
    public void Apply_edit_lets_an_element_that_already_overlaps_a_locked_element_change()
    {
        (Scene scene, _, Element above) = CreateOverlappingLockedElement();
        using var session = new AgentToolkitTestSession(scene);

        ToolResult<ApplyEditResponse> result = session.CreateEditTools().ApplyEdit(
            patch: ElementPatch(above, new JsonObject { [nameof(CoreObject.Name)] = "Renamed" }),
            schemaVersion: SchemaVersion.Current);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
            Assert.That(above.Name.Value, Is.EqualTo("Renamed"));
        });
    }

    // A locked element with another element over it on its layer, drawn above it.
    private static (Scene Scene, Element Locked, Element Above) CreateOverlappingLockedElement()
    {
        Scene scene = TestWorkspace.CreateScene();
        Element locked = AddElement(scene, "Locked", zIndex: 0);
        Element above = AddElement(scene, "Above", zIndex: 0);
        above.Start.Value = locked.Start.Value;
        locked.IsLocked.Value = true;
        return (scene, locked, above);
    }

    private static JsonObject FindElement(JsonObject document, Element element)
        => document["Elements"]!.AsArray().OfType<JsonObject>().Single(item => (string?)item["Id"] == element.Id.Value.ToString());

    private static Element CreateProtectedElement(out Scene scene, bool unreadable = false)
    {
        Scene created = TestWorkspace.CreateScene();
        AddElement(created, "Protected", zIndex: 0).AddObject(new RectShape());
        CoreSerializer.StoreToUri(created, created.Uri!);
        string elementPath = created.Children.Single().Uri!.LocalPath;
        var animation = new KeyFrameAnimation<float>();
        animation.KeyFrames.Add(new KeyFrame<float> { Value = { Value = 32 } });
        var shape = new RectShape();
        shape.Width.SetKeyFrameAnimation(animation);
        JsonObject animationJson = CoreSerializer.SerializeToJsonObject(shape)["Animations"]![nameof(RectShape.Width)]!
            .DeepClone().AsObject();
        animationJson[nameof(IKeyFrameAnimation.KeyFrames)]![0]![nameof(KeyFrame.Easing)] = "[Missing.Assembly]Missing.Namespace:MissingEasing";
        JsonObject json = JsonNode.Parse(File.ReadAllText(elementPath))!.AsObject();
        JsonObject shapeJson = json[nameof(Element.Objects)]![0]!.AsObject();
        (shapeJson["Animations"] ??= new JsonObject())[nameof(RectShape.Width)] = animationJson;
        File.WriteAllText(elementPath, unreadable ? """{"Objects":[""" : json.ToJsonString());

        scene = CoreSerializer.RestoreFromUri<Scene>(created.Uri!);
        Element element = scene.Children.Single();
        Assert.That(element.IsRecoveryProtected, Is.True);
        return element;
    }

    private static JsonObject AsMcpArgument(JsonObject json)
    {
        return JsonNode.Parse(json.ToJsonString(), s_mcpArguments)!.AsObject();
    }

    private static JsonObject ElementPatch(Element element, JsonObject members)
    {
        members["Id"] = element.Id.Value.ToString();
        return new JsonObject { ["Elements"] = new JsonArray(members) };
    }

    private static JsonObject LayerPatch(TimelineLayer layer, JsonObject members)
    {
        members["Id"] = layer.Id.Value.ToString();
        return new JsonObject { ["Layers"] = new JsonArray(members) };
    }

    private static JsonObject InsertPatch(string name, int zIndex)
    {
        return new JsonObject
        {
            ["Elements"] = new JsonArray(new JsonObject
            {
                ["$type"] = "[Beutl.ProjectSystem]:Element",
                [nameof(CoreObject.Name)] = name,
                [nameof(Element.Start)] = TimeSpan.Zero.ToString("c"),
                [nameof(Element.Length)] = TimeSpan.FromSeconds(2).ToString("c"),
                [nameof(Element.ZIndex)] = zIndex,
            })
        };
    }

    private static Element AddElement(Scene scene, string name, int zIndex)
    {
        var element = new Element
        {
            Name = { Value = name },
            Start = { Value = MediaTime.FromSeconds(scene.Children.Count * 3) },
            Length = { Value = MediaTime.FromSeconds(2) },
            ZIndex = { Value = zIndex },
            Uri = new Uri(Path.Combine(Path.GetDirectoryName(scene.Uri!.LocalPath)!, $"{Guid.NewGuid():N}.belm"))
        };
        scene.Children.Add(element);
        return element;
    }
}

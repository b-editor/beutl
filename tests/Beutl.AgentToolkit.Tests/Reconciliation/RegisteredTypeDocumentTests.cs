using System.Collections;
using System.Text.Json.Nodes;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Tests.Helpers;
using Beutl.AgentToolkit.Tools;
using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Audio;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transitions;
using Beutl.JsonConverters;
using Beutl.NodeGraph;
using Beutl.ProjectSystem;
using Beutl.Serialization;

namespace Beutl.AgentToolkit.Tests.Reconciliation;

// The applier repeats the serializer's populate rules from outside, so each type that a document can name is checked:
// one written with nothing but its $type is what its constructor builds, and writing back what was read changes nothing.
[TestFixture]
public sealed class RegisteredTypeDocumentTests
{
    private static IEnumerable<TestCaseData> Types()
        => TestRegisteredTypes.All()
            .OrderBy(type => type.FullName, StringComparer.Ordinal)
            .Select(type => new TestCaseData(type).SetArgDisplayNames(type.Name));

    [TestCaseSource(nameof(Types))]
    public void A_document_with_only_the_type_creates_what_the_constructor_does(Type type)
    {
        Scene scene = TestWorkspace.CreateScene();
        using var session = new AgentToolkitTestSession(scene);
        EditTools tools = session.CreateEditTools();
        Placement placement = Place(type);

        ToolResult<ApplyEditResponse> apply = tools.ApplyEdit(patch: placement.Patch, schemaVersion: SchemaVersion.Current);

        Assert.That(apply.IsSuccess, Is.True,
            $"{apply.Error?.Message} If a document puts an object of this type somewhere else, teach Place() where.");
        object actual = placement.Find(scene);
        Assert.That(actual, Is.TypeOf(type));
        Assert.That(Describe(actual), Is.EqualTo(Describe(Activator.CreateInstance(type)!)),
            "Writing only the $type did not create what the constructor does. Fix how the applier populates a new object "
            + "of this type, or list it in s_leftOut with the reason.");
    }

    [TestCaseSource(nameof(Types))]
    public void Writing_back_the_document_that_was_read_changes_nothing(Type type)
    {
        Scene scene = TestWorkspace.CreateScene();
        using var session = new AgentToolkitTestSession(scene);
        EditTools tools = session.CreateEditTools();
        ToolResult<ApplyEditResponse> insert = tools.ApplyEdit(patch: Place(type).Patch, schemaVersion: SchemaVersion.Current);
        Assert.That(insert.IsSuccess, Is.True, insert.Error?.Message);
        JsonObject document = session.Documents.Read(scene);
        CoreObject[] before = [.. scene.EnumerateAllChildren<CoreObject>()];
        object? recorded = session.History.PeekUndo();

        ToolResult<ApplyEditResponse> apply = tools.ApplyEdit(desired: (JsonObject)document.DeepClone());

        Assert.Multiple(() =>
        {
            Assert.That(apply.IsSuccess, Is.True, apply.Error?.Message);
            Assert.That(apply.Value?.ChangeCount, Is.Zero);
            Assert.That(session.History.PeekUndo(), Is.SameAs(recorded), "The write was recorded in the history.");
            Assert.That(session.Documents.Read(scene).ToJsonString(), Is.EqualTo(document.ToJsonString()));
            Assert.That(
                before.Except<CoreObject>(scene.EnumerateAllChildren<CoreObject>(), ReferenceEqualityComparer.Instance)
                    .Select(item => item.GetType().Name),
                Is.Empty,
                "Replaced");
        });
    }

    // Where a document puts an object of the type, and where the object is after the edit.
    private sealed record Placement(JsonObject Patch, Func<Scene, object> Find);

    private static Placement Place(Type type)
    {
        if (type == typeof(Element))
        {
            return new(Elements(NewElement()), scene => scene.Children.Single());
        }

        if (type == typeof(SceneMarker))
        {
            return new(new JsonObject { [nameof(Scene.Markers)] = new JsonArray(Discriminated(type)) },
                scene => scene.Markers.Single());
        }

        if (type == typeof(SceneInput))
        {
            return new(new JsonObject { [nameof(Scene.Inputs)] = new JsonArray(Discriminated(type)) },
                scene => scene.Inputs.Single());
        }

        if (type == typeof(ElementMarker))
        {
            JsonObject marked = NewElement(Discriminated(typeof(RectShape)));
            marked[nameof(Element.Markers)] = new JsonArray(Discriminated(type));
            return new(Elements(marked), scene => scene.Children.Single().Markers.Single());
        }

        if (type.IsAssignableTo(typeof(Easing)))
        {
            JsonObject animated = Discriminated(typeof(RectShape));
            // The $kf shorthand names an easing with a string, so the object form is written out.
            JsonObject keyFrame = Discriminated(typeof(KeyFrame<float>));
            keyFrame[nameof(IKeyFrame.KeyTime)] = "00:00:00.5";
            keyFrame[nameof(KeyFrame<float>.Value)] = 50;
            keyFrame[nameof(KeyFrame.Easing)] = Discriminated(type);
            JsonObject animation = Discriminated(typeof(KeyFrameAnimation<float>));
            animation[nameof(KeyFrameAnimation<float>.KeyFrames)] = new JsonArray(keyFrame);
            animated["Animations"] = new JsonObject { [nameof(Drawable.Opacity)] = animation };
            return new(Elements(NewElement(animated)), scene =>
            {
                var rect = (RectShape)scene.Children.Single().Objects.Single();
                return ((KeyFrame<float>)((KeyFrameAnimation<float>)rect.Opacity.GetKeyFrameAnimation()!).KeyFrames.Single()).Easing.Value;
            });
        }

        if (type.IsAssignableTo(typeof(ClipTransition)))
        {
            JsonObject entering = NewElement(Discriminated(typeof(RectShape)));
            entering[nameof(Element.EnterTransition)] = Discriminated(type);
            return new(Elements(entering), scene => scene.Children.Single().EnterTransition.Value!);
        }

        if (type.IsAssignableTo(typeof(GraphNode)))
        {
            JsonObject graph = Discriminated(typeof(NodeGraphDrawable));
            graph["Model"] = new JsonObject { ["Nodes"] = new JsonArray(Discriminated(type)) };
            return new(Elements(NewElement(graph)), scene =>
                ((NodeGraphDrawable)scene.Children.Single().Objects.Single()).Model.Value!.Nodes.Single());
        }

        return PlaceObject(type);
    }

    // An engine object is an element's own object when it draws or plays, and otherwise sits in a property of an object
    // that does. The names of those properties are the way back to it.
    private static Placement PlaceObject(Type type)
    {
        var path = new List<(Type Holder, string Property, bool IsList)>();
        Type current = type;
        var seen = new HashSet<Type> { type };
        while (!current.IsAssignableTo(typeof(Drawable)) && !current.IsAssignableTo(typeof(Sound)))
        {
            if (FindHolder(current, seen) is not { } holder)
                break;

            path.Insert(0, holder);
            current = holder.Holder;
            seen.Add(current);
        }

        JsonObject node = Discriminated(type);
        for (int i = path.Count - 1; i >= 0; i--)
        {
            JsonObject holder = Discriminated(path[i].Holder);
            holder[path[i].Property] = path[i].IsList ? new JsonArray(node) : node;
            node = holder;
        }

        Type root = path.Count > 0 ? path[0].Holder : type;
        // A flow operator takes its input from the PortalObject before it.
        JsonObject element = typeof(IFlowOperator).IsAssignableFrom(root) && root != typeof(PortalObject)
            ? NewElement(Discriminated(typeof(PortalObject)), node)
            : NewElement(node);

        return new(Elements(element), scene =>
        {
            object target = scene.Children.Single().Objects.Single(obj => obj.GetType() == root);
            foreach ((_, string property, bool isList) in path)
            {
                IProperty member = ((EngineObject)target).Properties.Single(item => item.Name == property);
                target = isList ? ((IList)member)[((IList)member).Count - 1]! : member.Value!;
            }

            return target;
        });
    }

    private static (Type Holder, string Property, bool IsList)? FindHolder(Type type, HashSet<Type> seen)
    {
        object instance = Activator.CreateInstance(type)!;
        IEnumerable<Type> holders = TestRegisteredTypes.All()
            .Where(holder => holder.IsAssignableTo(typeof(EngineObject)) && !seen.Contains(holder))
            .OrderBy(holder => holder.IsAssignableTo(typeof(Drawable)) || holder.IsAssignableTo(typeof(Sound)) ? 0 : 1)
            // A plain shape is the simplest holder, so it is tried first.
            .ThenBy(holder => holder == typeof(RectShape) ? 0 : 1)
            .ThenBy(holder => holder.FullName, StringComparer.Ordinal);
        foreach (Type holder in holders)
        {
            var engine = (EngineObject)Activator.CreateInstance(holder)!;
            foreach (IProperty property in engine.Properties)
            {
                Type held = property is IListProperty list ? list.ElementType : property.ValueType;
                if (held != typeof(object) && held.IsInstanceOfType(instance))
                    return (holder, property.Name, property is IListProperty);
            }
        }

        return null;
    }

    private static JsonObject Discriminated(Type type) => new() { ["$type"] = IdentityHelper.WriteDiscriminator(type) };

    private static JsonObject NewElement(params JsonObject[] objects)
    {
        JsonObject element = Discriminated(typeof(Element));
        element[nameof(Element.Start)] = "00:00:00";
        element[nameof(Element.Length)] = "00:00:01";
        element[nameof(Element.Objects)] = new JsonArray(objects);
        return element;
    }

    private static JsonObject Elements(JsonObject element) => new() { ["Elements"] = new JsonArray(element) };

    // What the object saves, without the Ids, which every instance has of its own.
    private static string Describe(object value)
    {
        JsonNode node;
        using (MediaTimeJsonConverter.WriteTimeSpanStrings())
        {
            node = value is ICoreSerializable serializable
                ? CoreSerializer.SerializeToJsonObject(serializable, new CoreSerializerOptions
                {
                    Mode = CoreSerializationMode.EmbedReferencedObjects,
                    KeepUnknownMembers = false
                })
                : CoreSerializer.SerializeToJsonNode(value);
        }

        RemoveIds(node);
        if (value is EngineObject)
        {
            // The element that holds an object gives it these.
            var root = (JsonObject)node;
            root.Remove(nameof(EngineObject.Start));
            root.Remove(nameof(EngineObject.Duration));
            root.Remove(nameof(EngineObject.ZIndex));
        }
        else if (value is Element)
        {
            // A document has to give an element its time.
            var root = (JsonObject)node;
            root.Remove(nameof(Element.Start));
            root.Remove(nameof(Element.Length));
        }

        return node.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
    }

    private static void RemoveIds(JsonNode? node)
    {
        if (node is JsonObject obj)
        {
            obj.Remove(nameof(CoreObject.Id));
            obj.Remove("Uri");
            foreach (KeyValuePair<string, JsonNode?> pair in obj)
                RemoveIds(pair.Value);
        }
        else if (node is JsonArray array)
        {
            foreach (JsonNode? item in array)
                RemoveIds(item);
        }
    }
}

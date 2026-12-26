using System.Text.Json.Nodes;
using Beutl.AgentToolkit.Documents;
using Beutl.AgentToolkit.Reconciliation;
using Beutl.AgentToolkit.Tests.Helpers;
using Beutl.Animation;
using Beutl.Audio.Effects;
using Beutl.Engine;
using Beutl.Graphics.Shapes;
using Beutl.Media;
using Beutl.NodeGraph;
using Beutl.NodeGraph.Nodes;
using Beutl.NodeGraph.Nodes.Group;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.Validation;

namespace Beutl.AgentToolkit.Tests.Documents;

public class DocumentRoundTripTests
{
    [Test]
    public void Write_with_a_present_non_object_animations_map_is_rejected_without_clearing_animations()
    {
        var text = new TextBlock { Text = { Value = "Title" } };
        var animation = new KeyFrameAnimation<float>();
        animation.KeyFrames.Add(
            new KeyFrame<float> { KeyTime = { Value = MediaTime.Zero }, Value = { Value = 0 } },
            out _
        );
        animation.KeyFrames.Add(
            new KeyFrame<float> { KeyTime = { Value = MediaTime.FromSeconds(1) }, Value = { Value = 100 } },
            out _
        );
        text.Opacity.SetKeyFrameAnimation(animation);
        var adapter = new DocumentAdapter(TestFonts.Manager);

        JsonObject document = adapter.Read(text);
        // A present-but-non-object Animations map is malformed, not an omission; it must be rejected
        // instead of clearing every animatable property's animation.
        document["Animations"] = new JsonArray();

        Assert.Throws<ReconcileException>(() => adapter.Write(text, document));
        Assert.That(text.Opacity.GetKeyFrameAnimation(), Is.SameAs(animation));
    }

    // A document shows times as TimeSpan strings, while files hold flicks, and reads them on the project's frame grid,
    // so writing it back unchanged keeps a frame that falls between ticks.
    [Test]
    public void A_document_shows_times_as_TimeSpan_strings_and_an_unchanged_write_keeps_exact_times()
    {
        string dir = TestWorkspace.CreateDirectory();
        var rate = new Rational(30000, 1001);
        var scene = new Scene(1920, 1080, "Scene")
        {
            Uri = new Uri(Path.Combine(dir, "Scene.scene")),
            FrameRate = { Value = rate },
        };
        _ = new Project { Items = { scene } };
        var element = new Element
        {
            Start = { Value = MediaTime.FromFrames(37, rate) },
            Length = { Value = MediaTime.FromFrames(41, rate) },
            Uri = new Uri(Path.Combine(dir, "first.belm")),
        };
        scene.Children.Add(element);
        var adapter = new DocumentAdapter(TestFonts.Manager);

        JsonObject document = adapter.Read(scene);
        adapter.Write(scene, document);
        CoreSerializer.StoreToUri(element, element.Uri!);

        JsonObject shown = document["Elements"]!.AsArray()[0]!.AsObject();
        Assert.Multiple(() =>
        {
            Assert.That(
                (string?)shown["Start"],
                Is.EqualTo(
                    TimeSpan.FromTicks(element.Start.Value.ToTicks(MidpointRounding.ToNegativeInfinity)).ToString("c")
                )
            );
            Assert.That(
                element.Range,
                Is.EqualTo(new TimeRange(MediaTime.FromFrames(37, rate), MediaTime.FromFrames(41, rate)))
            );
            Assert.That(
                File.ReadAllText(element.Uri!.LocalPath),
                Does.Contain($"\"Start\": {element.Start.Value.Flicks}")
            );
        });
    }

    [Test]
    public void Write_with_a_present_non_array_child_list_is_rejected_without_clearing_the_list()
    {
        string dir = TestWorkspace.CreateDirectory();
        var scene = new Scene(1920, 1080, "Scene") { Uri = new Uri(Path.Combine(dir, "Scene.scene")) };
        scene.Children.Add(
            new Element
            {
                Length = { Value = MediaTime.FromSeconds(1) },
                Uri = new Uri(Path.Combine(dir, "first.belm")),
            }
        );
        var adapter = new DocumentAdapter(TestFonts.Manager);

        JsonObject document = adapter.Read(scene);
        // A present-but-non-array Elements is a malformed document, not an intentional omission; it
        // must be rejected instead of falling through to the clear branch and erasing the timeline.
        document["Elements"] = new JsonObject();

        Assert.Throws<ReconcileException>(() => adapter.Write(scene, document));
        Assert.That(scene.Children, Has.Count.EqualTo(1));
    }

    [Test]
    public void Write_with_an_invalid_typed_list_member_leaves_the_original_list_intact()
    {
        var equalizer = new EqualizerEffect();
        int originalBandCount = equalizer.Bands.Count;
        Assert.That(originalBandCount, Is.GreaterThan(0));
        var adapter = new DocumentAdapter(TestFonts.Manager);

        JsonObject document = adapter.Read(equalizer);
        // A non-object, no-Id entry forces the wholesale ReplaceList path and fails validation; the
        // replacement must be rejected without first clearing the existing bands (Write can run
        // outside a HistoryManager transaction, so there is no rollback).
        document[nameof(EqualizerEffect.Bands)] = new JsonArray(JsonValue.Create(42));

        Assert.Throws<ReconcileException>(() => adapter.Write(equalizer, document));
        Assert.That(equalizer.Bands, Has.Count.EqualTo(originalBandCount));
    }

    [Test]
    public void Write_applies_animation_coercion_with_the_owner_property_context()
    {
        var target = new ContextValidatedEngineObject();
        var adapter = new DocumentAdapter(TestFonts.Manager);
        JsonObject document = adapter.Read(target);
        document["Animations"] = new JsonObject
        {
            [nameof(ContextValidatedEngineObject.Amount)] = new JsonObject
            {
                [KeyFrameShorthand.PropertyName] = new JsonArray(new JsonArray(0, 125)),
            },
        };

        adapter.Write(target, document);

        var animation = (KeyFrameAnimation<float>)target.Amount.GetKeyFrameAnimation()!;
        Assert.Multiple(() =>
        {
            Assert.That(animation.KeyFrames.Single().Value, Is.EqualTo(100));
            Assert.That(target.Validator.PropertyContextCalls, Is.GreaterThan(0));
            Assert.That(target.Validator.DefaultContextCalls, Is.Zero);
        });

        target.Validator.ResetCounts();
        JsonObject update = adapter.Read(target);
        var updatedAnimation = (JsonObject)update["Animations"]![nameof(ContextValidatedEngineObject.Amount)]!;
        var updatedKeyFrames = (JsonArray)updatedAnimation[nameof(IKeyFrameAnimation.KeyFrames)]!;
        updatedKeyFrames[0]![nameof(KeyFrame<float>.Value)] = 125;

        adapter.Write(target, update);

        Assert.Multiple(() =>
        {
            Assert.That(animation.KeyFrames.Single().Value, Is.EqualTo(100));
            Assert.That(target.Validator.PropertyContextCalls, Is.GreaterThan(0));
            Assert.That(target.Validator.DefaultContextCalls, Is.Zero);
        });
    }

    [Test]
    public void WriteThenRead_EmitsOnlyCurrentSerializedContent()
    {
        var root = new TestModel { Value = { Value = 3 } };
        var adapter = new DocumentAdapter(TestFonts.Manager);

        var document = adapter.Read(root);
        document["FutureField"] = "kept";

        adapter.Write(root, document);
        var reread = adapter.Read(root);

        Assert.Multiple(() =>
        {
            Assert.That(root.Value.Value, Is.EqualTo(3));
            Assert.That(reread.ContainsKey("FutureField"), Is.False);
        });
    }

    [Test]
    public void Write_of_a_group_nodes_own_document_keeps_its_inner_graph()
    {
        var group = new GroupNode();
        GraphGroup inner = group.Group.Value;
        inner.Nodes.Add(new RectGeometryNode());
        var adapter = new DocumentAdapter(TestFonts.Manager);

        // GroupNode saves Group as node-tree, so a document without "Group" does not ask to clear it.
        adapter.Write(group, adapter.Read(group));

        Assert.That(group.Group.Value, Is.SameAs(inner));
        Assert.That(inner.Nodes, Has.Count.EqualTo(1));
        Assert.DoesNotThrow(() => adapter.Read(group));
    }

    [Test]
    public void Write_of_its_own_document_keeps_the_values_an_engine_object_manages()
    {
        Type[] types =
        [
            .. new[] { typeof(EngineObject).Assembly, typeof(GraphNode).Assembly }
                .SelectMany(assembly => assembly.GetTypes())
                .Where(type =>
                    type is { IsAbstract: false, ContainsGenericParameters: false }
                    && type.IsAssignableTo(typeof(EngineObject))
                    && !type.IsAssignableTo(typeof(IFallback))
                    && type.GetConstructor(Type.EmptyTypes) != null
                ),
        ];
        var adapter = new DocumentAdapter(TestFonts.Manager);
        var lost = new List<string>();

        foreach (Type type in types)
        {
            var obj = (EngineObject)Activator.CreateInstance(type)!;
            IProperty[] held = [.. obj.Properties.Where(property => property.Value is not (null or string))];

            adapter.Write(obj, adapter.Read(obj));

            lost.AddRange(
                held.Where(property => property.Value is null).Select(property => $"{type.Name}.{property.Name}")
            );
        }

        Assert.That(lost, Is.Empty);
    }

    private sealed class ContextValidatedEngineObject : EngineObject
    {
        public ContextValidatedEngineObject()
        {
            Validator = new ContextSensitiveValidator();
            Amount = Property.CreateAnimatable(0f, Validator);
            ScanProperties<ContextValidatedEngineObject>();
            Amount.SetValidator(Validator);
        }

        public ContextSensitiveValidator Validator { get; }

        public IProperty<float> Amount { get; }
    }

    private sealed class ContextSensitiveValidator : IValidator<float>
    {
        public int PropertyContextCalls { get; private set; }

        public int DefaultContextCalls { get; private set; }

        public void ResetCounts()
        {
            PropertyContextCalls = 0;
            DefaultContextCalls = 0;
        }

        public bool TryCoerce(ValidationContext context, ref float value)
        {
            if (context.Target is not IProperty<float>)
            {
                DefaultContextCalls++;
                return false;
            }

            PropertyContextCalls++;
            value = Math.Clamp(value, 0, 100);
            return true;
        }

        public string? Validate(ValidationContext context, float value) => null;
    }
}

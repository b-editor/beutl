using Beutl.Animation;
using Beutl.Composition;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Engine.Expressions;
using Beutl.Graphics.Shapes;
using Beutl.NodeGraph;
using Beutl.NodeGraph.Composition;
using Beutl.NodeGraph.Nodes;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.UnitTests.TestInfrastructure;

namespace Beutl.UnitTests.NodeGraph;

// The inputs of the scene in node graphs: the node that gives their values, and the ports of a node that draws another scene.
[TestFixture]
public sealed class SceneInputNodeTests
{
    private SceneHistoryHarness _harness = null!;
    private Element _element = null!;
    private GraphModel _graph = null!;
    private RectGeometryNode _rect = null!;

    private Scene Scene => _harness.Scene;

    private IInputPort Width => Port(_rect, nameof(RectShape.Width));

    [SetUp]
    public void SetUp()
    {
        _harness = new SceneHistoryHarness("scene-input-nodes");
        var project = new Project { Items = { Scene } };
        _ = new BeutlApplication { Projects = { project } };
        _graph = new GraphModel();
        _rect = new RectGeometryNode();
        _graph.Nodes.Add(_rect);
        _element = AddGraph(Scene, _graph, MediaTime.FromSeconds(2));
        _element.Name.Value = "Band";
        _harness.History.Commit("Setup");
    }

    [TearDown]
    public void TearDown() => _harness.Dispose();

    [TestCase(true)]
    [TestCase(false)]
    public void A_wired_object_input_carries_its_wired_property_overrides_into_the_referenced_scene(bool isolated)
    {
        var card = CreateScene("card");
        var input = new SceneInput { Name = { Value = "Pen" } };
        input.PropertyNames.Add(nameof(RectShape.Pen));
        input.Holder.Value = new RectShape { Pen = { Value = new Beutl.Media.Pen() } };
        card.Inputs.Add(input);
        var shape = new RectShape();
        var element = new Element
        {
            Length = { Value = MediaTime.FromSeconds(5) },
            Uri = new Uri(Path.Combine(_harness.BasePath, "card.belm")),
        };
        element.AddObject(shape);
        card.Children.Add(element);
        SceneInputOperations.Link(input, [shape.Pen]);

        SceneNode node = AddSceneNode(card);
        var pen = new FactoryNode<Beutl.Media.Pen>();
        _graph.Nodes.Add(pen);
        _graph.Connect(Port(pen, nameof(Beutl.Media.Pen.Thickness)), NodeGraphTestHelpers.Source(_graph, 27f));
        _graph.Connect((IInputPort)InputPorts(node).Single(), pen.Items.OfType<IOutputPort>().Single());

        using var snapshot = new GraphSnapshot();
        var ctx = new CompositionContext(MediaTime.FromSeconds(2))
        {
            Fonts = TestFonts.Manager,
            DisableResourceShare = isolated,
        };
        snapshot.Build(_graph, ctx);
        snapshot.Evaluate(ctx);

        var resource = (SceneNode.Resource)snapshot.GetResource(snapshot.FindSlotIndex(node))!;
        var rect = (RectShape.Resource)resource.SceneResource!.Frame!.Value.Objects.Single();
        Assert.That(rect.Pen!.Thickness, Is.EqualTo(27f));
    }

    [Test]
    public void The_node_has_a_port_for_each_input_in_the_order_of_the_scene()
    {
        SceneInput first = AddInput(Scene, "First", 10);
        var node = new SceneInputsNode();
        _graph.Nodes.Add(node);
        SceneInput size = AddInput(Scene, "Size", 20, nameof(RectShape.Width), nameof(RectShape.Height));
        Assert.That(Labels(node), Is.EqualTo(new[] { "First", "Size Width", "Size Height" }));

        Scene.Inputs.Move(1, 0);
        first.Name.Value = "Renamed";
        Assert.That(Labels(node), Is.EqualTo(new[] { "Size Width", "Size Height", "Renamed" }));

        INodeMember port = node.Items[2];
        _harness.History.Commit("Setup");
        Scene.Inputs.Remove(first);
        _harness.History.Commit("Remove");
        Assert.That(Labels(node), Has.Length.EqualTo(2));
        _harness.History.Undo();
        Assert.That(node.Items[2], Is.SameAs(port), "What the history knows of a port still holds after an undo.");
        Assert.That(size.Name.Value, Is.EqualTo("Size"));
    }

    [Test]
    public void A_wire_gives_the_value_that_the_input_has_at_the_time()
    {
        SceneInput input = AddInput(Scene, "Width", 10);
        input.GetValueProperties()[0].SetPropertyAnimation(TestKeyFrames(0, 1, 100));
        SceneInputOperations.Connect(Width, input.GetValueProperties()[0]);

        Evaluate(_graph, MediaTime.FromSeconds(0.5));

        Assert.That(Received(Width), Is.EqualTo(50).Within(0.01));
    }

    [Test]
    public void A_placement_draws_the_graph_with_its_own_value()
    {
        SceneInput input = AddInput(Scene, "Width", 10);
        SceneInputOperations.Connect(Width, input.GetValueProperties()[0]);
        var outer = new Scene(100, 100, "outer") { Uri = new Uri(Path.Combine(_harness.BasePath, "outer.scene")) };
        var drawable = new SceneDrawable();
        var element = new Element { Length = { Value = MediaTime.FromSeconds(5) }, Uri = new Uri(Path.Combine(_harness.BasePath, "outer.belm")) };
        element.AddObject(drawable);
        outer.Children.Add(element);
        _ = SceneReferenceTestHelper.Create(Scene, outer);
        drawable.ReferencedScene.Expression = new ReferenceExpression<Scene?>(Scene.Id.Value);
        drawable.InputValues.Add(CreateValue(input, 77));

        using var compositor = new SceneCompositor(outer, TestFonts.RenderServices);
        compositor.EvaluateGraphics(MediaTime.FromSeconds(3));

        Assert.That(Received(Width), Is.EqualTo(77));
    }

    [Test]
    public void A_wire_from_the_free_port_makes_an_input_of_the_value_in_the_field()
    {
        _rect.Object.Value.Width.Value = 24;
        var node = new SceneInputsNode();
        _graph.Nodes.Add(node);
        _harness.History.Commit("Setup");
        var service = new NodeGraphMutationService(_harness.History);

        Assert.That(service.TryConnect(_graph, node, null, _rect, Width), Is.EqualTo(NodeConnectOutcome.PortAdded));

        SceneInput input = Scene.Inputs.Single();
        Assert.Multiple(() =>
        {
            Assert.That(input.Name.Value, Is.EqualTo("Band Width"));
            Assert.That(input.GetValueProperties().Single().Value, Is.EqualTo(24));
            Assert.That(SceneInputOperations.FindWires(Scene, input), Has.Count.EqualTo(1));
            Assert.That(new SceneInputUses(Scene).IsUsedByPictures(input), Is.True);
        });

        _harness.History.Undo();
        Assert.That((Scene.Inputs.Count, _graph.AllConnections.Count, node.Items.Count), Is.EqualTo((0, 0, 0)));
        _harness.History.Redo();
        Evaluate(_graph, MediaTime.Zero);
        Assert.That(Received(Width), Is.EqualTo(24));
    }

    // The value of such a port is no property of an object.
    [Test]
    public void A_port_with_a_value_of_its_own_gives_it_to_a_new_input()
    {
        var scene = new SceneNode();
        _graph.Nodes.Add(scene);
        scene.Time.Property!.SetValue(MediaTime.FromSeconds(3));

        Assert.That(SceneInputOperations.ConnectNew(scene.Time, MediaTime.Zero), Is.True);

        Assert.That(Scene.Inputs.Single().GetValueProperties().Single().Value, Is.EqualTo(MediaTime.FromSeconds(3)));
        var loaded = (SceneInput)CoreSerializer.DeserializeFromJsonObject(CoreSerializer.SerializeToJsonObject(Scene.Inputs.Single()), typeof(SceneInput));
        Assert.That(loaded.GetValueProperties().Single().Value, Is.EqualTo(MediaTime.FromSeconds(3)));
    }

    [Test]
    public void Deleting_an_input_leaves_its_value_in_the_field()
    {
        _rect.Object.Value.Width.Value = 24;
        SceneInput input = AddInput(Scene, "Width", 10);
        input.GetValueProperties()[0].SetPropertyAnimation(TestKeyFrames(2, 3, 100));
        SceneInputOperations.Connect(Width, input.GetValueProperties()[0]);
        _harness.History.Commit("Setup");

        Assert.That(SceneInputOperations.Delete(Scene, input, MediaTime.FromSeconds(2)), Is.Empty);
        _harness.History.Commit("Delete");

        Assert.Multiple(() =>
        {
            Assert.That(_graph.AllConnections, Is.Empty);
            Assert.That(_rect.Object.Value.Width.Evaluate(new EvaluationContext(MediaTime.FromSeconds(2.5))), Is.EqualTo(50).Within(0.01));
        });
        _harness.History.Undo();
        Evaluate(_graph, MediaTime.FromSeconds(2.5));
        Assert.That(Received(Width), Is.EqualTo(50).Within(0.01));
    }

    [Test]
    public void A_port_with_keyframes_of_its_own_keeps_the_value_of_a_deleted_input()
    {
        var node = new SceneNode();
        _graph.Nodes.Add(node);
        var field = (NodePropertyAdapter<MediaTime>)node.Time.Property!;
        field.Animation = new KeyFrameAnimation<MediaTime>
        {
            KeyFrames = { new KeyFrame<MediaTime> { Value = { Value = MediaTime.FromSeconds(9) } } },
        };
        var input = new SceneInput { PropertyNames = { "Value" }, Holder = { Value = new PortValueHolder<MediaTime> { Value = { Value = MediaTime.FromSeconds(3) } } } };
        Scene.Inputs.Add(input);
        SceneInputOperations.Connect(node.Time, input.GetValueProperties()[0]);

        SceneInputOperations.Delete(Scene, input, MediaTime.Zero);

        Assert.That((field.GetValue(), field.Animation), Is.EqualTo((MediaTime.FromSeconds(3), (KeyFrameAnimation<MediaTime>?)null)));
    }

    [Test]
    public void An_input_that_a_wire_leaves_stays_when_the_last_link_to_it_goes()
    {
        SceneInput input = AddInput(Scene, "Width", 10);
        SceneInputOperations.Connect(Width, input.GetValueProperties()[0]);
        var shape = new RectShape();
        _element.AddObject(shape);
        SceneInputOperations.Link(input, [shape.Width]);

        Assert.That(SceneInputOperations.Release(Scene, input, [shape.Width], MediaTime.Zero), Is.False);

        Assert.That(Scene.Inputs, Is.EqualTo(new[] { input }));
    }

    // The scene stands still while Time does, and so does what a field shows for an input that moves.
    [Test]
    public void A_field_shows_the_value_at_the_moment_that_the_node_draws()
    {
        Scene card = CreateCard(out SceneInput width, out _);
        width.GetValueProperties()[0].SetPropertyAnimation(TestKeyFrames(0, 1, 100));
        SceneNode node = AddSceneNode(card);
        node.Time.Property!.SetValue(MediaTime.FromSeconds(0.5));
        MediaTime time = MediaTime.FromSeconds(2);
        using var shown = new PlacedSceneInput(node, card, width, () => time);
        Assert.That(Shown(), Is.EqualTo(50).Within(0.01));

        time = MediaTime.FromSeconds(4);
        shown.RefreshDerived();
        Assert.That(Shown(), Is.EqualTo(50).Within(0.01));

        float Shown() => ((IExpressionProperty<float>)shown.Value.GetValueProperties()[0]).Evaluate(new EvaluationContext(time));
    }

    [Test]
    public void Wires_are_there_after_loading()
    {
        SceneInput input = AddInput(Scene, "Width", 11);
        SceneInputOperations.Connect(Width, input.GetValueProperties()[0]);
        SceneNode node = AddSceneNode(CreateCard(out _, out SceneInput height));
        node.InputValues.Add(CreateValue(height, 22));
        SceneInputOperations.Connect((IInputPort)InputPorts(node)[0], input.GetValueProperties()[0]);

        _graph = (GraphModel)CoreSerializer.DeserializeFromJsonObject(CoreSerializer.SerializeToJsonObject(_graph), typeof(GraphModel));
        AddGraph(Scene, _graph, MediaTime.Zero);
        node = _graph.Nodes.OfType<SceneNode>().Single();

        Assert.That(Draw(node), Is.EqualTo((11, 22)));
        Assert.That(Received(Port(_graph.Nodes.OfType<RectGeometryNode>().Single(), nameof(RectShape.Width))), Is.EqualTo(11));
        Assert.That(Labels(_graph.Nodes.OfType<SceneInputsNode>().Single()), Is.EqualTo(new[] { "Width" }));
        Assert.That(Labels(node), Is.EqualTo(new[] { "Width", "Height" }));
    }

    [Test]
    public void A_node_that_draws_a_scene_gives_it_values()
    {
        Scene card = CreateCard(out SceneInput width, out _);
        SceneNode node = AddSceneNode(card);
        Assert.That(Labels(node), Is.EqualTo(new[] { "Width", "Height" }));
        Assert.That(Draw(node), Is.EqualTo((10, 20)), "The values of the scene.");

        node.InputValues.Add(CreateValue(width, 33));
        Assert.That(Draw(node), Is.EqualTo((33, 20)), "A value of the node.");

        SceneInput outer = AddInput(Scene, "Outer", 44);
        SceneInputOperations.Connect((IInputPort)InputPorts(node)[0], outer.GetValueProperties()[0]);
        using var snapshot = new GraphSnapshot();
        Assert.That(Draw(node, snapshot: snapshot), Is.EqualTo((44, 20)), "What the wire gives.");
        outer.GetValueProperties()[0].Value = 55f;
        Assert.That(Draw(node, snapshot: snapshot), Is.EqualTo((55, 20)), "The same moment of the scene with another value.");
    }

    [Test]
    public void The_node_works_in_a_group()
    {
        SceneInput input = AddInput(Scene, "Width", 10);
        var group = new Beutl.NodeGraph.Nodes.Group.GroupNode();
        _graph.Nodes.Add(group);
        var rect = new RectGeometryNode();
        group.Group.Value.Nodes.Add(rect);

        SceneInputOperations.Connect(Port(rect, nameof(RectShape.Width)), input.GetValueProperties()[0]);
        Evaluate(_graph, MediaTime.Zero);

        Assert.That(group.Group.Value.Nodes.OfType<SceneInputsNode>().Count(), Is.EqualTo(1));
        Assert.That(Received(Port(rect, nameof(RectShape.Width))), Is.EqualTo(10));
    }

    // The field of a node that draws a scene has no property of its own until it is edited.
    [Test]
    public void A_value_for_another_scene_moves_to_a_new_input_and_back()
    {
        SceneNode node = AddSceneNode(CreateCard(out SceneInput width, out _));
        var port = (IInputPort)InputPorts(node)[0];
        node.InputValues.Add(CreateValue(width, 33));

        Assert.That(SceneInputOperations.ConnectNew(port, MediaTime.FromSeconds(2)), Is.True);
        SceneInput outer = Scene.Inputs.Single();
        Assert.That((outer.Name.Value, outer.GetValueProperties().Single().Value), Is.EqualTo(("Band Width", 33f)));

        outer.GetValueProperties()[0].Value = 44f;
        SceneInputOperations.Delete(Scene, outer, MediaTime.FromSeconds(2));
        Assert.Multiple(() =>
        {
            Assert.That(node.InputValues.Single().GetValueProperties().Single().Value, Is.EqualTo(44));
            Assert.That(Draw(node), Is.EqualTo((44, 20)));
        });
    }

    [Test]
    public void Exposing_a_value_for_another_scene_keeps_what_the_node_shows([Values] bool inGroup)
    {
        SceneNode node = AddSceneNode(CreateCard(out SceneInput width, out SceneInput height));
        node.InputValues.Add(CreateValue(width, 33));
        height.GetValueProperties()[0].SetPropertyAnimation(TestKeyFrames(0, 1, 100));
        node.Time.Property!.SetValue(MediaTime.FromSeconds(0.5));
        IDynamicPortNode inputs;
        IList<INodeMember> exposed;
        if (inGroup)
        {
            _graph.Nodes.Remove(node);
            var group = new Beutl.NodeGraph.Nodes.Group.GroupNode();
            _graph.Nodes.Add(group);
            var boundary = new Beutl.NodeGraph.Nodes.Group.GroupInput();
            group.Group.Value.Nodes.AddRange([boundary, node]);
            (inputs, exposed) = (boundary, group.Items);
        }
        else
        {
            var layer = new LayerInputNode();
            _graph.Nodes.Add(layer);
            (inputs, exposed) = (layer, layer.Items);
        }

        foreach (ISceneInputPort port in InputPorts(node))
            Assert.That(inputs.AddNodePort(port, out _), Is.True);

        Assert.That(exposed[0].Property!.GetValue(), Is.EqualTo(33f), "A value of the node.");
        Assert.That(exposed[1].Property!.GetValue(), Is.EqualTo(50f).Within(0.01), "The value of the scene at the moment shown.");
    }

    [Test]
    public void A_field_of_another_type_keeps_the_converted_value_of_a_deleted_input()
    {
        var node = new SceneNode();
        _graph.Nodes.Add(node);
        SceneInput seconds = AddInput(Scene, "Seconds", 3);
        SceneInputOperations.Connect(node.Time, seconds.GetValueProperties()[0]);

        SceneInputOperations.Delete(Scene, seconds, MediaTime.Zero);

        Assert.That(node.Time.Property!.GetValue(), Is.EqualTo(MediaTime.FromSeconds(3)));
    }

    // Keyframes of an input count from the start of the scene, and those of a field from the start of the element.
    [Test]
    public void Keyframes_of_a_port_move_to_a_new_input_and_back()
    {
        var node = new SceneNode();
        _graph.Nodes.Add(node);
        var field = (NodePropertyAdapter<MediaTime>)node.Time.Property!;
        field.Animation = new KeyFrameAnimation<MediaTime>
        {
            KeyFrames = { new KeyFrame<MediaTime> { KeyTime = { Value = MediaTime.FromSeconds(1) }, Value = { Value = MediaTime.FromSeconds(9) } } },
        };

        SceneInputOperations.ConnectNew(node.Time, MediaTime.Zero);
        SceneInput input = Scene.Inputs.Single();
        var moved = (IKeyFrameAnimation)input.GetValueProperties()[0].GetPropertyAnimation()!;
        Assert.That(moved.KeyFrames[0].KeyTime.Value, Is.EqualTo(MediaTime.FromSeconds(3)));

        field.Animation = null;
        SceneInputOperations.Delete(Scene, input, MediaTime.Zero);
        Assert.That(field.Animation!.KeyFrames[0].KeyTime.Value, Is.EqualTo(MediaTime.FromSeconds(1)));
    }

    [Test]
    public void The_node_is_added_to_the_left_where_no_other_node_lies()
    {
        SceneInput input = AddInput(Scene, "Width", 10);
        _rect.Position.Value = (576, 40);
        _graph.Nodes.Add(new RectGeometryNode { Position = { Value = (300, 20) } });

        SceneInputOperations.Connect(Width, input.GetValueProperties()[0]);

        Assert.That(_graph.Nodes.OfType<SceneInputsNode>().Single().Position.Value, Is.EqualTo((25d, 40d)));
    }

    [Test]
    public void An_element_follows_only_the_inputs_that_wires_leave()
    {
        SceneInput input = AddInput(Scene, "Width", 10);
        AddInput(Scene, "Other", 20);
        SceneInputOperations.Connect(Width, input.GetValueProperties()[0]);

        Assert.That(SceneInputOperations.CountFollowed(Scene, _element), Is.EqualTo(1));
    }

    // Keyframes of the node's own values count from the start of the element, as those of its other fields do.
    [Test]
    public void Keyframes_of_a_value_of_the_node_follow_the_element()
    {
        Scene card = CreateCard(out SceneInput width, out _);
        SceneNode node = AddSceneNode(card);
        SceneInputValue value = CreateValue(width, 0);
        value.GetValueProperties()[0].SetPropertyAnimation(TestKeyFrames(0, 1, 100));
        node.InputValues.Add(value);

        Assert.That(Draw(node, MediaTime.FromSeconds(2.5)).Width, Is.EqualTo(50).Within(0.01));
    }

    [Test]
    public void Choosing_another_scene_replaces_the_ports_and_an_undo_brings_the_wires_back()
    {
        Scene card = CreateCard(out _, out _);
        Scene title = CreateScene("title");
        AddInput(title, "Title", 5);
        SceneNode node = AddSceneNode(card);
        SceneInput outer = AddInput(Scene, "Outer", 44);
        SceneInputOperations.Connect((IInputPort)InputPorts(node)[0], outer.GetValueProperties()[0]);
        _harness.History.Commit("Setup");

        node.Object.Value.ReferencedScene.Expression = new ReferenceExpression<Scene?>(title.Id.Value);
        _harness.History.Commit("Choose");
        Assert.That(Labels(node), Is.EqualTo(new[] { "Title" }));
        Assert.That(_graph.AllConnections, Is.Empty);

        _harness.History.Undo();
        Assert.That(Labels(node), Is.EqualTo(new[] { "Width", "Height" }));
        Assert.That(Draw(node).Width, Is.EqualTo(44));
    }

    private static IInputPort Port(GraphNode node, string name) => node.Items.OfType<IInputPort>().Single(port => port.Name.Value == name);

    private static float Received(IInputPort port)
        => ((NodePortExpression<float>)((IExpressionProperty)port.Property!.GetEngineProperty()!).Expression!).Value;

    private static ISceneInputPort[] InputPorts(GraphNode node) => [.. node.Items.OfType<ISceneInputPort>()];

    private static string[] Labels(GraphNode node) => [.. InputPorts(node).Select(port => port.Display.Value!.GetName()!)];

    private static KeyFrameAnimation<float> TestKeyFrames(double start, double end, float value) => new()
    {
        KeyFrames =
        {
            new KeyFrame<float> { KeyTime = { Value = MediaTime.FromSeconds(start) }, Value = { Value = 0 }, Easing = { Value = new Beutl.Animation.Easings.LinearEasing() } },
            new KeyFrame<float> { KeyTime = { Value = MediaTime.FromSeconds(end) }, Value = { Value = value }, Easing = { Value = new Beutl.Animation.Easings.LinearEasing() } },
        },
    };

    private static void Evaluate(GraphModel graph, MediaTime time)
    {
        using var snapshot = new GraphSnapshot();
        var context = new CompositionContext(time) { Fonts = TestFonts.Manager };
        snapshot.Build(graph, context);
        snapshot.Evaluate(context);
    }

    // The width and the height of the card that the node draws.
    private (float Width, float Height) Draw(SceneNode node, MediaTime? time = null, GraphSnapshot? snapshot = null)
    {
        if (snapshot is null)
        {
            using var own = new GraphSnapshot();
            return Draw(node, time, own);
        }

        var context = new CompositionContext(time ?? MediaTime.FromSeconds(2)) { Fonts = TestFonts.Manager };
        snapshot.Build(_graph, context);
        snapshot.Evaluate(context);
        var resource = (SceneNode.Resource)snapshot.GetResource(snapshot.FindSlotIndex(node))!;
        var shape = (RectShape.Resource)resource.SceneResource!.Frame!.Value.Objects.Single();
        return (shape.Width, shape.Height);
    }

    private SceneNode AddSceneNode(Scene scene)
    {
        var node = new SceneNode();
        node.Object.Value.ReferencedScene.Expression = SceneReferenceTestHelper.Create(Scene, scene);
        _graph.Nodes.Add(node);
        return node;
    }

    private Scene CreateScene(string name)
    {
        var scene = new Scene(100, 100, name) { Uri = new Uri(Path.Combine(_harness.BasePath, $"{name}.scene")) };
        _ = SceneReferenceTestHelper.Create(Scene, scene);
        return scene;
    }

    // A scene with a rectangle whose width and height follow inputs.
    private Scene CreateCard(out SceneInput width, out SceneInput height)
    {
        Scene card = CreateScene("card");
        width = AddInput(card, "Width", 10);
        height = AddInput(card, "Height", 20, nameof(RectShape.Height));
        var shape = new RectShape();
        var element = new Element { Length = { Value = MediaTime.FromSeconds(5) }, Uri = new Uri(Path.Combine(_harness.BasePath, "card.belm")) };
        element.AddObject(shape);
        card.Children.Add(element);
        SceneInputOperations.Link(width, [shape.Width]);
        SceneInputOperations.Link(height, [shape.Height]);
        return card;
    }

    private Element AddGraph(Scene scene, GraphModel graph, MediaTime start)
    {
        var drawable = new NodeGraphDrawable();
        drawable.Model.Value = graph;
        var element = new Element
        {
            Start = { Value = start },
            Length = { Value = MediaTime.FromSeconds(5) },
            Uri = new Uri(Path.Combine(_harness.BasePath, $"{Guid.NewGuid():N}.belm")),
        };
        element.AddObject(drawable);
        scene.Children.Add(element);
        return element;
    }

    private static SceneInput AddInput(Scene scene, string name, float value, params string[] propertyNames)
    {
        var input = new SceneInput { Name = { Value = name } };
        Fill(input, value, propertyNames is [] ? [nameof(RectShape.Width)] : propertyNames);
        scene.Inputs.Add(input);
        return input;
    }

    private static SceneInputValue CreateValue(SceneInput input, float value)
    {
        var result = new SceneInputValue { InputId = { Value = input.Id.Value } };
        Fill(result, value, [.. input.PropertyNames]);
        return result;
    }

    private static void Fill(SceneInputContent content, float value, string[] propertyNames)
    {
        content.PropertyNames.AddRange(propertyNames);
        content.Holder.Value = new RectShape { Width = { Value = value }, Height = { Value = value } };
    }
}

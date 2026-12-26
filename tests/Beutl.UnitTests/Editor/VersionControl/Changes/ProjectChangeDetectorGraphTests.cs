using System.Globalization;
using System.Text.Json.Nodes;
using Beutl.Animation;
using Beutl.Editor.Components.VersionControlTab.ViewModels;
using Beutl.Editor.Services;
using Beutl.Editor.VersionControl.Changes;
using Beutl.Language;
using Beutl.Media;
using Beutl.NodeGraph;
using Beutl.NodeGraph.Nodes;
using Beutl.ProjectSystem;
using static Beutl.UnitTests.Editor.VersionControl.Changes.ProjectChangeDetectorTesting;
using static Beutl.UnitTests.NodeGraph.NodeGraphTestHelpers;

namespace Beutl.UnitTests.Editor.VersionControl.Changes;

// A node graph shows as nodes and connections: what a connection records in its ports adds nothing.
[TestFixture]
public class ProjectChangeDetectorGraphTests
{
    // A pen factory and a layer input that can feed its brush's opacity, not yet connected.
    private static (
        Element Element,
        NodeGraphDrawable Drawable,
        GraphModel Graph,
        FactoryNode<Pen> Factory,
        LayerInputNode.LayerInputPort<float> Source
    ) CreateGraphElement()
    {
        var element = new Element { Name = { Value = "Graph" }, Length = { Value = MediaTime.FromSeconds(4) } };
        var graph = new GraphModel();
        var factory = new FactoryNode<Pen>();
        factory.Object.Value.Brush.Value = new SolidColorBrush();
        graph.Nodes.Add(factory);
        LayerInputNode.LayerInputPort<float> source = Source(graph, 42f, "Opacity");
        // A layer input takes the name of the port it feeds when it is connected, as the editor connects it on
        // creation (LayerInputNode.AddNodePort).
        source.Name.Value = "Opacity";
        var drawable = new NodeGraphDrawable();
        drawable.Model.Value = graph;
        element.AddObject(drawable);
        return (element, drawable, graph, factory, source);
    }

    // A node without a name of its own shows its type's.
    private static string NodeName(GraphNode node) => new PersistedType(node.GetType(), null).DisplayName;

    private static LayerInputNode SourceNode(GraphModel graph) => graph.Nodes.OfType<LayerInputNode>().Single();

    // Puts a key frame animation on the source port, at the given seconds and values.
    private static KeyFrameAnimation<float> AnimatePort(
        LayerInputNode.LayerInputPort<float> source,
        params (double Seconds, float Value)[] keyFrames
    )
    {
        var animation = new KeyFrameAnimation<float>();
        foreach ((double seconds, float value) in keyFrames)
        {
            animation.KeyFrames.Add(
                new KeyFrame<float> { KeyTime = { Value = MediaTime.FromSeconds(seconds) }, Value = { Value = value } }
            );
        }

        ((NodePropertyAdapter<float>)source.Property!).Animation = animation;
        return animation;
    }

    // The element starts at 2 s, so a port key frame at 1 s is at 3 s in the scene.
    private static (
        Element Element,
        NodeGraphDrawable Drawable,
        GraphModel Graph,
        LayerInputNode.LayerInputPort<float> Source,
        string PortPath
    ) CreateAnimatedGraphElement()
    {
        (
            Element element,
            NodeGraphDrawable drawable,
            GraphModel graph,
            _,
            LayerInputNode.LayerInputPort<float> source
        ) = CreateGraphElement();
        element.Start.Value = MediaTime.FromSeconds(2);
        string port = PersistedMembers.DisplayName(typeof(LayerInputNode), "Opacity");
        string portPath = NodeName(SourceNode(graph)) + ElementChangeClassifier.PathSeparator + port;
        return (element, drawable, graph, source, portPath);
    }

    [Test]
    public void Adding_and_removing_a_node_is_a_graph_change()
    {
        (Element element, NodeGraphDrawable drawable, GraphModel graph, _, _) = CreateGraphElement();
        byte[] before = ToBytes(element);
        var scene = new SceneNode();
        graph.Nodes.Add(scene);
        byte[] after = ToBytes(element);

        IReadOnlyList<ProjectChange> added = DetectItems(before, after);
        IReadOnlyList<ProjectChange> removed = DetectItems(after, before);

        Assert.That(added, Has.Count.EqualTo(1));
        Assert.That(removed, Has.Count.EqualTo(1));
        Assert.Multiple(() =>
        {
            Assert.That(added[0].Kind, Is.EqualTo(ProjectChangeKind.NodeGraphChanged));
            Assert.That(added[0].ObjectPath, Is.EqualTo(new[] { drawable.Id.Value, graph.Id.Value }));
            Assert.That(added[0].PropertyName, Is.EqualTo("Nodes"));
            Assert.That(
                added[0].Title,
                Is.EqualTo(
                    string.Format(CultureInfo.CurrentCulture, Strings.VersionChange_AddedFormat, NodeName(scene))
                )
            );
            Assert.That(
                removed[0].Title,
                Is.EqualTo(
                    string.Format(CultureInfo.CurrentCulture, Strings.VersionChange_RemovedFormat, NodeName(scene))
                )
            );
        });
    }

    // Connecting also records the connection in both ports and puts a port expression on the brush's opacity.
    [Test]
    public void Connecting_two_ports_is_one_change_named_by_its_ends()
    {
        (Element element, _, GraphModel graph, FactoryNode<Pen> factory, LayerInputNode.LayerInputPort<float> source) =
            CreateGraphElement();
        byte[] before = ToBytes(element);
        INestedInputPort opacity = Find(factory, factory.Object.Value.Brush.Value!.Opacity);
        graph.Connect(opacity, source);
        byte[] after = ToBytes(element);

        IReadOnlyList<ProjectChange> connected = DetectItems(before, after);
        IReadOnlyList<ProjectChange> disconnected = DetectItems(after, before);

        string output =
            NodeName(SourceNode(graph))
            + ElementChangeClassifier.PathSeparator
            + PersistedMembers.DisplayName(typeof(LayerInputNode), "Opacity");
        string input =
            NodeName(factory)
            + ElementChangeClassifier.PathSeparator
            + PersistedMembers.DisplayName(factory.GetType(), opacity.Name.Value);
        Assert.That(connected, Has.Count.EqualTo(1));
        Assert.That(disconnected, Has.Count.EqualTo(1));
        Assert.Multiple(() =>
        {
            Assert.That(connected[0].Kind, Is.EqualTo(ProjectChangeKind.NodeGraphChanged));
            Assert.That(connected[0].PropertyName, Is.EqualTo("AllConnections"));
            Assert.That(
                connected[0].Title,
                Is.EqualTo(
                    string.Format(CultureInfo.CurrentCulture, Strings.VersionChange_ConnectedFormat, output, input)
                )
            );
            Assert.That(
                disconnected[0].Title,
                Is.EqualTo(
                    string.Format(CultureInfo.CurrentCulture, Strings.VersionChange_DisconnectedFormat, output, input)
                )
            );
        });
    }

    [Test]
    public void A_port_value_change_is_a_change_of_the_port()
    {
        (
            Element element,
            NodeGraphDrawable drawable,
            GraphModel graph,
            _,
            LayerInputNode.LayerInputPort<float> source
        ) = CreateGraphElement();
        GraphNode node = SourceNode(graph);
        byte[] before = ToBytes(element);
        source.Property!.SetValue(50f);

        IReadOnlyList<ProjectChange> items = DetectItems(before, ToBytes(element));

        string port = PersistedMembers.DisplayName(typeof(LayerInputNode), "Opacity");
        Assert.That(items, Has.Count.EqualTo(1));
        Assert.Multiple(() =>
        {
            Assert.That(items[0].Kind, Is.EqualTo(ProjectChangeKind.PropertyChanged));
            Assert.That(
                items[0].ObjectPath,
                Is.EqualTo(new[] { drawable.Id.Value, graph.Id.Value, node.Id.Value, source.Id.Value })
            );
            Assert.That(items[0].PropertyName, Is.EqualTo("Setter"));
            Assert.That(items[0].Path, Does.EndWith(NodeName(node) + ElementChangeClassifier.PathSeparator + port));
            Assert.That(
                items[0].Title,
                Is.EqualTo(string.Format(CultureInfo.CurrentCulture, Strings.VersionChange_ChangedFormat, port))
            );
            Assert.That(items[0].OldValue?.Text, Is.EqualTo(42f.ToString(CultureInfo.CurrentCulture)));
            Assert.That(items[0].NewValue?.Text, Is.EqualTo(50f.ToString(CultureInfo.CurrentCulture)));
        });
    }

    // Key frames inside a port's Setter wrapper are compared one by one, as an ordinary property's are.
    [Test]
    public void An_added_key_frame_on_an_animated_port_is_at_its_time_in_the_scene()
    {
        (
            Element element,
            NodeGraphDrawable drawable,
            GraphModel graph,
            LayerInputNode.LayerInputPort<float> source,
            string portPath
        ) = CreateAnimatedGraphElement();
        KeyFrameAnimation<float> animation = AnimatePort(source, (0, 10), (1, 20));
        GraphNode node = SourceNode(graph);
        byte[] before = ToBytes(element);
        var keyFrame = new KeyFrame<float> { KeyTime = { Value = MediaTime.FromSeconds(2) }, Value = { Value = 30 } };
        animation.KeyFrames.Add(keyFrame);

        IReadOnlyList<ProjectChange> items = DetectItems(before, ToBytes(element));

        Assert.That(items, Has.Count.EqualTo(1));
        Assert.Multiple(() =>
        {
            Assert.That(items[0].Kind, Is.EqualTo(ProjectChangeKind.KeyFrameAdded));
            Assert.That(
                items[0].ObjectPath,
                Is.EqualTo(new[] { drawable.Id.Value, graph.Id.Value, node.Id.Value, source.Id.Value })
            );
            Assert.That(items[0].PropertyName, Is.EqualTo("Setter"));
            Assert.That(items[0].KeyFrameId, Is.EqualTo(keyFrame.Id.Value));
            Assert.That(items[0].Time, Is.EqualTo(MediaTime.FromSeconds(4)));
            Assert.That(items[0].Path, Does.EndWith(portPath));
            Assert.That(items[0].Title, Is.EqualTo(Strings.VersionChange_KeyFrameAdded));
            Assert.That(items[0].NewValue?.Text, Is.EqualTo(30f.ToString(CultureInfo.CurrentCulture)));
        });
    }

    [Test]
    public void A_moved_and_revalued_key_frame_on_an_animated_port_are_key_frame_changes()
    {
        (Element element, _, _, LayerInputNode.LayerInputPort<float> source, string portPath) =
            CreateAnimatedGraphElement();
        KeyFrameAnimation<float> animation = AnimatePort(source, (0, 10), (1, 20));
        byte[] before = ToBytes(element);
        animation.KeyFrames[0].KeyTime.Value = MediaTime.FromSeconds(0.5);
        ((KeyFrame<float>)animation.KeyFrames[1]).Value.Value = 25;

        IReadOnlyList<ProjectChange> items = DetectItems(before, ToBytes(element));

        Assert.That(items, Has.Count.EqualTo(2));
        Assert.Multiple(() =>
        {
            Assert.That(items[0].Kind, Is.EqualTo(ProjectChangeKind.KeyFrameMoved));
            Assert.That(items[0].PropertyName, Is.EqualTo("Setter"));
            Assert.That(items[0].KeyFrameId, Is.EqualTo(animation.KeyFrames[0].Id.Value));
            Assert.That(items[0].Time, Is.EqualTo(MediaTime.FromSeconds(2.5)));
            Assert.That(items[0].OldValue?.Time, Is.EqualTo(MediaTime.FromSeconds(2)));
            Assert.That(items[0].NewValue?.Time, Is.EqualTo(MediaTime.FromSeconds(2.5)));
            Assert.That(items[0].Path, Does.EndWith(portPath));
            Assert.That(items[1].Kind, Is.EqualTo(ProjectChangeKind.KeyFrameValueChanged));
            Assert.That(items[1].PropertyName, Is.EqualTo("Setter"));
            Assert.That(items[1].KeyFrameId, Is.EqualTo(animation.KeyFrames[1].Id.Value));
            Assert.That(items[1].Time, Is.EqualTo(MediaTime.FromSeconds(3)));
            Assert.That(items[1].OldValue?.Text, Is.EqualTo(20f.ToString(CultureInfo.CurrentCulture)));
            Assert.That(items[1].NewValue?.Text, Is.EqualTo(25f.ToString(CultureInfo.CurrentCulture)));
        });
    }

    [Test]
    public void A_removed_key_frame_on_an_animated_port_is_at_its_former_time()
    {
        (Element element, _, _, LayerInputNode.LayerInputPort<float> source, string portPath) =
            CreateAnimatedGraphElement();
        KeyFrameAnimation<float> animation = AnimatePort(source, (0, 10), (1, 20));
        byte[] before = ToBytes(element);
        IKeyFrame keyFrame = animation.KeyFrames[1];
        animation.KeyFrames.Remove(keyFrame);

        IReadOnlyList<ProjectChange> items = DetectItems(before, ToBytes(element));

        Assert.That(items, Has.Count.EqualTo(1));
        Assert.Multiple(() =>
        {
            Assert.That(items[0].Kind, Is.EqualTo(ProjectChangeKind.KeyFrameRemoved));
            Assert.That(items[0].PropertyName, Is.EqualTo("Setter"));
            Assert.That(items[0].KeyFrameId, Is.EqualTo(keyFrame.Id.Value));
            Assert.That(items[0].Time, Is.EqualTo(MediaTime.FromSeconds(3)));
            Assert.That(items[0].Path, Does.EndWith(portPath));
            Assert.That(items[0].OldValue?.Text, Is.EqualTo(20f.ToString(CultureInfo.CurrentCulture)));
        });
    }

    [Test]
    public void The_global_clock_of_an_animated_port_is_its_own_change()
    {
        (Element element, _, _, LayerInputNode.LayerInputPort<float> source, string portPath) =
            CreateAnimatedGraphElement();
        KeyFrameAnimation<float> animation = AnimatePort(source, (0, 10), (1, 20));
        byte[] before = ToBytes(element);
        animation.UseGlobalClock.Value = true;

        IReadOnlyList<ProjectChange> items = DetectItems(before, ToBytes(element));

        string display = PersistedMembers.DisplayName(typeof(KeyFrameAnimation<float>), "UseGlobalClock");
        Assert.That(items, Has.Count.EqualTo(1));
        Assert.Multiple(() =>
        {
            Assert.That(items[0].Kind, Is.EqualTo(ProjectChangeKind.PropertyChanged));
            Assert.That(items[0].PropertyName, Is.EqualTo("UseGlobalClock"));
            Assert.That(items[0].ObjectPath[^1], Is.EqualTo(animation.Id.Value));
            Assert.That(items[0].Path, Does.EndWith(portPath + ElementChangeClassifier.PathSeparator + display));
            Assert.That(
                items[0].Title,
                Is.EqualTo(string.Format(CultureInfo.CurrentCulture, Strings.VersionChange_ChangedFormat, display))
            );
        });
    }

    [Test]
    public void A_value_change_on_an_animated_port_is_a_change_of_the_port()
    {
        (Element element, _, _, LayerInputNode.LayerInputPort<float> source, string portPath) =
            CreateAnimatedGraphElement();
        AnimatePort(source, (0, 10), (1, 20));
        byte[] before = ToBytes(element);
        source.Property!.SetValue(50f);

        IReadOnlyList<ProjectChange> items = DetectItems(before, ToBytes(element));

        Assert.That(items, Has.Count.EqualTo(1));
        Assert.Multiple(() =>
        {
            Assert.That(items[0].Kind, Is.EqualTo(ProjectChangeKind.PropertyChanged));
            Assert.That(items[0].PropertyName, Is.EqualTo("Setter"));
            Assert.That(items[0].Path, Does.EndWith(portPath));
            Assert.That(items[0].OldValue?.Text, Is.EqualTo(42f.ToString(CultureInfo.CurrentCulture)));
            Assert.That(items[0].NewValue?.Text, Is.EqualTo(50f.ToString(CultureInfo.CurrentCulture)));
        });
    }

    // With an animation on one side only there are no key frames to pair, so the port change stays one item.
    [Test]
    public void Animating_a_port_is_one_change_of_the_port()
    {
        (Element element, _, _, LayerInputNode.LayerInputPort<float> source, string portPath) =
            CreateAnimatedGraphElement();
        byte[] before = ToBytes(element);
        AnimatePort(source, (0, 10), (1, 20));

        IReadOnlyList<ProjectChange> items = DetectItems(before, ToBytes(element));

        string port = PersistedMembers.DisplayName(typeof(LayerInputNode), "Opacity");
        Assert.That(items, Has.Count.EqualTo(1));
        Assert.Multiple(() =>
        {
            Assert.That(items[0].Kind, Is.EqualTo(ProjectChangeKind.PropertyChanged));
            Assert.That(items[0].PropertyName, Is.EqualTo("Setter"));
            Assert.That(items[0].Path, Does.EndWith(portPath));
            Assert.That(
                items[0].Title,
                Is.EqualTo(string.Format(CultureInfo.CurrentCulture, Strings.VersionChange_ChangedFormat, port))
            );
        });
    }

    // Animations of different types are a replaced animation, not edits to pair up by member.
    [Test]
    public void An_animation_of_a_different_type_on_a_port_is_one_change_of_the_port()
    {
        (Element element, _, _, LayerInputNode.LayerInputPort<float> source, string portPath) =
            CreateAnimatedGraphElement();
        AnimatePort(source, (0, 10), (1, 20));
        byte[] before = ToBytes(element);

        JsonObject after = ToJson(element);
        RetypePortAnimation(after);

        IReadOnlyList<ProjectChange> items = DetectItems(before, ToBytes(after));

        Assert.That(items, Has.Count.EqualTo(1));
        Assert.Multiple(() =>
        {
            Assert.That(items[0].Kind, Is.EqualTo(ProjectChangeKind.PropertyChanged));
            Assert.That(items[0].PropertyName, Is.EqualTo("Setter"));
            Assert.That(items[0].Path, Does.EndWith(portPath));
        });
    }

    // Saved as KeyFrameAnimation<float>; rewriting its $type as the double one is a different animation type.
    private static void RetypePortAnimation(JsonNode? node)
    {
        if (node is JsonObject obj)
        {
            if (
                obj["Animation"] is JsonObject { } animation
                && PersistedJson.GetString(animation, PersistedJson.TypeKey) is { } type
                && type.Contains("KeyFrameAnimation", StringComparison.Ordinal)
            )
            {
                animation[PersistedJson.TypeKey] = type.Replace("System:Single", "System:Double");
                return;
            }

            foreach (KeyValuePair<string, JsonNode?> member in obj)
            {
                RetypePortAnimation(member.Value);
            }
        }
        else if (node is JsonArray array)
        {
            foreach (JsonNode? item in array)
            {
                RetypePortAnimation(item);
            }
        }
    }

    // A port key frame row opens the Graph Editor on the animation its adapter holds.
    [Test]
    public void A_port_key_frame_change_resolves_to_the_animations_key_frame()
    {
        (
            Element element,
            NodeGraphDrawable drawable,
            GraphModel graph,
            LayerInputNode.LayerInputPort<float> source,
            _
        ) = CreateAnimatedGraphElement();
        KeyFrameAnimation<float> animation = AnimatePort(source, (0, 10), (1, 20), (2, 30));
        GraphNode node = SourceNode(graph);
        var keyFrame = (KeyFrame<float>)animation.KeyFrames[2];
        var scene = new Scene(1920, 1080, "Main");
        scene.Children.Add(element);
        var changes = new ElementChanges(
            element.Id.Value,
            ElementChangeStatus.Modified,
            element.Name.Value,
            "scene/clip.belm",
            0,
            element.Start.Value,
            element.Length.Value,
            element.AccentColor.Value,
            []
        );
        var change = new ProjectChange(
            ProjectChangeKind.KeyFrameAdded,
            "Added a keyframe",
            null,
            null,
            null,
            MediaTime.FromSeconds(4),
            [drawable.Id.Value, graph.Id.Value, node.Id.Value, source.Id.Value],
            "Setter",
            KeyFrameId: keyFrame.Id.Value
        );

        SceneLocation? location = VersionChangeLocationResolver.Resolve(
            new VersionChangeTarget("scene/main.scene", changes, change),
            [(scene, "scene/main.scene")],
            StringComparison.Ordinal
        );

        Assert.Multiple(() =>
        {
            Assert.That(location, Is.Not.Null);
            Assert.That(location!.Animation, Is.SameAs(animation));
            Assert.That(location.KeyFrame, Is.SameAs(keyFrame));
            Assert.That(location.TargetObject, Is.SameAs(source));
        });
    }

    [Test]
    public void Moving_nodes_is_one_change_that_counts_them()
    {
        (Element element, _, GraphModel graph, FactoryNode<Pen> factory, _) = CreateGraphElement();
        byte[] before = ToBytes(element);
        factory.Position.Value = (100, 50);
        SourceNode(graph).Position.Value = (-20, 10);
        factory.IsExpanded.Value = false;

        IReadOnlyList<ProjectChange> items = DetectItems(before, ToBytes(element));

        Assert.That(items, Has.Count.EqualTo(1));
        Assert.Multiple(() =>
        {
            Assert.That(items[0].Kind, Is.EqualTo(ProjectChangeKind.NodeGraphChanged));
            Assert.That(items[0].Title, Is.EqualTo(Strings.VersionChange_NodesRearranged));
            Assert.That(items[0].Count, Is.EqualTo(2));
            Assert.That(items[0].ObjectPath[^1], Is.EqualTo(graph.Id.Value));
        });
    }

    [Test]
    public void A_change_inside_a_node_object_follows_the_object_rules()
    {
        (Element element, _, GraphModel graph, FactoryNode<Pen> factory, _) = CreateGraphElement();
        Pen pen = factory.Object.Value;
        byte[] before = ToBytes(element);
        pen.Thickness.Value = 5;

        IReadOnlyList<ProjectChange> items = DetectItems(before, ToBytes(element));

        Assert.That(items, Has.Count.EqualTo(1));
        Assert.Multiple(() =>
        {
            Assert.That(items[0].Kind, Is.EqualTo(ProjectChangeKind.PropertyChanged));
            Assert.That(items[0].PropertyName, Is.EqualTo("Thickness"));
            Assert.That(
                items[0].ObjectPath.TakeLast(3),
                Is.EqualTo(new[] { graph.Id.Value, factory.Id.Value, pen.Id.Value })
            );
            Assert.That(items[0].Path, Does.Contain(NodeName(factory) + ElementChangeClassifier.PathSeparator));
        });
    }
}

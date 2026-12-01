using System.Globalization;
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
    private static (Element Element, NodeGraphDrawable Drawable, GraphModel Graph, FactoryNode<Pen> Factory, LayerInputNode.LayerInputPort<float> Source)
        CreateGraphElement()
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
            Assert.That(added[0].Title, Is.EqualTo(string.Format(CultureInfo.CurrentCulture, Strings.VersionChange_AddedFormat, NodeName(scene))));
            Assert.That(removed[0].Title, Is.EqualTo(string.Format(CultureInfo.CurrentCulture, Strings.VersionChange_RemovedFormat, NodeName(scene))));
        });
    }

    // Connecting also records the connection in both ports and puts a port expression on the brush's opacity.
    [Test]
    public void Connecting_two_ports_is_one_change_named_by_its_ends()
    {
        (Element element, _, GraphModel graph, FactoryNode<Pen> factory, LayerInputNode.LayerInputPort<float> source)
            = CreateGraphElement();
        byte[] before = ToBytes(element);
        INestedInputPort opacity = Find(factory, factory.Object.Value.Brush.Value!.Opacity);
        graph.Connect(opacity, source);
        byte[] after = ToBytes(element);

        IReadOnlyList<ProjectChange> connected = DetectItems(before, after);
        IReadOnlyList<ProjectChange> disconnected = DetectItems(after, before);

        string output = NodeName(SourceNode(graph)) + ElementChangeClassifier.PathSeparator
                        + PersistedMembers.DisplayName(typeof(LayerInputNode), "Opacity");
        string input = NodeName(factory) + ElementChangeClassifier.PathSeparator
                       + PersistedMembers.DisplayName(factory.GetType(), opacity.Name.Value);
        Assert.That(connected, Has.Count.EqualTo(1));
        Assert.That(disconnected, Has.Count.EqualTo(1));
        Assert.Multiple(() =>
        {
            Assert.That(connected[0].Kind, Is.EqualTo(ProjectChangeKind.NodeGraphChanged));
            Assert.That(connected[0].PropertyName, Is.EqualTo("AllConnections"));
            Assert.That(connected[0].Title, Is.EqualTo(string.Format(CultureInfo.CurrentCulture, Strings.VersionChange_ConnectedFormat, output, input)));
            Assert.That(disconnected[0].Title, Is.EqualTo(string.Format(CultureInfo.CurrentCulture, Strings.VersionChange_DisconnectedFormat, output, input)));
        });
    }

    [Test]
    public void A_port_value_change_is_a_change_of_the_port()
    {
        (Element element, NodeGraphDrawable drawable, GraphModel graph, _, LayerInputNode.LayerInputPort<float> source)
            = CreateGraphElement();
        GraphNode node = SourceNode(graph);
        byte[] before = ToBytes(element);
        source.Property!.SetValue(50f);

        IReadOnlyList<ProjectChange> items = DetectItems(before, ToBytes(element));

        string port = PersistedMembers.DisplayName(typeof(LayerInputNode), "Opacity");
        Assert.That(items, Has.Count.EqualTo(1));
        Assert.Multiple(() =>
        {
            Assert.That(items[0].Kind, Is.EqualTo(ProjectChangeKind.PropertyChanged));
            Assert.That(items[0].ObjectPath, Is.EqualTo(new[] { drawable.Id.Value, graph.Id.Value, node.Id.Value, source.Id.Value }));
            Assert.That(items[0].PropertyName, Is.EqualTo("Setter"));
            Assert.That(items[0].Path, Does.EndWith(NodeName(node) + ElementChangeClassifier.PathSeparator + port));
            Assert.That(items[0].Title, Is.EqualTo(string.Format(CultureInfo.CurrentCulture, Strings.VersionChange_ChangedFormat, port)));
            Assert.That(items[0].OldValue?.Text, Is.EqualTo(42f.ToString(CultureInfo.CurrentCulture)));
            Assert.That(items[0].NewValue?.Text, Is.EqualTo(50f.ToString(CultureInfo.CurrentCulture)));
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
            Assert.That(items[0].ObjectPath.TakeLast(3), Is.EqualTo(new[] { graph.Id.Value, factory.Id.Value, pen.Id.Value }));
            Assert.That(items[0].Path, Does.Contain(NodeName(factory) + ElementChangeClassifier.PathSeparator));
        });
    }
}

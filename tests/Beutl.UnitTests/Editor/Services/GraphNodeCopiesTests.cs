using System.Text.Json.Nodes;
using Beutl.Editor.Services;
using Beutl.Graphics.Effects;
using Beutl.Language;
using Beutl.NodeGraph;
using Beutl.NodeGraph.Nodes;
using Beutl.NodeGraph.Nodes.Group;
using Beutl.NodeGraph.Nodes.Shaders;
using Beutl.NodeGraph.Nodes.Utilities;
using Beutl.Serialization;
using Beutl.UnitTests.TestInfrastructure;

namespace Beutl.UnitTests.Editor.Services;

[TestFixture]
public sealed class GraphNodeCopiesTests
{
    [Test]
    public void The_copy_has_the_nodes_and_only_the_connections_between_them()
    {
        var source = new RandomSingleNode { Position = { Value = (10, 20) } };
        var middle = new PreviewNode();
        var output = new OutputNode();
        var graph = new GraphModel();
        graph.Nodes.AddRange([source, middle, output]);
        IInputPort middleInput = middle.Items.OfType<IInputPort>().First();
        graph.Connect(middleInput, source.Value);
        graph.Connect(output.InputPort, source.Value);

        GraphModel copy = GraphNodeCopies.Take(graph, [source, middle]);

        var copiedSource = (RandomSingleNode)copy.Nodes[0];
        IInputPort copiedInput = copy.Nodes[1].Items.OfType<IInputPort>().First();
        Assert.Multiple(() =>
        {
            Assert.That(copy.Nodes.Select(node => node.GetType()), Is.EqualTo(new[] { typeof(RandomSingleNode), typeof(PreviewNode) }));
            Assert.That(copiedSource.Position.Value, Is.EqualTo((10d, 20d)));
            Assert.That(copy.AllConnections, Has.Count.EqualTo(1));
            Assert.That(copiedInput.Connection.Value.Value, Is.SameAs(copy.AllConnections[0]));
            Assert.That(copiedSource.Value.Connections.Select(connection => connection.Id), Is.EqualTo(new[] { copy.AllConnections[0].Id.Value }),
                "The one to the output node is not left behind.");
            Assert.That(graph.AllConnections, Has.Count.EqualTo(2), "The original stays as it is.");
        });
    }

    [Test]
    public void The_nodes_and_their_connections_go_into_a_graph_as_one_step()
    {
        var graph = new GraphModel();
        var source = new RandomSingleNode();
        var output = new OutputNode { Position = { Value = (200, 0) } };
        graph.Nodes.AddRange([source, output]);
        graph.Connect(output.InputPort, source.Value);
        GraphModel copy = Regenerate(GraphNodeCopies.Take(graph, graph.Nodes));
        using var harness = new HistoryHarness(graph);

        GraphNode[] added = [];
        harness.History.ExecuteInTransaction(() => added = GraphNodeCopies.MoveInto(graph, copy, 30, 40), CommandNames.PasteNode);

        Assert.Multiple(() =>
        {
            Assert.That(graph.Nodes, Has.Count.EqualTo(4));
            Assert.That(added.Select(node => node.Position.Value), Is.EqualTo(new[] { (30d, 40d), (230d, 40d) }));
            Assert.That(graph.Nodes.Select(node => node.Id.Value).Distinct().Count(), Is.EqualTo(4));
            AssertConnected();
        });

        harness.History.Undo();
        Assert.That((graph.Nodes.Count, graph.AllConnections.Count), Is.EqualTo((2, 1)));
        harness.History.Redo();
        Assert.That(graph.Nodes, Has.Count.EqualTo(4));
        AssertConnected();

        // A connection of the copies can be taken away like any other.
        graph.Disconnect(graph.AllConnections[1]);
        Assert.That(((OutputNode)graph.Nodes[3]).InputPort.Connection.Value.IsNull, Is.True);

        void AssertConnected()
        {
            Connection connection = graph.AllConnections[1];
            Assert.That(connection.Output.Value.Value, Is.SameAs(((RandomSingleNode)graph.Nodes[2]).Value));
            Assert.That(connection.Input.Value.Value, Is.SameAs(((OutputNode)graph.Nodes[3]).InputPort));
        }
    }

    [Test]
    public void What_the_graph_does_not_take_is_left_out()
    {
        var group = new GroupNode();
        group.Group.Value.Nodes.AddRange([new GroupInput(), new RandomSingleNode(), new GroupOutput()]);

        Assert.Multiple(() =>
        {
            Assert.That(Paste(new GroupNode().Group.Value), Is.EqualTo(new[] { typeof(GroupInput), typeof(RandomSingleNode), typeof(GroupOutput) }));
            Assert.That(Paste(new GraphModel()), Is.EqualTo(new[] { typeof(RandomSingleNode) }));
            Assert.That(Paste(group.Group.Value), Is.EqualTo(new[] { typeof(RandomSingleNode) }), "The group has an input and an output.");
        });

        Type[] Paste(GraphModel target)
        {
            GraphModel copy = Regenerate(GraphNodeCopies.Take(group.Group.Value, group.Group.Value.Nodes));
            GraphNodeCopies.LeaveOutUnfit(target, copy);
            return [.. GraphNodeCopies.MoveInto(target, copy, 0, 0).Select(node => node.GetType())];
        }
    }

    [Test]
    public void A_group_and_a_loop_keep_what_is_in_them()
    {
        var group = new GroupNode { Name = { Value = "Look" } };
        var inner = new RandomSingleNode();
        var innerOutput = new GroupOutput();
        group.Group.Value.Nodes.AddRange([inner, innerOutput]);
        innerOutput.AddNodePort(inner.Value, out _);
        var loop = new ShaderRepeatNode();
        var graph = new GraphModel();
        graph.Nodes.AddRange([group, loop]);

        GraphModel copy = Regenerate(GraphNodeCopies.Take(graph, graph.Nodes));
        var target = new GraphModel();
        GraphNode[] added = GraphNodeCopies.MoveInto(target, copy, 0, 0);

        var copiedGroup = (GroupNode)added[0];
        Assert.Multiple(() =>
        {
            Assert.That(copiedGroup.Name.Value, Is.EqualTo("Look"));
            Assert.That(copiedGroup.Group.Value.Nodes.Select(node => node.GetType()), Is.EqualTo(new[] { typeof(RandomSingleNode), typeof(GroupOutput) }));
            Assert.That(copiedGroup.Group.Value.AllConnections, Has.Count.EqualTo(1));
            Assert.That(((ShaderRepeatNode)added[1]).Group.Value.Nodes.Select(node => node.GetType()),
                Is.EqualTo(loop.Group.Value.Nodes.Select(node => node.GetType())));
            Assert.That(added[1].Items.Select(item => item.Name.Value), Is.EqualTo(loop.Items.Select(item => item.Name.Value)));
        });
    }

    [Test]
    public void A_node_of_a_missing_plugin_is_copied_with_its_connection()
    {
        var source = new RandomSingleNode();
        var output = new OutputNode();
        var original = new GraphModel();
        original.Nodes.AddRange([source, output]);
        original.Connect(output.InputPort, source.Value);
        JsonObject json = CoreSerializer.SerializeToJsonObject(original);
        json["Nodes"]![0]!["$type"] = "[Missing.Plugin]Missing:Node";
        var graph = (GraphModel)CoreSerializer.DeserializeFromJsonObject(json, typeof(GraphModel));

        GraphModel copy = Regenerate(GraphNodeCopies.Take(graph, graph.Nodes));
        GraphNodeCopies.MoveInto(graph, copy, 0, 0);

        Assert.That(graph.Nodes.OfType<FallbackGraphNode>().Count(), Is.EqualTo(2));
        Assert.That(graph.AllConnections, Has.Count.EqualTo(2));
        GraphNodeCopies.LeaveOutUnfit(graph, graph);
        NodeGraphMutationService.RemoveNodeCore(graph, graph.Nodes[2]);
        Assert.That(graph.AllConnections, Has.Count.EqualTo(1), "The connection goes with the copy it belongs to.");
    }

    // As pasting does.
    private static GraphModel Regenerate(GraphModel copy)
    {
        ObjectRegenerator.Regenerate(copy, copy.GetType(), out ICoreSerializable result);
        return (GraphModel)result;
    }
}

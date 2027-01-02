using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Nodes;
using Beutl.Animation;
using Beutl.Editor;
using Beutl.Editor.Services;
using Beutl.Media;
using Beutl.NodeGraph;
using Beutl.NodeGraph.Nodes;
using Beutl.NodeGraph.Nodes.Group;
using Beutl.NodeGraph.Nodes.Shaders;
using Beutl.NodeGraph.Nodes.Utilities;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.UnitTests.TestInfrastructure;

namespace Beutl.UnitTests.Editor.Services;

[TestFixture]
public class NodeGraphMutationServiceTests
{
    private HistoryHarness _harness = null!;
    private GraphGroup _graph = null!;
    private HistoryManager _history = null!;
    private NodeGraphMutationService _service = null!;

    [SetUp]
    public void Setup()
    {
        _graph = new GraphGroup();
        _harness = new HistoryHarness(_graph);
        _history = _harness.History;
        _service = new NodeGraphMutationService(_history);
    }

    [TearDown]
    public void TearDown()
    {
        _harness.Dispose();
    }

    [Test]
    public void AddNode_FirstGroupInput_Added()
    {
        int beforeUndo = _history.UndoCount;
        int beforeNodes = _graph.Nodes.Count;

        bool added = _service.AddNode(_graph, new GroupInput(), x: 100, y: 50);

        Assert.Multiple(() =>
        {
            Assert.That(added, Is.True);
            Assert.That(_graph.Nodes.Count, Is.EqualTo(beforeNodes + 1));
            Assert.That(_history.UndoCount, Is.EqualTo(beforeUndo + 1));
        });
    }

    [Test]
    public void AddNode_DuplicateGroupInput_Rejected_NoCommit()
    {
        _service.AddNode(_graph, new GroupInput(), 0, 0);
        int beforeUndo = _history.UndoCount;
        int beforeNodes = _graph.Nodes.Count;

        // GraphGroup allows only one GroupInput: the second add must reject (guard centralized here).
        bool added = _service.AddNode(_graph, new GroupInput(), 50, 50);

        Assert.Multiple(() =>
        {
            Assert.That(added, Is.False);
            Assert.That(_graph.Nodes.Count, Is.EqualTo(beforeNodes));
            Assert.That(_history.UndoCount, Is.EqualTo(beforeUndo));
        });
    }

    [Test]
    public void AddNode_DuplicateGroupOutput_Rejected()
    {
        _service.AddNode(_graph, new GroupOutput(), 0, 0);

        bool added = _service.AddNode(_graph, new GroupOutput(), 0, 0);

        Assert.That(added, Is.False);
    }

    // What the add-node menu does not offer in a group cannot be put there by another route either.
    [TestCase(typeof(OutputNode))]
    [TestCase(typeof(FilterEffectInputNode))]
    [TestCase(typeof(ShaderLoopInfoNode))]
    public void AddNode_ANodeThatDoesNotBelongInAGroup_Rejected(Type type)
    {
        int beforeUndo = _history.UndoCount;

        bool added = _service.AddNode(_graph, (GraphNode)Activator.CreateInstance(type)!, 0, 0);

        Assert.Multiple(() =>
        {
            Assert.That(added, Is.False);
            Assert.That(_graph.Nodes, Is.Empty);
            Assert.That(_history.UndoCount, Is.EqualTo(beforeUndo));
        });
    }

    [Test]
    public void AddNodeAndConnect_AddsAndConnectsInOneUndoStep()
    {
        // The output node belongs to a top-level graph.
        var graph = new GraphModel();
        using var harness = new HistoryHarness(graph);
        var service = new NodeGraphMutationService(harness.History);
        var source = new FilterEffectInputNode();
        graph.Nodes.Add(source);
        harness.History.Commit("Seed");
        int beforeUndo = harness.History.UndoCount;
        var output = new OutputNode();

        bool added = service.AddNodeAndConnect(graph, output, 120, 80, source.Output, output.InputPort);

        Assert.Multiple(() =>
        {
            Assert.That(added, Is.True);
            Assert.That(output.Position.Value, Is.EqualTo((120d, 80d)));
            Assert.That(graph.Nodes, Does.Contain(output));
            Assert.That(graph.AllConnections, Has.Count.EqualTo(1));
            Assert.That(harness.History.UndoCount, Is.EqualTo(beforeUndo + 1));
        });

        harness.History.Undo();
        Assert.That(graph.Nodes, Does.Not.Contain(output));
        Assert.That(graph.AllConnections, Is.Empty);
    }

    [Test]
    public void AddNodeAndConnect_MaterializesDynamicPortInOneUndoStep()
    {
        var output = new OutputNode();
        _graph.Nodes.Add(output);
        _history.Commit("Seed");
        int beforeUndo = _history.UndoCount;
        var input = new GroupInput();

        bool added = _service.AddNodeAndConnect(_graph, input, 120, 80, output.InputPort, null);

        Assert.Multiple(() =>
        {
            Assert.That(added, Is.True);
            Assert.That(input.Items, Has.Count.EqualTo(1));
            Assert.That(_graph.AllConnections, Has.Count.EqualTo(1));
            Assert.That(_history.UndoCount, Is.EqualTo(beforeUndo + 1));
        });

        _history.Undo();
        Assert.That(_graph.Nodes, Does.Not.Contain(input));
        Assert.That(_graph.AllConnections, Is.Empty);
    }

    [Test]
    public void AddNodeAndConnect_FromExistingDynamicOutput_ConnectsNewGroupOutputInOneUndoStep()
    {
        var sink = new OutputNode();
        var groupInput = new GroupInput();
        _graph.Nodes.Add(sink);
        _graph.Nodes.Add(groupInput);
        Assert.That(groupInput.AddNodePort(sink.InputPort, out _), Is.True);
        _history.Commit("Seed");
        int beforeUndo = _history.UndoCount;
        var sourcePort = (IOutputPort)groupInput.Items.Single();
        var groupOutput = new GroupOutput();

        bool added = _service.AddNodeAndConnect(_graph, groupOutput, 120, 80, sourcePort, null);

        Assert.Multiple(() =>
        {
            Assert.That(added, Is.True);
            Assert.That(groupOutput.Items, Has.Count.EqualTo(1));
            Assert.That(_graph.AllConnections, Has.Count.EqualTo(2));
            Assert.That(_history.UndoCount, Is.EqualTo(beforeUndo + 1));
        });

        _history.Undo();
        Assert.That(_graph.Nodes, Does.Not.Contain(groupOutput));
        Assert.That(_graph.AllConnections, Has.Count.EqualTo(1));
    }

    [Test]
    public void AddNodeAndConnect_RejectedConnectionRollsBackNode()
    {
        // The output node belongs to a top-level graph.
        var graph = new GraphModel();
        using var harness = new HistoryHarness(graph);
        var service = new NodeGraphMutationService(harness.History);
        var source = new FilterEffectInputNode();
        graph.Nodes.Add(source);
        harness.History.Commit("Seed");
        int beforeUndo = harness.History.UndoCount;

        bool added = service.AddNodeAndConnect(graph, new OutputNode(), 120, 80, source.Output, null);

        Assert.Multiple(() =>
        {
            Assert.That(added, Is.False);
            Assert.That(graph.Nodes, Has.Count.EqualTo(1));
            Assert.That(graph.AllConnections, Is.Empty);
            Assert.That(harness.History.UndoCount, Is.EqualTo(beforeUndo));
        });
    }

    [Test]
    public void TryConnect_OccupiedSingleInput_DoesNotAddPartialConnection()
    {
        var first = new FilterEffectInputNode();
        var second = new FilterEffectInputNode();
        var target = new OutputNode();
        _graph.Nodes.Add(first);
        _graph.Nodes.Add(second);
        _graph.Nodes.Add(target);
        _history.Commit("Seed");
        Assert.That(_service.TryConnect(_graph, first, first.Output, target, target.InputPort),
            Is.EqualTo(NodeConnectOutcome.Connected));
        int beforeUndo = _history.UndoCount;

        NodeConnectOutcome outcome = _service.TryConnect(_graph, second, second.Output, target, target.InputPort);

        Assert.Multiple(() =>
        {
            Assert.That(outcome, Is.EqualTo(NodeConnectOutcome.None));
            Assert.That(_graph.AllConnections, Has.Count.EqualTo(1));
            Assert.That(second.Output.Connections, Is.Empty);
            Assert.That(_history.UndoCount, Is.EqualTo(beforeUndo));
        });
    }

    [Test]
    public void CheckConnect_ResolvesPortsAndReportsTheCurrentInputState()
    {
        var source = new SwitchNode();
        var target = new GeometryShapeNode();
        var dynamicNode = new GroupInput();
        var brush = new SolidColorBrush();
        target.Fill.Property!.SetValue(brush);
        _graph.Nodes.AddRange([source, target, dynamicNode]);
        IInputPort nested = target.NestedInputPorts.Single(port => ReferenceEquals(port.Property!.GetEngineProperty(), brush.Opacity));
        Connection fillConnection = _graph.Connect(target.Fill, source.Output);

        NodeConnectionRejection rejection = NodeGraphMutationService.CheckConnect(_graph, nested, source.Output,
            out IInputPort? input, out IOutputPort? output);

        Assert.Multiple(() =>
        {
            Assert.That(rejection, Is.EqualTo(NodeConnectionRejection.InputLocked));
            Assert.That(input, Is.SameAs(nested));
            Assert.That(output, Is.SameAs(source.Output));
            Assert.That(NodeGraphMutationService.CheckAddPort(_graph, dynamicNode, nested, grownOnOutputSide: true),
                Is.EqualTo(NodeConnectionRejection.InputLocked));
        });

        _graph.Disconnect(fillConnection);
        Assert.That(NodeGraphMutationService.CheckConnect(_graph, nested, source.Output, out _, out _),
            Is.EqualTo(NodeConnectionRejection.None));

        _graph.Connect(nested, source.Output);
        Assert.That(NodeGraphMutationService.CheckConnect(_graph, nested, source.Output, out _, out _),
            Is.EqualTo(NodeConnectionRejection.InputOccupied));
    }

    [Test]
    public void TryConnect_SameNode_IsRefused()
    {
        var node = new SwitchNode();
        _graph.Nodes.Add(node);
        _history.Commit("Seed");
        int beforeUndo = _history.UndoCount;

        Assert.Multiple(() =>
        {
            Assert.That(_service.CanConnect(_graph, node, node.Output, node, node.True), Is.False);
            Assert.That(_service.TryConnect(_graph, node, node.Output, node, node.True),
                Is.EqualTo(NodeConnectOutcome.None));
            Assert.That(_graph.AllConnections, Is.Empty);
            Assert.That(_history.UndoCount, Is.EqualTo(beforeUndo));
        });
    }

    [Test]
    public void TryConnect_ThatClosesACycle_IsRefused()
    {
        var first = new SwitchNode();
        var second = new SwitchNode();
        var third = new SwitchNode();
        _graph.Nodes.AddRange([first, second, third]);
        _graph.Connect(second.True, first.Output);
        _graph.Connect(third.True, second.Output);
        _history.Commit("Seed");
        int beforeUndo = _history.UndoCount;

        Assert.Multiple(() =>
        {
            Assert.That(_service.CanConnect(_graph, first, first.True, third, third.Output), Is.False);
            Assert.That(_service.TryConnect(_graph, third, third.Output, first, first.True),
                Is.EqualTo(NodeConnectOutcome.None));
            Assert.That(_graph.AllConnections, Has.Count.EqualTo(2));
            Assert.That(_history.UndoCount, Is.EqualTo(beforeUndo));
        });
    }

    [Test]
    public void TryConnect_AnOutputTheInputCannotConvert_IsRefused()
    {
        var source = new TypedPortsNode();
        var target = new TypedPortsNode();
        _graph.Nodes.AddRange([source, target]);
        _history.Commit("Seed");
        int beforeUndo = _history.UndoCount;

        Assert.Multiple(() =>
        {
            Assert.That(NodeGraphMutationService.CheckConnect(_graph, source.ColorOutput, target.FloatInput, out _, out _),
                Is.EqualTo(NodeConnectionRejection.IncompatibleType));
            Assert.That(_service.CanConnect(_graph, source, source.ColorOutput, target, target.FloatInput), Is.False);
            Assert.That(_service.CanConnect(_graph, target, target.FloatInput, source, source.ColorOutput), Is.False, "Either way round");
            Assert.That(_service.TryConnect(_graph, source, source.ColorOutput, target, target.FloatInput),
                Is.EqualTo(NodeConnectOutcome.None));
            Assert.That(_graph.AllConnections, Is.Empty);
            Assert.That(_history.UndoCount, Is.EqualTo(beforeUndo));
        });
    }

    [Test]
    public void TryConnect_AnOutputTheInputMayConvert_IsAccepted()
    {
        var source = new TypedPortsNode();
        var target = new TypedPortsNode();
        _graph.Nodes.AddRange([source, target]);

        Assert.Multiple(() =>
        {
            // A string becomes a point when it parses, which only evaluation can tell.
            Assert.That(_service.TryConnect(_graph, source, source.StringOutput, target, target.PointInput),
                Is.EqualTo(NodeConnectOutcome.Connected));
            Assert.That(_service.TryConnect(_graph, source, source.FloatOutput, target, target.FloatInput),
                Is.EqualTo(NodeConnectOutcome.Connected));
            Assert.That(_service.CanConnect(_graph, source, source.ObjectOutput, target, target.ColorInput), Is.True,
                "An object output gives its type only at evaluation.");
            Assert.That(_graph.AllConnections, Has.Count.EqualTo(2));
        });
    }

    [Test]
    public void RewireListSlot_ToAnOutputTheListCannotCollect_KeepsTheConnection()
    {
        var source = new TypedPortsNode();
        var target = new TypedPortsNode();
        _graph.Nodes.AddRange([source, target]);
        Assert.That(_service.TryConnect(_graph, source, source.FloatOutput, target, target.FloatList),
            Is.EqualTo(NodeConnectOutcome.Connected));
        Connection connection = _graph.AllConnections.Single();
        int beforeUndo = _history.UndoCount;

        bool rewired = _service.RewireListSlot(_graph, connection, source, source.ColorOutput);

        Assert.Multiple(() =>
        {
            Assert.That(rewired, Is.False);
            Assert.That(_graph.AllConnections, Is.EqualTo(new[] { connection }));
            Assert.That(connection.Output.Value.Value, Is.SameAs(source.FloatOutput));
            Assert.That(target.FloatList.Connections.Select(c => c.Value), Is.EqualTo(new[] { connection }));
            Assert.That(_history.UndoCount, Is.EqualTo(beforeUndo));
        });
    }

    [Test]
    public void CanConnect_WithAnUndecidedPort_AnswersWhatTryConnectDoes()
    {
        var input = new GroupInput();
        var output = new GroupOutput();
        var first = new SwitchNode();
        var occupied = new SwitchNode();
        _graph.Nodes.AddRange([input, output, first, occupied]);
        _graph.Connect(occupied.True, first.Output);
        _history.Commit("Seed");
        int beforeUndo = _history.UndoCount;

        Assert.Multiple(() =>
        {
            Assert.That(_service.CanConnect(_graph, input, null, first, first.True), Is.True, "A new output for an input");
            Assert.That(_service.CanConnect(_graph, first, first.True, input, null), Is.True, "Either way round");
            Assert.That(_service.CanConnect(_graph, output, null, first, first.Output), Is.True, "A new input for an output");
            Assert.That(_service.CanConnect(_graph, input, null, first, first.Output), Is.False, "A new output for an output");
            Assert.That(_service.CanConnect(_graph, output, null, first, first.True), Is.False, "A new input for an input");
            Assert.That(_service.CanConnect(_graph, input, null, occupied, occupied.True), Is.False, "An occupied input");
            Assert.That(_service.CanConnect(_graph, input, null, output, null), Is.False, "Two undecided ports");
            Assert.That(_service.CanConnect(_graph, first, null, occupied, occupied.False), Is.False, "A node that adds no port");
            Assert.That(_service.CanConnect(_graph, first, first.Output, occupied, occupied.False), Is.True, "Two existing ports");
            Assert.That(_service.CanConnect(_graph, occupied, occupied.Output, first, first.True), Is.False, "A cycle");
            Assert.That(_history.UndoCount, Is.EqualTo(beforeUndo), "Asking changes nothing.");
            Assert.That(input.Items, Is.Empty);
            Assert.That(output.Items, Is.Empty);
            Assert.That(_service.TryConnect(_graph, input, null, first, first.True), Is.EqualTo(NodeConnectOutcome.PortAdded));
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public void TryConnect_RejectsWrongSideOrMissingTypeBeforeCallingTheDynamicNode(bool typeless)
    {
        var node = new RecordingGroupInput();
        var other = new SwitchNode();
        var typelessInput = new TypelessInput();
        other.Items.Add(typelessInput);
        _graph.Nodes.AddRange([node, other]);
        INodePort mate = typeless ? typelessInput : other.Output;

        NodeConnectionRejection rejection = NodeGraphMutationService.CheckAddPort(_graph, node, mate, grownOnOutputSide: typeless);
        bool canConnect = _service.CanConnect(_graph, node, null, other, mate);
        NodeConnectOutcome outcome = _service.TryConnect(_graph, node, null, other, mate);

        Assert.Multiple(() =>
        {
            Assert.That(rejection, Is.EqualTo(typeless ? NodeConnectionRejection.NoPortType : NodeConnectionRejection.WrongSide));
            Assert.That(canConnect, Is.False);
            Assert.That(outcome, Is.EqualTo(NodeConnectOutcome.None));
            Assert.That(node.AddPortCalls, Is.Zero);
            Assert.That(_graph.AllConnections, Is.Empty);
        });
    }

    [Test]
    public void TryConnect_ANewPortThatClosesACycle_IsRefused()
    {
        var layer = new LayerInputNode();
        var brush = new SolidColorBrush();
        var brushOutput = new LayerInputNode.LayerInputPort<Brush>();
        brushOutput.SetupProperty("Brush");
        brushOutput.Property!.SetValue(brush);
        layer.Items.Add(brushOutput);
        var source = new SwitchNode();
        _graph.Nodes.AddRange([layer, source]);
        // The brush's properties are inputs of the layer node, which then consumes the switch.
        _graph.Connect(layer.NestedInputPorts.Single(p => ReferenceEquals(p.Property!.GetEngineProperty(), brush.Color)), source.Output);
        INodePort opacity = layer.NestedInputPorts.Single(p => ReferenceEquals(p.Property!.GetEngineProperty(), brush.Opacity));
        _history.Commit("Seed");
        int beforeUndo = _history.UndoCount;

        Assert.Multiple(() =>
        {
            Assert.That(_service.CanConnect(_graph, layer, null, source, source.True), Is.False);
            Assert.That(_service.TryConnect(_graph, layer, null, source, source.True), Is.EqualTo(NodeConnectOutcome.None));
            Assert.That(_service.CanConnect(_graph, layer, null, layer, opacity), Is.False, "Its own input");
            Assert.That(_service.TryConnect(_graph, layer, null, layer, opacity), Is.EqualTo(NodeConnectOutcome.None));
            Assert.That(layer.Items, Has.Count.EqualTo(1));
            Assert.That(_graph.AllConnections, Has.Count.EqualTo(1));
            Assert.That(_history.UndoCount, Is.EqualTo(beforeUndo));
        });
    }

    [Test]
    public void TryConnect_BranchesThatMeetAgain_AreNotACycle()
    {
        var source = new SwitchNode();
        var left = new SwitchNode();
        var right = new SwitchNode();
        var sink = new SwitchNode();
        _graph.Nodes.AddRange([source, left, right, sink]);
        _graph.Connect(left.True, source.Output);
        _graph.Connect(right.True, source.Output);
        _graph.Connect(sink.True, left.Output);
        _history.Commit("Seed");

        Assert.That(_service.TryConnect(_graph, right, right.Output, sink, sink.False),
            Is.EqualTo(NodeConnectOutcome.Connected));
    }

    [Test]
    public void RemoveNode_WithASavedSelfConnection_RemovesTheNode()
    {
        var node = new SwitchNode();
        _graph.Nodes.Add(node);
        // Earlier versions accepted this, so saved projects can still hold it.
        _graph.Connect(node.True, node.Output);
        _history.Commit("Seed");

        _service.RemoveNode(_graph, node);

        Assert.Multiple(() =>
        {
            Assert.That(_graph.Nodes, Does.Not.Contain(node));
            Assert.That(_graph.AllConnections, Is.Empty);
        });
        Assert.That(_history.Undo(), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(_graph.Nodes, Does.Contain(node));
            Assert.That(_graph.AllConnections, Has.Count.EqualTo(1));
        });
    }

    [Test]
    public void TryConnect_DynamicOutputToOccupiedInput_DoesNotAddPartialPort()
    {
        var source = new FilterEffectInputNode();
        var dynamicSource = new GroupInput();
        var target = new OutputNode();
        _graph.Nodes.Add(source);
        _graph.Nodes.Add(dynamicSource);
        _graph.Nodes.Add(target);
        _history.Commit("Seed");
        Assert.That(_service.TryConnect(_graph, source, source.Output, target, target.InputPort),
            Is.EqualTo(NodeConnectOutcome.Connected));
        int beforeUndo = _history.UndoCount;

        NodeConnectOutcome outcome = _service.TryConnect(_graph, dynamicSource, null, target, target.InputPort);

        Assert.Multiple(() =>
        {
            Assert.That(outcome, Is.EqualTo(NodeConnectOutcome.None));
            Assert.That(dynamicSource.Items, Is.Empty);
            Assert.That(_graph.AllConnections, Has.Count.EqualTo(1));
            Assert.That(_history.UndoCount, Is.EqualTo(beforeUndo));
        });
    }

    [Test]
    public void RewireListSlot_ToAnotherOutput_ReplacesTheSlotInOneUndoStep()
    {
        var (first, second, list, moved) = SeedListSlots();
        var third = new ExpressionNode();
        _graph.Nodes.Add(third);
        _history.Commit("Seed");
        int beforeUndo = _history.UndoCount;

        bool rewired = _service.RewireListSlot(_graph, moved, third, third.Output);

        Assert.Multiple(() =>
        {
            Assert.That(rewired, Is.True);
            Assert.That(SlotSources(list), Is.EqualTo(new object[] { third.Output, second.Output }));
            Assert.That(first.Output.Connections, Is.Empty);
            Assert.That(_graph.AllConnections, Has.Count.EqualTo(2));
            Assert.That(_history.UndoCount, Is.EqualTo(beforeUndo + 1));
        });

        _history.Undo();
        Assert.That(SlotSources(list), Is.EqualTo(new object[] { first.Output, second.Output }));
        Assert.That(third.Output.Connections, Is.Empty);
    }

    // A dynamic-port node reports PortAdded rather than Connected, which is still a successful rewire.
    [Test]
    public void RewireListSlot_ToADynamicPortNode_AddsItsPortInTheSlotInOneUndoStep()
    {
        var (first, second, list, moved) = SeedListSlots();
        var input = new GroupInput();
        _graph.Nodes.Add(input);
        _history.Commit("Seed");
        int beforeUndo = _history.UndoCount;

        bool rewired = _service.RewireListSlot(_graph, moved, input, null);

        Assert.Multiple(() =>
        {
            Assert.That(rewired, Is.True);
            Assert.That(input.Items, Has.Count.EqualTo(1));
            Assert.That(SlotSources(list), Is.EqualTo(new object[] { input.Items.Single(), second.Output }));
            Assert.That(_history.UndoCount, Is.EqualTo(beforeUndo + 1));
        });

        _history.Undo();
        Assert.That(input.Items, Is.Empty);
        Assert.That(SlotSources(list), Is.EqualTo(new object[] { first.Output, second.Output }));
    }

    public enum RejectedRewire { AnotherInput, SameList, SameOutput }

    [Test]
    public void RewireListSlot_ToAPortThatCannotTakeIt_KeepsTheConnectionAndCommitsNothing([Values] RejectedRewire target)
    {
        var (first, second, list, moved) = SeedListSlots();
        _history.Commit("Seed");
        int beforeUndo = _history.UndoCount;

        bool rewired = target switch
        {
            RejectedRewire.AnotherInput => _service.RewireListSlot(_graph, moved, first, first.InputPort),
            RejectedRewire.SameList => _service.RewireListSlot(_graph, moved, list, list.InputPort),
            _ => _service.RewireListSlot(_graph, moved, first, first.Output),
        };

        Assert.Multiple(() =>
        {
            Assert.That(rewired, Is.False);
            Assert.That(SlotSources(list), Is.EqualTo(new object[] { first.Output, second.Output }));
            Assert.That(list.InputPort.Connections[0].Value, Is.SameAs(moved));
            Assert.That(_graph.AllConnections, Does.Contain(moved));
            Assert.That(first.Output.Connections.Select(c => c.Value), Is.EqualTo(new[] { moved }));
            // History leaves Status out, so the rollback cannot bring it back from the Disconnected the removal set.
            Assert.That(moved.Status.Value, Is.EqualTo(ConnectionStatus.Connected));
            Assert.That(_history.UndoCount, Is.EqualTo(beforeUndo));
        });
    }

    // Two ExpressionNodes feed a third's list input; the first slot's connection is returned.
    private (ExpressionNode First, ExpressionNode Second, ExpressionNode List, Connection FirstSlot) SeedListSlots()
    {
        var first = new ExpressionNode();
        var second = new ExpressionNode();
        var list = new ExpressionNode();
        _graph.Nodes.AddRange([first, second, list]);
        Connection firstSlot = _graph.Connect(list.InputPort, first.Output);
        _graph.Connect(list.InputPort, second.Output);
        return (first, second, list, firstSlot);
    }

    private static object?[] SlotSources(ExpressionNode list)
        => [.. list.InputPort.Connections.Select(c => c.Value!.Output.Value.Value)];

    [Test]
    public void RenameNode_SameName_NoCommit()
    {
        var node = new GroupInput { Name = { Value = "Source" } };
        _service.AddNode(_graph, node, 0, 0);
        int before = _history.UndoCount;

        bool changed = _service.RenameNode(node, "Source");

        Assert.Multiple(() =>
        {
            Assert.That(changed, Is.False);
            Assert.That(node.Name.Value, Is.EqualTo("Source"));
            Assert.That(_history.UndoCount, Is.EqualTo(before));
        });
    }

    [Test]
    public void RenameNode_DifferentName_CommitsOnce()
    {
        var node = new GroupInput { Name = { Value = "Source" } };
        _service.AddNode(_graph, node, 0, 0);
        int before = _history.UndoCount;

        bool changed = _service.RenameNode(node, "Renamed");

        Assert.Multiple(() =>
        {
            Assert.That(changed, Is.True);
            Assert.That(node.Name.Value, Is.EqualTo("Renamed"));
            Assert.That(_history.UndoCount, Is.EqualTo(before + 1));
        });
    }

    [Test]
    public void MoveNodes_EmptyList_NoCommit()
    {
        int before = _history.UndoCount;

        _service.MoveNodes([]);

        Assert.That(_history.UndoCount, Is.EqualTo(before));
    }

    [Test]
    public void MoveNodes_MultipleNodes_OneHistoryEntry()
    {
        var a = new GroupInput();
        var b = new GroupOutput();
        _service.AddNode(_graph, a, 0, 0);
        _service.AddNode(_graph, b, 0, 0);
        int before = _history.UndoCount;

        _service.MoveNodes([
            (a, 10, 20),
            (b, 100, 200),
        ]);

        Assert.Multiple(() =>
        {
            Assert.That(a.Position.Value, Is.EqualTo((10d, 20d)));
            Assert.That(b.Position.Value, Is.EqualTo((100d, 200d)));
            // All the moves collapse into one history entry.
            Assert.That(_history.UndoCount, Is.EqualTo(before + 1));
        });
    }

    [Test]
    public void RemoveNode_OnDisconnectedNode_RemovesAndCommits()
    {
        var node = new GroupInput();
        _service.AddNode(_graph, node, 0, 0);
        int beforeUndo = _history.UndoCount;
        int beforeNodes = _graph.Nodes.Count;

        _service.RemoveNode(_graph, node);

        Assert.Multiple(() =>
        {
            Assert.That(_graph.Nodes.Count, Is.EqualTo(beforeNodes - 1));
            Assert.That(_history.UndoCount, Is.EqualTo(beforeUndo + 1));
        });
    }

    // A missing plugin's node has no ports, so the connections that name the ports it was saved with go with it, as a
    // node's connections do. Undo brings both back.
    [Test]
    public void RemoveNode_OnAMissingPluginsNode_RemovesItsConnectionsAndUndoBringsThemBack()
    {
        var source = new RandomSingleNode();
        var output = new OutputNode();
        var original = new GraphModel();
        original.Nodes.AddRange([source, output]);
        original.Connect(output.InputPort, source.Value);
        JsonObject json = CoreSerializer.SerializeToJsonObject(original);
        json["Nodes"]![0]!["$type"] = "[Missing.Plugin]Missing:Node";
        var graph = (GraphModel)CoreSerializer.DeserializeFromJsonObject(json, typeof(GraphModel));
        using var harness = new HistoryHarness(graph);
        var service = new NodeGraphMutationService(harness.History);
        var fallback = (FallbackGraphNode)graph.Nodes[0];
        var healthy = (OutputNode)graph.Nodes[1];
        Connection connection = graph.AllConnections.Single();

        service.RemoveNode(graph, fallback);
        bool removedConnection = graph.AllConnections.Count == 0 && healthy.InputPort.Connection.Value.IsNull;
        bool undone = harness.History.Undo();

        Assert.Multiple(() =>
        {
            Assert.That(removedConnection, Is.True);
            Assert.That(undone, Is.True);
            Assert.That(graph.Nodes, Does.Contain(fallback));
            Assert.That(graph.AllConnections.Single(), Is.SameAs(connection));
            Assert.That(healthy.InputPort.Connection.Value.Id, Is.EqualTo(connection.Id.Value));
        });
    }

    [Test]
    public void RemovingUnavailableNodeKeepsAHealthyConnectionWithTheSamePortId()
    {
        var source = new RandomSingleNode();
        var unavailable = new OutputNode();
        var healthy = new OutputNode { InputPort = { Id = { Value = unavailable.InputPort.Id.Value } } };
        var original = new GraphModel();
        original.Nodes.AddRange([source, unavailable, healthy]);
        Connection unavailableLink = original.Connect(unavailable.InputPort, source.Value);
        Connection healthyLink = original.Connect(healthy.InputPort, source.Value);
        JsonObject json = CoreSerializer.SerializeToJsonObject(original);
        json["Nodes"]![1]!["$type"] = "[Missing.Plugin]Missing:Node";
        var graph = (GraphModel)CoreSerializer.DeserializeFromJsonObject(json, typeof(GraphModel));
        using var harness = new HistoryHarness(graph);
        var service = new NodeGraphMutationService(harness.History);
        var fallback = (FallbackGraphNode)graph.Nodes[1];
        var restoredHealthy = (OutputNode)graph.Nodes[2];
        Connection restoredUnavailableLink = graph.AllConnections[0];
        Connection restoredHealthyLink = graph.AllConnections[1];
        Assert.Multiple(() =>
        {
            Assert.That(restoredUnavailableLink.Id.Value, Is.EqualTo(unavailableLink.Id.Value));
            Assert.That(restoredUnavailableLink.Input.Value.Id, Is.EqualTo(unavailable.InputPort.Id.Value));
            Assert.That(restoredUnavailableLink.Input.Value.Value, Is.Null);
            Assert.That(restoredHealthyLink.Input.Value.Value, Is.SameAs(restoredHealthy.InputPort));
        });

        service.RemoveNode(graph, fallback);
        Assert.Multiple(() =>
        {
            Assert.That(graph.AllConnections.Single().Id.Value, Is.EqualTo(healthyLink.Id.Value));
            Assert.That(restoredHealthy.InputPort.Connection.Value.Value, Is.SameAs(restoredHealthyLink));
        });
        Assert.That(harness.History.Undo(), Is.True);
        Assert.That(graph.AllConnections, Is.EqualTo(new[] { restoredUnavailableLink, restoredHealthyLink }));
        Assert.That(harness.History.Redo(), Is.True);
        Assert.That(graph.AllConnections.Single(), Is.SameAs(restoredHealthyLink));
    }

    public enum Mutation
    {
        AddNode, AddNodeAndConnect, RemoveNode, MoveNodes, RenameNode, RemovePort,
        MoveConnectionSlot, RewireListSlot, RenamePort, TryConnect, DisconnectAll, DisconnectConnection,
    }

    public enum ClipState { Editable, LockedClip, LockedLayer, Protected }

    // Saving a protected clip would not write the edit, so it is refused there as on a locked clip.
    [Test]
    public void Mutations_OnALockedOrProtectedClip_ChangeNothingAndCommitNothing(
        [Values] Mutation mutation, [Values] ClipState state)
    {
        using var harness = new SceneHistoryHarness("beutl_node_graph_lock");
        Element element = harness.AddElement(MediaTime.Zero, MediaTime.FromSeconds(1));
        var drawable = new NodeGraphDrawable();
        element.AddObject(drawable);
        GraphModel graph = drawable.Model.Value!;
        var first = new ExpressionNode();
        var second = new ExpressionNode();
        var free = new ExpressionNode();
        var list = new ExpressionNode();
        var output = new OutputNode();
        var group = new GroupInput();
        graph.Nodes.AddRange([first, second, free, list, output, group]);
        graph.Connect(list.InputPort, first.Output);
        graph.Connect(list.InputPort, second.Output);
        Assert.That(group.AddNodePort(output.InputPort, out Connection? groupConnection), Is.True);
        var groupPort = (INodePort)group.Items.Single();
        switch (state)
        {
            case ClipState.LockedClip:
                element.IsLocked.Value = true;
                break;
            case ClipState.LockedLayer:
                harness.AddLayer(element.ZIndex.Value).IsLocked.Value = true;
                break;
            case ClipState.Protected:
                // Something else in the clip could not be loaded, so removing a node repairs nothing either.
                element.AddObject(RecoveryBlockers.CreateUnmigratedObject());
                element.SuppressedStorageSource = new SuppressedStorageSource([], element.Uri!);
                break;
        }

        harness.History.Commit("Setup");
        string before = CoreSerializer.SerializeToJsonObject(graph).ToJsonString();
        int undoCount = harness.History.UndoCount;
        var service = new NodeGraphMutationService(harness.History);
        var added = new OutputNode();

        switch (mutation)
        {
            case Mutation.AddNode: service.AddNode(graph, new ExpressionNode(), 10, 10); break;
            case Mutation.AddNodeAndConnect: service.AddNodeAndConnect(graph, added, 10, 10, free.Output, added.InputPort); break;
            case Mutation.RemoveNode: service.RemoveNode(graph, first); break;
            case Mutation.MoveNodes: service.MoveNodes([(first, 50, 60)]); break;
            case Mutation.RenameNode: service.RenameNode(first, "Renamed"); break;
            case Mutation.RemovePort: service.RemovePort(group, groupPort); break;
            case Mutation.MoveConnectionSlot: service.MoveConnectionSlot(list.InputPort, 0, 1); break;
            case Mutation.RewireListSlot: service.RewireListSlot(graph, list.InputPort.Connections[0].Value!, free, free.Output); break;
            case Mutation.RenamePort: service.RenamePort(groupPort, "Renamed"); break;
            case Mutation.TryConnect: service.TryConnect(graph, free, free.Output, list, list.InputPort); break;
            case Mutation.DisconnectAll: service.DisconnectAll(graph, list.InputPort); break;
            case Mutation.DisconnectConnection: service.DisconnectConnection(graph, groupConnection!); break;
        }

        string after = CoreSerializer.SerializeToJsonObject(graph).ToJsonString();
        bool editable = state == ClipState.Editable;
        Assert.Multiple(() =>
        {
            Assert.That(after == before, Is.EqualTo(!editable), editable ? "The edit applies to an editable clip." : "The graph must not change.");
            Assert.That(harness.History.UndoCount, Is.EqualTo(undoCount + (editable ? 1 : 0)));
        });
    }

    // #6735: the link stayed in the graph, to a port that no node had any more.
    [Test]
    public void RemovePort_AtTheBoundaryOfAGroup_RemovesTheLinksOutsideToo(
        [Values(typeof(GroupNode), typeof(ShaderRepeatNode), typeof(ShaderReplayNode))] Type type, [Values] bool isInput)
    {
        // A group follows its boundary in a hierarchy with a root.
        ((IModifiableHierarchical)new TestHierarchicalRoot()).AddChild(_graph);
        var group = (GroupNode)Activator.CreateInstance(type)!;
        var other = new RandomSingleNode();
        _graph.Nodes.AddRange([group, other]);
        GraphGroup inner = group.Group.Value;
        if (inner.Input.Value is null) inner.Nodes.Add(new GroupInput());
        if (inner.Output.Value is null) inner.Nodes.Add(new GroupOutput());
        inner.Input.Value!.Items.Add(new GroupInput.GroupInputPort<float> { Name = { Value = "State" } });
        inner.Output.Value!.Items.Add(new GroupOutput.GroupOutputPort<float> { Name = { Value = "State" } });
        INodeMember Outer(bool input) => group.Items.Single(port => port.Name.Value == "State" && port is IInputPort == input);
        _graph.Connect((IInputPort)Outer(input: true), other.Value);
        _graph.Connect(other.Items.OfType<IInputPort>().First(), (IOutputPort)Outer(input: false));
        Connection[] links = [.. _graph.AllConnections];
        _history.Commit("Test setup");

        GraphNode boundary = isInput ? inner.Input.Value! : inner.Output.Value!;
        Assert.That(_service.RemovePort(boundary, (INodePort)boundary.Items[^1]), Is.True);
        // The way in and the way out of a loop's state go together.
        Assert.That(_graph.AllConnections, Is.EqualTo(group is ShaderLoopNode ? [] : isInput ? links[1..] : links[..1]));

        _history.Undo();
        Assert.That(_graph.AllConnections, Is.EqualTo(links));
        Assert.That(new[] { true, false }.Select(input => GraphModel.GetPortConnections(Outer(input)).Single().Value), Is.EqualTo(links));
    }

    [Test]
    public void RemoveNode_AtTheBoundaryOfAGroup_RemovesTheLinksOutsideToo(
        [Values(typeof(GroupNode), typeof(ShaderRepeatNode))] Type type, [Values] bool isInput, [Values] bool inList)
    {
        ((IModifiableHierarchical)new TestHierarchicalRoot()).AddChild(_graph);
        var group = (GroupNode)Activator.CreateInstance(type)!;
        var other = new RandomSingleNode();
        _graph.Nodes.AddRange([group, other]);
        GraphGroup inner = group.Group.Value;
        if (inner.Input.Value is null) inner.Nodes.Add(new GroupInput());
        if (inner.Output.Value is null) inner.Nodes.Add(new GroupOutput());
        inner.Input.Value!.Items.Add(new GroupInput.GroupInputPort<float> { Name = { Value = "State" } });
        inner.Output.Value!.Items.Add(new GroupOutput.GroupOutputPort<float> { Name = { Value = "State" } });
        inner.Connect((IInputPort)inner.Output.Value.Items[^1], (IOutputPort)inner.Input.Value.Items[^1]);
        INodeMember Outer(bool input) => group.Items.Single(port => port.Name.Value == "State" && port is IInputPort == input);
        _graph.Connect((IInputPort)Outer(input: true), other.Value);
        _graph.Connect(other.Items.OfType<IInputPort>().First(), (IOutputPort)Outer(input: false));
        Connection[] links = [.. _graph.AllConnections];
        Connection[] remaining = isInput ? links[1..] : links[..1];
        _history.Commit("Test setup");

        GraphNode boundary = isInput ? inner.Input.Value! : inner.Output.Value!;
        if (inList) _service.RemoveNode(inner, [boundary]);
        else _service.RemoveNode(inner, boundary);
        Assert.That(_graph.AllConnections, Is.EqualTo(remaining));
        Assert.That(inner.AllConnections, Is.Empty);

        _history.Undo();
        Assert.That(_graph.AllConnections, Is.EqualTo(links));
        Assert.That(inner.AllConnections, Has.Count.EqualTo(1));
        Assert.That(new[] { true, false }.Select(input => GraphModel.GetPortConnections(Outer(input)).Single().Value), Is.EqualTo(links));
        Assert.That(links[0].Input.Value.Value, Is.SameAs(Outer(true)));
        Assert.That(links[1].Output.Value.Value, Is.SameAs(Outer(false)));

        _history.Redo();
        Assert.That(_graph.AllConnections, Is.EqualTo(remaining));
        Assert.That(inner.Nodes, Does.Not.Contain(boundary));
    }

    // A keyframe whose easing could not be read is the one thing in a node that protects its clip, so removing that
    // node repairs the clip; any other node stays as it is while the clip is protected.
    [Test]
    public void RemoveNode_OnAProtectedClip_RemovesOnlyTheNodeHoldingWhatCouldNotBeLoadedAndCompletesTheRepair()
    {
        using var harness = new SceneHistoryHarness("beutl_node_graph_repair");
        Element element = harness.AddElement(MediaTime.Zero, MediaTime.FromSeconds(1));
        var drawable = new NodeGraphDrawable();
        element.AddObject(drawable);
        GraphModel graph = drawable.Model.Value!;
        var healthy = new ExpressionNode();
        RectGeometryNode lossy = CreateNodeWithUnreadableEasing();
        graph.Nodes.AddRange([healthy, lossy]);
        element.SuppressedStorageSource = new SuppressedStorageSource([], element.Uri!);
        harness.History.Commit("Setup");
        int undoCount = harness.History.UndoCount;
        var service = new NodeGraphMutationService(harness.History);
        Assert.That(SceneRecovery.HoldsRecoveryBlocker(lossy), Is.True);

        service.RemoveNode(graph, healthy);
        Assert.That(graph.Nodes, Does.Contain(healthy), "Removing a node that holds nothing unreadable repairs nothing.");

        service.RemoveNode(graph, lossy);
        Assert.Multiple(() =>
        {
            Assert.That(graph.Nodes, Does.Not.Contain(lossy));
            Assert.That(element.SuppressedStorageSource, Is.Null, "The repair completes.");
            Assert.That(ElementEditability.IsEditable(element), Is.True);
            Assert.That(harness.History.UndoCount, Is.EqualTo(undoCount + 1));
        });

        Assert.That(harness.History.Undo(), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(graph.Nodes, Does.Contain(lossy));
            Assert.That(element.SuppressedStorageSource, Is.Not.Null, "Undo puts the protection back.");
        });
    }

    private sealed class TypelessInput : InputPort<object?>
    {
        public override Type? AssociatedType => null;
    }

    // Reads a node back from JSON whose width keyframe names an easing type that is not loaded.
    private static RectGeometryNode CreateNodeWithUnreadableEasing()
    {
        var node = new RectGeometryNode();
        var animation = new KeyFrameAnimation<float>();
        animation.KeyFrames.Add(new KeyFrame<float> { KeyTime = { Value = MediaTime.Zero }, Value = { Value = 32 } });
        node.Object.Value.Width.SetKeyFrameAnimation(animation);
        JsonObject json = CoreSerializer.SerializeToJsonObject(node);
        json["Object"]!["Animations"]![nameof(RectGeometry.Width)]![nameof(IKeyFrameAnimation.KeyFrames)]![0]![nameof(KeyFrame.Easing)] =
            RecoveryBlockers.MissingEasingType;
        return (RectGeometryNode)CoreSerializer.DeserializeFromJsonObject(json, typeof(RectGeometryNode));
    }
}

internal sealed partial class RecordingGroupInput : GroupInput
{
    public int AddPortCalls { get; private set; }

    public override bool AddNodePort(INodePort port, [NotNullWhen(true)] out Connection? connection)
    {
        AddPortCalls++;
        return base.AddNodePort(port, out connection);
    }
}

internal sealed partial class TypedPortsNode : GraphNode
{
    public TypedPortsNode()
    {
        ColorOutput = AddOutput<Color>("ColorOutput");
        StringOutput = AddOutput<string>("StringOutput");
        FloatOutput = AddOutput<float>("FloatOutput");
        ObjectOutput = AddOutput<object>("ObjectOutput");
        FloatInput = AddInput<float>("FloatInput");
        PointInput = AddInput<Beutl.Graphics.Point>("PointInput");
        ColorInput = AddInput<Color>("ColorInput");
        FloatList = AddListInput<float>("FloatList");
    }

    public OutputPort<Color> ColorOutput { get; }

    public OutputPort<string> StringOutput { get; }

    public OutputPort<float> FloatOutput { get; }

    public OutputPort<object> ObjectOutput { get; }

    public InputPort<float> FloatInput { get; }

    public InputPort<Beutl.Graphics.Point> PointInput { get; }

    public InputPort<Color> ColorInput { get; }

    public ListInputPort<float> FloatList { get; }
}

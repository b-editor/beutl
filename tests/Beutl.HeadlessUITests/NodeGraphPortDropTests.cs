using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.PanAndZoom;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Beutl.Controls;
using Beutl.Editor;
using Beutl.Editor.Components.NodeGraphTab.ViewModels;
using Beutl.Editor.Components.NodeGraphTab.Views;
using Beutl.Editor.Observers;
using Beutl.Editor.Services;
using Beutl.Extensibility;
using Beutl.Language;
using Beutl.Media;
using Beutl.NodeGraph;
using Beutl.NodeGraph.Composition;
using Beutl.NodeGraph.Nodes;
using Beutl.NodeGraph.Nodes.Shaders;
using Beutl.NodeGraph.Nodes.Utilities;
using Beutl.Testing.Headless;
using FluentAvalonia.UI.Controls;
using Moq;
using Reactive.Bindings;

namespace Beutl.HeadlessUITests;

[TestFixture, NonParallelizable]
public class NodeGraphPortDropTests
{
    [AvaloniaTest]
    [TestCase(0.5d)]
    [TestCase(1d)]
    [TestCase(1.5d)]
    [TestCase(2d)]
    public void OutputDroppedOnEmptyGraph_OffersCompatibleNodesAndConnectsSelectedNode(double scale)
    {
        using var feedback = new HapticFeedbackRecorder();
        var graph = new GraphModel();
        var source = new FilterEffectInputNode { Position = { Value = (20, 40) } };
        graph.Nodes.Add(source);
        var sequence = new OperationSequenceGenerator();
        using var history = new HistoryManager(sequence);
        using var observer = new CoreObjectOperationObserver(null, graph, sequence);
        history.Subscribe(observer);
        var service = new NodeGraphMutationService(history);
        using var vm = CreateViewModel(graph, service);
        var view = new NodeGraphView { DataContext = vm };
        var window = new Window
        {
            Content = view,
            Width = 800,
            Height = 550,
        };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(3);
            var zoom = view.FindControl<ZoomBorder>("zoomBorder")!;
            zoom.EnableAnimations = false;
            zoom.SetMatrix(new Matrix(scale, 0, 0, scale, 0, 0), true);
            HeadlessTestHelpers.Render(3);
            var socket = view.GetVisualDescendants()
                .OfType<NodePortPoint>()
                .Single(p => p.DataContext is OutputPortViewModel output && output.Model == source.Output);
            Point from = socket.TranslatePoint(new Point(5, 5), window)!.Value;
            Point to = new(440, 210);
            var canvas = view.FindControl<Canvas>("canvas")!;
            Point graphPoint = window.TranslatePoint(to, canvas)!.Value;

            window.MouseMove(from);
            window.MouseDown(from, MouseButton.Left);
            window.MouseMove(to, RawInputModifiers.LeftMouseButton);
            window.MouseUp(to, MouseButton.Left);
            HeadlessTestHelpers.Render(3);

            FAMenuFlyout menu = view.PortDropMenu!;
            Assert.That(menu, Is.Not.Null);
            Assert.That(menu.IsOpen, Is.True);
            Assert.That(graph.Nodes, Has.Count.EqualTo(1));
            Assert.That(feedback.Pulses, Is.Empty);
            FAMenuFlyoutSubItem brushes = menu
                .Items.OfType<FAMenuFlyoutSubItem>()
                .Single(item => Equals(item.Text, GraphicsStrings.Brush));
            Assert.That(
                brushes.Items.OfType<FAMenuFlyoutItem>().Select(item => item.Text),
                Does.Contain(GraphicsStrings.DrawableBrushNode)
            );
            FAMenuFlyoutSubItem utilities = menu
                .Items.OfType<FAMenuFlyoutSubItem>()
                .Single(item => Equals(item.Text, NodeGraphStrings.ToolsAndValues));
            FAMenuFlyoutSubItem math = utilities
                .Items.OfType<FAMenuFlyoutSubItem>()
                .Single(item => Equals(item.Text, NodeGraphStrings.Math));
            FAMenuFlyoutSubItem selector = math
                .Items.OfType<FAMenuFlyoutSubItem>()
                .Single(item => Equals(item.Text, NodeGraphStrings.ConditionalSwitch));
            Assert.That(
                selector.Items.Cast<FAMenuFlyoutItem>().Select(item => item.Text),
                Is.EquivalentTo(new[] { NodeGraphStrings.Port_True, NodeGraphStrings.Port_False })
            );
            FAMenuFlyoutSubItem inputAndOutput = OpenInputAndOutput(menu);
            FAMenuFlyoutItem outputItem = inputAndOutput
                .Items.OfType<FAMenuFlyoutItem>()
                .Single(item => Equals(item.Text, GraphNodeRegistry.FindItem(typeof(OutputNode))!.DisplayName));
            HeadlessTestHelpers.Click(outputItem, move: true, ticks: 3);
            Assert.That(feedback.Pulses, Is.Empty, "Adding a suggested node is not a port hover.");

            OutputNode added = graph.Nodes.OfType<OutputNode>().Single();
            Assert.Multiple(() =>
            {
                Assert.That(added.Position.Value.X, Is.EqualTo(graphPoint.X - 215 / 2d).Within(1));
                Assert.That(added.Position.Value.Y, Is.EqualTo(graphPoint.Y).Within(1));
                Assert.That(graph.AllConnections, Has.Count.EqualTo(1));
                Assert.That(graph.AllConnections[0].Output.Value.Value, Is.SameAs(source.Output));
                Assert.That(graph.AllConnections[0].Input.Value.Value, Is.SameAs(added.InputPort));
                Assert.That(history.UndoCount, Is.EqualTo(1));
            });

            history.Undo();
            Assert.That(graph.Nodes, Has.Count.EqualTo(1));
            Assert.That(graph.AllConnections, Is.Empty);
            Assert.That(feedback.Pulses, Is.Empty);

            GraphNodeView sourceView = view.GetVisualDescendants().OfType<GraphNodeView>().Single();
            Point body = sourceView.TranslatePoint(new Point(100, 55), window)!.Value;
            window.MouseMove(from);
            window.MouseDown(from, MouseButton.Left);
            window.MouseMove(body, RawInputModifiers.LeftMouseButton);
            window.MouseUp(body, MouseButton.Left);
            HeadlessTestHelpers.Render(3);
            Assert.That(
                view.PortDropMenu?.IsOpen,
                Is.Not.True,
                "Dropping on a node body should cancel the wire without opening suggestions."
            );
        }
        finally
        {
            view.DataContext = null;
            window.Close();
        }
    }

    [AvaloniaTest]
    public void ADroppedOrSuggestedNodeIsCenteredOnThePointerWhateverItsWidth()
    {
        var graph = new GraphModel();
        var source = new FilterEffectInputNode { Position = { Value = (20, 40) } };
        graph.Nodes.Add(source);
        var sequence = new OperationSequenceGenerator();
        using var history = new HistoryManager(sequence);
        using var observer = new CoreObjectOperationObserver(null, graph, sequence);
        history.Subscribe(observer);
        Mock<IEditorContext> editor = NodeGraphTestContext.Create(new NodeGraphMutationService(history));
        using var playing = new ReactivePropertySlim<bool>();
        var player = new Mock<IPreviewPlayer>();
        player.SetupGet(x => x.IsPlaying).Returns(playing);
        editor.Setup(x => x.GetService(typeof(IPreviewPlayer))).Returns(player.Object);
        using var vm = new NodeGraphViewModel(graph, editor.Object);
        var item = new GraphNodeRegistry.RegistryItem("Pass", Colors.Teal, typeof(ShaderFullscreenPassNode));
        var found = CompatibleNodeFinder.Find(graph, source.Output, [item]);

        Assert.That(
            vm.TryAddSuggestedNode(found[item], found[item].Ports[0], source.Output, new Point(500, 100)),
            Is.True
        );
        vm.AddNodeUnderPointer(typeof(ShaderFullscreenPassNode), new Point(900, 200));

        ShaderFullscreenPassNode[] added = [.. graph.Nodes.OfType<ShaderFullscreenPassNode>()];
        Assert.That(added[0].EditorWidth, Is.GreaterThan(215));
        Assert.Multiple(() =>
        {
            Assert.That(added[0].Position.Value.X, Is.EqualTo(500 - added[0].EditorWidth / 2));
            Assert.That(added[0].Position.Value.Y, Is.EqualTo(100));
            Assert.That(added[1].Position.Value.X, Is.EqualTo(900 - added[1].EditorWidth / 2));
            Assert.That(added[1].Position.Value.Y, Is.EqualTo(200));
        });
    }

    [AvaloniaTest]
    public void ShaderOutputDroppedOnEmptyGraph_OffersGraphOutputAndConnectsIt()
    {
        var graph = new GraphModel();
        var source = new ShaderFullscreenPassNode { Position = { Value = (20, 40) } };
        graph.Nodes.Add(source);
        IOutputPort color = source.Items.OfType<IOutputPort>().Single(port => port.Name.Value == "Out.color");
        var sequence = new OperationSequenceGenerator();
        using var history = new HistoryManager(sequence);
        using var observer = new CoreObjectOperationObserver(null, graph, sequence);
        history.Subscribe(observer);
        // A pass shows its errors through a monitor, which stops while the preview plays.
        Mock<IEditorContext> editor = NodeGraphTestContext.Create(new NodeGraphMutationService(history));
        using var playing = new ReactivePropertySlim<bool>();
        var player = new Mock<IPreviewPlayer>();
        player.SetupGet(x => x.IsPlaying).Returns(playing);
        editor.Setup(x => x.GetService(typeof(IPreviewPlayer))).Returns(player.Object);
        using var vm = new NodeGraphViewModel(graph, editor.Object);
        var view = new NodeGraphView { DataContext = vm };
        var window = new Window
        {
            Content = view,
            Width = 800,
            Height = 550,
        };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(3);
            var socket = view.GetVisualDescendants()
                .OfType<NodePortPoint>()
                .Single(p => p.DataContext is OutputPortViewModel output && output.Model == color);
            Point from = socket.TranslatePoint(new Point(5, 5), window)!.Value;
            Point to = new(700, 300);

            window.MouseMove(from);
            window.MouseDown(from, MouseButton.Left);
            window.MouseMove(to, RawInputModifiers.LeftMouseButton);
            window.MouseUp(to, MouseButton.Left);
            HeadlessTestHelpers.Render(3);

            FAMenuFlyout menu = view.PortDropMenu!;
            Assert.That(menu, Is.Not.Null);
            Assert.That(menu.IsOpen, Is.True);
            FAMenuFlyoutSubItem inputAndOutput = OpenInputAndOutput(menu);
            FAMenuFlyoutItem outputItem = inputAndOutput
                .Items.OfType<FAMenuFlyoutItem>()
                .Single(item => Equals(item.Text, GraphNodeRegistry.FindItem(typeof(OutputNode))!.DisplayName));
            HeadlessTestHelpers.Click(outputItem, move: true, ticks: 3);

            OutputNode added = graph.Nodes.OfType<OutputNode>().Single();
            Assert.That(graph.AllConnections, Has.Count.EqualTo(1));
            Assert.That(graph.AllConnections[0].Output.Value.Value, Is.SameAs(color));
            Assert.That(graph.AllConnections[0].Input.Value.Value, Is.SameAs(added.InputPort));
        }
        finally
        {
            view.DataContext = null;
            window.Close();
        }
    }

    [AvaloniaTest]
    public void InputDroppedOnEmptyGraph_OffersDynamicSourceAndConnectsIt()
    {
        var graph = new GraphModel();
        var target = new RandomSingleNode { Position = { Value = (20, 40) } };
        graph.Nodes.Add(target);
        var sequence = new OperationSequenceGenerator();
        using var history = new HistoryManager(sequence);
        using var observer = new CoreObjectOperationObserver(null, graph, sequence);
        history.Subscribe(observer);
        var service = new NodeGraphMutationService(history);
        using var vm = CreateViewModel(graph, service);
        var view = new NodeGraphView { DataContext = vm };
        var window = new Window
        {
            Content = view,
            Width = 800,
            Height = 550,
        };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(3);
            string?[] labels = view.GetVisualDescendants().OfType<TextBlock>().Select(x => x.Text).ToArray();
            Assert.That(
                labels,
                Does.Contain(NodeGraphStrings.Port_Value)
                    .And.Contain(NodeGraphStrings.Port_Maximum)
                    .And.Contain(NodeGraphStrings.Port_Minimum)
            );
            var socket = view.GetVisualDescendants()
                .OfType<NodePortPoint>()
                .Single(p => p.DataContext is InputPortViewModel input && input.Model == target.Maximum);
            Point from = socket.TranslatePoint(new Point(5, 5), window)!.Value;
            Point to = new(440, 210);
            window.MouseMove(from);
            window.MouseDown(from, MouseButton.Left);
            window.MouseMove(to, RawInputModifiers.LeftMouseButton);
            window.MouseUp(to, MouseButton.Left);
            HeadlessTestHelpers.Render(3);

            FAMenuFlyout menu = view.PortDropMenu!;
            Assert.That(menu, Is.Not.Null);
            Assert.That(menu.IsOpen, Is.True);
            FAMenuFlyoutSubItem inputAndOutput = OpenInputAndOutput(menu);
            Assert.That(
                inputAndOutput
                    .Items.OfType<FAMenuFlyoutItem>()
                    .Any(item => Equals(item.Text, GraphNodeRegistry.FindItem(typeof(OutputNode))!.DisplayName)),
                Is.False
            );
            FAMenuFlyoutItem inputItem = inputAndOutput
                .Items.OfType<FAMenuFlyoutItem>()
                .Single(item => Equals(item.Text, GraphNodeRegistry.FindItem(typeof(LayerInputNode))!.DisplayName));
            HeadlessTestHelpers.Click(inputItem, move: true, ticks: 3);

            LayerInputNode added = graph.Nodes.OfType<LayerInputNode>().Single();
            Assert.Multiple(() =>
            {
                Assert.That(added.Items, Has.Count.EqualTo(1));
                Assert.That(graph.AllConnections, Has.Count.EqualTo(1));
                Assert.That(graph.AllConnections[0].Input.Value.Value, Is.SameAs(target.Maximum));
                Assert.That(graph.AllConnections[0].Output.Value.Value, Is.SameAs(added.Items[0]));
                Assert.That(history.UndoCount, Is.EqualTo(1));
            });

            history.Undo();
            Assert.That(graph.Nodes, Has.Count.EqualTo(1));
            Assert.That(graph.AllConnections, Is.Empty);
        }
        finally
        {
            view.DataContext = null;
            window.Close();
        }
    }

    [AvaloniaTest]
    [TestCase(0.5d)]
    [TestCase(2d)]
    public void FourPixelPortDrag_DoesNotOpenPickerAtDifferentZoomLevels(double scale)
    {
        var graph = new GraphModel();
        var source = new FilterEffectInputNode { Position = { Value = (20, 40) } };
        graph.Nodes.Add(source);
        using var vm = CreateViewModel(graph, new Mock<INodeGraphMutationService>().Object);
        var view = new NodeGraphView { DataContext = vm };
        var window = new Window
        {
            Content = view,
            Width = 800,
            Height = 550,
        };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(3);
            var zoom = view.FindControl<ZoomBorder>("zoomBorder")!;
            zoom.EnableAnimations = false;
            zoom.SetMatrix(new Matrix(scale, 0, 0, scale, 0, 0), true);
            HeadlessTestHelpers.Render(3);
            var socket = view.GetVisualDescendants()
                .OfType<NodePortPoint>()
                .Single(p => p.DataContext is OutputPortViewModel output && output.Model == source.Output);
            Point from = socket.TranslatePoint(new Point(5, 5), window)!.Value;
            Point to = from + new Vector(4, 0);

            window.MouseMove(from);
            window.MouseDown(from, MouseButton.Left);
            window.MouseMove(to, RawInputModifiers.LeftMouseButton);
            window.MouseUp(to, MouseButton.Left);
            HeadlessTestHelpers.Render(3);

            Assert.That(view.PortDropMenu?.IsOpen, Is.Not.True);
            Assert.That(graph.Nodes, Has.Count.EqualTo(1));
        }
        finally
        {
            view.DataContext = null;
            window.Close();
        }
    }

    [AvaloniaTest]
    public void RejectedSuggestedNode_DisposesSelectionWithoutChangingGraph()
    {
        var graph = new GraphModel();
        var source = new RandomSingleNode();
        graph.Nodes.Add(source);
        var mutation = new Mock<INodeGraphMutationService>();
        using var vm = CreateViewModel(graph, mutation.Object);
        var item = new GraphNodeRegistry.RegistryItem("Disposable node", Colors.Teal, typeof(DisposableCandidateNode));
        var found = CompatibleNodeFinder.Find(graph, source.Value, [item]);
        int probeDisposals = DisposableCandidateNode.Disposals;

        bool added = vm.TryAddSuggestedNode(found[item], found[item].Ports.Single(), source.Value, new Point(120, 80));

        Assert.Multiple(() =>
        {
            Assert.That(added, Is.False);
            Assert.That(DisposableCandidateNode.Disposals, Is.EqualTo(probeDisposals + 1));
            Assert.That(graph.Nodes, Has.Count.EqualTo(1));
            Assert.That(graph.AllConnections, Is.Empty);
        });
        mutation.Verify(
            s =>
                s.AddNodeAndConnect(
                    graph,
                    It.IsAny<GraphNode>(),
                    120 - 215 / 2d,
                    80,
                    source.Value,
                    It.IsAny<INodePort>()
                ),
            Times.Once
        );
    }

    private static FAMenuFlyoutSubItem OpenInputAndOutput(FAMenuFlyout menu)
    {
        var submenu = menu
            .Items.OfType<FAMenuFlyoutSubItem>()
            .Single(item => Equals(item.Text, NodeGraphStrings.InputAndOutput));
        Assert.That(submenu.Focus(), Is.True);
        TopLevel topLevel = TopLevel.GetTopLevel(submenu)!;
        topLevel.KeyPress(Key.Right, RawInputModifiers.None, PhysicalKey.ArrowRight, null);
        topLevel.KeyRelease(Key.Right, RawInputModifiers.None, PhysicalKey.ArrowRight, null);
        HeadlessTestHelpers.Render(3);
        return submenu;
    }

    private static NodeGraphViewModel CreateViewModel(GraphModel graph, INodeGraphMutationService mutation) =>
        new(graph, NodeGraphTestContext.Create(mutation).Object);
}

public sealed partial class DisposableCandidateNode : GraphNode, IDisposable
{
    public static int Disposals;

    public DisposableCandidateNode()
    {
        Input = AddInput<float>("Input");
    }

    public InputPort<float> Input { get; }

    public void Dispose() => Disposals++;

    public partial class Resource
    {
        public override void Update(GraphCompositionContext context) { }
    }
}

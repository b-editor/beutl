using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.VisualTree;
using Beutl.Editor.Components.NodeGraphTab.ViewModels;
using Beutl.Editor.Components.NodeGraphTab.Views;
using Beutl.NodeGraph;
using Beutl.NodeGraph.Nodes;
using Beutl.NodeGraph.Nodes.Utilities;
using Beutl.Testing.Headless;

namespace Beutl.HeadlessUITests;

[TestFixture]
public sealed class NodeGraphFadeTests
{
    // What a graph opens with appears as it is. A node added afterwards fades in with the connections it brings, while a
    // wire drawn between nodes already there shows as it was drawn.
    [AvaloniaTest]
    public async Task Nodes_added_after_the_graph_shows_fade_in_with_the_connections_they_bring()
    {
        var graph = new GraphModel();
        var source = new RandomSingleNode();
        var target = new OutputNode { Position = { Value = (320, 0) } };
        graph.Nodes.Add(source);
        graph.Nodes.Add(target);
        graph.Connect(target.InputPort, source.Value);
        using var vm = new NodeGraphViewModel(graph, NodeGraphTestContext.Create(player: true).Object);
        var view = new NodeGraphView { DataContext = vm };
        var window = new Window
        {
            Content = view,
            Width = 900,
            Height = 700,
        };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(3);
            Assert.Multiple(() =>
            {
                Assert.That(
                    view.GetVisualDescendants().OfType<GraphNodeView>().Select(node => node.Opacity),
                    Is.All.EqualTo(1)
                );
                Assert.That(
                    view.GetVisualDescendants().OfType<ConnectionLine>().Select(line => line.Opacity),
                    Is.All.EqualTo(1)
                );
            });

            // A node and a connection to it, as a node dropped on a port brings.
            var added = new OutputNode { Position = { Value = (320, 320) } };
            graph.Nodes.Add(added);
            graph.Connect(added.InputPort, source.Value);
            HeadlessTestHelpers.Settle();
            GraphNodeView addedView = NodeOf(view, added);
            ConnectionLine addedLine = LineTo(view, added);
            Assert.Multiple(() =>
            {
                Assert.That(addedView.Opacity, Is.LessThan(1), "The node did not fade in.");
                Assert.That(addedLine.Opacity, Is.LessThan(1), "The connection did not come in with its node.");
                Assert.That(NodeOf(view, source).Opacity, Is.EqualTo(1));
            });
            await Settled(addedView, addedLine);

            // A wire drawn between two nodes that are already there.
            var free = new OutputNode { Position = { Value = (640, 320) } };
            graph.Nodes.Add(free);
            HeadlessTestHelpers.Settle();
            await Settled(NodeOf(view, free));
            graph.Connect(free.InputPort, source.Value);
            HeadlessTestHelpers.Settle();
            Assert.That(
                LineTo(view, free).Opacity,
                Is.EqualTo(1),
                "A drawn wire faded in after the preview had shown it."
            );
        }
        finally
        {
            window.Close();
        }
    }

    private static GraphNodeView NodeOf(Visual view, GraphNode node) =>
        view.GetVisualDescendants()
            .OfType<GraphNodeView>()
            .Single(nodeView => ((GraphNodeViewModel)nodeView.DataContext!).GraphNode == node);

    private static ConnectionLine LineTo(Visual view, GraphNode node) =>
        view.GetVisualDescendants()
            .OfType<ConnectionLine>()
            .Single(line => line.ConnectionViewModel?.InputPortVM.Value?.GraphNodeViewModel.GraphNode == node);

    private static Task Settled(params Visual[] visuals)
    {
        return HeadlessTestHelpers.WaitUntilAsync(
            () =>
            {
                HeadlessTestHelpers.Render();
                return visuals.All(visual => visual.Opacity == 1);
            },
            message: "The fade did not end."
        );
    }
}

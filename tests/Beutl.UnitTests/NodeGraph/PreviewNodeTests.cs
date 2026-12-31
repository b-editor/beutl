using Beutl.Editor;
using Beutl.Graphics;
using Beutl.Media;
using Beutl.Media.Source;
using Beutl.NodeGraph;
using Beutl.NodeGraph.Nodes;
using Beutl.NodeGraph.Nodes.Utilities;

namespace Beutl.UnitTests.NodeGraph;

public class PreviewNodeTests
{
    [Test]
    public void UnopenedGraphAndExportSnapshotDoNotProducePictures()
    {
        var graph = new GraphModel();
        var preview = new PreviewNode();
        var rect = new RectGeometryNode();
        var shape = new GeometryShapeNode();
        rect.Object.Value.Width.Value = 200;
        rect.Object.Value.Height.Value = 150;
        shape.Fill.Property!.SetValue(new SolidColorBrush(Colors.Lime));
        graph.Nodes.AddRange([preview, rect, shape]);
        graph.Connect(shape.Geometry, rect.OutputPort);
        graph.Connect(preview.Input, shape.Output);
        using var scene = NodeGraphTestHelpers.AttachToScene(graph, "preview");
        AssertNoPictures(graph);
        using (preview.AcquirePreview())
        {
            NodeGraphTestHelpers.Evaluate(graph);
            Assert.That(preview.Items.OfType<NodeMonitor<Ref<Bitmap>?>>().Single().Value, Is.Not.Null);
            var snapshot = SceneSnapshot.Create(scene.Scene);
            var copy = (NodeGraphDrawable)snapshot.Children.Single().Objects.Single();
            AssertNoPictures(copy.Model.Value!);
        }
        AssertNoPictures(graph);
    }

    [Test]
    public void OnlyLiveViewersExecuteTheRenderNode()
    {
        using var source = new CountingOpaqueSourceRenderNode(new Rect(0, 0, 32, 24));
        var input = new FixedRenderNodeGraphNode(source);
        var graph = new GraphModel();
        var preview = new PreviewNode();
        graph.Nodes.AddRange([input, preview]);
        graph.Connect(preview.Input, input.Output);
        NodeGraphTestHelpers.Evaluate(graph);
        Assert.That(source.ExecutionCount, Is.Zero);
        // A previous editor could save the playback suppression flag.
        var monitor = preview.Items.OfType<NodeMonitor<Ref<Bitmap>?>>().Single();
        monitor.IsEnabled.Value = false;
        using var first = preview.AcquirePreview();
        using var second = preview.AcquirePreview();
        NodeGraphTestHelpers.Evaluate(graph);
        Assert.That(source.ExecutionCount, Is.EqualTo(1));
        first.Dispose();
        first.Dispose();
        NodeGraphTestHelpers.Evaluate(graph);
        Assert.That(source.ExecutionCount, Is.EqualTo(2));
        using var playing = preview.AcquirePreview(render: false);
        var picture = monitor.Value;
        Assert.That(picture, Is.Not.Null);
        second.Dispose();
        Assert.That(monitor.IsEnabled.Value, Is.False);
        NodeGraphTestHelpers.Evaluate(graph);
        Assert.That(source.ExecutionCount, Is.EqualTo(2));
        Assert.That(monitor.Value, Is.SameAs(picture));
        playing.Dispose();
        Assert.That(monitor.Value, Is.Null);
        NodeGraphTestHelpers.Evaluate(graph);
        Assert.That(source.ExecutionCount, Is.EqualTo(2));
    }

    private static void AssertNoPictures(GraphModel graph)
    {
        var monitor = graph.Nodes.OfType<PreviewNode>().Single().Items.OfType<NodeMonitor<Ref<Bitmap>?>>().Single();
        int pictures = 0;
        monitor.ContentChanged += (_, _) =>
        {
            if (monitor.Value != null) pictures++;
        };
        for (int i = 0; i < 10; i++)
            NodeGraphTestHelpers.Evaluate(graph);
        monitor.Value?.Dispose();
        Assert.That(pictures, Is.Zero);
    }
}

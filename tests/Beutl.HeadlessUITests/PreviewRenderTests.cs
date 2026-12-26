using Avalonia.Headless.NUnit;
using Beutl.Composition;
using Beutl.Graphics;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Shapes;
using Beutl.Media;
using Beutl.Media.Pixel;
using Beutl.NodeGraph;
using Beutl.NodeGraph.Nodes;
using Beutl.ProjectSystem;
using Beutl.Services;
using Beutl.ViewModels;

namespace Beutl.HeadlessUITests;

// GPU-gated: renders a real preview frame through SceneRenderer. Skips cleanly when no
// Vulkan/MoltenVK/SwiftShader device is available; runs (e.g. on macOS/MoltenVK) when one is.
[TestFixture]
public class PreviewRenderTests
{
    private static async Task<Scene> NewSceneWithRectangle(string name)
    {
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync(name, 320, 240);
        await TestShell.AddElementAsync(
            editor,
            () =>
                new RectShape
                {
                    Width = { Value = 200 },
                    Height = { Value = 150 },
                    Fill = { Value = new SolidColorBrush(Colors.Red) },
                },
            MediaTime.Zero,
            MediaTime.FromSeconds(2)
        );
        return editor.Scene;
    }

    [AvaloniaTest]
    public async Task SceneRenderer_renders_a_non_empty_preview_frame()
    {
        TestGpu.RequireAnyDevice();
        await TestReset.ResetShellAsync();

        Scene scene = await NewSceneWithRectangle("preview");

        Bitmap snapshot = RenderThread.Dispatcher.Invoke(() =>
        {
            using var renderer = new SceneRenderer(
                scene,
                new SceneRenderServices(TestShell.FontManager),
                RenderIntent.Preview
            );
            CompositionFrame frame = renderer.Compositor.EvaluateGraphics(MediaTime.Zero);
            renderer.Render(frame);
            return renderer.Snapshot();
        });

        using (snapshot)
        {
            Assert.That(snapshot.Width, Is.EqualTo(320));
            Assert.That(snapshot.Height, Is.EqualTo(240));
            AssertContainsRedPixel(snapshot);
        }
    }

    [AvaloniaTest]
    public async Task SceneRenderer_renders_through_the_player_view_model()
    {
        TestGpu.RequireAnyDevice();
        await TestReset.ResetShellAsync();

        Scene scene = await NewSceneWithRectangle("playerpreview");
        var editor = (EditViewModel)TestShell.Editor.SelectedTabItem.Value!.Context.Value;

        Bitmap snapshot = RenderThread.Dispatcher.Invoke(() =>
        {
            SceneRenderer renderer = editor.Renderer.Value;
            CompositionFrame frame = renderer.Compositor.EvaluateGraphics(MediaTime.Zero);
            renderer.Render(frame);
            return renderer.Snapshot();
        });

        using (snapshot)
        {
            Assert.That(snapshot.Width, Is.GreaterThan(0));
            Assert.That(snapshot.Height, Is.GreaterThan(0));
            AssertContainsRedPixel(snapshot);
        }
    }

    // Evaluation runs on the render thread, and OffUiThreadWriteCheck fails the test if it writes Connection.Status there.
    [AvaloniaTest]
    public async Task Previewing_a_node_graph_sets_its_connection_statuses_on_the_UI_thread()
    {
        TestGpu.RequireAnyDevice();
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("nodegraphpreview", 320, 240);
        var drawable = new NodeGraphDrawable();
        GraphModel graph = drawable.Model.Value!;
        var rect = new RectGeometryNode();
        var shape = new GeometryShapeNode();
        var output = new OutputNode();
        graph.Nodes.AddRange([rect, shape, output]);
        Connection[] connections =
        [
            graph.Connect(shape.Geometry, rect.OutputPort),
            graph.Connect(output.InputPort, shape.Output),
        ];
        await TestShell.AddElementAsync(editor, () => drawable, MediaTime.Zero, MediaTime.FromSeconds(2));

        editor.FrameCacheManager.Value.Clear();
        editor.Player.QueuePreviewRender();
        RenderThreadDrain.Drain(TimeSpan.FromSeconds(60));

        Assert.That(
            connections.Select(connection => connection.Status.Value),
            Is.All.EqualTo(ConnectionStatus.Success)
        );
    }

    // The scene holds only an opaque red rectangle, so a red pixel proves the frame was drawn.
    // The surface is RgbaF16, so convert to BGRA first.
    private static void AssertContainsRedPixel(Bitmap snapshot)
    {
        using Bitmap bgra = snapshot.Convert(BitmapColorType.Bgra8888);
        foreach (Bgra8888 p in bgra.GetPixelSpan<Bgra8888>())
        {
            if (p.A > 0 && p.R > 200 && p.G < 80 && p.B < 80)
                return;
        }

        Assert.Fail("Rendered frame contains no red pixel; SceneRenderer produced a blank/transparent frame.");
    }
}

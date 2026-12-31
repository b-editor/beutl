using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Controls;
using Beutl.Editor.Components.NodeGraphTab.ViewModels;
using Beutl.Editor.Components.NodeGraphTab.Views;
using Beutl.Editor.Components.PropertyEditors;
using Beutl.Editor.Services;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Shapes;
using Beutl.Media;
using Beutl.Media.Source;
using Beutl.NodeGraph;
using Beutl.NodeGraph.Nodes;
using Beutl.NodeGraph.Nodes.Utilities;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Reactive.Bindings;
using SkiaSharp;
using BtlBitmap = Beutl.Media.Bitmap;

namespace Beutl.HeadlessUITests;

// The picture a Preview node shows in the graph, from its monitor to the pixels of the window (#6116).
[TestFixture]
public class NodePreviewPictureTests
{
    [AvaloniaTest]
    public void A_picture_the_node_already_has_shows_when_the_graph_opens()
    {
        var (graph, monitor) = CreatePreviewGraph();
        using Ref<BtlBitmap> picture = CreatePicture(SKColors.Red, 64, 32);
        monitor.Value = picture;
        using NodeGraphViewModel viewModel = OpenGraph(graph);
        // The view model has the picture before there is a view, so the view can only get it when it is made.
        Assert.That(MonitorViewModelOf(viewModel).DisplayBitmap, Is.Not.Null);
        Window window = ShowGraph(viewModel);
        try
        {
            AssertShows(window, SKColors.Red, 64, 32);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public void A_picture_that_arrives_after_the_graph_opens_shows()
    {
        var (graph, monitor) = CreatePreviewGraph();
        using Ref<BtlBitmap> picture = CreatePicture(SKColors.Red, 64, 32);
        using NodeGraphViewModel viewModel = OpenGraph(graph);
        Window window = ShowGraph(viewModel);
        try
        {
            AssertShowsNo(window, SKColors.Red);

            monitor.Value = picture;

            AssertShows(window, SKColors.Red, 64, 32);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task A_new_picture_replaces_the_one_before_it_and_nothing_keeps_that_one()
    {
        var (graph, monitor) = CreatePreviewGraph();
        using Ref<BtlBitmap> first = CreatePicture(SKColors.Red, 64, 32);
        using Ref<BtlBitmap> second = CreatePicture(SKColors.Blue, 30, 45);
        monitor.Value = first;
        using NodeGraphViewModel viewModel = OpenGraph(graph);
        Window window = ShowGraph(viewModel);
        try
        {
            AssertShows(window, SKColors.Red, 64, 32);
            // Held so that no finalizer can let go of the view model's copy in place of the code under test.
            Ref<BtlBitmap> copyOfFirst = MonitorViewModelOf(viewModel).DisplayBitmap!;

            // As PreviewNode does it: the new picture is set, and then the node releases the one it replaced.
            monitor.Value = second;
            first.Dispose();

            AssertShows(window, SKColors.Blue, 30, 45);
            AssertShowsNo(window, SKColors.Red);
            await HeadlessTestHelpers.WaitUntilAsync(
                () =>
                {
                    HeadlessTestHelpers.Render();
                    return first.RefCount == 0;
                },
                message: "The replaced picture is still held.");
            GC.KeepAlive(copyOfFirst);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public void Of_two_pictures_made_before_the_UI_thread_runs_the_last_one_shows()
    {
        var (graph, monitor) = CreatePreviewGraph();
        using Ref<BtlBitmap> first = CreatePicture(SKColors.Red, 64, 32);
        using Ref<BtlBitmap> second = CreatePicture(SKColors.Blue, 30, 45);
        using Ref<BtlBitmap> third = CreatePicture(SKColors.Lime, 40, 40);
        BtlBitmap thirdBitmap = third.Value;
        monitor.Value = first;
        using NodeGraphViewModel viewModel = OpenGraph(graph);
        NodeMonitorViewModel monitorViewModel = MonitorViewModelOf(viewModel);
        Window window = ShowGraph(viewModel);
        try
        {
            AssertShows(window, SKColors.Red, 64, 32);
            BtlBitmap firstBitmap = monitorViewModel.DisplayBitmap!.Value;

            // The node replaces its picture twice on another thread, as it does on the render thread, while this
            // one has no chance to run.
            Exception? failure = null;
            var renderThread = new Thread(() =>
            {
                try
                {
                    monitor.Value = second;
                    first.Dispose();
                    monitor.Value = third;
                    second.Dispose();
                }
                catch (Exception ex)
                {
                    failure = ex;
                }
            });
            renderThread.Start();
            Assert.That(renderThread.Join(TestLimits.Hang), Is.True);
            Assert.That(failure, Is.Null);
            Assert.That(monitorViewModel.DisplayBitmap!.Value, Is.SameAs(firstBitmap), "The UI thread has not run yet.");

            AssertShows(window, SKColors.Lime, 40, 40);
            AssertShowsNo(window, SKColors.Blue);
            Assert.That(monitorViewModel.DisplayBitmap!.Value, Is.SameAs(thirdBitmap));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public void A_null_picture_leaves_nothing_drawn()
    {
        var (graph, monitor) = CreatePreviewGraph();
        using Ref<BtlBitmap> picture = CreatePicture(SKColors.Red, 64, 32);
        monitor.Value = picture;
        using NodeGraphViewModel viewModel = OpenGraph(graph);
        Window window = ShowGraph(viewModel);
        try
        {
            AssertShows(window, SKColors.Red, 64, 32);

            monitor.Value = null;
            picture.Dispose();

            AssertShowsNo(window, SKColors.Red);
            Assert.That(MonitorViewModelOf(viewModel).DisplayBitmap, Is.Null);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public void A_picture_released_before_it_arrives_leaves_the_one_shown()
    {
        var (graph, monitor) = CreatePreviewGraph();
        using Ref<BtlBitmap> first = CreatePicture(SKColors.Red, 64, 32);
        Ref<BtlBitmap> released = CreatePicture(SKColors.Blue, 30, 45);
        released.Dispose();
        monitor.Value = first;
        using NodeGraphViewModel viewModel = OpenGraph(graph);
        NodeMonitorViewModel monitorViewModel = MonitorViewModelOf(viewModel);
        Window window = ShowGraph(viewModel);
        try
        {
            AssertShows(window, SKColors.Red, 64, 32);
            Ref<BtlBitmap> shown = monitorViewModel.DisplayBitmap!;

            monitor.Value = released;
            first.Dispose();

            AssertShows(window, SKColors.Red, 64, 32);
            Assert.That(monitorViewModel.DisplayBitmap, Is.SameAs(shown));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task Closing_the_graph_releases_the_view_models_copy_and_takes_no_new_picture(bool closeWindowFirst)
    {
        var (graph, monitor) = CreatePreviewGraph();
        using Ref<BtlBitmap> picture = CreatePicture(SKColors.Red, 64, 32);
        using Ref<BtlBitmap> later = CreatePicture(SKColors.Blue, 30, 45);
        monitor.Value = picture;
        using NodeGraphViewModel viewModel = OpenGraph(graph);
        NodeMonitorViewModel monitorViewModel = MonitorViewModelOf(viewModel);
        Window window = ShowGraph(viewModel);
        try
        {
            AssertShows(window, SKColors.Red, 64, 32);
            Ref<BtlBitmap> copy = monitorViewModel.DisplayBitmap!;
            BitmapView view = window.GetVisualDescendants().OfType<BitmapView>().Single();

            if (closeWindowFirst)
            {
                window.Close();
                await HeadlessTestHelpers.WaitUntilAsync(
                    () =>
                    {
                        HeadlessTestHelpers.Render();
                        return picture.RefCount == 2;
                    },
                    message: "The view still holds the picture after the window closes.");
                Assert.That(picture.RefCount, Is.EqualTo(2), "The node's and the view model's.");
            }

            viewModel.Dispose();
            await HeadlessTestHelpers.WaitUntilAsync(
                () =>
                {
                    HeadlessTestHelpers.Render();
                    return picture.RefCount == 1;
                },
                message: "The view still holds the picture after the graph closes.");
            Assert.That(picture.RefCount, Is.EqualTo(1), "Only the node's.");

            Assert.Multiple(() =>
            {
                Assert.That(monitorViewModel.DisplayBitmap, Is.Null);
                Assert.That(copy.Value, Is.Null, "The view model releases its own copy.");
            });
            Assert.That(() =>
            {
                monitor.Value = later;
                HeadlessTestHelpers.Render(3);
            }, Throws.Nothing);
            Assert.That(later.RefCount, Is.EqualTo(1), "A closed graph takes no new picture.");
            GC.KeepAlive(view);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task Clearing_the_graph_views_data_context_releases_the_views_picture()
    {
        var (graph, monitor) = CreatePreviewGraph();
        using Ref<BtlBitmap> picture = CreatePicture(SKColors.Red, 64, 32);
        monitor.Value = picture;
        using NodeGraphViewModel viewModel = OpenGraph(graph);
        Window window = ShowGraph(viewModel);
        try
        {
            AssertShows(window, SKColors.Red, 64, 32);
            BitmapView view = window.GetVisualDescendants().OfType<BitmapView>().Single();
            var graphView = (NodeGraphView)window.Content!;

            graphView.DataContext = null;

            await HeadlessTestHelpers.WaitUntilAsync(
                () =>
                {
                    HeadlessTestHelpers.Render();
                    return picture.RefCount == 2;
                },
                message: "The cleared graph view still holds the picture.");
            Assert.That(picture.RefCount, Is.EqualTo(2), "The node's and the view model's.");
            GC.KeepAlive(view);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task Taking_the_graph_view_out_of_the_window_releases_the_views_picture_and_putting_it_back_shows_it_again()
    {
        var (graph, monitor) = CreatePreviewGraph();
        using Ref<BtlBitmap> picture = CreatePicture(SKColors.Red, 64, 32);
        monitor.Value = picture;
        using NodeGraphViewModel viewModel = OpenGraph(graph);
        Window window = ShowGraph(viewModel);
        try
        {
            AssertShows(window, SKColors.Red, 64, 32);
            BitmapView view = window.GetVisualDescendants().OfType<BitmapView>().Single();
            var graphView = (NodeGraphView)window.Content!;

            window.Content = null;
            await HeadlessTestHelpers.WaitUntilAsync(
                () =>
                {
                    HeadlessTestHelpers.Render();
                    return picture.RefCount == 2;
                },
                message: "The graph view still holds the picture while it is out of the window.");
            Assert.That(picture.RefCount, Is.EqualTo(2), "The node's and the view model's.");

            window.Content = graphView;
            AssertShows(window, SKColors.Red, 64, 32);
            GC.KeepAlive(view);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task Drawing_the_graph_view_into_a_render_target_bitmap_releases_the_views_picture_when_the_graph_closes()
    {
        var (graph, monitor) = CreatePreviewGraph();
        using Ref<BtlBitmap> picture = CreatePicture(SKColors.Red, 64, 32);
        monitor.Value = picture;
        using NodeGraphViewModel viewModel = OpenGraph(graph);
        Window window = ShowGraph(viewModel);
        try
        {
            AssertShows(window, SKColors.Red, 64, 32);
            BitmapView view = window.GetVisualDescendants().OfType<BitmapView>().Single();
            var graphView = (NodeGraphView)window.Content!;
            int held = picture.RefCount;

            using var target = new RenderTargetBitmap(Avalonia.PixelSize.FromSize(graphView.Bounds.Size, 1));
            target.Render(graphView);
            target.Render(graphView);
            Assert.That(picture.RefCount, Is.EqualTo(held), "Drawing the graph view into a render target left a clone behind.");

            window.Close();
            viewModel.Dispose();
            await HeadlessTestHelpers.WaitUntilAsync(
                () =>
                {
                    HeadlessTestHelpers.Render();
                    return picture.RefCount == 1;
                },
                message: "The picture drawn into a render target still holds the preview picture.");
            Assert.That(picture.RefCount, Is.EqualTo(1), "Only the node's.");
            GC.KeepAlive(view);
        }
        finally
        {
            window.Close();
        }
    }

    // Without a view: BitmapView holds a copy of its own, so only this way are all the other copies the view model's.
    [AvaloniaTest]
    public void The_view_model_holds_one_copy_of_the_latest_picture_until_the_graph_closes()
    {
        var (graph, monitor) = CreatePreviewGraph();
        using Ref<BtlBitmap> first = CreatePicture(SKColors.Red, 64, 32);
        using Ref<BtlBitmap> second = CreatePicture(SKColors.Blue, 30, 45);
        using Ref<BtlBitmap> later = CreatePicture(SKColors.Lime, 40, 40);
        using NodeGraphViewModel viewModel = OpenGraph(graph);
        NodeMonitorViewModel monitorViewModel = MonitorViewModelOf(viewModel);

        monitor.Value = first;
        HeadlessTestHelpers.Settle();
        Assert.That(first.RefCount, Is.EqualTo(2), "The node's and the view model's.");
        Ref<BtlBitmap> copyOfFirst = monitorViewModel.DisplayBitmap!;

        monitor.Value = second;
        HeadlessTestHelpers.Settle();
        Assert.Multiple(() =>
        {
            Assert.That(first.RefCount, Is.EqualTo(1), "Only the node's: the view model released its older copy.");
            Assert.That(second.RefCount, Is.EqualTo(2));
        });
        // Held until here so that no finalizer can release the older copy in place of the view model.
        GC.KeepAlive(copyOfFirst);

        viewModel.Dispose();
        Assert.Multiple(() =>
        {
            Assert.That(monitorViewModel.DisplayBitmap, Is.Null);
            Assert.That(second.RefCount, Is.EqualTo(1), "Only the node's.");
        });

        Assert.That(() =>
        {
            monitor.Value = later;
            HeadlessTestHelpers.Settle();
        }, Throws.Nothing);
        Assert.That(later.RefCount, Is.EqualTo(1));
    }

    // No picture is set by hand: the node draws the rectangle it is given on the render thread and hands it on.
    [AvaloniaTest]
    public async Task PreviewNodeGeneratesPicturesOnlyForVisibleStoppedViewers()
    {
        TestGpu.RequireAnyDevice();
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("nodegraphpicture", 320, 240);
        var drawable = new NodeGraphDrawable();
        GraphModel graph = drawable.Model.Value!;
        var preview = new PreviewNode { Position = { Value = (24, 24) } };
        var rect = new RectGeometryNode { Position = { Value = (320, 24) } };
        var shape = new GeometryShapeNode { Position = { Value = (320, 180) } };
        var output = new OutputNode { Position = { Value = (320, 360) } };
        rect.Object.Value.Width.Value = 200;
        rect.Object.Value.Height.Value = 150;
        shape.Fill.Property!.SetValue(new SolidColorBrush(Colors.Lime));
        graph.Nodes.AddRange([preview, rect, shape, output]);
        graph.Connect(shape.Geometry, rect.OutputPort);
        graph.Connect(preview.Input, shape.Output);
        graph.Connect(output.InputPort, shape.Output);
        await TestShell.AddElementAsync(editor, () => drawable, MediaTime.Zero, MediaTime.FromSeconds(2));

        var monitor = preview.Items.OfType<NodeMonitor<Ref<BtlBitmap>?>>().Single();
        int pictures = 0;
        monitor.ContentChanged += (_, _) =>
        {
            if (monitor.Value != null) Interlocked.Increment(ref pictures);
        };

        void Render(bool expected, string state)
        {
            HeadlessTestHelpers.Settle();
            RenderThreadDrain.Drain(TimeSpan.FromSeconds(60));
            int before = pictures;
            editor.FrameCacheManager.Value.Clear();
            editor.Player.QueuePreviewRender();
            RenderThreadDrain.Drain(TimeSpan.FromSeconds(60));
            Assert.That(pictures > before, Is.EqualTo(expected), state);
        }

        using var playing = new ReactivePropertySlim<bool>(false);
        var context = NodeGraphTestContext.Create();
        var player = new Mock<IPreviewPlayer>();
        player.SetupGet(x => x.IsPlaying).Returns(playing);
        context.Setup(x => x.GetService(typeof(IPreviewPlayer))).Returns(player.Object);
        using var viewModel = new NodeGraphViewModel(graph, context.Object);
        Window window = ShowGraph(viewModel);
        try
        {
            Render(true, "visible");
            AssertShows(window, SKColors.Lime, 200, 150);
            var view = (NodeGraphView)window.Content!;
            view.IsVisible = false;
            shape.Fill.Property!.SetValue(new SolidColorBrush(Colors.Red));
            Render(false, "hidden");
            Assert.That(monitor.Value, Is.Null);
            view.IsVisible = true;
            Render(true, "restored");
            AssertShows(window, SKColors.Red, 200, 150);
            var image = window.GetVisualDescendants().OfType<BitmapView>().Single();
            Size size = image.Bounds.Size;
            var picture = monitor.Value;
            playing.Value = true;
            shape.Fill.Property!.SetValue(new SolidColorBrush(Colors.Blue));
            Render(false, "playing");
            HeadlessTestHelpers.Render(3);
            HeadlessCapture.SaveIfRequested(window, nameof(NodePreviewPictureTests), "playing");
            Assert.That(monitor.Value, Is.SameAs(picture));
            Assert.That(image.Bounds.Size, Is.EqualTo(size));
            AssertShows(window, SKColors.Red, 200, 150);
            playing.Value = false;
            Render(true, "paused");
            AssertShows(window, SKColors.Blue, 200, 150);
            shape.Fill.Property!.SetValue(new SolidColorBrush(Colors.Red));

            var node = viewModel.Nodes.Single(n => n.GraphNode == preview);
            node.IsExpanded.Value = false;
            Render(false, "collapsed");
            Assert.That(monitor.Value, Is.Null);
            playing.Value = true;
            node.IsExpanded.Value = true;
            Render(false, "expanded during playback");
            using var second = OpenGraph(graph);
            Window other = ShowGraph(second);
            try
            {
                Render(true, "second viewer stopped");
                playing.Value = false;
                second.Dispose();
                second.Dispose();
                Render(true, "first viewer still open");
            }
            finally
            {
                other.Close();
            }
        }
        finally
        {
            window.Close();
        }

        Render(false, "closed");
        Assert.That(monitor.Value, Is.Null);
        int beforeReopen = pictures;
        using var reopened = new NodeGraphTabViewModel(editor);
        reopened.Model.Value = graph;
        var again = new Window
        {
            Content = new NodeGraphTabView { DataContext = reopened },
            Width = 640,
            Height = 480,
            RequestedThemeVariant = ThemeVariant.Dark,
        };
        try
        {
            again.Show();
            HeadlessTestHelpers.Render(3);
            // The editor has to refresh a stopped frame without a seek or another edit.
            RenderThreadDrain.Drain(TimeSpan.FromSeconds(60));
            Assert.That(pictures, Is.GreaterThan(beforeReopen));
            // The full editor also shows the same color in the shape's fill editor.
            var display = MonitorViewModelOf(reopened.NodeGraph.Value!).DisplayBitmap;
            Assert.That(display, Is.Not.Null);
            Assert.That(display!.Value.SKBitmap.GetPixel(100, 75), Is.EqualTo(SKColors.Red));
            reopened.Model.Value = null;
            Render(false, "tab cleared");
        }
        finally
        {
            again.Close();
        }
    }

    [AvaloniaTest]
    public async Task PreviewNodeReopensOnCachedFilterEffectFrame()
    {
        TestGpu.RequireAnyDevice();
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("nodefilterpicture", 320, 240);
        var effect = new NodeGraphFilterEffect();
        GraphModel graph = effect.Model.Value!;
        var preview = new PreviewNode { Position = { Value = (24, 24) } };
        var input = new FilterEffectInputNode { Position = { Value = (320, 24) } };
        var output = new OutputNode { Position = { Value = (320, 180) } };
        graph.Nodes.AddRange([preview, input, output]);
        graph.Connect(preview.Input, input.Output);
        graph.Connect(output.InputPort, input.Output);
        var shape = new RectShape
        {
            Width = { Value = 200 },
            Height = { Value = 150 },
            Fill = { Value = new SolidColorBrush(Colors.Lime) },
            FilterEffect = { Value = effect },
        };
        await TestShell.AddElementAsync(editor, () => shape, MediaTime.Zero, MediaTime.FromSeconds(2));
        var monitor = preview.Items.OfType<NodeMonitor<Ref<BtlBitmap>?>>().Single();
        var playing = editor.Player.IsPlaying;
        var cache = editor.FrameCacheManager.Value;
        cache.IsEnabled = false;
        using var model = new NodeGraphViewModel(graph, editor);
        Window first = ShowGraph(model);
        try
        {
            RenderThreadDrain.Drain(TimeSpan.FromSeconds(60));
            Assert.That(monitor.Value, Is.Not.Null);
        }
        finally
        {
            first.Close();
        }

        cache.IsEnabled = true;
        editor.Player.QueuePreviewRender();
        RenderThreadDrain.Drain(TimeSpan.FromSeconds(60));
        Assert.That(monitor.Value, Is.Null);
        Assert.That(cache.TryGet(0, out var cached), Is.True);
        using var frame = cached;
        Window reopened = ShowGraph(model);
        try
        {
            RenderThreadDrain.Drain(TimeSpan.FromSeconds(60));
            Assert.That(monitor.Value, Is.Not.Null, "A cached scene frame cannot supply the filter preview.");
            AssertShows(reopened, SKColors.Lime, 200, 150);
            HeadlessCapture.SaveIfRequested(reopened, nameof(NodePreviewPictureTests), "cached-filter");

            playing.Value = true;
            shape.Fill.Value = new SolidColorBrush(Colors.Blue);
            HeadlessTestHelpers.Settle();
            RenderThreadDrain.Drain(TimeSpan.FromSeconds(60));
            editor.Player.QueuePreviewRender();
            RenderThreadDrain.Drain(TimeSpan.FromSeconds(60));
            Assert.That(cache.TryGet(0, out var paused), Is.True);
            using var pausedFrame = paused;
            AssertShows(reopened, SKColors.Lime, 200, 150);
            playing.Value = false;
            RenderThreadDrain.Drain(TimeSpan.FromSeconds(60));
            AssertShows(reopened, SKColors.Blue, 200, 150);
            shape.Fill.Value = new SolidColorBrush(Colors.Lime);
            editor.Player.ToggleEffectComparison();
            Assert.That(((IEffectComparisonSelection)editor.Player).TryChooseComparisonEffect(effect), Is.True);
            RenderThreadDrain.Drain(TimeSpan.FromSeconds(60));
        }
        finally
        {
            reopened.Close();
        }

        Assert.That(monitor.Value, Is.Null);
        Window comparison = ShowGraph(model);
        try
        {
            RenderThreadDrain.Drain(TimeSpan.FromSeconds(60));
            HeadlessTestHelpers.Render(3);
            HeadlessCapture.SaveIfRequested(comparison, nameof(NodePreviewPictureTests), "comparison-filter");
            Assert.That(monitor.Value, Is.Not.Null, "Reopening during comparison must refresh the live graph.");
            AssertShows(comparison, SKColors.Lime, 200, 150);
        }
        finally
        {
            comparison.Close();
        }
    }

    [AvaloniaTest]
    public async Task PreviewNodeReopensAfterSelectedEditingStage()
    {
        TestGpu.RequireAnyDevice();
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("nodestagepicture", 320, 240);
        var stage = new CornerPin();
        var effect = new NodeGraphFilterEffect();
        GraphModel graph = effect.Model.Value!;
        var preview = new PreviewNode { Position = { Value = (24, 24) } };
        var input = new FilterEffectInputNode { Position = { Value = (320, 24) } };
        var invert = new FilterEffectNode<Invert> { Position = { Value = (320, 120) } };
        var output = new OutputNode { Position = { Value = (320, 220) } };
        graph.Nodes.AddRange([preview, input, invert, output]);
        graph.Connect(preview.Input, input.Output);
        graph.Connect((IInputPort)invert.Items[1], input.Output);
        graph.Connect(output.InputPort, (IOutputPort)invert.Items[0]);
        var shape = new RectShape
        {
            Width = { Value = 200 },
            Height = { Value = 150 },
            Fill = { Value = new SolidColorBrush(Colors.Lime) },
        };
        var effects = (FilterEffectGroup)shape.FilterEffect.Value!;
        effects.Children.Add(stage);
        effects.Children.Add(effect);
        await TestShell.AddElementAsync(editor, () => shape, MediaTime.Zero, MediaTime.FromSeconds(2));

        var monitor = preview.Items.OfType<NodeMonitor<Ref<BtlBitmap>?>>().Single();
        int pictures = 0;
        monitor.ContentChanged += (_, _) =>
        {
            if (monitor.Value != null) Interlocked.Increment(ref pictures);
        };

        var cache = editor.FrameCacheManager.Value;
        cache.IsEnabled = true;
        editor.Player.QueuePreviewRender();
        RenderThreadDrain.Drain(TimeSpan.FromSeconds(60));
        Assert.That(monitor.Value, Is.Null);
        Assert.That(editor.Player.PreviewImage.Value!.Value.SKBitmap.GetPixel(100, 75), Is.EqualTo(SKColors.Magenta));

        using var model = new NodeGraphViewModel(graph, editor);
        int beforeNormal = pictures;
        Window normal = ShowGraph(model);
        try
        {
            RenderThreadDrain.Drain(TimeSpan.FromSeconds(60));
            Assert.That(monitor.Value, Is.Not.Null);
            AssertShows(normal, SKColors.Lime, 200, 150);
            Assert.That(pictures - beforeNormal, Is.EqualTo(1), "Normal reopen should render the live chain once.");
        }
        finally
        {
            normal.Close();
        }

        Assert.That(monitor.Value, Is.Null);
        editor.GetRequiredService<IEditorSelection>().Select(stage);
        HeadlessTestHelpers.Settle();
        RenderThreadDrain.Drain(TimeSpan.FromSeconds(60));
        Assert.That(editor.Player.ShownEditingStage.Value, Is.SameAs(stage));
        Assert.That(editor.Player.PreviewImage.Value!.Value.SKBitmap.GetPixel(100, 75), Is.EqualTo(SKColors.Lime));

        Window staged = ShowGraph(model);
        try
        {
            RenderThreadDrain.Drain(TimeSpan.FromSeconds(60));
            Assert.That(monitor.Value, Is.Not.Null, "Reopening while an earlier editing stage is selected must refresh the live graph.");
            AssertShows(staged, SKColors.Lime, 200, 150);
            Assert.That(editor.Player.ShownEditingStage.Value, Is.SameAs(stage));
            Assert.That(editor.Player.PreviewImage.Value!.Value.SKBitmap.GetPixel(100, 75), Is.EqualTo(SKColors.Lime));
        }
        finally
        {
            staged.Close();
        }

        Assert.That(monitor.Value, Is.Null);
        using IDisposable clean = ((IPreviewPlayer)editor.Player).AcquireCleanPreview();
        HeadlessTestHelpers.Settle();
        RenderThreadDrain.Drain(TimeSpan.FromSeconds(60));
        Assert.That(cache.TryGet(0, out var cached), Is.True);
        using var cachedFrame = cached;

        int beforeClean = pictures;
        Window stagedClean = ShowGraph(model);
        try
        {
            RenderThreadDrain.Drain(TimeSpan.FromSeconds(60));
            Assert.That(monitor.Value, Is.Not.Null, "Reopening with clean preview and a cached frame must refresh the live graph.");
            AssertShows(stagedClean, SKColors.Lime, 200, 150);
            Assert.That(pictures - beforeClean, Is.EqualTo(1), "Clean preview should satisfy the live refresh in a single full-chain render.");
            Assert.That(editor.Player.ShownEditingStage.Value, Is.SameAs(stage));
            Assert.That(editor.Player.PreviewImage.Value!.Value.SKBitmap.GetPixel(100, 75), Is.EqualTo(SKColors.Lime));
            Assert.That(editor.Player.CleanPreviewImage.Value!.Value.SKBitmap.GetPixel(100, 75), Is.EqualTo(SKColors.Magenta));
        }
        finally
        {
            stagedClean.Close();
        }
    }

    // A graph of one Preview node, placed where the view shows all of it, and the monitor that holds its picture.
    private static (GraphModel Graph, NodeMonitor<Ref<BtlBitmap>?> Monitor) CreatePreviewGraph()
    {
        var node = new PreviewNode { Position = { Value = (24, 24) } };
        var graph = new GraphModel();
        graph.Nodes.Add(node);
        return (graph, node.Items.OfType<NodeMonitor<Ref<BtlBitmap>?>>().Single());
    }

    // With a stopped player, which turns the monitor on. The view model takes in what the node already has on the
    // dispatcher, which is run here, so that it has that before there is a view.
    private static NodeGraphViewModel OpenGraph(GraphModel graph)
    {
        var viewModel = new NodeGraphViewModel(graph, NodeGraphTestContext.Create(player: true).Object);
        HeadlessTestHelpers.Settle();
        return viewModel;
    }

    private static Window ShowGraph(NodeGraphViewModel viewModel)
    {
        var window = new Window
        {
            Content = new NodeGraphView { DataContext = viewModel },
            Width = 640,
            Height = 480,
            RequestedThemeVariant = ThemeVariant.Dark,
        };
        window.Show();
        HeadlessTestHelpers.Render(3);
        return window;
    }

    private static NodeMonitorViewModel MonitorViewModelOf(NodeGraphViewModel viewModel)
        => viewModel.Nodes.SelectMany(node => node.Items).OfType<NodeMonitorViewModel>().Single();

    // As PreviewNode makes its picture: one reference, which the node holds.
    private static Ref<BtlBitmap> CreatePicture(SKColor color, int width, int height)
    {
        var bitmap = new SKBitmap(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
        bitmap.Erase(color);
        return Ref<BtlBitmap>.Create(new BtlBitmap(bitmap));
    }

    // The node's bitmap view takes the picture's shape, and the window shows the color over all of the view.
    private static void AssertShows(Window window, SKColor color, int width, int height)
    {
        HeadlessTestHelpers.Render(3);
        BitmapView view = window.GetVisualDescendants().OfType<BitmapView>().Single();
        var shown = new Rect(view.TranslatePoint(default, window)!.Value, view.Bounds.Size);
        // A hollow picture has the same bounds, so the pixels inside the view, away from its edge, are checked too.
        (Rect? drawn, int otherPixels) = FindColor(window, color, shown.Deflate(2));
        Assert.That(drawn, Is.Not.Null, $"The window has no {color} pixel.");
        Assert.Multiple(() =>
        {
            Assert.That(shown.Width / shown.Height, Is.EqualTo((double)width / height).Within(3).Percent);
            Assert.That(drawn!.Value.X, Is.EqualTo(shown.X).Within(2));
            Assert.That(drawn.Value.Y, Is.EqualTo(shown.Y).Within(2));
            Assert.That(drawn.Value.Width, Is.EqualTo(shown.Width).Within(2));
            Assert.That(drawn.Value.Height, Is.EqualTo(shown.Height).Within(2));
            Assert.That(otherPixels, Is.Zero, $"Pixels inside the picture view are not {color}.");
        });
    }

    private static void AssertShowsNo(Window window, SKColor color)
    {
        HeadlessTestHelpers.Render(3);
        Assert.That(FindColor(window, color).Bounds, Is.Null, $"The window has {color} pixels.");
    }

    // The smallest rectangle around the pixels of the color in the window's last frame (null when it has none), and the
    // number of pixels in the area that are of another color.
    private static (Rect? Bounds, int OtherPixels) FindColor(Window window, SKColor color, Rect area = default)
    {
        using var frame = window.CaptureRenderedFrame()!;
        using ILockedFramebuffer buffer = frame.Lock();
        Assert.That(buffer.Format, Is.EqualTo(PixelFormat.Rgba8888).Or.EqualTo(PixelFormat.Bgra8888));
        int red = buffer.Format == PixelFormat.Rgba8888 ? 0 : 2;
        var row = new byte[buffer.RowBytes];
        int left = int.MaxValue, top = int.MaxValue, right = -1, bottom = -1, otherPixels = 0;
        for (int y = 0; y < buffer.Size.Height; y++)
        {
            Marshal.Copy(buffer.Address + y * buffer.RowBytes, row, 0, row.Length);
            for (int x = 0; x < buffer.Size.Width; x++)
            {
                if (IsNear(row[x * 4 + red], color.Red)
                    && IsNear(row[x * 4 + 1], color.Green)
                    && IsNear(row[x * 4 + 2 - red], color.Blue))
                {
                    left = Math.Min(left, x);
                    top = Math.Min(top, y);
                    right = Math.Max(right, x);
                    bottom = Math.Max(bottom, y);
                }
                else if (area.Contains(new Point(x + 0.5, y + 0.5)))
                {
                    otherPixels++;
                }
            }
        }

        return (right < 0 ? null : new Rect(left, top, right - left + 1, bottom - top + 1), otherPixels);

        static bool IsNear(byte actual, byte expected) => Math.Abs(actual - expected) <= 8;
    }
}

using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Beutl.Animation;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Extensibility;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transitions;
using Beutl.Media;
using Beutl.Media.Source;
using Beutl.Models;
using Beutl.NodeGraph;
using Beutl.NodeGraph.Nodes;
using Beutl.ProjectSystem;
using Beutl.PropertyAdapters;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.Views;
using Microsoft.Extensions.DependencyInjection;
using Bitmap = Beutl.Media.Bitmap;
using Vector = Avalonia.Vector;

namespace Beutl.HeadlessUITests;

// Property editors drop cached preview frames through IFrameCacheInvalidator, not through EditViewModel.
[TestFixture]
public sealed class FrameCacheInvalidatorTests
{
    [AvaloniaTest]
    public void A_property_editor_invalidates_the_range_of_its_element()
    {
        var shape = new RectShape();
        var element = new Element
        {
            Start = { Value = MediaTime.FromSeconds(1) },
            Length = { Value = MediaTime.FromSeconds(2) },
        };
        element.AddObject(shape);
        var invalidator = new RecordingInvalidator();
        using var editor = new NumberEditorViewModel<float>(
            new AnimatablePropertyAdapter<float>((AnimatableProperty<float>)shape.Width, shape)
        );
        editor.Accept(new Services(element, invalidator));

        editor.InvalidateFrameCache();

        Assert.That(invalidator.Ranges, Is.EqualTo(new[] { element.Range }));
    }

    [AvaloniaTest]
    public async Task The_editor_drops_the_cached_frames_of_the_range_only()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("frame-cache-invalidator");
        FrameCacheManager cache = editor.FrameCacheManager.Value;
        bool enabled = cache.IsEnabled;
        Rational rate = editor.Player.GetFrameRate();
        int fiveSeconds = (int)MediaTime.FromSeconds(5).ToFrame(rate, MidpointRounding.AwayFromZero);
        int tenSeconds = (int)MediaTime.FromSeconds(10).ToFrame(rate, MidpointRounding.AwayFromZero);
        cache.IsEnabled = true;
        try
        {
            Add(cache, fiveSeconds);
            Add(cache, tenSeconds);

            editor
                .GetRequiredService<IFrameCacheInvalidator>()
                .Invalidate(new TimeRange(MediaTime.FromSeconds(5), MediaTime.FromSeconds(1)));

            Assert.That(Contains(cache, fiveSeconds), Is.False);
            Assert.That(Contains(cache, tenSeconds), Is.True);
        }
        finally
        {
            cache.Clear();
            cache.IsEnabled = enabled;
        }
    }

    // A port's key frames hang below its node in the hierarchy, which is how the edit finds its element.
    [AvaloniaTest]
    public async Task Editing_a_key_frame_of_a_node_port_drops_the_cached_frames_of_its_element()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("frame-cache-node-port");
        FrameCacheManager cache = editor.FrameCacheManager.Value;
        bool enabled = cache.IsEnabled;
        int frame = (int)MediaTime.FromSeconds(1).ToFrame(editor.Player.GetFrameRate(), MidpointRounding.AwayFromZero);
        var keyFrame = new KeyFrame<VideoSource?> { KeyTime = { Value = MediaTime.FromSeconds(1) } };
        var animation = new KeyFrameAnimation<VideoSource?>();
        animation.KeyFrames.Add(keyFrame);
        var node = new VideoSourceNode();
        ((IAnimatablePropertyAdapter)node.Source.Property!).Animation = animation;
        var graph = new NodeGraphDrawable();
        graph.Model.Value!.Nodes.Add(node);
        var element = new Element { Length = { Value = MediaTime.FromSeconds(2) } };
        element.Objects.Add(graph);
        editor.Scene.Children.Add(element);
        editor.HistoryManager.Commit();
        cache.IsEnabled = true;
        try
        {
            Add(cache, frame);
            Assert.That(Contains(cache, frame), Is.True);

            keyFrame.KeyTime.Value = MediaTime.FromSeconds(1.5);
            editor.HistoryManager.Commit();

            Assert.That(Contains(cache, frame), Is.False);
        }
        finally
        {
            cache.Clear();
            cache.IsEnabled = enabled;
        }
    }

    [AvaloniaTest]
    public async Task Editing_an_exposed_brush_after_removing_its_original_node_drops_cached_frames()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("frame-cache-layer-input");
        FrameCacheManager cache = editor.FrameCacheManager.Value;
        bool enabled = cache.IsEnabled;
        int frame = (int)MediaTime.FromSeconds(1).ToFrame(editor.Player.GetFrameRate(), MidpointRounding.AwayFromZero);
        var graph = new NodeGraphDrawable();
        GraphModel model = graph.Model.Value!;
        var element = new Element { Length = { Value = MediaTime.FromSeconds(2) } };
        element.Objects.Add(graph);
        var inputs = new LayerInputNode();
        var original = new GeometryShapeNode();
        original.Fill.Property!.SetValue(new SolidColorBrush(Colors.Red));
        model.Nodes.Add(inputs);
        model.Nodes.Add(original);
        Assert.That(inputs.AddNodePort(original.Fill, out _), Is.True);
        var port = (LayerInputNode.ILayerInputPort)inputs.Items.Single();
        NodeGraphMutationService.RemoveNodeCore(model, original);
        var replacement = new GeometryShapeNode();
        model.Nodes.Add(replacement);
        model.Connect(replacement.Fill, port);
        var brush = (SolidColorBrush)port.Property!.GetValue()!;

        cache.IsEnabled = true;
        try
        {
            Add(cache, frame);
            editor.Scene.Children.Add(element);
            editor.HistoryManager.Commit();
            Assert.That(Contains(cache, frame), Is.False);

            Add(cache, frame);
            Assert.That(Contains(cache, frame), Is.True);
            brush.Color.Value = Colors.Blue;
            editor.HistoryManager.Commit();

            Assert.That(Contains(cache, frame), Is.False);
        }
        finally
        {
            cache.Clear();
            cache.IsEnabled = enabled;
        }
    }

    // A transition draws the clip before the cut for a while after it, so an edit of that clip shows there too.
    [AvaloniaTest]
    public async Task A_running_edit_shows_in_a_transition_past_the_elements_range()
    {
        (EditViewModel editor, Element outgoing, RectShape shape) = await OpenTransitionSceneAsync(
            "frame-cache-transition"
        );
        editor.GetRequiredService<IEditorClock>().Seek(MediaTime.FromSeconds(2.5));
        var view = new PlayerView { DataContext = editor.Player };
        var window = new Window
        {
            Content = view,
            Width = 800,
            Height = 600,
        };
        FrameCacheManager cache = editor.FrameCacheManager.Value;
        bool enabled = cache.IsEnabled;
        try
        {
            window.Show();
            cache.IsEnabled = true;
            cache.Clear();
            editor.Player.QueuePreviewRender();
            byte[] before = await PreviewPixelsAsync(editor);
            int outside = FrameAt(editor, 3.5);
            Add(cache, outside);

            // What a property editor does for each step of a drag.
            shape.Width.Value = 800;
            editor.GetRequiredService<IFrameCacheInvalidator>().Invalidate(outgoing.Range);
            byte[] during = await PreviewPixelsAsync(editor);
            editor.HistoryManager.Commit("width");
            byte[] committed = await PreviewPixelsAsync(editor);

            Assert.That(Contains(cache, outside), Is.True, "Frames outside the transition stay.");
            cache.Clear();
            editor.Player.QueuePreviewRender();
            byte[] uncached = await PreviewPixelsAsync(editor);
            Assert.Multiple(() =>
            {
                Assert.That(SamePicture(during, before), Is.False, "While the edit runs.");
                Assert.That(SamePicture(during, uncached), Is.True, "While the edit runs.");
                Assert.That(SamePicture(committed, uncached), Is.True, "After the edit is recorded.");
            });
        }
        finally
        {
            window.Close();
            cache.Clear();
            cache.IsEnabled = enabled;
        }
    }

    [AvaloniaTest]
    public async Task A_transform_handle_drag_drops_the_cached_frames_of_the_transition_past_its_element()
    {
        (EditViewModel editor, Element outgoing, _) = await OpenTransitionSceneAsync("frame-cache-transition-handle");
        editor.GetRequiredService<IEditorSelection>().Select(outgoing);
        editor.GetRequiredService<IEditorClock>().Seek(MediaTime.FromSeconds(0.5));
        var view = new PlayerView { DataContext = editor.Player };
        var window = new Window
        {
            Content = view,
            Width = 800,
            Height = 600,
        };
        FrameCacheManager cache = editor.FrameCacheManager.Value;
        bool enabled = cache.IsEnabled;
        Point point = default;
        try
        {
            window.Show();
            await PreviewPixelsAsync(editor);
            point = view
                .image.TranslatePoint(new Point(view.image.Bounds.Width / 2, view.image.Bounds.Height / 2), window)!
                .Value;
            cache.IsEnabled = true;
            cache.Clear();
            int afterCut = FrameAt(editor, 2.5);
            Add(cache, afterCut);

            window.MouseDown(point, MouseButton.Left);
            window.MouseMove(point + new Vector(20, 10), RawInputModifiers.LeftMouseButton);

            Assert.That(editor.HistoryManager.HasPendingOperations, Is.True, "The drag must have moved the shape.");
            Assert.That(Contains(cache, afterCut), Is.False);
        }
        finally
        {
            window.MouseUp(point, MouseButton.Left);
            window.Close();
            cache.Clear();
            cache.IsEnabled = enabled;
        }
    }

    // Two clips meeting at 2 s, with a cross dissolve that plays from 1 s to 3 s.
    private static async Task<(EditViewModel Editor, Element Outgoing, RectShape Shape)> OpenTransitionSceneAsync(
        string name
    )
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync(name);
        var shape = new RectShape { Width = { Value = 400 }, Height = { Value = 200 } };
        Element outgoing = (
            await TestShell.AddElementAsync(editor, () => shape, MediaTime.Zero, MediaTime.FromSeconds(2))
        ).Elements.Single();
        Element incoming = (
            await TestShell.AddElementAsync(
                editor,
                () => new RectShape { Width = { Value = 100 }, Height = { Value = 600 } },
                MediaTime.FromSeconds(2),
                MediaTime.FromSeconds(2)
            )
        ).Elements.Single();
        outgoing.ExitTransition.Value = new CrossDissolveTransition { Duration = { Value = MediaTime.FromSeconds(1) } };
        incoming.EnterTransition.Value = new CrossDissolveTransition
        {
            Duration = { Value = MediaTime.FromSeconds(1) },
        };
        editor.HistoryManager.Commit("test setup");
        return (editor, outgoing, shape);
    }

    private static bool SamePicture(byte[] left, byte[] right) =>
        left.Length == right.Length && !left.Where((value, i) => Math.Abs(value - right[i]) > 4).Any();

    private static int FrameAt(EditViewModel editor, double seconds) =>
        (int)MediaTime.FromSeconds(seconds).ToFrame(editor.Player.GetFrameRate(), MidpointRounding.AwayFromZero);

    // A cached frame is held in 8 bits and sRGB, so it is compared to a fresh render with a tolerance.
    private static async Task<byte[]> PreviewPixelsAsync(EditViewModel editor)
    {
        for (int i = 0; i < 3; i++)
        {
            HeadlessTestHelpers.Render();
            await RenderThread.Dispatcher.InvokeAsync(static () => { });
        }

        HeadlessTestHelpers.Render();
        using Ref<Bitmap> image = editor.Player.PreviewImage.Value!.Clone();
        using Bitmap pixels = image.Value.Convert(
            BitmapColorType.Bgra8888,
            BitmapAlphaType.Premul,
            BitmapColorSpace.Srgb
        );
        return pixels.GetPixelSpan<byte>().ToArray();
    }

    private static void Add(FrameCacheManager cache, int frame)
    {
        using Ref<Bitmap> bitmap = Ref<Bitmap>.Create(new Bitmap(16, 16));
        cache.Add(frame, bitmap);
    }

    private static bool Contains(FrameCacheManager cache, int frame)
    {
        if (!cache.TryGet(frame, out Ref<Bitmap>? cached))
        {
            return false;
        }

        cached.Dispose();
        return true;
    }

    private sealed class RecordingInvalidator : IFrameCacheInvalidator
    {
        public List<TimeRange> Ranges { get; } = [];

        public void Invalidate(TimeRange range) => Ranges.Add(range);
    }

    private sealed class Services(Element element, IFrameCacheInvalidator invalidator)
        : IPropertyEditorContextVisitor,
            IServiceProvider
    {
        public void Visit(IPropertyEditorContext context) { }

        public object? GetService(Type serviceType) =>
            serviceType == typeof(Beutl.Services.INotificationService) ? TestShell.Notifications
            : serviceType == typeof(Beutl.Media.FontManager) ? TestShell.FontManager
            : serviceType == typeof(Beutl.Media.Decoding.DecoderRegistry) ? TestShell.Decoders
            : serviceType == typeof(Element) ? element
            : serviceType == typeof(IFrameCacheInvalidator) ? invalidator
            : null;
    }
}

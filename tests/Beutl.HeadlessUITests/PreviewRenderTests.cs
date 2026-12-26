using System.Reactive.Linq;
using Avalonia.Headless.NUnit;
using Beutl.Animation;
using Beutl.Composition;
using Beutl.Configuration;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Shapes;
using Beutl.Media;
using Beutl.Media.Pixel;
using Beutl.Media.Source;
using Beutl.Models;
using Beutl.NodeGraph;
using Beutl.NodeGraph.Nodes;
using Beutl.ProjectSystem;
using Beutl.Services;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Reactive.Bindings;

namespace Beutl.HeadlessUITests;

// GPU-gated: renders a real preview frame through SceneRenderer. Skips cleanly when no
// Vulkan/MoltenVK/SwiftShader device is available; runs (e.g. on macOS/MoltenVK) when one is.
[TestFixture]
public class PreviewRenderTests
{
    private static async Task<Scene> NewSceneWithRectangle(string name)
    {
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync(name, 320, 240);
        await TestShell.AddElementAsync(editor, () => new RectShape
        {
            Width = { Value = 200 },
            Height = { Value = 150 },
            Fill = { Value = new SolidColorBrush(Colors.Red) }
        }, MediaTime.Zero, MediaTime.FromSeconds(2));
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
            using var renderer = new SceneRenderer(scene, new SceneRenderServices(TestShell.FontManager), RenderIntent.Preview);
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
        Connection[] connections = [graph.Connect(shape.Geometry, rect.OutputPort), graph.Connect(output.InputPort, shape.Output)];
        await TestShell.AddElementAsync(editor, () => drawable, MediaTime.Zero, MediaTime.FromSeconds(2));

        editor.FrameCacheManager.Value.Clear();
        editor.Player.QueuePreviewRender();
        RenderThreadDrain.Drain(TimeSpan.FromSeconds(60));

        Assert.That(connections.Select(connection => connection.Status.Value), Is.All.EqualTo(ConnectionStatus.Success));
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

    private static Ref<Bitmap> CacheMarker()
        => Ref<Bitmap>.Create(new Bitmap(63, 37, BitmapColorType.RgbaF16, BitmapAlphaType.Premul, BitmapColorSpace.LinearSrgb));

    private static Ref<Bitmap> ReadCache(FrameCacheManager cache)
    {
        Assert.That(cache.TryGet(0, out var result), Is.True);
        return result!;
    }

    private static void Drain() => RenderThreadDrain.Drain(TimeSpan.FromSeconds(60));

    private static async Task WithCachedPreview(UIToneMappingOperator mode, Func<EditViewModel, EditorConfig, Task> check)
    {
        TestGpu.RequireAnyDevice();
        await TestReset.ResetShellAsync();
        var config = TestShell.Configuration.EditorConfig;
        var saved = (config.IsFrameCacheEnabled.Value, config.UseHdrPreview.Value, config.ToneMappingMode.Value,
            config.ToneMappingExposure.Value, config.FrameCacheScale.Value);
        try
        {
            config.IsFrameCacheEnabled.Value = true;
            config.UseHdrPreview.Value = false;
            config.ToneMappingMode.Value = mode;
            config.FrameCacheScale.Value = FrameCacheConfigScale.Original;
            var editor = await TestShell.OpenNewSceneEditorAsync("linear-cache", 320, 240);
            editor.Player.QueuePreviewRender();
            Drain();
            // Distinguish a hit from a freshly rendered 320 x 240 snapshot.
            using var marker = CacheMarker();
            editor.FrameCacheManager.Value.Add(0, marker);
            editor.Player.QueuePreviewRender();
            Drain();
            Assert.That(editor.Player.PreviewImage.Value!.Value.Width, Is.EqualTo(63));
            await check(editor, config);
        }
        finally
        {
            (config.IsFrameCacheEnabled.Value, config.UseHdrPreview.Value, config.ToneMappingMode.Value,
                config.ToneMappingExposure.Value, config.FrameCacheScale.Value) = saved;
            Drain();
        }
    }

    [AvaloniaTest]
    public Task PausedPreviewRefreshes() => CheckRefresh(false, false);

    [AvaloniaTest]
    public Task DisabledCacheRefreshes() => CheckRefresh(true, false);

    [AvaloniaTest]
    public Task HdrRefreshes() => CheckRefresh(false, true);

    [AvaloniaTest]
    public Task HdrRefreshesWithDisabledCache() => CheckRefresh(true, true);

    private static Task CheckRefresh(bool disable, bool hdr)
        => WithCachedPreview(UIToneMappingOperator.Auto, (editor, config) =>
        {
            Assert.That(editor.Player.PreviewImage.Value!.Value.ColorType, Is.EqualTo(BitmapColorType.Bgra8888));
            if (disable)
                config.IsFrameCacheEnabled.Value = false;
            if (hdr)
                config.UseHdrPreview.Value = true;
            else
                config.ToneMappingMode.Value = UIToneMappingOperator.Reinhard;
            Drain();
            Assert.That(editor.Player.PreviewImage.Value!.Value.ColorSpace, Is.EqualTo(BitmapColorSpace.LinearSrgb));
            return Task.CompletedTask;
        });

    [AvaloniaTest]
    public Task SwitchingToneMappingOnLastShuttleFrameRefreshesPreview()
        => WithCachedPreview(UIToneMappingOperator.Auto, async (editor, config) =>
        {
            var player = editor.Player;
            player.CurrentFrame.Value = MediaTime.FromFrames(1, player.GetFrameRate());
            Drain();

            // Hold the final seek open until its cached picture is on screen and the setting has changed.
            bool switchedOnCachedFrame = false;
            using var seek = player.CurrentFrame.Where(time => time == MediaTime.Zero).Take(1).Subscribe(_ =>
            {
                Drain();
                var bitmap = player.PreviewImage.Value!.Value;
                switchedOnCachedFrame = player.IsPlaying.Value
                    && bitmap.Width == 63 && bitmap.ColorType == BitmapColorType.Bgra8888;
                config.ToneMappingMode.Value = UIToneMappingOperator.Reinhard;
            });

            player.ShuttleBackward();
            await HeadlessTestHelpers.WaitUntilAsync(() => !player.IsPlaybackActive, TimeSpan.FromSeconds(60));
            Drain();
            Assert.That(switchedOnCachedFrame, Is.True);
            Assert.That(player.PreviewImage.Value!.Value.ColorSpace, Is.EqualTo(BitmapColorSpace.LinearSrgb));
        });

    [AvaloniaTest]
    public Task ChangingOperatorAndExposureKeepsLinearPreview() => WithCachedPreview(UIToneMappingOperator.Reinhard, (editor, config) =>
    {
        var image = editor.Player.PreviewImage.Value!;
        Assert.That(image.Value.ColorSpace, Is.EqualTo(BitmapColorSpace.LinearSrgb));
        var cache = editor.FrameCacheManager.Value;
        config.ToneMappingMode.Value = UIToneMappingOperator.ACES;
        config.ToneMappingExposure.Value += 1;
        Drain();
        Assert.That(editor.Player.PreviewImage.Value, Is.SameAs(image));
        using var hit = ReadCache(cache);
        Assert.That(hit.Value.Width, Is.EqualTo(63));
        editor.PreviewScale.Value = editor.PreviewScaleOptions.First(x => x != editor.PreviewScale.Value);
        Drain();
        Assert.That(editor.FrameCacheManager.Value, Is.Not.SameAs(cache));
        using var marker = CacheMarker();
        editor.FrameCacheManager.Value.Add(0, marker);
        using var replacement = ReadCache(editor.FrameCacheManager.Value);
        Assert.That(replacement.Value.ColorSpace, Is.EqualTo(BitmapColorSpace.LinearSrgb));
        return Task.CompletedTask;
    });

    [AvaloniaTest]
    public Task PlaybackReadsLinearCache() => WithCachedPreview(UIToneMappingOperator.Reinhard, async (editor, config) =>
    {
        using var playing = new ReactivePropertySlim<bool>(true);
        using var player = new BufferedPlayer(editor, playing, editor.Player.GetFrameRate(), CancellationToken.None);
        player.Start(new PlaybackRange(0, 1));
        await HeadlessTestHelpers.WaitUntilAsync(() => player.QueuedFrames > 0, TimeSpan.FromSeconds(60), pump: false);
        playing.Value = false;
        await HeadlessTestHelpers.WaitUntilAsync(() => player.ProducerStopped, TimeSpan.FromSeconds(60), pump: false);
        Assert.That(player.TryDequeue(out var frame), Is.True);
        using (frame)
        {
            Assert.That(frame.Bitmap.Value.Width, Is.EqualTo(63));
            Assert.That(frame.Bitmap.Value.ColorSpace, Is.EqualTo(BitmapColorSpace.LinearSrgb));
        }
    });

    private const int ReadAheadFrames = 5;

    // 8-bit frames cannot be tone mapped, so playback takes the ones it read ahead again.
    [AvaloniaTest]
    public Task PlaybackTakesReadAheadFramesAgainInLinearLight([Values] bool hdr)
        => WithCachedPreview(UIToneMappingOperator.Auto, (editor, config) => WithReadAheadMarkers(editor, async player =>
        {
            if (hdr)
                config.UseHdrPreview.Value = true;
            else
                config.ToneMappingMode.Value = UIToneMappingOperator.Reinhard;

            for (int time = 0; time < ReadAheadFrames; time++)
            {
                using BufferedPlayer.Frame frame = await TakeAsync(player);
                Assert.That(frame.Time, Is.EqualTo(time));
                Assert.That(frame.Bitmap.Value.ColorSpace, Is.EqualTo(BitmapColorSpace.LinearSrgb), $"Frame {time}");
            }
        }));

    [AvaloniaTest]
    public Task PlaybackKeepsRenderedFramesWhenToneMappingStarts()
        => WithCachedPreview(UIToneMappingOperator.Auto, async (editor, config) =>
        {
            config.IsFrameCacheEnabled.Value = false;
            using var playing = new ReactivePropertySlim<bool>(true);
            using var player = new BufferedPlayer(editor, playing, editor.Player.GetFrameRate(), CancellationToken.None);
            player.Start(new PlaybackRange(0, ReadAheadFrames));
            await HeadlessTestHelpers.WaitUntilAsync(
                () => player.QueuedFrames == ReadAheadFrames, TimeSpan.FromSeconds(60), pump: false);

            // Keep the producer from replacing dropped frames before we count them.
            using var release = new CancellationTokenSource();
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Task job = RenderThread.Dispatcher.InvokeAsync(() =>
            {
                entered.TrySetResult();
                release.Token.WaitHandle.WaitOne(TimeSpan.FromSeconds(60));
            });
            try
            {
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
                config.ToneMappingMode.Value = UIToneMappingOperator.Reinhard;
                Assert.That(player.QueuedFrames, Is.EqualTo(ReadAheadFrames));
            }
            finally
            {
                release.Cancel();
                await job;
            }
        });

    [AvaloniaTest]
    public Task PlaybackRejectsStaleCacheRead([Values] bool queued)
        => WithCachedPreview(UIToneMappingOperator.Auto, (editor, config) =>
        {
            using var playing = new ReactivePropertySlim<bool>(true);
            using var player = new BufferedPlayer(editor, playing, editor.Player.GetFrameRate(), CancellationToken.None);
            if (queued)
                player.TryQueue(new BufferedPlayer.Frame(CacheMarker(), 0));

            // Split the cache hit at the point where the producer would hand it to the queue.
            using var stale = ReadCache(editor.FrameCacheManager.Value);
            config.ToneMappingMode.Value = UIToneMappingOperator.Reinhard;
            var result = player.TryQueue(new BufferedPlayer.Frame(stale.Clone(), 1));
            Assert.That(result, Is.EqualTo(BufferedPlayer.EnqueueResult.Dropped));
            Assert.That(player.QueuedFrames, Is.EqualTo(queued ? 1 : 0));
            return Task.CompletedTask;
        });

    // Linear frames draw right with another operator or with none, so playback keeps them.
    [AvaloniaTest]
    public Task PlaybackKeepsLinearReadAheadFrames(
        [Values(UIToneMappingOperator.ACES, UIToneMappingOperator.None)] UIToneMappingOperator next)
        => WithCachedPreview(UIToneMappingOperator.Reinhard, (editor, config) => WithReadAheadMarkers(editor, async player =>
        {
            // Without cached copies, a frame taken again would come at the scene's size.
            editor.FrameCacheManager.Value.Clear();
            config.ToneMappingMode.Value = next;
            config.ToneMappingExposure.Value += 1;

            for (int time = 0; time < ReadAheadFrames; time++)
            {
                using BufferedPlayer.Frame frame = await TakeAsync(player);
                Assert.That(frame.Bitmap.Value.Width, Is.EqualTo(63), $"Frame {time}");
            }
        }));

    // Fills the cache with markers and lets playback read all of them ahead.
    private static async Task WithReadAheadMarkers(EditViewModel editor, Func<BufferedPlayer, Task> check)
    {
        using var marker = CacheMarker();
        for (int time = 0; time < ReadAheadFrames; time++)
            editor.FrameCacheManager.Value.Add(time, marker);
        using var playing = new ReactivePropertySlim<bool>(true);
        using var player = new BufferedPlayer(editor, playing, editor.Player.GetFrameRate(), CancellationToken.None);
        player.Start(new PlaybackRange(0, ReadAheadFrames));
        await HeadlessTestHelpers.WaitUntilAsync(
            () => player.QueuedFrames == ReadAheadFrames, TimeSpan.FromSeconds(60), pump: false);
        await check(player);
    }

    private static async Task<BufferedPlayer.Frame> TakeAsync(BufferedPlayer player)
    {
        BufferedPlayer.Frame frame = default;
        await HeadlessTestHelpers.WaitUntilAsync(
            () => player.TryDequeue(out frame), TimeSpan.FromSeconds(60), pump: false);
        return frame;
    }
}

// A tone mapping switch during playback must not redraw the playhead over newer playback frames.
[TestFixture, NonParallelizable]
public class PreviewRenderDuringPlaybackTests
{
    private const int Rate = 30;
    private const int FrameCount = 120;
    private const int ReadAheadFrames = 40;
    private const int BlockedSpanFrames = 20;
    private static readonly Rational s_rate = new(Rate);

    private static MediaTime T(int frame) => MediaTime.FromFrames(frame, s_rate);

    private static int F(MediaTime time) => (int)time.ToFrame(s_rate, MidpointRounding.AwayFromZero);

    // Every picture shows its own frame number in a bar 2 * (frame + 1) pixels wide.
    private static int FrameOf(Bitmap bitmap)
    {
        Span<Half> row = bitmap.GetRow<Half>(bitmap.Height / 2);
        int count = 0;
        for (int x = 0; x < bitmap.Width; x++)
        {
            if ((double)row[x * 4] > 0.5)
                count++;
        }

        return (count / 2) - 1;
    }

    [AvaloniaTest]
    public async Task SwitchingToneMappingDuringPlaybackShowsNoOlderPicture(
        [Values(UIToneMappingOperator.Auto, UIToneMappingOperator.Reinhard)] UIToneMappingOperator initial)
    {
        TestGpu.RequireAnyDevice();
        await TestReset.ResetShellAsync();
        EditorConfig config = TestShell.Configuration.EditorConfig;
        var saved = (config.IsFrameCacheEnabled.Value, config.UseHdrPreview.Value, config.ToneMappingMode.Value,
            config.FrameCacheScale.Value);
        try
        {
            config.IsFrameCacheEnabled.Value = false;
            config.UseHdrPreview.Value = false;
            config.ToneMappingMode.Value = initial;
            config.FrameCacheScale.Value = FrameCacheConfigScale.Original;
            (_, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync(
                "playback-tone-mapping", 320, 240, frameRate: Rate, duration: T(FrameCount), reset: false);

            var drawable = new FrameGatedDrawable();
            var frameIndex = new KeyFrameAnimation<float>();
            frameIndex.KeyFrames.Add(new KeyFrame<float>
            {
                KeyTime = { Value = T(0) },
                Value = { Value = 0 }
            });
            frameIndex.KeyFrames.Add(new KeyFrame<float>
            {
                KeyTime = { Value = T(FrameCount) },
                Value = { Value = FrameCount }
            });
            drawable.FrameIndex.SetKeyFrameAnimation(frameIndex);
            drawable.FilterEffect.Value = new ColorGrading { Exposure = { Value = 2 } };
            var element = new Element { Length = { Value = T(FrameCount) } };
            element.AddObject(drawable);
            scene.Children.Add(element);
            // Let the paused preview compile the effect before the playback clock starts.
            await HeadlessTestHelpers.WaitUntilAsync(() =>
            {
                RenderThreadDrain.Drain(TimeSpan.FromSeconds(60));
                using var image = editor.Player.PreviewImage.Value?.TryClone();
                return image?.Value is { } bitmap && FrameOf(bitmap) == 0;
            }, TimeSpan.FromSeconds(60), "The paused preview did not draw the first bar.");

            var sampleLock = new object();
            int newest = 0;
            bool older = false;
            int renders = 0;
            var shown = new List<int>();
            using IDisposable previewSubscription = editor.Player.PreviewImage.Skip(1).Subscribe(image =>
            {
                using Ref<Bitmap>? held = image?.TryClone();
                if (held?.Value is not { } bitmap)
                    return;

                int frame = FrameOf(bitmap);
                lock (sampleLock)
                {
                    shown.Add(frame);
                    if (frame < newest)
                        older = true;
                    if (frame > newest)
                        newest = frame;
                }
            });
            using IDisposable renderSubscription = editor.Player.AfterRendered.Subscribe(
                _ => Interlocked.Increment(ref renders));

            int Newest()
            {
                lock (sampleLock)
                    return newest;
            }

            bool Older()
            {
                lock (sampleLock)
                    return older;
            }

            editor.Player.Play();
            try
            {
                // Wait until playback runs and the producer has read ahead far past the playhead.
                await HeadlessTestHelpers.WaitUntilAsync(() =>
                {
                    int current = F(editor.Player.CurrentFrame.Value);
                    int buffered = F(editor.BufferStatus.EndTime.Value);
                    return editor.Player.IsPlaying.Value && current >= 2 && buffered - current >= ReadAheadFrames;
                }, TimeSpan.FromSeconds(60), "Playback did not read ahead.");

                int switchedAt = F(editor.Player.CurrentFrame.Value);
                int threshold = switchedAt + BlockedSpanFrames;
                Task entered = drawable.BlockThrough(threshold);
                config.ToneMappingMode.Value = initial == UIToneMappingOperator.Auto
                    ? UIToneMappingOperator.Reinhard
                    : UIToneMappingOperator.Auto;

                await HeadlessTestHelpers.WaitUntilAsync(
                    () => entered.IsCompleted || Newest() >= threshold + 1,
                    TimeSpan.FromSeconds(60),
                    "Neither the queued redraw nor newer playback frames arrived.");

                if (entered.IsCompleted)
                {
                    await HeadlessTestHelpers.WaitUntilAsync(
                        () => Newest() >= threshold + 1,
                        TimeSpan.FromSeconds(60),
                        "Playback did not move on while the redraw was blocked.");
                    int newestWhileBlocked = Newest();
                    int rendersBeforeRelease = Volatile.Read(ref renders);
                    drawable.Open();
                    await HeadlessTestHelpers.WaitUntilAsync(
                        () => Volatile.Read(ref renders) > rendersBeforeRelease || Older(),
                        TimeSpan.FromSeconds(60),
                        "The blocked redraw did not finish.");
                    List<int> frames;
                    lock (sampleLock)
                        frames = [.. shown];
                    Assert.That(Older(), Is.False,
                        $"A redraw showed a picture older than frame {newestWhileBlocked}: {string.Join(", ", frames)}");
                }
                else
                {
                    List<int> frames;
                    lock (sampleLock)
                        frames = [.. shown];
                    Assert.That(Older(), Is.False,
                        $"Playback showed a picture older than the last one: {string.Join(", ", frames)}");
                }
            }
            finally
            {
                drawable.Open();
                await editor.Player.Pause();
                RenderThreadDrain.Drain(TimeSpan.FromSeconds(60));
            }
        }
        finally
        {
            (config.IsFrameCacheEnabled.Value, config.UseHdrPreview.Value, config.ToneMappingMode.Value,
                config.FrameCacheScale.Value) = saved;
            RenderThreadDrain.Drain(TimeSpan.FromSeconds(60));
        }
    }
}

// Draws its animated frame number as a white bar, and waits while the frame is within the blocked range.
internal sealed partial class FrameGatedDrawable : Drawable
{
    private readonly ManualResetEventSlim _gate = new(true);
    private TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _blockedThroughFrame = -1;

    public FrameGatedDrawable() => ScanProperties<FrameGatedDrawable>();

    public IExpressionProperty<float> FrameIndex { get; } = Property.CreateAnimatable(0f);

    public Task BlockThrough(int frame)
    {
        _entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _gate.Reset();
        Volatile.Write(ref _blockedThroughFrame, frame);
        return _entered.Task;
    }

    public void Open() => _gate.Set();

    private void Draw(GraphicsContext2D context, float frame)
    {
        if (frame <= Volatile.Read(ref _blockedThroughFrame))
        {
            _entered.TrySetResult();
            _gate.Wait(TimeSpan.FromSeconds(120));
        }

        context.DrawRectangle(new Rect(0, 0, 2 * (frame + 1), 240), Brushes.Resource.White, null);
    }

    public new partial class Resource
    {
        protected override Size MeasureCore(Size availableSize) => new(320, 240);

        protected override void OnDraw(GraphicsContext2D context)
            => RequireOriginal().Draw(context, MathF.Round(FrameIndex));
    }
}

using Avalonia.Headless.NUnit;
using Beutl.Composition;
using Beutl.Configuration;
using Beutl.Editor.Components.PropertyEditors;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Engine.Expressions;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Shapes;
using Beutl.Media;
using Beutl.Media.Source;
using Beutl.Models;
using Beutl.NodeGraph;
using Beutl.NodeGraph.Nodes;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.Services;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.HeadlessUITests;

// The editor of a scene hears the edits of its own scene. An edit of a scene that it draws has to reach it too.
[NonParallelizable]
[TestFixture]
public class NestedScenePreviewTests
{
    private const int Width = 64;
    private const int Height = 48;
    private const int Rate = 30;

    private static readonly MediaTime s_duration = MediaTime.FromSeconds(10);

    // When the outer scene draws the nested one.
    private static readonly TimeRange s_nestedRange = new(MediaTime.Zero, MediaTime.FromSeconds(2));

    // Pure colors stay apart through the color conversions, also the lossy ones of the frame cache.
    private static readonly Color[] s_palette = [Colors.Black, Colors.Red, Colors.Lime, Colors.Blue];

    private bool _frameCacheEnabled;

    private static EditorConfig EditorConfig => TestShell.Configuration.EditorConfig;

    [SetUp]
    public void SetUp() => _frameCacheEnabled = EditorConfig.IsFrameCacheEnabled.Value;

    [TearDown]
    public void TearDown() => EditorConfig.IsFrameCacheEnabled.Value = _frameCacheEnabled;

    [AvaloniaTest]
    public async Task An_edit_shows_in_the_preview_of_the_scene_that_draws_it([Values] bool frameCache)
    {
        (Project project, EditViewModel outer) = await OpenOuterSceneAsync(frameCache);
        (EditViewModel inner, SolidColorBrush fill) = OpenFilledScene(project, "inner", Colors.Red);
        AddElement(outer.Scene, CreateSceneDrawable(inner.Scene), s_nestedRange);
        await ShowAsync(outer, Colors.Red);

        Edit(inner, fill, Colors.Lime);

        await WaitForPreviewAsync(outer, Colors.Lime);
    }

    [AvaloniaTest]
    public async Task An_edit_two_scenes_down_shows_in_the_preview([Values] bool frameCache)
    {
        (Project project, EditViewModel outer) = await OpenOuterSceneAsync(frameCache);
        (EditViewModel inner, SolidColorBrush fill) = OpenFilledScene(project, "inner", Colors.Red);
        EditViewModel middle = OpenScene(project, "middle");
        AddElement(middle.Scene, CreateSceneDrawable(inner.Scene), s_nestedRange);
        AddElement(outer.Scene, CreateSceneDrawable(middle.Scene), s_nestedRange);
        await ShowAsync(outer, Colors.Red);

        Edit(inner, fill, Colors.Lime);

        await WaitForPreviewAsync(outer, Colors.Lime);
    }

    [AvaloniaTest]
    public async Task An_edit_shows_in_the_preview_of_a_scene_whose_node_graph_draws_it([Values] bool frameCache)
    {
        (Project project, EditViewModel outer) = await OpenOuterSceneAsync(frameCache);
        (EditViewModel inner, SolidColorBrush fill) = OpenFilledScene(project, "inner", Colors.Red);
        AddElement(outer.Scene, CreateSceneGraph(inner.Scene), s_nestedRange);
        await ShowAsync(outer, Colors.Red);

        Edit(inner, fill, Colors.Lime);

        await WaitForPreviewAsync(outer, Colors.Lime);
    }

    // Scene.Edited is not raised for either, as the scene's own editor follows them in other ways.
    [AvaloniaTest]
    public async Task The_start_and_the_frame_size_of_a_nested_scene_show_in_the_preview()
    {
        (Project project, EditViewModel outer) = await OpenOuterSceneAsync(frameCache: false);
        (EditViewModel inner, _) = OpenFilledScene(project, "inner", Colors.Red);
        AddRectangle(
            inner.Scene,
            Colors.Lime,
            new TimeRange(MediaTime.FromSeconds(5), MediaTime.FromSeconds(5)),
            zIndex: 1
        );
        AddElement(outer.Scene, CreateSceneDrawable(inner.Scene), s_nestedRange);
        await ShowAsync(outer, Colors.Red);

        inner.Scene.Start.Value = MediaTime.FromSeconds(5);
        inner.HistoryManager.Commit();
        await WaitForPreviewAsync(outer, Colors.Lime);
        Assert.That(ShownColor(outer, 0, 0), Is.EqualTo(Colors.Lime));

        inner.Scene.FrameSize.Value = new PixelSize(Width / 2, Height / 2);
        inner.HistoryManager.Commit();
        await HeadlessTestHelpers.WaitUntilAsync(
            () => ShownColor(outer, 0, 0) == Colors.Black,
            TimeSpan.FromSeconds(30),
            "The nested frame did not shrink."
        );
        Assert.That(ShownColor(outer), Is.EqualTo(Colors.Lime));
    }

    // The frame cache goes with the renderer, and so does the compositor that hears of the edits.
    [AvaloniaTest]
    public async Task An_edit_shows_in_the_preview_after_its_renderer_was_replaced()
    {
        (Project project, EditViewModel outer) = await OpenOuterSceneAsync(frameCache: false);
        (EditViewModel inner, SolidColorBrush fill) = OpenFilledScene(project, "inner", Colors.Red);
        AddElement(outer.Scene, CreateSceneDrawable(inner.Scene), s_nestedRange);
        await ShowAsync(outer, Colors.Red);
        SceneRenderer replaced = outer.Renderer.Value;
        outer.PreviewScale.Value = RenderScale.Half;
        Assert.That(outer.Renderer.Value, Is.Not.SameAs(replaced));
        await ShowAsync(outer, Colors.Red);

        Edit(inner, fill, Colors.Lime);

        await WaitForPreviewAsync(outer, Colors.Lime);
    }

    [AvaloniaTest]
    public async Task Editing_the_shown_scene_replaces_a_cached_paused_preview_without_seeking()
    {
        (_, EditViewModel editor) = await OpenOuterSceneAsync(frameCache: true);
        SolidColorBrush fill = AddRectangle(editor.Scene, Colors.Red, s_nestedRange);
        editor.HistoryManager.Commit();
        await ShowAsync(editor, Colors.Red);

        FrameCacheManager cache = editor.FrameCacheManager.Value;
        const int Inside = 10,
            Outside = 3 * Rate;
        AddCachedFrame(cache, Inside, Colors.Blue);
        AddCachedFrame(cache, Outside, Colors.Blue);

        IEditorClock clock = editor.GetRequiredService<IEditorClock>();
        MediaTime time = MediaTime.FromFrames(Inside, new Rational(Rate));
        clock.Seek(time);
        // Nothing in the scene draws blue, so the paused preview must have read the old cached frame.
        await WaitForPreviewAsync(editor, Colors.Blue);

        Edit(editor, fill, Colors.Lime);

        await WaitForPreviewAsync(editor, Colors.Lime);
        Assert.Multiple(() =>
        {
            Assert.That(clock.CurrentTime.Value, Is.EqualTo(time));
            Assert.That(editor.Player.IsPlaying.Value, Is.False);
            Assert.That(IsCached(cache, Outside), Is.True, "an edit must not discard unrelated cached frames");
        });
    }

    [AvaloniaTest]
    public async Task An_edit_drops_the_cached_frames_that_show_the_nested_scene_and_keeps_the_others()
    {
        (Project project, EditViewModel outer) = await OpenOuterSceneAsync(frameCache: true);
        (EditViewModel inner, SolidColorBrush fill) = OpenFilledScene(project, "inner", Colors.Red);
        AddElement(outer.Scene, CreateSceneDrawable(inner.Scene), s_nestedRange);
        await ShowAsync(outer, Colors.Red);
        FrameCacheManager cache = outer.FrameCacheManager.Value;
        const int Inside = 10,
            Outside = 3 * Rate;
        AddCachedFrame(cache, Inside, Colors.Blue);
        AddCachedFrame(cache, Outside, Colors.Blue);

        // A color that nothing draws, so it can only come from the cache.
        outer.GetRequiredService<IEditorClock>().Seek(MediaTime.FromFrames(Inside, new Rational(Rate)));
        await WaitForPreviewAsync(outer, Colors.Blue);
        Assert.That(IsCached(cache, 0), Is.True);

        Edit(inner, fill, Colors.Lime);

        Assert.That(IsCached(cache, 0), Is.False);
        await WaitForPreviewAsync(outer, Colors.Lime);
        Assert.That(IsCached(cache, Outside), Is.True);
    }

    // A frame whose drawing began before the edits must not enter the cache behind them, where the next render finds it.
    [AvaloniaTest]
    public async Task Edits_during_a_render_show_in_one_more_render([Values] bool frameCache)
    {
        (Project project, EditViewModel outer) = await OpenOuterSceneAsync(frameCache);
        (EditViewModel inner, SolidColorBrush fill) = OpenFilledScene(project, "inner", Colors.Red);
        AddElement(outer.Scene, CreateSceneDrawable(inner.Scene), s_nestedRange);
        var gate = new GatedDrawable();
        AddElement(outer.Scene, gate, s_nestedRange, zIndex: 1);
        await ShowAsync(outer, Colors.Red);
        using var renders = new RenderCounter(outer);
        outer.FrameCacheManager.Value.Clear();

        Task entered = gate.Close();
        try
        {
            // The gate is drawn only when it has changed.
            gate.Opacity.Value = 50;
            await HeadlessTestHelpers.WaitUntilAsync(() => entered.IsCompleted, TimeSpan.FromSeconds(30));
            foreach (Color color in (Color[])[Colors.Blue, Colors.Red, Colors.Lime])
            {
                Edit(inner, fill, color);
                HeadlessTestHelpers.Settle();
            }
        }
        finally
        {
            gate.Open();
        }

        await WaitForPreviewAsync(outer, Colors.Lime);
        DrainRenders();
        Assert.That(
            renders.Count,
            Is.EqualTo(2),
            "The render in flight is shown, and one more follows for all the edits."
        );
    }

    [AvaloniaTest]
    public async Task An_edit_renders_nothing_while_the_shown_frame_does_not_draw_the_nested_scene()
    {
        (Project project, EditViewModel outer) = await OpenOuterSceneAsync(frameCache: false);
        (EditViewModel inner, SolidColorBrush fill) = OpenFilledScene(project, "inner", Colors.Red);
        AddElement(outer.Scene, CreateSceneDrawable(inner.Scene), s_nestedRange);
        IEditorClock clock = outer.GetRequiredService<IEditorClock>();
        await ShowAsync(outer, Colors.Red);
        clock.Seek(MediaTime.FromSeconds(3));
        await WaitForPreviewAsync(outer, Colors.Black);
        DrainRenders();
        using var renders = new RenderCounter(outer);

        Edit(inner, fill, Colors.Lime);
        await WaitForPreviewAsync(inner, Colors.Lime);
        DrainRenders();

        Assert.That(renders.Count, Is.Zero);

        clock.Seek(MediaTime.Zero);
        await WaitForPreviewAsync(outer, Colors.Lime);
    }

    [AvaloniaTest]
    public async Task An_edit_of_a_scene_that_nothing_draws_renders_no_other_scene()
    {
        (Project project, EditViewModel outer) = await OpenOuterSceneAsync(frameCache: false);
        (EditViewModel inner, _) = OpenFilledScene(project, "inner", Colors.Red);
        (EditViewModel unused, SolidColorBrush unusedFill) = OpenFilledScene(project, "unused", Colors.Red);
        AddElement(outer.Scene, CreateSceneDrawable(inner.Scene), s_nestedRange);
        await ShowAsync(outer, Colors.Red);
        using var outerRenders = new RenderCounter(outer);
        using var innerRenders = new RenderCounter(inner);

        Edit(unused, unusedFill, Colors.Lime);
        await WaitForPreviewAsync(unused, Colors.Lime);
        DrainRenders();

        Assert.That((outerRenders.Count, innerRenders.Count), Is.EqualTo((0, 0)));
    }

    [AvaloniaTest]
    public async Task Edits_render_an_outer_scene_that_is_not_on_screen_once_when_it_is_shown()
    {
        (Project project, EditViewModel outer) = await OpenOuterSceneAsync(frameCache: false);
        (EditViewModel inner, SolidColorBrush fill) = OpenFilledScene(project, "inner", Colors.Red);
        AddElement(outer.Scene, CreateSceneDrawable(inner.Scene), s_nestedRange);
        await ShowAsync(outer, Colors.Red);
        TestShell.Editor.ActivateTabItem(inner.Scene);
        DrainRenders();
        using var renders = new RenderCounter(outer);

        foreach (Color color in (Color[])[Colors.Blue, Colors.Red, Colors.Lime])
        {
            Edit(inner, fill, color);
            await WaitForPreviewAsync(inner, color);
            DrainRenders();
        }

        Assert.That(renders.Count, Is.Zero);

        TestShell.Editor.ActivateTabItem(outer.Scene);
        await WaitForPreviewAsync(outer, Colors.Lime);
        DrainRenders();
        Assert.That(renders.Count, Is.EqualTo(1));

        // Nothing was edited since.
        TestShell.Editor.ActivateTabItem(inner.Scene);
        TestShell.Editor.ActivateTabItem(outer.Scene);
        DrainRenders();
        Assert.That(renders.Count, Is.EqualTo(1));
    }

    // The comparison draws a copy of the scene and of the scenes in it, which an edit takes anew.
    [AvaloniaTest]
    public async Task An_edit_shows_in_the_preview_while_an_effect_is_compared()
    {
        (Project project, EditViewModel outer) = await OpenOuterSceneAsync(frameCache: false);
        (EditViewModel inner, SolidColorBrush fill) = OpenFilledScene(project, "inner", Colors.Red);
        SceneDrawable drawable = CreateSceneDrawable(inner.Scene);
        var effect = new Blur();
        drawable.FilterEffect.Value = effect;
        AddElement(outer.Scene, drawable, s_nestedRange);
        await ShowAsync(outer, Colors.Red);
        PlayerViewModel player = outer.Player;
        player.ToggleEffectComparison();
        Assert.That(((IEffectComparisonSelection)player).TryChooseComparisonEffect(effect), Is.True);
        await HeadlessTestHelpers.WaitUntilAsync(
            () => player.EffectComparisonImage.Value is not null,
            TimeSpan.FromSeconds(30),
            "The comparison does not show."
        );
        DrainRenders();

        Edit(inner, fill, Colors.Lime);

        await WaitForPreviewAsync(outer, Colors.Lime);
        player.ToggleEffectComparison();
    }

    [AvaloniaTest]
    public async Task A_cycle_present_on_the_first_draw_does_not_stall_the_paused_preview([Values] bool frameCache)
    {
        (Project project, EditViewModel outer) = await OpenOuterSceneAsync(frameCache);
        (EditViewModel inner, SolidColorBrush fill) = OpenFilledScene(project, "inner", Colors.Red);
        // Install both references before rendering either reference, as when opening already linked scenes.
        AddElement(outer.Scene, CreateSceneDrawable(inner.Scene), s_nestedRange);
        Element back = AddElement(inner.Scene, CreateSceneDrawable(outer.Scene), s_nestedRange, zIndex: 1);

        await ShowAsync(outer, Colors.Red);
        Assert.That(outer.Player.PreviewRenderError.Value, Is.Null);

        inner.Scene.Children.Remove(back);
        inner.HistoryManager.Commit();
        Edit(inner, fill, Colors.Lime);
        await WaitForPreviewAsync(outer, Colors.Lime);
        Assert.That(outer.Player.PreviewRenderError.Value, Is.Null);
    }

    // Two scenes that draw each other draw one copy of each. An edit shows in the preview and its renders end, and
    // edits keep showing once one of them is taken out.
    [AvaloniaTest]
    public async Task Edits_of_two_scenes_that_draw_each_other_end()
    {
        (Project project, EditViewModel outer) = await OpenOuterSceneAsync(frameCache: false);
        (EditViewModel inner, SolidColorBrush fill) = OpenFilledScene(project, "inner", Colors.Red);
        var counter = new EvaluationCounter();
        AddElement(inner.Scene, counter, new TimeRange(MediaTime.Zero, s_duration), zIndex: 1);
        AddElement(outer.Scene, CreateSceneDrawable(inner.Scene), s_nestedRange);
        await ShowAsync(outer, Colors.Red);

        Element back = AddElement(inner.Scene, CreateSceneDrawable(outer.Scene), s_nestedRange, zIndex: 2);
        inner.HistoryManager.Commit();
        Edit(inner, fill, Colors.Lime);

        await WaitForPreviewAsync(outer, Colors.Lime);
        DrainRenders();
        int evaluations = counter.Count;
        await Task.Delay(300);
        DrainRenders();
        Assert.Multiple(() =>
        {
            Assert.That(counter.Count, Is.EqualTo(evaluations), "The scenes keep rendering each other.");
            Assert.That(outer.Player.PreviewRenderError.Value, Is.Null);
            Assert.That(inner.Player.PreviewRenderError.Value, Is.Null);
        });

        inner.Scene.Children.Remove(back);
        inner.HistoryManager.Commit();
        Edit(inner, fill, Colors.Blue);
        await WaitForPreviewAsync(outer, Colors.Blue);
    }

    [AvaloniaTest]
    public async Task Seeking_back_after_an_expression_switch_refreshes_the_previously_referenced_scene(
        [Values] bool locked
    )
    {
        (Project project, EditViewModel outer) = await OpenOuterSceneAsync(frameCache: true);
        (EditViewModel first, SolidColorBrush fill) = OpenFilledScene(project, "first", Colors.Red);
        (EditViewModel second, _) = OpenFilledScene(project, "second", Colors.Blue);
        var drawable = new SceneDrawable
        {
            ReferencedScene = { Expression = new SwitchSceneAtOneSecond(first.Scene, second.Scene) },
        };
        AddElement(outer.Scene, drawable, s_nestedRange);
        // The test expression is not stored in the project. Keep this sample in memory.
        await ShowAsync(outer, Colors.Red);
        FrameCacheManager cache = outer.FrameCacheManager.Value;
        Assert.That(IsCached(cache, 0), Is.True);
        const int Outside = 3 * Rate;
        AddCachedFrame(cache, Outside, Colors.Blue);
        if (locked)
            cache.Lock(0, 1);

        IEditorClock clock = outer.GetRequiredService<IEditorClock>();
        using (var renders = new RenderCounter(outer))
        {
            int nestedEdits = 0;
            void CountEdit(object? sender, EventArgs args) => Interlocked.Increment(ref nestedEdits);
            outer.NestedSceneEdited += CountEdit;
            try
            {
                clock.Seek(MediaTime.FromSeconds(1.5));
                await WaitForPreviewAsync(outer, Colors.Blue);
                DrainRenders();
                Assert.Multiple(() =>
                {
                    Assert.That(renders.Count, Is.EqualTo(1), "only the seek should render a preview");
                    Assert.That(Volatile.Read(ref nestedEdits), Is.Zero, "a reference switch is not a scene edit");
                    Assert.That(IsCached(cache, 0), Is.False, "the old picture must be a cache miss, even when pinned");
                    if (locked)
                        Assert.That(cache.CalculateBlocks(0, 1).Single().IsLocked, Is.True);
                });
            }
            finally
            {
                outer.NestedSceneEdited -= CountEdit;
            }
        }

        Edit(first, fill, Colors.Lime);
        clock.Seek(MediaTime.Zero);
        await WaitForPreviewAsync(outer, Colors.Lime);
        Assert.That(IsCached(cache, Outside), Is.True, "a reference switch must not clear unrelated frames");
    }

    private sealed class SwitchSceneAtOneSecond(Scene first, Scene second) : IExpression<Scene?>
    {
        public string ExpressionString => "test scene switch";

        public bool Validate(out string? error)
        {
            error = null;
            return true;
        }

        public Scene Evaluate(ExpressionContext context) => context.Time < MediaTime.FromSeconds(1) ? first : second;
    }

    // Opens a project whose scene is the outer one, with nothing in it yet.
    private static async Task<(Project Project, EditViewModel Outer)> OpenOuterSceneAsync(bool frameCache)
    {
        TestGpu.RequireAnyDevice();
        EditorConfig.IsFrameCacheEnabled.Value = frameCache;
        (Project project, _, EditViewModel outer) = await TestShell.OpenNewSceneAsync(
            "nested-preview",
            Width,
            Height,
            frameRate: Rate,
            duration: s_duration
        );
        return (project, outer);
    }

    private static EditViewModel OpenScene(Project project, string name)
    {
        var scene = new Scene(Width, Height, name) { Duration = { Value = s_duration } };
        string directory = Path.Combine(Path.GetDirectoryName(project.Uri!.LocalPath)!, name);
        CoreSerializer.StoreToUri(scene, UriHelper.CreateFromPath(Path.Combine(directory, $"{name}.scene")));
        ProjectPersistence.AddItemAndPersist(project, scene);
        TestShell.Editor.ActivateTabItem(scene);
        HeadlessTestHelpers.Settle();
        return (EditViewModel)TestShell.Editor.SelectedTabItem.Value!.Context.Value;
    }

    // Opens a scene whose whole frame has one color.
    private static (EditViewModel Editor, SolidColorBrush Fill) OpenFilledScene(
        Project project,
        string name,
        Color color
    )
    {
        EditViewModel editor = OpenScene(project, name);
        return (editor, AddRectangle(editor.Scene, color, new TimeRange(MediaTime.Zero, s_duration)));
    }

    private static SolidColorBrush AddRectangle(Scene scene, Color color, TimeRange range, int zIndex = 0)
    {
        var fill = new SolidColorBrush(color);
        AddElement(
            scene,
            new RectShape
            {
                Width = { Value = Width },
                Height = { Value = Height },
                Fill = { Value = fill },
            },
            range,
            zIndex
        );
        return fill;
    }

    // As picking the scene in the property editor writes it.
    private static SceneDrawable CreateSceneDrawable(Scene scene) =>
        new() { ReferencedScene = { Expression = new ReferenceExpression<Scene?>(scene.Id.Value) } };

    private static NodeGraphDrawable CreateSceneGraph(Scene scene)
    {
        var drawable = new NodeGraphDrawable();
        GraphModel graph = drawable.Model.Value!;
        var node = new SceneNode();
        node.Object.Value.ReferencedScene.Expression = new ReferenceExpression<Scene?>(scene.Id.Value);
        var output = new OutputNode();
        graph.Nodes.AddRange([node, output]);
        graph.Connect(output.InputPort, node.Output);
        return drawable;
    }

    // Leave the commit to the caller when the test exercises edits through the history.
    private static Element AddElement(Scene scene, EngineObject obj, TimeRange range, int zIndex = 0)
    {
        var element = new Element
        {
            Start = { Value = range.Start },
            Length = { Value = range.Duration },
            ZIndex = { Value = zIndex },
        };
        element.AddObject(obj);
        scene.Children.Add(element);
        return element;
    }

    private static void Edit(EditViewModel editor, SolidColorBrush fill, Color color)
    {
        fill.Color.Value = color;
        editor.HistoryManager.Commit();
    }

    // Puts the editor on screen, with the frame under its playhead drawn as the scene is now.
    private static async Task ShowAsync(EditViewModel editor, Color color)
    {
        TestShell.Editor.ActivateTabItem(editor.Scene);
        editor.FrameCacheManager.Value.Clear();
        editor.Player.QueuePreviewRender();
        await WaitForPreviewAsync(editor, color);
        DrainRenders();
    }

    private static Task WaitForPreviewAsync(EditViewModel editor, Color color) =>
        HeadlessTestHelpers.WaitUntilAsync(
            () => ShownColor(editor) == color,
            TimeSpan.FromSeconds(30),
            $"The preview of {editor.Scene.Name.Value} does not show {color}."
        );

    // Finishes the renders that are queued, and the ones that they queue.
    private static void DrainRenders()
    {
        for (int i = 0; i < 3; i++)
            RenderThreadDrain.Drain(TimeSpan.FromSeconds(60));
    }

    // The color of the shown frame at a relative position, or null before the first frame.
    private static Color? ShownColor(EditViewModel editor, double x = 0.5, double y = 0.5)
    {
        using Ref<Bitmap>? image = editor.Player.PreviewImage.Value?.TryClone();
        if (image is null)
            return null;

        using Bitmap bgra = image.Value.Convert(BitmapColorType.Bgra8888, BitmapAlphaType.Premul);
        Span<byte> pixel = bgra.GetRow((int)(y * (bgra.Height - 1))).Slice((int)(x * (bgra.Width - 1)) * 4, 4);
        (int b, int g, int r) = (pixel[0], pixel[1], pixel[2]);
        return s_palette.MinBy(color => Math.Abs(color.R - r) + Math.Abs(color.G - g) + Math.Abs(color.B - b));
    }

    private static void AddCachedFrame(FrameCacheManager cache, int frame, Color color)
    {
        var bitmap = new Bitmap(Width, Height);
        bitmap.SKBitmap.Erase(new SkiaSharp.SKColor(color.R, color.G, color.B));
        using Ref<Bitmap> image = Ref<Bitmap>.Create(bitmap);
        cache.Add(frame, image);
    }

    private static bool IsCached(FrameCacheManager cache, int frame)
    {
        if (!cache.TryGet(frame, out Ref<Bitmap>? cached))
            return false;

        cached.Dispose();
        return true;
    }

    // Counts the frames that a paused preview draws.
    private sealed class RenderCounter : IDisposable
    {
        private readonly IDisposable _subscription;
        private int _count;

        public RenderCounter(EditViewModel editor) =>
            _subscription = editor.Player.AfterRendered.Subscribe(_ => Interlocked.Increment(ref _count));

        public int Count => Volatile.Read(ref _count);

        public void Dispose() => _subscription.Dispose();
    }
}

// Draws nothing. While closed, drawing it waits.
internal sealed partial class GatedDrawable : Drawable
{
    private readonly ManualResetEventSlim _open = new(true);
    private TaskCompletionSource _entered = new();

    // The task completes when a render arrives at the gate.
    public Task Close()
    {
        _entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _open.Reset();
        return _entered.Task;
    }

    public void Open() => _open.Set();

    private void Pass()
    {
        _entered.TrySetResult();
        _open.Wait(TimeSpan.FromSeconds(60));
    }

    public new partial class Resource
    {
        protected override Size MeasureCore(Size availableSize) => new(16, 16);

        protected override void OnDraw(GraphicsContext2D context) => RequireOriginal().Pass();
    }
}

// Draws nothing, and counts how often it is evaluated.
internal sealed partial class EvaluationCounter : Drawable
{
    private int _count;

    public int Count => Volatile.Read(ref _count);

    public new partial class Resource
    {
        partial void PostReconcile(EvaluationCounter obj, CompositionContext context) =>
            Interlocked.Increment(ref obj._count);

        protected override Size MeasureCore(Size availableSize) => new(16, 16);

        protected override void OnDraw(GraphicsContext2D context) { }
    }
}

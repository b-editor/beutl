using System.Reactive.Disposables;
using System.Reactive.Linq;

using Avalonia.Headless.NUnit;

using Beutl.Composition;
using Beutl.Editor.Components.TimelineTab.Models;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.Services;
using Beutl.Graphics;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Shapes;
using Beutl.Media;
using Beutl.Models;
using Beutl.ProjectSystem;
using Beutl.Testing.Headless;
using Beutl.ViewModels;

using Microsoft.Extensions.DependencyInjection;

namespace Beutl.HeadlessUITests;

// The setting that keeps frames as they are shown is off here, as it is at first.
[NonParallelizable]
[TestFixture]
public sealed class RenderAndPlayTests
{
    internal const int Rate = 10;
    // Too many to be rendered before a test does something meanwhile.
    private const int ManyFrames = 6000;
    private static readonly TimeSpan s_timeout = TestLimits.Hang;

    private Func<FrameStore>? _frameStore;

    // The frames stay in memory here; StoredFramesTests has them on the disk.
    [SetUp]
    public void SetUp() => (_frameStore, TestShell.Editor.FrameStoreFactory) = (TestShell.Editor.FrameStoreFactory, null);

    [TearDown]
    public void TearDown() => TestShell.Editor.FrameStoreFactory = _frameStore;

    [AvaloniaTest]
    public async Task Renders_the_selected_range_and_then_plays_it_and_returns_to_its_start()
    {
        EditViewModel editor = await OpenEditor(18);
        SelectRange(editor, 4, 9);
        IEditorClock clock = Seek(editor, 1);
        var shown = new List<int>();
        using IDisposable subscription = clock.CurrentTime.Skip(1).Subscribe(time => shown.Add(Frame(time)));
        bool hasPlayed = false;
        using IDisposable playback = editor.Player.IsPlaying.Where(static playing => playing).Subscribe(_ => hasPlayed = true);

        await editor.Player.RenderAndPlayAsync().WaitAsync(s_timeout);

        Assert.Multiple(() =>
        {
            Assert.That(GetKept(editor), Is.EqualTo(new[] { (4, 5) }));
            Assert.That(hasPlayed, Is.True);
            // Playback skips frames on a slow machine, also the last one.
            Assert.That(shown, Has.All.InRange(4, 8));
            Assert.That(Frame(clock.CurrentTime.Value), Is.EqualTo(4));
            Assert.That(editor.Player.IsPlaying.Value, Is.False);
        });
    }

    [AvaloniaTest]
    [TestCase(true, 5, 3)]
    [TestCase(false, 14, 4)]
    public async Task Without_a_range_it_renders_the_selected_elements_or_the_rest_of_the_scene(bool selects, int first, int length)
    {
        EditViewModel editor = await OpenEditor(18);
        Element element = await AddRectangle(editor, 5, 3);
        IEditorSelection selection = editor.GetRequiredService<IEditorSelection>();
        selection.Select(null);
        selection.SelectedElements.Clear();
        if (selects) selection.SelectedElements.Add(element);
        Seek(editor, 14);

        await editor.Player.RenderAndPlayAsync().WaitAsync(s_timeout);

        Assert.That(GetKept(editor), Is.EqualTo(new[] { (first, length) }));
    }

    [AvaloniaTest]
    public async Task With_the_loop_on_it_repeats_what_it_rendered()
    {
        EditViewModel editor = await OpenEditor(18);
        editor.GetRequiredService<IEditorSelection>().SelectedElements.Replace([await AddRectangle(editor, 5, 3)]);
        IEditorClock clock = Seek(editor, 1);
        editor.Player.IsLoopEnabled.Value = true;
        var shown = new List<int>();
        using IDisposable subscription = clock.CurrentTime.Skip(1).Subscribe(time => shown.Add(Frame(time)));
        try
        {
            await editor.Player.RenderAndPlayAsync().WaitAsync(s_timeout);
            await HeadlessTestHelpers.WaitUntilAsync(() => shown.Count(static frame => frame == 5) >= 3, s_timeout, pump: false);
            Assert.That(shown, Has.All.InRange(5, 7));
        }
        finally
        {
            await editor.Player.Pause();
        }
    }

    [AvaloniaTest]
    public async Task An_edit_ends_the_rendering_without_playing_and_what_is_ready_stays()
    {
        EditViewModel editor = await OpenEditor(ManyFrames);
        Seek(editor, 0);
        using IDisposable noPlayback = editor.Player.IsPlaying.Where(static playing => playing)
            .Subscribe(_ => Assert.Fail("An edit must not be followed by playback."));
        Task run = await StartAndWaitForFrames(editor);

        await AddRectangle(editor, ManyFrames - 10, 5);
        await run.WaitAsync(s_timeout);

        Assert.Multiple(() =>
        {
            Assert.That(editor.FrameCacheManager.Value.Contains(0), Is.True);
            Assert.That(editor.FrameCacheManager.Value.CountMissing(0, ManyFrames), Is.GreaterThan(0));
            Assert.That(editor.Player.IsRendering, Is.False);
            Assert.That(editor.Player.Rendering.Value, Is.Null);
        });
    }

    [AvaloniaTest]
    public async Task Playing_during_the_rendering_plays_what_is_ready()
    {
        EditViewModel editor = await OpenEditor(ManyFrames);
        IEditorClock clock = Seek(editor, 0);
        Task run = await StartAndWaitForFrames(editor);

        var shown = new List<int>();
        using (clock.CurrentTime.Skip(1).Subscribe(time => shown.Add(Frame(time))))
        {
            await editor.Player.PlayPause.ExecuteAsync();
            // To its end it would take as long as the scene at worst.
            await HeadlessTestHelpers.WaitUntilAsync(() => shown.Count > 0, s_timeout, pump: false);
            await editor.Player.Pause();
        }

        int ready = ManyFrames - editor.FrameCacheManager.Value.CountMissing(0, ManyFrames);
        await run.WaitAsync(s_timeout);
        Assert.Multiple(() =>
        {
            Assert.That(shown, Has.All.LessThan(ready));
            Assert.That(ready, Is.LessThan(ManyFrames));
        });
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task When_memory_is_full_the_start_of_the_range_stays_and_plays(bool hasPartsReady)
    {
        EditViewModel editor = await OpenEditor(18);
        FrameCacheManager cache = editor.FrameCacheManager.Value;
        FrameCacheBudget budget = editor.EditorService.FrameCacheBudget;
        long size = budget.MaxSize;
        try
        {
            SelectRange(editor, 14, 15);
            await editor.Player.RenderAndPlayAsync().WaitAsync(s_timeout);
            long frame = cache.CalculateByteCount(14, 15);
            Assert.That(frame, Is.GreaterThan(0));
            budget.MaxSize = (frame * 5) + (frame / 2);
            if (hasPartsReady)
            {
                // They fill the memory. The part at the end goes for what is missing before it, and the one at the start stays.
                foreach ((int first, int end) in new[] { (2, 4), (9, 12) })
                {
                    SelectRange(editor, first, end);
                    await editor.Player.RenderAndPlayAsync().WaitAsync(s_timeout);
                }

                Assert.That(GetKept(editor), Is.EqualTo(new[] { (2, 2), (9, 3) }));
            }

            var limits = new List<(MediaTime Limit, int Done)>();
            using IDisposable subscription = editor.Player.Rendering
                .Subscribe(status =>
                {
                    if (status?.Limit is { } limit) limits.Add((limit, status.Done));
                });

            SelectRange(editor, 2, 12);
            await editor.Player.RenderAndPlayAsync().WaitAsync(s_timeout);

            Assert.Multiple(() =>
            {
                Assert.That(GetKept(editor), Is.EqualTo(new[] { (2, 5) }), "A frame of another place makes room first.");
                Assert.That(limits, Is.EqualTo(new[] { (Time(7), 5) }));
            });

            await editor.Player.RenderAndPlayAsync().WaitAsync(s_timeout);

            Assert.Multiple(() =>
            {
                Assert.That(GetKept(editor), Is.EqualTo(new[] { (2, 5) }), "A second time must not push out a frame that was ready.");
                Assert.That(limits, Is.EqualTo(new[] { (Time(7), 5), (Time(7), 5) }));
            });
        }
        finally
        {
            budget.MaxSize = size;
        }
    }

    [AvaloniaTest]
    public async Task Frames_that_go_during_the_rendering_are_rendered_again()
    {
        EditViewModel editor = await OpenEditor(18);
        await AddProbe(editor, 18);
        SelectRange(editor, 0, 12);
        using (RenderedFrameProbe.OnFrame(frame =>
        {
            if (frame == 9) editor.FrameCacheManager.Value.DeleteRange(0, 3);
        }))
        {
            await editor.Player.RenderAndPlayAsync().WaitAsync(s_timeout);
        }

        Assert.That(GetKept(editor), Is.EqualTo(new[] { (0, 12) }));
    }

    [AvaloniaTest]
    public async Task A_frame_that_fails_after_the_rendering_was_canceled_leaves_the_playhead()
    {
        EditViewModel editor = await OpenEditor(18);
        await AddProbe(editor, 18);
        IEditorClock clock = Seek(editor, 0);
        bool isCanceled = false;
        using (RenderedFrameProbe.OnFrame(frame =>
        {
            if (frame != 5 || !editor.Player.TryCancelRendering()) return;
            isCanceled = true;
            throw new InvalidOperationException("The frame fails.");
        }))
        {
            await editor.Player.RenderAndPlayAsync().WaitAsync(s_timeout);
        }

        Assert.Multiple(() =>
        {
            Assert.That(isCanceled, Is.True);
            Assert.That(Frame(clock.CurrentTime.Value), Is.Zero);
        });
    }

    [AvaloniaTest]
    public async Task Playing_what_is_ready_can_be_canceled_until_it_plays()
    {
        EditViewModel editor = await OpenEditor(ManyFrames);
        Seek(editor, 0);
        using IDisposable noPlayback = editor.Player.IsPlaying.Where(static playing => playing)
            .Subscribe(_ => Assert.Fail("It must not play after it was canceled."));
        Task run = await StartAndWaitForFrames(editor);

        Task play = editor.Player.PlayPause.ExecuteAsync();
        Assert.That(editor.Player.TryCancelRendering(), Is.True);

        await Task.WhenAll(play, run).WaitAsync(s_timeout);
        Assert.That(editor.Player.IsRendering, Is.False);
    }

    [AvaloniaTest]
    public async Task It_takes_the_preview_back_from_a_review()
    {
        EditViewModel editor = await OpenEditor(18);
        SelectRange(editor, 4, 9);
        PlayerViewModel player = editor.Player;
        player.BeginReview(new(static () => { }, player.EndReview, static () => { }));

        await player.RenderAndPlayAsync().WaitAsync(s_timeout);

        Assert.Multiple(() =>
        {
            Assert.That(player.IsReviewing.Value, Is.False);
            Assert.That(GetKept(editor), Is.EqualTo(new[] { (4, 5) }));
        });
    }

    private static async Task<Task> StartAndWaitForFrames(EditViewModel editor)
    {
        Task run = editor.Player.RenderAndPlayAsync();
        await HeadlessTestHelpers.WaitUntilAsync(
            () => editor.FrameCacheManager.Value.CountMissing(0, ManyFrames) <= ManyFrames - 5, s_timeout, pump: false);
        Assert.That(editor.Player.IsRendering, Is.True);
        return run;
    }

    private static (int Start, int Length)[] GetKept(EditViewModel editor)
        => [.. editor.FrameCacheManager.Value.CalculateBlocks().Select(static block => (block.Start, block.Length))];

    private static void SelectRange(EditViewModel editor, int first, int end)
        => editor.FindToolTab<TimelineTabViewModel>()!.FrameSelection.Value = new FrameSelectionRange(Time(first), Time(end));

    private static IEditorClock Seek(EditViewModel editor, int frame)
    {
        IEditorClock clock = editor.GetRequiredService<IEditorClock>();
        clock.Seek(Time(frame));
        RenderThreadDrain.Drain(s_timeout);
        return clock;
    }

    private static MediaTime Time(int frame) => MediaTime.FromFrames(frame, new Rational(Rate));

    private static int Frame(MediaTime time) => (int)time.ToFrame(new Rational(Rate), MidpointRounding.AwayFromZero);

    private static async Task<Element> AddRectangle(EditViewModel editor, int first, int length)
    {
        Element[] before = [.. editor.Scene.Children];
        await TestShell.AddElementAsync(editor, static () => new RectShape(), Time(first), Time(length), layer: 0);
        return editor.Scene.Children.Except(before).Single();
    }

    internal static async Task AddProbe(EditViewModel editor, int length)
    {
        await TestShell.AddElementAsync(editor, static () => new RenderedFrameProbe(), Time(0), Time(length), layer: 0);
        RenderThreadDrain.Drain(s_timeout);
    }

    private static async Task<EditViewModel> OpenEditor(int frameCount)
    {
        TestGpu.RequireAnyDevice();
        (_, _, EditViewModel editor) = await TestShell.OpenNewSceneAsync("render-and-play", 64, 36,
            frameRate: Rate, sampleRate: 48000, duration: Time(frameCount));
        RenderThreadDrain.Drain(s_timeout);
        Assert.That(editor.FrameCacheManager.Value.IsEnabled, Is.False);
        return editor;
    }
}

// Tells on the render thread which frame is about to be rendered.
internal sealed partial class RenderedFrameProbe : Drawable
{
    private static Action<int>? s_onFrame;

    public static IDisposable OnFrame(Action<int> action)
    {
        Assert.That(Interlocked.CompareExchange(ref s_onFrame, action, null), Is.Null);
        return Disposable.Create(static () => Volatile.Write(ref s_onFrame, null));
    }

    public new partial class Resource
    {
        partial void PostReconcile(RenderedFrameProbe obj, CompositionContext context)
            => Volatile.Read(ref s_onFrame)?.Invoke((int)context.Time.ToFrame(new Rational(RenderAndPlayTests.Rate), MidpointRounding.AwayFromZero));

        protected override Size MeasureCore(Size availableSize) => Size.Empty;

        protected override void OnDraw(GraphicsContext2D context)
        {
        }
    }
}

using System.Reactive.Linq;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Beutl.Configuration;
using Beutl.Editor.Services;
using Beutl.Graphics.Shapes;
using Beutl.Media;
using Beutl.Media.Source;
using Beutl.Models;
using Beutl.ProjectSystem;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Button = Avalonia.Controls.Button;
using Point = Avalonia.Point;
using Window = Avalonia.Controls.Window;

namespace Beutl.HeadlessUITests;

// The parts that playback skipped frames of are rendered while the user does nothing.
[NonParallelizable]
[TestFixture]
public sealed class IdleRenderingTests
{
    private const int Rate = RenderAndPlayTests.Rate;
    // Too many to be rendered before a test does something meanwhile.
    private const int ManyFrames = 6000;
    private static readonly TimeSpan s_timeout = TestLimits.Hang;

    private static EditorConfig Config => TestShell.Configuration.EditorConfig;

    private Func<FrameStore>? _frameStore;

    // The frames stay in memory here; StoredFramesTests has them on the disk.
    [SetUp]
    public void SetUp() => (_frameStore, TestShell.Editor.FrameStoreFactory) = (TestShell.Editor.FrameStoreFactory, null);

    // The editor that a test leaves would hear the input of later ones.
    [TearDown]
    public async Task TearDown()
    {
        await TestReset.ResetShellAsync();
        Config.RenderSkippedParts.Value = true;
        TestShell.Editor.FrameStoreFactory = _frameStore;
    }

    [AvaloniaTest]
    public async Task What_playback_skipped_is_rendered_and_plays_from_the_cache_the_next_time()
    {
        EditViewModel editor = await OpenEditor(20);
        await RenderAndPlayTests.AddProbe(editor, 20);
        PlayerViewModel player = editor.Player;
        int slow = 0;
        using (RenderedFrameProbe.OnFrame(frame =>
        {
            if (frame is < 5 or >= 15) return;
            // Longer than playback can wait for.
            Interlocked.Increment(ref slow);
            Thread.Sleep(3 * 1000 / Rate);
        }))
        {
            player.Play();
            await UntilStopped(player);
            (int Start, int End)[] skipped = player.SkippedFrames.GetRanges();
            Assert.That(skipped, Is.Not.Empty);

            await Until(() => skipped.All(range => editor.FrameCacheManager.Value.CountMissing(range.Start, Math.Min(range.End, 20)) == 0));
            int drawn = Volatile.Read(ref slow);
            player.Play();
            await UntilStopped(player);

            Assert.That(Volatile.Read(ref slow) - drawn, Is.LessThan(drawn), "The parts that are ready are not rendered again.");
        }
    }

    [AvaloniaTest]
    public async Task The_playhead_and_the_shown_picture_stay()
    {
        EditViewModel editor = await OpenEditor(20);
        IEditorClock clock = Seek(editor, 2);
        MarkSkipped(editor, 5, 15);
        await Until(() => editor.Player.PreviewImage.Value is not null);
        Ref<Bitmap>? shown = editor.Player.PreviewImage.Value;
        var times = new List<MediaTime>();
        using IDisposable subscription = clock.CurrentTime.Skip(1).Subscribe(times.Add);

        editor.Player.Rest();
        await Until(() => editor.FrameCacheManager.Value.CountMissing(5, 15) == 0 && !editor.Player.IsIdleRendering);

        Assert.Multiple(() =>
        {
            Assert.That(times, Is.Empty);
            Assert.That(editor.Player.PreviewImage.Value, Is.SameAs(shown));
            Assert.That(editor.FrameCacheManager.Value.CalculateBlocks().Select(static block => (block.Start, block.Length)), Is.EqualTo(new[] { (5, 10) }));
        });
    }

    [AvaloniaTest]
    public async Task Input_ends_it_and_it_goes_on_after_a_rest()
    {
        EditViewModel editor = await OpenEditor(ManyFrames);
        FrameCacheManager cache = editor.FrameCacheManager.Value;
        MarkSkipped(editor, 0, ManyFrames);
        editor.Player.Rest();
        await Until(() => cache.CountMissing(0, ManyFrames) < ManyFrames);

        // Long enough to see that nothing goes on meanwhile.
        editor.Player.RestTime = s_timeout;
        new Button().RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.A });
        Assert.That(editor.Player.IsIdleRendering, Is.False);
        await editor.Player.IdleTask.WaitAsync(s_timeout);
        int missing = cache.CountMissing(0, ManyFrames);
        Assert.That(missing, Is.GreaterThan(0));

        editor.Player.RestTime = TimeSpan.Zero;
        editor.Player.Rest();
        await Until(() => cache.CountMissing(0, ManyFrames) < missing);
    }

    [AvaloniaTest]
    [TestCase(true)]
    [TestCase(false)]
    public async Task What_an_edit_changed_is_rendered_again_unless_it_is_light(bool isHeavy)
    {
        EditViewModel editor = await OpenEditor(20);
        await RenderAndPlayTests.AddProbe(editor, 20);
        FrameCacheManager cache = editor.FrameCacheManager.Value;
        MarkSkipped(editor, 0, 10);
        using (RenderedFrameProbe.OnFrame(_ => Thread.Sleep(isHeavy ? 1000 / Rate : 0)))
        {
            editor.Player.Rest();
            await Until(() => cache.CountMissing(0, 10) == 0 && !editor.Player.IsIdleRendering);
            Assert.That(editor.Player.SkippedFrames.IsEmpty, Is.EqualTo(!isHeavy));

            await TestShell.AddElementAsync(editor, static () => new RectShape(), Time(5), Time(3), layer: 1);

            if (isHeavy)
                await Until(() => cache.CountMissing(0, 10) == 0);
            else
                Assert.That(cache.CountMissing(0, 10), Is.EqualTo(3));
        }
    }

    [AvaloniaTest]
    public async Task Nothing_is_rendered_ahead_with_the_setting_off_or_without_a_skipped_part()
    {
        EditViewModel editor = await OpenEditor(20);
        editor.Player.Rest();
        Assert.That(editor.Player.IsResting, Is.False);

        Config.RenderSkippedParts.Value = false;
        MarkSkipped(editor, 0, 10);
        editor.Player.Rest();
        Assert.That(editor.Player.IsResting, Is.False);

        Config.RenderSkippedParts.Value = true;
        await Until(() => editor.FrameCacheManager.Value.CountMissing(0, 10) == 0);
    }

    [AvaloniaTest]
    public async Task Another_frame_rate_forgets_the_parts()
    {
        EditViewModel editor = await OpenEditor(20);
        MarkSkipped(editor, 0, 10);

        editor.Scene.FrameRate.Value = new Rational(Rate * 2);

        await Until(() => editor.Player.SkippedFrames.IsEmpty);
    }

    [AvaloniaTest]
    public async Task Playback_ends_it()
    {
        EditViewModel editor = await OpenEditor(ManyFrames);
        MarkSkipped(editor, 100, ManyFrames);
        editor.Player.Rest();
        await Until(() => editor.Player.IsIdleRendering);

        editor.Player.Play();

        Assert.That(editor.Player.IsIdleRendering, Is.False);
        await editor.Player.Pause();
    }

    [AvaloniaTest]
    public async Task A_button_that_is_held_down_puts_it_off()
    {
        EditViewModel editor = await OpenEditor(20);
        FrameCacheManager cache = editor.FrameCacheManager.Value;
        var window = new Window { Width = 100, Height = 100, Background = Avalonia.Media.Brushes.White };
        window.Show();
        try
        {
            window.MouseDown(new Point(50, 50), MouseButton.Left);
            MarkSkipped(editor, 0, 10);
            editor.Player.Rest();
            HeadlessTestHelpers.Render(3);
            Assert.That((editor.Player.IsIdleRendering, editor.Player.IsResting), Is.EqualTo((false, true)));

            window.MouseUp(new Point(50, 50), MouseButton.Left);
            await Until(() => cache.CountMissing(0, 10) == 0);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task An_export_ends_it_and_it_goes_on_afterwards()
    {
        EditViewModel editor = await OpenEditor(ManyFrames);
        FrameCacheManager cache = editor.FrameCacheManager.Value;
        MarkSkipped(editor, 0, ManyFrames);
        editor.Player.Rest();
        await Until(() => editor.Player.IsIdleRendering);

        int missing;
        // As one that an agent starts, without any input.
        using (editor.EditorService.TrackRunningOutputOfAnyProject(new TestRunningOutput("launch.mp4")))
        {
            Assert.That(editor.Player.IsIdleRendering, Is.False);
            await editor.Player.IdleTask.WaitAsync(s_timeout);
            missing = cache.CountMissing(0, ManyFrames);
            Assert.That(missing, Is.GreaterThan(0));
        }

        await Until(() => cache.CountMissing(0, ManyFrames) < missing);
    }

    [AvaloniaTest]
    public async Task It_stops_where_memory_is_full_and_leaves_what_was_rendered_on_request()
    {
        EditViewModel editor = await OpenEditor(20);
        FrameCacheManager cache = editor.FrameCacheManager.Value;
        FrameCacheBudget budget = editor.EditorService.FrameCacheBudget;
        long size = budget.MaxSize;
        try
        {
            MarkSkipped(editor, 0, 5);
            editor.Player.Rest();
            await Until(() => cache.CountMissing(0, 5) == 0 && !editor.Player.IsIdleRendering);
            long frame = cache.CalculateByteCount(0, 1);
            budget.MaxSize = (frame * 7) + (frame / 2);

            MarkSkipped(editor, 10, 20);
            editor.Player.Rest();
            await Until(() => cache.CountMissing(10, 20) == 8 && !editor.Player.IsIdleRendering);

            Assert.That(cache.CalculateBlocks().Select(static block => (block.Start, block.Length)), Is.EqualTo(new[] { (0, 5), (10, 2) }));
        }
        finally
        {
            budget.MaxSize = size;
        }
    }

    private static void MarkSkipped(EditViewModel editor, int start, int end)
    {
        for (int frame = start; frame < end; frame++)
            editor.Player.SkippedFrames.Add(frame);
    }

    private static Task Until(Func<bool> condition) => HeadlessTestHelpers.WaitUntilAsync(condition, s_timeout, pump: false);

    private static Task UntilStopped(PlayerViewModel player) => Until(() => !player.IsPlaybackActive);

    private static IEditorClock Seek(EditViewModel editor, int frame)
    {
        IEditorClock clock = editor.GetRequiredService<IEditorClock>();
        clock.Seek(Time(frame));
        RenderThreadDrain.Drain(s_timeout);
        return clock;
    }

    private static MediaTime Time(int frame) => MediaTime.FromFrames(frame, new Rational(Rate));

    private static async Task<EditViewModel> OpenEditor(int frameCount)
    {
        TestGpu.RequireAnyDevice();
        (_, _, EditViewModel editor) = await TestShell.OpenNewSceneAsync("idle-rendering", 64, 36,
            frameRate: Rate, sampleRate: 48000, duration: Time(frameCount));
        RenderThreadDrain.Drain(s_timeout);
        editor.Player.RestTime = TimeSpan.Zero;
        editor.Player.SkippedFrames.BeginPlayback(new Rational(Rate));
        return editor;
    }
}

using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.VisualTree;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Shapes;
using Beutl.Language;
using Beutl.Media;
using Beutl.Models;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.Views;
using Reactive.Bindings;
using Step = Beutl.Models.PlaybackResolutionSteps.Step;
using TextBlock = Avalonia.Controls.TextBlock;

namespace Beutl.HeadlessUITests;

// Playback with the automatic resolution. What a frame takes is made up, so that the speed of the machine does not matter.
[TestFixture]
[NonParallelizable]
public class PlaybackResolutionTests
{
    private const int Rate = 30;

    [TearDown]
    public Task TearDown() => TestReset.ResetShellAsync();

    [AvaloniaTest]
    public async Task Frames_at_a_lower_step_are_smaller_and_not_kept()
    {
        EditViewModel editor = await OpenAsync();
        FrameCacheManager cache = editor.FrameCacheManager.Value;
        cache.IsEnabled = true;
        cache.Clear();
        // Only fewer samples are fast enough.
        using var resolution = new PlaybackResolution { Measured = static step => (Milliseconds(step.MaxTimeSamples is null ? 90 : 5), 0) };

        List<(int Frame, Step? Step, int Width)> frames = await PlayAsync(editor, resolution, count: 30);

        Assert.Multiple(() =>
        {
            Assert.That(frames.Select(static frame => frame.Frame), Is.EqualTo(Enumerable.Range(0, 30)));
            Assert.That(frames.Select(static frame => frame.Step).Distinct(),
                Is.EqualTo(new Step?[] { null, new Step(0.5f), new Step(0.25f, 4) }), "A step that brings nothing leads to the last one.");
            Assert.That(frames.Select(static frame => frame.Width).Distinct(), Is.EqualTo(new[] { 320, 160, 80 }));
            Assert.That(editor.Renderer.Value.Compositor.MaxTimeSamples, Is.Null, "A paused frame takes all samples.");
        });

        int firstLowered = frames.FindIndex(static frame => frame.Step is not null);
        await HeadlessTestHelpers.WaitUntilAsync(() => cache.CalculateByteCount(firstLowered - 1, firstLowered) > 0);
        Assert.That(cache.CalculateByteCount(firstLowered, 30), Is.Zero);
        (int start, int end) = editor.Player.SkippedFrames.GetRanges()[0];
        Assert.That((start, end >= 30), Is.EqualTo((0, true)), "The part is rendered as the preview shows it while nothing else goes on.");
    }

    // The window shows the scene to somebody else.
    [AvaloniaTest]
    public async Task Stays_at_the_resolution_of_the_preview_while_the_scene_is_presented()
    {
        EditViewModel editor = await OpenAsync();
        using var resolution = new PlaybackResolution { Measured = static _ => (Milliseconds(90), 0) };
        editor.Player.SetPresentationFrameSize(new Beutl.Graphics.Size(320, 180));

        List<(int Frame, Step? Step, int Width)> frames = await PlayAsync(editor, resolution, count: 12);

        Assert.That(frames.Select(static frame => frame.Width).Distinct(), Is.EqualTo(new[] { 320 }));
    }

    [AvaloniaTest]
    [TestCase(RenderScale.FitToPreviewer, true)]
    [TestCase(RenderScale.Full, false)]
    public async Task The_box_tells_the_resolution_in_use_until_playback_stops(RenderScale chosen, bool lowers)
    {
        EditViewModel editor = await OpenAsync();
        PlayerViewModel player = editor.Player;
        var view = new PlayerView { DataContext = player };
        var window = new Window { Content = view, Width = 900, Height = 600 };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(3);
            editor.PreviewScale.Value = chosen;
            HeadlessTestHelpers.Settle();
            HeadlessTestHelpers.Render(2);
            double width = view.resolutionComboBox.Bounds.Width;
            int asked = 0;
            player.PlaybackMeasured = step =>
            {
                Interlocked.Increment(ref asked);
                return (Milliseconds(step.Scale > 0.25f ? 90 * step.Scale : 5), 0);
            };

            player.Play();
            if (lowers)
            {
                await HeadlessTestHelpers.WaitUntilAsync(() => player.LoweredPlaybackStep.Value is { Scale: 0.25f });
                HeadlessTestHelpers.Render(2);
                Assert.Multiple(() =>
                {
                    Assert.That(Shown(view), Is.EqualTo("1/4"));
                    Assert.That(ToolTip.GetTip(view.resolutionComboBox), Is.EqualTo(Strings.RenderScale_Lowered_Tip));
                    Assert.That(view.resolutionComboBox.Bounds.Width, Is.EqualTo(width));
                    Assert.That(player.PreviewImage.Value!.Value.Width, Is.LessThan(editor.Renderer.Value.DeviceSize.Width));
                });
            }
            else
            {
                MediaTime later = MediaTime.FromFrames(10, new Rational(Rate));
                await HeadlessTestHelpers.WaitUntilAsync(() => editor.Player.CurrentFrame.Value >= later);
                Assert.That(asked, Is.Zero, "The other choices are never lowered.");
            }

            await player.Pause();
            await HeadlessTestHelpers.WaitUntilAsync(
                () => player.PreviewImage.Value?.Value.Width == editor.Renderer.Value.DeviceSize.Width);
            HeadlessTestHelpers.Render(2);
            Assert.Multiple(() =>
            {
                Assert.That(Shown(view), Is.EqualTo(chosen == RenderScale.Full ? Strings.RenderScale_Full : Strings.RenderScale_Auto));
                Assert.That(ToolTip.GetTip(view.resolutionComboBox), Is.EqualTo(Strings.PreviewRenderQuality));
            });
        }
        finally
        {
            await player.Pause();
            window.Close();
        }
    }

    private static TimeSpan Milliseconds(double value) => TimeSpan.FromMilliseconds(value);

    // The text that one sees in the box.
    private static string? Shown(PlayerView view)
        => view.resolutionComboBox.GetVisualDescendants().OfType<TextBlock>()
            .Single(static text => text is { IsEffectivelyVisible: true, Opacity: > 0, Text: { Length: > 0 } }).Text;

    private static async Task<List<(int Frame, Step? Step, int Width)>> PlayAsync(EditViewModel editor, PlaybackResolution resolution, int count)
    {
        using var isPlaying = new ReactivePropertySlim<bool>(true);
        using var player = new BufferedPlayer(editor, isPlaying, new Rational(Rate), CancellationToken.None, resolution: resolution);
        var frames = new List<(int, Step?, int)>();
        try
        {
            player.Start(new PlaybackRange(0, count));
            while (frames.Count < count)
            {
                await HeadlessTestHelpers.WaitUntilAsync(() => player.QueuedFrames > 0);
                if (!player.TryDequeue(out BufferedPlayer.Frame frame)) continue;
                using (frame) frames.Add((frame.Time, frame.LoweredTo, frame.Bitmap.Value.Width));
            }
        }
        finally
        {
            isPlaying.Value = false;
            await HeadlessTestHelpers.WaitUntilAsync(() => player.ProducerStopped, pump: false);
        }

        return frames;
    }

    private static async Task<EditViewModel> OpenAsync()
    {
        TestGpu.RequireAnyDevice();
        var (_, _, editor) = await TestShell.OpenNewSceneAsync("playback-resolution", 320, 180, duration: MediaTime.FromSeconds(30));
        await TestShell.AddElementAsync(editor, static () => new RectShape
        {
            Width = { Value = 80 },
            Height = { Value = 80 },
            Fill = { Value = new SolidColorBrush(Colors.White) },
            FilterEffect = { Value = new MotionBlur() },
        }, MediaTime.Zero, MediaTime.FromSeconds(30));
        return editor;
    }
}

using System.Globalization;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using Avalonia.Headless.NUnit;
using Beutl.Editor;
using Beutl.Editor.Services;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Shapes;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Pixel;
using Beutl.Models;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.HeadlessUITests;

// Export and the preview draw the same element on every frame, also when the times were read back from a file and fall
// up to a tick short of their frames (#2885).
[TestFixture]
public sealed class ExportPreviewFrameParityTests
{
    private static readonly string[] s_rates = ["30", "30000/1001"];
    private static readonly Color[] s_colors = [Colors.Red, Colors.Lime, Colors.Blue];

    [AvaloniaTest]
    public async Task Saved_frame_matches_the_preview_at_a_cut(
        [ValueSource(nameof(s_rates))] string rateText, [Values(2.3, 2.5, 2.7, 3.0)] double position)
    {
        TestGpu.RequireAnyDevice();
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("save-frame-cut", 16, 16);
        Rational rate = Rational.Parse(rateText, CultureInfo.InvariantCulture);
        editor.Scene.FrameRate.Value = rate;
        MediaTime cut = MediaTime.FromFrames(3, rate);
        await AddRectAsync(editor, Colors.Red, MediaTime.Zero, cut);
        await AddRectAsync(editor, Colors.Lime, cut, cut);
        var playhead = new MediaTime((long)Math.Round(MediaTime.FromFrames(1, rate).Flicks * position));

        int preview = await PreviewAsync(editor, playhead);
        using Bitmap saved = await editor.Player.DrawFrameAtScale(1f);

        Assert.Multiple(() =>
        {
            Assert.That(preview, Is.EqualTo(position < 2.5 ? 0 : 1));
            Assert.That(Center(saved), Is.EqualTo(preview));
            Assert.That(editor.Player.CurrentFrame.Value, Is.EqualTo(playhead));
        });
    }

    [AvaloniaTest]
    public async Task Export_and_preview_draw_the_same_element_on_each_frame([ValueSource(nameof(s_rates))] string rateText)
    {
        TestGpu.RequireAnyDevice();
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("frame-parity", 16, 16);
        Scene scene = editor.Scene;
        scene.FrameRate.Value = Rational.Parse(rateText, CultureInfo.InvariantCulture);
        Rational rate = scene.GetFrameRate();
        scene.Duration.Value = ThroughFile(new Element { Length = { Value = MediaTime.FromFrames(9, rate) } }).Length.Value;
        var starts = new List<MediaTime>();
        for (int i = 0; i < s_colors.Length; i++)
        {
            Element saved = ThroughFile(new Element
            {
                Start = { Value = MediaTime.FromFrames(3 * i, rate) },
                Length = { Value = MediaTime.FromFrames(3, rate) },
            });
            await AddRectAsync(editor, s_colors[i], saved.Start.Value, saved.Length.Value);
            starts.Add(saved.Start.Value);
        }

        List<int> exported = await ExportAsync(scene, rate);

        var previewed = new List<int>();
        for (int frame = 0; frame < exported.Count; frame++)
        {
            // A frame where an element begins is reached on the element's start, as snapping to it does.
            previewed.Add(await PreviewAsync(editor, frame % 3 == 0 ? starts[frame / 3] : MediaTime.FromFrames(frame, rate)));
        }

        Assert.Multiple(() =>
        {
            Assert.That(exported, Is.EqualTo(Enumerable.Range(0, 9).Select(frame => frame / 3)));
            Assert.That(previewed, Is.EqualTo(exported));
        });
    }

    // A scene that starts between two frames is exported from the frame the preview begins at, so each cut lands on the
    // same frame in both (#6258). A 30 fps scene exported at 60 draws each of its frames twice.
    [AvaloniaTest]
    [TestCase("30", 1.7, 1)]
    [TestCase("30", 1.5, 1)]
    [TestCase("30000/1001", 1.7, 1)]
    [TestCase("30000/1001", 1.5, 1)]
    [TestCase("30", 1.7, 2)]
    public async Task Export_and_preview_draw_the_same_frames_of_a_scene_that_starts_between_frames(
        string rateText, double startInFrames, int exportedPerFrame)
    {
        TestGpu.RequireAnyDevice();
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("frame-parity-start", 16, 16);
        Scene scene = editor.Scene;
        scene.FrameRate.Value = Rational.Parse(rateText, CultureInfo.InvariantCulture);
        Rational rate = scene.GetFrameRate();
        for (int i = 0; i < s_colors.Length; i++)
            await AddRectAsync(editor, s_colors[i], MediaTime.FromFrames(3 * i, rate), MediaTime.FromFrames(3, rate));

        var start = new MediaTime((long)Math.Round(MediaTime.FromFrames(1, rate).Flicks * startInFrames));
        scene.Start.Value = start;
        scene.Duration.Value = MediaTime.FromFrames(9, rate) - start;

        List<int> exported = await ExportAsync(scene, new Rational(rate.Numerator * exportedPerFrame, rate.Denominator));

        List<int> previewed = await PreviewPlayedAsync(editor, rate);

        Assert.Multiple(() =>
        {
            Assert.That(previewed, Is.EqualTo(new[] { 0, 1, 1, 1, 2, 2, 2 }));
            Assert.That(exported, Is.EqualTo(previewed.SelectMany(element => Enumerable.Repeat(element, exportedPerFrame))));
        });
    }

    // At 59 fps a frame is not a whole number of flicks. The start of an export and the time from it, each rounded, added up
    // to a flick short of the cut at frame 15, and the element that ends there was drawn once more (#6293).
    [AvaloniaTest]
    [TestCase(14)]
    [TestCase(14.25)]
    public async Task Export_and_preview_draw_the_same_frames_where_a_frame_is_not_whole_flicks(double startInFrames)
    {
        TestGpu.RequireAnyDevice();
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("frame-parity-flicks", 16, 16);
        Scene scene = editor.Scene;
        scene.FrameRate.Value = new Rational(59);
        Rational rate = scene.GetFrameRate();
        MediaTime cut = MediaTime.FromFrames(15, rate);
        await AddRectAsync(editor, Colors.Red, MediaTime.Zero, cut);
        await AddRectAsync(editor, Colors.Lime, cut, MediaTime.FromFrames(10, rate));

        var start = new MediaTime((long)Math.Round(MediaTime.FromFrames(1, rate).Flicks * startInFrames));
        scene.Start.Value = start;
        scene.Duration.Value = MediaTime.FromFrames(20, rate) - start;

        List<int> exported = await ExportAsync(scene, rate);

        List<int> previewed = await PreviewPlayedAsync(editor, rate);

        Assert.Multiple(() =>
        {
            Assert.That(previewed, Is.EqualTo(new[] { 0, 1, 1, 1, 1, 1 }));
            Assert.That(exported, Is.EqualTo(previewed));
        });
    }

    // The elements the preview draws on the frames it plays: from the frame nearest the start to the frame at the end.
    private static async Task<List<int>> PreviewPlayedAsync(EditViewModel editor, Rational rate)
    {
        MediaTime start = editor.Scene.Start.Value;
        PlaybackRange range = PlaybackRange.From(start, start, editor.Scene.Duration.Value, rate);
        var previewed = new List<int>();
        for (int frame = range.StartFrame; frame < range.EndFrame; frame++)
        {
            // The first one is reached on the scene's own start, as going to the start of the scene does.
            previewed.Add(await PreviewAsync(
                editor, frame == range.StartFrame ? start : MediaTime.FromFrames(frame, rate)));
        }

        return previewed;
    }

    private static Task<ElementAddResult> AddRectAsync(EditViewModel editor, Color color, MediaTime start, MediaTime length)
        => TestShell.AddElementAsync(editor, () => new RectShape
        {
            Width = { Value = 16 },
            Height = { Value = 16 },
            Fill = { Value = new SolidColorBrush(color) },
        }, start, length);

    // The elements drawn by the frames an export of the scene renders.
    private static async Task<List<int>> ExportAsync(Scene scene, Rational rate)
    {
        var exported = new List<int>();
        Scene snapshot = SceneSnapshot.Create(scene);
        using SceneRenderer renderer = ExportRendererFactory.Create(snapshot, TestShell.FontManager, new DecoderRegistry(new()));
        using var progress = new Subject<MediaTime>();
        using var provider = new FrameProviderImpl(snapshot, rate, renderer, progress);
        while (await provider.ReadNextFrame() is { } bitmap)
        {
            using (bitmap)
                exported.Add(Center(bitmap));
        }

        return exported;
    }

    // The element the paused preview draws with the playhead at time.
    private static async Task<int> PreviewAsync(EditViewModel editor, MediaTime time)
    {
        editor.GetRequiredService<IEditorClock>().Seek(time);
        HeadlessTestHelpers.Settle();
        editor.FrameCacheManager.Value.Clear();
        var rendered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using (editor.Player.AfterRendered.Take(1).Subscribe(_ => rendered.TrySetResult()))
        {
            editor.Player.QueuePreviewRender();
            await rendered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }

        HeadlessTestHelpers.Settle();
        return Center(editor.Player.PreviewImage.Value!.Value);
    }

    private static Element ThroughFile(Element element)
        => (Element)CoreSerializer.DeserializeFromJsonObject(CoreSerializer.SerializeToJsonObject(element), typeof(Element));

    // The element drawn at the centre, by its colour: 0 red, 1 green, 2 blue, or -1 for nothing.
    private static int Center(Bitmap bitmap)
    {
        using Bitmap bgra = bitmap.Convert(BitmapColorType.Bgra8888);
        Bgra8888 pixel = bgra.GetPixelSpan<Bgra8888>()[bgra.Width * (bgra.Height / 2) + bgra.Width / 2];
        if (pixel.A < 128) return -1;
        return pixel.R > 128 ? 0 : pixel.G > 128 ? 1 : pixel.B > 128 ? 2 : -1;
    }
}

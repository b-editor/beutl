using Beutl.Animation;
using Beutl.Editor;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Transitions;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Mattes;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.UnitTests.Engine.Graphics.Rendering;
using Beutl.UnitTests.TestInfrastructure;

namespace Beutl.UnitTests.Editor;

// The frames that the analyses are asked for are those that are drawn, so each case is checked against what a render asks for.
[TestFixture]
public sealed class BackgroundRemovalFinderTests
{
    private static readonly PixelSize s_frame = new(64, 36);
    private static readonly Rational s_rate = new(30, 1);

    [Test]
    public void A_video_shows_the_frames_of_its_time()
    {
        Scene scene = CreateScene(CreateElement(CreateVideo(), length: 1));

        (int[] found, int[] drawn) = Run(scene, [0, 1, 2, 29]);

        Assert.Multiple(() =>
        {
            Assert.That(found, Is.EqualTo(new[] { 0, 1, 2, 29 }));
            Assert.That(drawn, Is.EqualTo(found));
        });
    }

    [Test]
    public void Speed_skips_frames()
    {
        SourceVideo video = CreateVideo();
        video.Speed.Value = 200;
        Scene scene = CreateScene(CreateElement(video, length: 1));

        (int[] found, int[] drawn) = Run(scene, [0, 5, 10]);

        Assert.Multiple(() =>
        {
            Assert.That(found, Is.EqualTo(new[] { 0, 10, 20 }));
            Assert.That(drawn, Is.EqualTo(found));
        });
    }

    [Test]
    public void An_animated_speed_is_integrated_as_a_render_integrates_it()
    {
        SourceVideo video = CreateVideo();
        var speed = new KeyFrameAnimation<float>();
        speed.KeyFrames.Add(new KeyFrame<float> { KeyTime = { Value = MediaTime.Zero }, Value = { Value = 100 } });
        speed.KeyFrames.Add(new KeyFrame<float> { KeyTime = { Value = MediaTime.FromSeconds(1) }, Value = { Value = 300 } });
        video.Speed.SetKeyFrameAnimation(speed);
        Scene scene = CreateScene(CreateElement(video, length: 1));

        (int[] found, int[] drawn) = Run(scene, [0, 10, 20, 29]);

        Assert.Multiple(() =>
        {
            Assert.That(drawn, Is.EqualTo(found));
            // At twice the average speed over the second, and more than that towards its end.
            Assert.That(found[^1], Is.GreaterThan(48));
        });
    }

    [Test]
    public void An_offset_starts_further_into_the_file()
    {
        SourceVideo video = CreateVideo();
        video.OffsetPosition.Value = MediaTime.FromSeconds(1);
        Scene scene = CreateScene(CreateElement(video, length: 1));

        (int[] found, int[] drawn) = Run(scene, [0, 5]);

        Assert.Multiple(() =>
        {
            Assert.That(found, Is.EqualTo(new[] { 30, 35 }));
            Assert.That(drawn, Is.EqualTo(found));
        });
    }

    // Trimming the start of an element moves its start and leaves the file as it is, which the offset then makes up for.
    [Test]
    public void A_trimmed_start_shows_the_frames_from_where_it_was_cut()
    {
        SourceVideo video = CreateVideo();
        video.OffsetPosition.Value = MediaTime.FromSeconds(0.5);
        Element element = CreateElement(video, start: 0.5, length: 0.5);
        Scene scene = CreateScene(element);

        (int[] found, int[] drawn) = Run(scene, [15, 16, 29]);

        Assert.Multiple(() =>
        {
            Assert.That(found, Is.EqualTo(new[] { 15, 16, 29 }));
            Assert.That(drawn, Is.EqualTo(found));
        });
    }

    [Test]
    public void A_loop_starts_the_file_again()
    {
        SourceVideo video = CreateVideo(frames: 30);
        video.IsLoop.Value = true;
        Scene scene = CreateScene(CreateElement(video, length: 3));

        (int[] found, int[] drawn) = Run(scene, [0, 29, 30, 75]);

        Assert.Multiple(() =>
        {
            Assert.That(found, Is.EqualTo(new[] { 0, 29, 0, 15 }));
            Assert.That(drawn, Is.EqualTo(found));
        });
    }

    [Test]
    public void A_reversed_video_shows_its_frames_from_the_end()
    {
        SourceVideo video = CreateVideo();
        Element element = CreateElement(video, length: 1);
        element.Objects.Add(new DrawableTimeController { Reverse = { Value = true } });
        Scene scene = CreateScene(element);

        (int[] found, int[] drawn) = Run(scene, [0, 10, 29]);

        Assert.Multiple(() =>
        {
            Assert.That(drawn, Is.EqualTo(found));
            Assert.That(found[0], Is.GreaterThan(found[1]));
            Assert.That(found[1], Is.GreaterThan(found[2]));
        });
    }

    [Test]
    public void An_image_has_its_one_picture()
    {
        string path = Path.Combine(Path.GetTempPath(), $"beutl_finder_{Guid.NewGuid():N}.png");
        using (var bitmap = new Bitmap(16, 9))
            bitmap.Save(path, EncodedImageFormat.Png);
        try
        {
            var source = new ImageSource();
            source.ReadFrom(new Uri(path));
            var image = new SourceImage { Source = { Value = source }, FilterEffect = { Value = new BackgroundRemoval() } };
            Scene scene = CreateScene(CreateElement(image, length: 1));

            BackgroundRemovalShot[] shots = Find(scene, 3);

            Assert.Multiple(() =>
            {
                Assert.That(shots.Single().Subject.IsStill, Is.True);
                Assert.That(shots.Single().Subject.Path, Is.EqualTo(path));
                Assert.That(shots.Single().Frame, Is.Zero);
            });
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Test]
    public void Another_effect_in_front_leaves_nothing_to_analyse()
    {
        SourceVideo video = CreateVideo();
        var effects = new FilterEffectGroup();
        effects.Children.Add(new Blur { Sigma = { Value = new Beutl.Graphics.Size(1, 1) } });
        effects.Children.Add(new BackgroundRemoval());
        video.FilterEffect.Value = effects;

        Assert.That(Find(CreateScene(CreateElement(video, length: 1)), 3), Is.Empty);
    }

    [Test]
    public void An_effect_that_is_off_does_not_count_wherever_it_is([Values] bool removalIsOff)
    {
        SourceVideo video = CreateVideo();
        var removal = new BackgroundRemoval();
        var effects = new FilterEffectGroup();
        var blur = new Blur { Sigma = { Value = new Beutl.Graphics.Size(1, 1) } };
        effects.Children.Add(blur);
        effects.Children.Add(removal);
        video.FilterEffect.Value = effects;
        if (removalIsOff)
            removal.IsEnabled.Value = false;
        else
            blur.IsEnabled.Value = false;

        Scene scene = CreateScene(CreateElement(video, length: 1));
        (int[] found, int[] drawn) = Run(scene, [3]);

        Assert.Multiple(() =>
        {
            Assert.That(found, removalIsOff ? Is.Empty : Is.EqualTo(new[] { 3 }));
            // A render finds the frame too, where the effect in front is off.
            Assert.That(drawn, Is.EqualTo(found));
        });
    }

    [Test]
    public void A_video_in_a_group_is_found()
    {
        var group = new DrawableGroup();
        group.Children.Add(CreateVideo());
        Scene scene = CreateScene(CreateElement(group, length: 1));

        Assert.That(Find(scene, 3).Single().Frame, Is.EqualTo(3));
    }

    // Each of the two is drawn for half a second past the cut, and an export wants the frames that it shows there.
    [Test]
    public async Task An_export_wants_what_both_sides_of_a_transition_draw()
    {
        Element outgoing = CreateElement(CreateSteadyVideo(offset: 0), length: 1);
        // Its frames are other ones than those of the first.
        Element incoming = CreateElement(CreateSteadyVideo(offset: 1.5), start: 1, length: 1);
        outgoing.ExitTransition.Value = new CrossDissolveTransition { Duration = { Value = MediaTime.FromSeconds(0.5) } };
        incoming.EnterTransition.Value = new CrossDissolveTransition { Duration = { Value = MediaTime.FromSeconds(0.5) } };
        Scene scene = CreateScene(outgoing, incoming);

        int[] wanted = await CollectAsync(scene, MediaTime.FromSeconds(2));
        int[] drawn = [.. Run(scene, [.. Enumerable.Range(0, 60)]).Drawn.Distinct().Order()];
        TimeRange[] ranges = RenderThread.Dispatcher.Invoke(() =>
        {
            using var finder = new BackgroundRemovalFinder(scene, new SceneRenderServices(Decoders: CreateDecoders()));
            return new[] { finder.GetDrawnRange(outgoing), finder.GetDrawnRange(incoming) };
        });

        Assert.Multiple(() =>
        {
            Assert.That(wanted, Is.EqualTo(drawn));
            Assert.That(wanted, Is.EqualTo(Enumerable.Range(0, 30).Concat(Enumerable.Range(45, 30))));
            Assert.That(ranges[0].End, Is.EqualTo(MediaTime.FromSeconds(1.5)));
            Assert.That(ranges[1].Start, Is.EqualTo(MediaTime.FromSeconds(0.5)));
        });
    }

    // The first element is on the layer 0, and lends its picture to the one on the layer 1 where that has a track matte.
    [TestCase(false, true, 30, 75)]
    [TestCase(false, false, 30, 60, 75)]
    [TestCase(true, true, 30, 60, 75)]
    [TestCase(true, false, 30, 60, 75)]
    public async Task An_export_wants_what_is_hidden_only_where_it_is_a_matte(bool isMatte, bool isHidden, params int[] starts)
    {
        Scene scene = CreateScene(
            CreateElement(CreateSteadyVideo(offset: 2), length: 0.1), CreateElement(CreateSteadyVideo(offset: 1), length: 0.1),
            CreateElement(CreateSteadyVideo(offset: 2.5), length: 0.1));
        for (int i = 0; i < 3; i++)
            scene.Children[i].ZIndex.Value = i;
        scene.Children[0].IsVisibleInOutput.Value = !isHidden;
        if (isMatte)
        {
            scene.Children[1].MatteMode.Value = MatteMode.Alpha;
            scene.Children[1].MatteSourceKind.Value = MatteSourceKind.Layer;
            scene.Children[1].MatteSourceZIndex.Value = 0;
        }

        int[] wanted = await CollectAsync(scene, MediaTime.FromSeconds(0.1));

        Assert.That(wanted, Is.EqualTo(starts.SelectMany(start => Enumerable.Range(start, 3))));
    }

    // The renderer takes a matte from a layer that solo leaves out.
    [Test]
    public async Task An_export_wants_the_matte_of_a_layer_that_is_solo()
    {
        Scene scene = CreateScene(
            CreateElement(CreateSteadyVideo(offset: 2), length: 0.1), CreateElement(CreateSteadyVideo(offset: 1), length: 0.1),
            CreateElement(CreateSteadyVideo(offset: 2.5), length: 0.1));
        for (int i = 0; i < 3; i++)
            scene.Children[i].ZIndex.Value = i;
        scene.Children[1].MatteMode.Value = MatteMode.Alpha;
        scene.Children[1].MatteSourceKind.Value = MatteSourceKind.Layer;
        scene.Children[1].MatteSourceZIndex.Value = 0;
        scene.Layers.Add(new TimelineLayer { ZIndex = { Value = 1 }, IsSolo = { Value = true } });

        Assert.That(await CollectAsync(scene, MediaTime.FromSeconds(0.1)), Is.EqualTo(new[] { 30, 31, 32, 60, 61, 62 }));
    }

    [Test]
    public void A_scene_that_is_shown_has_its_transitions_and_track_mattes_looked_through()
    {
        Element outgoing = CreateElement(CreateSteadyVideo(offset: 0), length: 1);
        Element incoming = CreateElement(CreateSteadyVideo(offset: 1), start: 1, length: 1);
        outgoing.ExitTransition.Value = new CrossDissolveTransition { Duration = { Value = MediaTime.FromSeconds(0.5) } };
        incoming.EnterTransition.Value = new CrossDissolveTransition { Duration = { Value = MediaTime.FromSeconds(0.5) } };
        Element matte = CreateElement(CreateSteadyVideo(offset: 2), length: 2);
        Element masked = CreateElement(CreateSteadyVideo(offset: 0.5), length: 2);
        (matte.ZIndex.Value, masked.ZIndex.Value) = (1, 2);
        matte.IsVisibleInOutput.Value = false;
        masked.MatteMode.Value = MatteMode.Alpha;
        masked.MatteSourceKind.Value = MatteSourceKind.Layer;
        masked.MatteSourceZIndex.Value = 1;
        var shown = new SceneDrawable();
        Scene outer = CreateScene(CreateElement(shown, length: 2));
        shown.ReferencedScene.Value = CreateScene(outgoing, incoming, matte, masked);

        // In the middle of the first half of the transition: the end of the one side is not reached, and the other is held at its start.
        (int[] found, int[] drawn) = Run(outer, [24]);

        Assert.That(found.Order(), Is.EqualTo(new[] { 24, 30, 39, 84 }));
        Assert.That(drawn.Distinct().Order(), Is.EqualTo(found.Order()));
    }

    // The scene is named, and no child of what shows it.
    [Test]
    public void A_video_in_a_scene_that_is_shown_is_found([Values] bool isNamed)
    {
        Scene inner = CreateScene(CreateElement(CreateVideo(), start: 0.1, length: 1));
        var shown = new SceneDrawable();
        Scene outer = CreateScene(CreateElement(shown, start: 0.5, length: 2));
        if (isNamed)
            shown.ReferencedScene.Expression = SceneReferenceTestHelper.Create(outer, inner);
        else
            shown.ReferencedScene.Value = inner;

        // Frame 21 of the outer scene is 6 of the inner one, whose video starts at 3.
        (int[] found, int[] drawn) = Run(outer, [21]);

        Assert.Multiple(() =>
        {
            Assert.That(BackgroundRemovalFinder.MayShow(outer.Children[0]), Is.True);
            Assert.That(found, Is.EqualTo(new[] { 3 }));
            Assert.That(drawn, Is.EqualTo(found));
        });
    }

    [Test]
    public void A_scene_that_shows_itself_is_looked_through_once()
    {
        var shown = new SceneDrawable();
        Scene scene = CreateScene(CreateElement(shown, length: 1), CreateElement(new SceneDrawable(), length: 1));
        shown.ReferencedScene.Expression = SceneReferenceTestHelper.Create(scene, scene);

        Assert.That(scene.Children.Select(BackgroundRemovalFinder.MayShow), Is.EqualTo(new[] { false, false }));
    }

    [Test]
    public void Only_elements_with_the_effect_are_looked_at()
    {
        SourceVideo plain = CreateVideo();
        plain.FilterEffect.Value = new Blur();
        Element with = CreateElement(CreateVideo(), length: 1);
        Element without = CreateElement(plain, length: 1);

        Assert.Multiple(() =>
        {
            Assert.That(BackgroundRemovalFinder.MayShow(with), Is.True);
            Assert.That(BackgroundRemovalFinder.MayShow(without), Is.False);
        });
    }

    [Test]
    public void The_frames_around_a_frame_are_wanted_where_it_reduces_flicker()
    {
        var subject = new BackgroundMatteSubject("clip", default, false, null, BackgroundRemovalAccuracy.Standard);
        var effect = new BackgroundRemoval();
        var steadied = new List<int>();
        var plain = new List<int>();
        var still = new List<int>();
        var between = new List<int>();
        var steadiedBetween = new List<int>();

        new BackgroundRemovalShot(subject, effect, true, false, 1).AddWanted(steadied);
        new BackgroundRemovalShot(subject, effect, false, false, 1).AddWanted(plain);
        new BackgroundRemovalShot(subject with { IsStill = true }, effect, true, false, 0).AddWanted(still);
        // The picture is made of the frame and of one beside it.
        new BackgroundRemovalShot(subject, effect, false, true, 4).AddWanted(between);
        new BackgroundRemovalShot(subject, effect, true, true, 4).AddWanted(steadiedBetween);

        Assert.Multiple(() =>
        {
            Assert.That(steadied, Is.EqualTo(new[] { 0, 1, 2, 3 }));
            Assert.That(plain, Is.EqualTo(new[] { 1 }));
            Assert.That(still, Is.EqualTo(new[] { 0 }));
            Assert.That(between, Is.EqualTo(new[] { 3, 4, 5 }));
            Assert.That(steadiedBetween, Is.EqualTo(new[] { 1, 2, 3, 4, 5, 6, 7 }));
        });
    }

    private static SourceVideo CreateVideo(int frames = 90)
    {
        var source = new VideoSource();
        source.ReadFrom(new Uri(TestMediaHelper.CreateTestVideoFile(s_frame.Width, s_frame.Height, s_rate, frames)));
        return new SourceVideo
        {
            Source = { Value = source },
            FilterEffect = { Value = new BackgroundRemoval() },
        };
    }

    // Without the frames around a frame, so that what is wanted is what is shown.
    private static SourceVideo CreateSteadyVideo(double offset)
    {
        SourceVideo video = CreateVideo();
        video.OffsetPosition.Value = MediaTime.FromSeconds(offset);
        ((BackgroundRemoval)video.FilterEffect.Value!).ReduceFlicker.Value = false;
        return video;
    }

    private static async Task<int[]> CollectAsync(Scene scene, MediaTime duration)
    {
        IReadOnlyList<BackgroundRemovalNeed> needs = await BackgroundRemovalPreparation.CollectAsync(
            scene, new TimeRange(MediaTime.Zero, duration), s_rate, new SceneRenderServices(Decoders: CreateDecoders(new Recorder())),
            CancellationToken.None);
        return [.. needs.SelectMany(need => need.Wanted.Frames.Enumerate()).Distinct().Order()];
    }

    private static Element CreateElement(Drawable drawable, double start = 0, double length = 1)
    {
        var element = new Element
        {
            Start = { Value = MediaTime.FromSeconds(start) },
            Length = { Value = MediaTime.FromSeconds(length) },
        };
        element.Objects.Add(drawable);
        return element;
    }

    private static Scene CreateScene(params Element[] elements)
    {
        var scene = new Scene(s_frame.Width, s_frame.Height, "finder") { Duration = { Value = MediaTime.FromSeconds(4) } };
        foreach (Element element in elements)
            scene.Children.Add(element);
        return scene;
    }

    private static DecoderRegistry CreateDecoders(IBackgroundMatteProvider? mattes = null)
    {
        var decoders = new DecoderRegistry(new()) { BackgroundMattes = mattes };
        decoders.Register(new TestDecoderInfo());
        return decoders;
    }

    private static BackgroundRemovalShot[] Find(Scene scene, int sample)
        => RenderThread.Dispatcher.Invoke(() =>
        {
            using var finder = new BackgroundRemovalFinder(scene, new SceneRenderServices(Decoders: CreateDecoders()));
            var shots = new List<BackgroundRemovalShot>();
            foreach (Element element in scene.Children)
                finder.Find(element, MediaTime.FromFrames(sample, s_rate), shots);
            return shots.ToArray();
        });

    // The frame that the finder gives for each sample, and the frames that a render of those samples asks for.
    private static (int[] Found, int[] Drawn) Run(Scene scene, int[] samples)
    {
        int[] found = [.. samples.SelectMany(sample => Find(scene, sample).Select(shot => shot.Frame))];
        var mattes = new Recorder();
        RenderThread.Dispatcher.Invoke(() =>
        {
            using var compositor = new SceneCompositor(scene, new SceneRenderServices(Decoders: CreateDecoders(mattes)));
            using Renderer renderer = RendererTestSupport.CreateCpuRenderer(s_frame.Width, s_frame.Height, intent: RenderIntent.Preview);
            foreach (int sample in samples)
                renderer.Render(compositor.EvaluateGraphics(MediaTime.FromFrames(sample, s_rate)));
        });
        return (found, [.. mattes.Frames]);
    }

    private sealed class Recorder : IBackgroundMatteProvider
    {
        public event EventHandler? MatteAdded
        {
            add { }
            remove { }
        }

        public List<int> Frames { get; } = [];

        public BackgroundMatte? FindForFile(MediaFrame frame, in BackgroundMatteRequest request)
        {
            Frames.Add(frame.Index ?? 0);
            return null;
        }

        public BackgroundMatte? FindForPicture(Bitmap picture, in BackgroundMatteRequest request) => null;
    }
}

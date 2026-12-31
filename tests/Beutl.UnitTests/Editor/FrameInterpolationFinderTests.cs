using Beutl.Editor;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.Rendering;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Interpolation;
using Beutl.Media.Mattes;
using Beutl.ProjectSystem;
using Beutl.UnitTests.TestInfrastructure;

namespace Beutl.UnitTests.Editor;

// The moments that the analyses are asked for are those that are drawn.
[TestFixture]
public sealed class FrameInterpolationFinderTests
{
    private string _folder = null!;

    [SetUp]
    public void SetUp() => _folder = Directory.CreateTempSubdirectory("beutl_interpolation_").FullName;

    [TearDown]
    public void TearDown() => Directory.Delete(_folder, recursive: true);

    [Test]
    public void A_slow_video_shows_moments_between_its_frames()
    {
        Scene scene = CreateScene(CreateElement(CreateVideo()));

        Assert.That(Find(scene, 0, 1, 2, 3, 4, 5), Is.EqualTo(new[] { (0, 16), (0, 32), (0, 48), (1, 16) }));
    }

    [Test]
    public void A_video_in_a_group_and_in_a_scene_that_is_shown_is_found()
    {
        var group = new DrawableGroup();
        group.Children.Add(CreateVideo());
        Scene inner = CreateScene(CreateElement(CreateVideo()));
        inner.Uri = new Uri(Path.Combine(_folder, "inner.scene"));
        var shown = new SceneDrawable();
        shown.ReferencedScene.Value = inner;

        Scene scene = CreateScene(CreateElement(group), CreateElement(shown));
        var scenes = new HashSet<Scene>();

        Assert.Multiple(() =>
        {
            Assert.That(Find(scene, 2), Is.EqualTo(new[] { (0, 32), (0, 32) }));
            Assert.That(scene.Children.Select(element => FrameInterpolationFinder.MayShow(element, scenes)), Is.All.True);
            Assert.That(scenes, Is.EqualTo(new[] { inner }));
        });
    }

    [Test]
    public void Nothing_is_looked_at_without_the_optical_flow()
    {
        Element[] elements =
        [
            CreateElement(CreateVideo(interpolation: FrameInterpolation.Blend)),
            CreateElement(CreateVideo(interpolation: FrameInterpolation.None)),
        ];
        SourceVideo off = CreateVideo();
        off.IsEnabled.Value = false;

        Assert.Multiple(() =>
        {
            Assert.That(elements.Append(CreateElement(off)).Select(element => FrameInterpolationFinder.MayShow(element, null)), Is.All.False);
            Assert.That(Find(CreateScene(elements), 1, 2, 3), Is.Empty);
        });
    }

    [Test]
    public async Task An_export_collects_the_moments_of_its_own_frame_rate_and_range()
    {
        // As many frames a second as the scene, so there is something between them only in an export of 60.
        Scene scene = CreateScene(CreateElement(CreateVideo(speed: 100)));
        var range = new TimeRange(MediaTime.Zero, MediaTime.FromSeconds(0.1));

        IReadOnlyList<FrameInterpolationNeed> atSceneRate = await CollectAsync(scene, range, null);
        IReadOnlyList<FrameInterpolationNeed> at60 = await CollectAsync(scene, range, new Rational(60, 1));

        Assert.Multiple(() =>
        {
            Assert.That(atSceneRate, Is.Empty);
            Assert.That(
                at60.Single().Wanted.Moments.Enumerate().Select(FrameMoment.FromKey),
                Is.EqualTo(new[] { new FrameMoment(0, 32), new FrameMoment(1, 32), new FrameMoment(2, 32) }));
            Assert.That(at60.Single().Element, Is.SameAs(scene.Children[0]));
        });
    }

    [Test]
    public async Task What_a_render_needs_is_made_before_it()
    {
        Scene scene = CreateScene(CreateElement(CreateVideo()));
        DecoderRegistry decoders = MovingSquareVideo.CreateDecoders();
        var preparer = new Preparer();
        decoders.FrameInterpolation = preparer;

        using IDisposable? wanted = await FrameInterpolationPreparation.PrepareAsync(
            scene, new TimeRange(MediaTime.Zero, MediaTime.FromFrames(4, MovingSquareVideo.Rate)), null, new SceneRenderServices(Decoders: decoders),
            null, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(wanted, Is.SameAs(preparer));
            Assert.That(preparer.Wanted.Single().Moments.Enumerate(), Is.EqualTo(new[] { 16, 32, 48 }));
        });
    }

    private SourceVideo CreateVideo(float speed = 25, FrameInterpolation interpolation = FrameInterpolation.OpticalFlow)
        => MovingSquareVideo.CreateVideo(MovingSquareVideo.CreateFile(_folder), speed, interpolation);

    private static Task<IReadOnlyList<FrameInterpolationNeed>> CollectAsync(Scene scene, TimeRange range, Rational? rate)
        => FrameInterpolationPreparation.CollectAsync(
            scene, range, rate, new SceneRenderServices(Decoders: MovingSquareVideo.CreateDecoders()), CancellationToken.None);

    private static Element CreateElement(Drawable drawable)
    {
        var element = new Element { Length = { Value = MediaTime.FromSeconds(1) } };
        element.Objects.Add(drawable);
        return element;
    }

    private static Scene CreateScene(params Element[] elements)
    {
        var scene = new Scene(MovingSquareVideo.Width, MovingSquareVideo.Height, "slow") { Duration = { Value = MediaTime.FromSeconds(1) } };
        foreach (Element element in elements)
            scene.Children.Add(element);
        return scene;
    }

    private static (int Frame, int Phase)[] Find(Scene scene, params int[] frames)
        => RenderThread.Dispatcher.Invoke(() =>
        {
            using var finder = new FrameInterpolationFinder(scene, new SceneRenderServices(Decoders: MovingSquareVideo.CreateDecoders()));
            var shots = new List<FrameInterpolationShot>();
            foreach (int frame in frames)
            {
                foreach (Element element in scene.Children)
                    finder.Find(element, MediaTime.FromFrames(frame, MovingSquareVideo.Rate), shots);
            }

            return shots.Select(shot => (FrameMoment.FromKey(shot.Moment).Frame, FrameMoment.FromKey(shot.Moment).Phase)).ToArray();
        });

    private sealed class Preparer : IFrameInterpolationProvider, IFrameInterpolationPreparer, IDisposable
    {
        public event EventHandler? FrameAdded
        {
            add { }
            remove { }
        }

        public IReadOnlyList<InterpolatedMoments> Wanted { get; private set; } = [];

        public Task<IDisposable> PrepareAsync(
            IReadOnlyList<InterpolatedMoments> wanted, IProgress<BackgroundMattePreparationProgress>? progress, CancellationToken cancellationToken)
        {
            Wanted = wanted;
            return Task.FromResult<IDisposable>(this);
        }

        public IReadOnlyList<InterpolatedFrame>? FindFrames(in FrameInterpolationRequest request, VideoFramePair pair) => null;

        public BackgroundMatte? FindMatte(
            in FrameInterpolationRequest request, VideoFramePair pair, BackgroundMatte before, BackgroundMatte after) => null;

        public void Dispose()
        {
        }
    }
}

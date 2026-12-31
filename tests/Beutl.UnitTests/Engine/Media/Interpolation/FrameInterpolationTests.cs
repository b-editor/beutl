using Beutl.Animation;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Rendering;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Interpolation;
using Beutl.Media.Mattes;
using Beutl.Media.Pixel;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.UnitTests.Engine.Graphics.Rendering;
using Beutl.UnitTests.TestInfrastructure;

namespace Beutl.UnitTests.Engine.Media.Interpolation;

// What a slow video shows between two of its frames.
[TestFixture]
public sealed class FrameInterpolationTests
{
    private string _folder = null!;

    [SetUp]
    public void SetUp() => _folder = Directory.CreateTempSubdirectory("beutl_interpolation_").FullName;

    [TearDown]
    public void TearDown() => Directory.Delete(_folder, recursive: true);

    [Test]
    public void A_blend_lays_the_two_frames_over_each_other_and_a_frame_itself_stays_as_it_is()
    {
        SourceVideo video = CreateVideo(FrameInterpolation.Blend);

        // A quarter of the speed: the frame 2, a quarter of the way to 3, half of it, three quarters, and 3.
        Bitmap[] drawn = Draw(video, [8, 9, 10, 11, 12]);

        // The four columns that the square leaves behind, and the four that it reaches.
        int left = MovingSquareVideo.LeftOf(2) + 1, right = MovingSquareVideo.LeftOf(2) + MovingSquareVideo.Side + 1;
        Assert.Multiple(() =>
        {
            Assert.That(drawn.Select(picture => ReadGray(picture, left)), Is.EqualTo(new[] { 220, 170, 120, 70, 20 }).Within(1));
            Assert.That(drawn.Select(picture => ReadGray(picture, right)), Is.EqualTo(new[] { 20, 70, 120, 170, 220 }).Within(1));
        });
    }

    [Test]
    public void Without_interpolation_the_nearest_frame_is_shown()
    {
        SourceVideo video = CreateVideo(FrameInterpolation.None);

        Bitmap[] drawn = Draw(video, [8, 9, 10, 11, 12]);

        int left = MovingSquareVideo.LeftOf(2) + 1;
        Assert.That(drawn.Select(picture => ReadGray(picture, left)), Is.EqualTo(new[] { 220, 220, 20, 20, 20 }).Within(1));
    }

    [Test]
    public void Nothing_is_laid_over_the_first_frame_of_another_scene()
    {
        SourceVideo video = CreateVideo(FrameInterpolation.Blend, content: "cut 3");

        Bitmap[] drawn = Draw(video, [9, 10, 11]);

        Assert.Multiple(() =>
        {
            Assert.That(IsSame(drawn[0], MovingSquareVideo.Draw(2)), Is.True);
            Assert.That(IsSame(drawn[1], MovingSquareVideo.Draw(3, "cut 3")), Is.True);
            Assert.That(IsSame(drawn[2], MovingSquareVideo.Draw(3, "cut 3")), Is.True);
        });
    }

    [Test]
    public void The_last_frame_is_held()
    {
        SourceVideo video = CreateVideo(FrameInterpolation.Blend);

        Bitmap[] drawn = Draw(video, [44, 45, 47]);

        Assert.That(drawn.Select(picture => IsSame(picture, MovingSquareVideo.Draw(11))), Is.All.True);
    }

    // The reader is past the first of the two frames once it has read the second one, so it would have to go back each time.
    [Test]
    public void Each_frame_is_read_once_while_the_video_plays()
    {
        var videos = new MovingSquareVideo();
        SourceVideo video = CreateVideo(FrameInterpolation.Blend);

        Draw(video, [.. Enumerable.Range(0, 24)], MovingSquareVideo.CreateDecoders(videos));

        Assert.That(videos.Reads, Is.EqualTo(Enumerable.Range(0, 7)));
    }

    [Test]
    public void The_optical_flow_asks_for_the_moments_that_are_drawn()
    {
        SourceVideo video = CreateVideo(FrameInterpolation.OpticalFlow);
        var provider = new Provider();

        Bitmap[] drawn = Draw(video, [4, 5, 6, 7], provider: provider);

        Assert.Multiple(() =>
        {
            Assert.That(provider.Asked.Select(request => (request.Frame.Index, request.Phase)), Is.EqualTo(new[] { (1, 16), (1, 32), (1, 48) }));
            // How far it is to the next picture, so that it can be made at once.
            Assert.That(provider.Asked.Select(request => request.Step), Is.All.EqualTo(16));
            Assert.That(provider.Asked.Select(request => request.Waits), Is.All.False);
            Assert.That(ReadGray(drawn[0], 0), Is.EqualTo(20).Within(1));
            Assert.That(drawn.Skip(1).Select(picture => ReadGray(picture, 0)), Is.EqualTo(new[] { 116, 132, 148 }).Within(1));
        });
    }

    [Test]
    public void What_is_not_there_yet_shows_the_nearest_frame_and_a_render_that_writes_its_output_waits()
    {
        SourceVideo video = CreateVideo(FrameInterpolation.OpticalFlow);
        var provider = new Provider { HasNothingWithoutWaiting = true };

        Bitmap preview = Draw(video, [6], provider: provider)[0];
        Bitmap output = Draw(video, [6], provider: provider, intent: RenderIntent.Delivery)[0];

        Assert.Multiple(() =>
        {
            Assert.That(IsSame(preview, MovingSquareVideo.Draw(2)), Is.True);
            Assert.That(ReadGray(output, 0), Is.EqualTo(132).Within(1));
        });
    }

    [Test]
    public void What_was_made_with_the_frame_that_was_asked_for_is_kept_until_it_is_drawn()
    {
        SourceVideo video = CreateVideo(FrameInterpolation.OpticalFlow);
        var provider = new Provider { MakesAll = true };

        Bitmap[] drawn = Draw(video, [5, 6, 7, 9], provider: provider);

        Assert.Multiple(() =>
        {
            Assert.That(provider.Asked.Select(request => request.Moment), Is.EqualTo(new[] { new FrameMoment(1, 16), new FrameMoment(2, 16) }));
            Assert.That(drawn.Select(picture => ReadGray(picture, 0)), Is.EqualTo(new[] { 116, 132, 148, 116 }).Within(1));
        });
    }

    [Test]
    public void Only_the_last_pictures_that_were_made_are_kept()
    {
        using var pair = new VideoFramePair(static frame => Ref<Bitmap>.Create(MovingSquareVideo.Draw(frame)));
        pair.MoveTo(1);
        Bitmap[] made = [.. Enumerable.Range(1, 10).Select(_ => new Bitmap(2, 2))];

        for (int i = 0; i < made.Length; i++)
            pair.Keep(FrameInterpolation.Blend, i + 1, Ref<Bitmap>.Create(made[i]));

        int[] kept = [.. Enumerable.Range(1, 10).Where(phase => pair.TryGetMade(FrameInterpolation.Blend, phase, out _))];
        Assert.Multiple(() =>
        {
            Assert.That(kept, Is.EqualTo(new[] { 7, 8, 9, 10 }));
            Assert.That(made.Select(picture => picture.IsDisposed), Is.EqualTo(Enumerable.Range(1, 10).Select(phase => phase < 7)));
        });
    }

    [TestCase(100, 30, false)]
    [TestCase(200, 30, false)]
    [TestCase(50, 30, true)]
    // A video of 30 frames a second in a scene of 60 is a slow one, and in one of 30.3 it is not.
    [TestCase(100, 60, true)]
    [TestCase(50, 15, false)]
    [TestCase(0, 30, false)]
    public void Only_a_video_with_fewer_frames_than_the_scene_is_interpolated(float speed, int sceneRate, bool isInterpolated)
    {
        SourceVideo video = CreateVideo(FrameInterpolation.OpticalFlow, speed);
        // Between two frames at every speed.
        video.OffsetPosition.Value = MediaTime.FromFrames(5, new Rational(120, 1));
        var provider = new Provider();

        Draw(video, [2], provider: provider, sceneRate: new Rational(sceneRate, 1));

        Assert.Multiple(() =>
        {
            Assert.That(provider.Asked, Has.Count.EqualTo(isInterpolated ? 1 : 0));
            Assert.That(video.CanInterpolate(MovingSquareVideo.Rate, new Rational(sceneRate, 1)), Is.EqualTo(isInterpolated));
        });
    }

    [Test]
    public void A_video_that_slows_down_to_a_stop_stays_between_its_frames()
    {
        SourceVideo video = CreateVideo(FrameInterpolation.OpticalFlow);
        var speed = new KeyFrameAnimation<float>();
        speed.KeyFrames.Add(new KeyFrame<float> { KeyTime = { Value = MediaTime.Zero }, Value = { Value = 50 } });
        speed.KeyFrames.Add(new KeyFrame<float> { KeyTime = { Value = MediaTime.FromSeconds(0.3) }, Value = { Value = 0 } });
        video.Speed.SetKeyFrameAnimation(speed);
        var provider = new Provider();

        Draw(video, [12, 20], provider: provider);

        Assert.Multiple(() =>
        {
            // Half of 0.3 seconds at half the speed, which is 2.25 frames.
            Assert.That(provider.Asked.Select(request => request.Moment), Is.All.EqualTo(new FrameMoment(2, 16)));
            Assert.That(provider.Asked, Is.Not.Empty);
            Assert.That(video.CanInterpolate(MovingSquareVideo.Rate, MovingSquareVideo.Rate), Is.True);
        });
    }

    [Test]
    public void A_removed_background_is_cut_out_between_the_frames_as_well()
    {
        SourceVideo video = CreateVideo(FrameInterpolation.OpticalFlow);
        video.FilterEffect.Value = new BackgroundRemoval { ReduceFlicker = { Value = false } };
        var provider = new Provider();
        var mattes = new Mattes();
        DecoderRegistry decoders = MovingSquareVideo.CreateDecoders();
        decoders.BackgroundMattes = mattes;

        Draw(video, [5], decoders, provider);

        Assert.Multiple(() =>
        {
            Assert.That(mattes.Frames, Is.SupersetOf(new[] { 1, 2 }));
            Assert.That(provider.Mattes, Is.EqualTo(new[] { (new FrameMoment(1, 16), (byte)1, (byte)2) }));
        });
    }

    [Test]
    public void A_project_without_it_is_saved_as_before()
    {
        SourceVideo with = CreateVideo(FrameInterpolation.Blend);
        SourceVideo without = CreateVideo(FrameInterpolation.None);

        var read = (SourceVideo)CoreSerializer.DeserializeFromJsonObject(CoreSerializer.SerializeToJsonObject(with), typeof(SourceVideo));

        Assert.Multiple(() =>
        {
            Assert.That(CoreSerializer.SerializeToJsonObject(without).ToJsonString(), Does.Not.Contain(nameof(SourceVideo.FrameInterpolation)));
            Assert.That(read.FrameInterpolation.Value, Is.EqualTo(FrameInterpolation.Blend));
        });
    }

    [Test]
    public void Frames_are_the_same_or_move_or_belong_to_two_scenes()
    {
        using Bitmap first = MovingSquareVideo.Draw(2);
        using Bitmap second = MovingSquareVideo.Draw(3);
        using Bitmap other = MovingSquareVideo.Draw(3, "cut 3");
        using Bitmap deepFirst = first.Convert(BitmapColorType.Rgba16161616);
        using Bitmap deepSecond = second.Convert(BitmapColorType.Rgba16161616);
        using Bitmap deepOther = other.Convert(BitmapColorType.Rgba16161616);

        Assert.Multiple(() =>
        {
            Assert.That(FrameComparer.Compare(first, first), Is.EqualTo(FrameChange.None));
            Assert.That(FrameComparer.Compare(first, second), Is.EqualTo(FrameChange.Motion));
            Assert.That(FrameComparer.Compare(first, other), Is.EqualTo(FrameChange.Cut));
            Assert.That(FrameComparer.Compare(deepFirst, deepFirst), Is.EqualTo(FrameChange.None));
            Assert.That(FrameComparer.Compare(deepFirst, deepSecond), Is.EqualTo(FrameChange.Motion));
            Assert.That(FrameComparer.Compare(deepFirst, deepOther), Is.EqualTo(FrameChange.Cut));
        });
    }

    // As the hand of a clock, or the pointer in a recording of a screen.
    [Test]
    public void A_single_pixel_that_moves_is_motion_and_what_compression_changes_is_not()
    {
        using Bitmap first = MovingSquareVideo.Draw(2);
        using Bitmap moved = first.Clone();
        using Bitmap compressed = first.Clone();
        moved.GetRow<Bgra8888>(1)[3] = new Bgra8888(60, 60, 60, 255);
        compressed.GetRow<Bgra8888>(1)[3] = new Bgra8888(22, 22, 22, 255);

        Assert.Multiple(() =>
        {
            Assert.That(FrameComparer.Compare(first, moved), Is.EqualTo(FrameChange.Motion));
            Assert.That(FrameComparer.Compare(first, compressed), Is.EqualTo(FrameChange.None));
        });
    }

    [Test]
    public void Frames_with_16_bits_a_channel_are_mixed_with_all_of_them()
    {
        using var first = new Bitmap(3, 2, BitmapColorType.Rgba16161616, BitmapAlphaType.Opaque);
        using var second = new Bitmap(3, 2, BitmapColorType.Rgba16161616, BitmapAlphaType.Opaque);
        first.GetPixelSpan<ushort>().Fill(1000);
        second.GetPixelSpan<ushort>().Fill(1064);

        using Bitmap mixed = FrameMixer.Mix(first, second, 16);

        Assert.That(mixed.GetPixelSpan<ushort>().ToArray(), Is.All.EqualTo(1016));
    }

    private SourceVideo CreateVideo(FrameInterpolation interpolation, float speed = 25, string content = "")
        => MovingSquareVideo.CreateVideo(MovingSquareVideo.CreateFile(_folder, content), speed, interpolation);

    // Draws the frames of a scene that has nothing but the video.
    private static Bitmap[] Draw(
        SourceVideo video, int[] frames, DecoderRegistry? decoders = null, Provider? provider = null,
        RenderIntent intent = RenderIntent.Preview, Rational? sceneRate = null)
    {
        decoders ??= MovingSquareVideo.CreateDecoders();
        decoders.FrameInterpolation = provider;
        Rational rate = sceneRate ?? MovingSquareVideo.Rate;
        var element = new Element { Length = { Value = MediaTime.FromSeconds(4) } };
        element.Objects.Add(video);
        var scene = new Scene(MovingSquareVideo.Width, MovingSquareVideo.Height, "slow")
        {
            Duration = { Value = MediaTime.FromSeconds(4) },
            FrameRate = { Value = rate },
        };
        scene.Children.Add(element);
        Bitmap[] pictures = RenderThread.Dispatcher.Invoke(() =>
        {
            using var compositor = new SceneCompositor(scene, new SceneRenderServices(Decoders: decoders));
            using Renderer renderer = RendererTestSupport.CreateCpuRenderer(MovingSquareVideo.Width, MovingSquareVideo.Height, intent: intent);
            return frames.Select(frame =>
            {
                renderer.Render(compositor.EvaluateGraphics(MediaTime.FromFrames(frame, rate)));
                using Bitmap drawn = renderer.Snapshot();
                return drawn.Convert(BitmapColorType.Bgra8888, colorSpace: BitmapColorSpace.Srgb);
            }).ToArray();
        });
        // It can be drawn once more.
        element.Objects.Remove(video);
        return pictures;
    }

    private static int ReadGray(Bitmap picture, int x) => picture.GetRow<Bgra8888>(MovingSquareVideo.Height / 2)[x].G;

    private static bool IsSame(Bitmap drawn, Bitmap frame)
    {
        for (int y = 0; y < drawn.Height; y++)
        {
            ReadOnlySpan<Bgra8888> row = drawn.GetRow<Bgra8888>(y), wanted = frame.GetRow<Bgra8888>(y);
            for (int x = 0; x < row.Length; x++)
            {
                if (Math.Abs(row[x].G - wanted[x].G) > 1)
                    return false;
            }
        }

        return true;
    }

    // Makes frames of one gray, which tells the phase.
    private sealed class Provider : IFrameInterpolationProvider
    {
        public event EventHandler? FrameAdded
        {
            add { }
            remove { }
        }

        public List<FrameInterpolationRequest> Asked { get; } = [];

        public List<(FrameMoment, byte, byte)> Mattes { get; } = [];

        public bool HasNothingWithoutWaiting { get; init; }

        public bool MakesAll { get; init; }

        public IReadOnlyList<InterpolatedFrame>? FindFrames(in FrameInterpolationRequest request, VideoFramePair pair)
        {
            Asked.Add(request);
            if (HasNothingWithoutWaiting && !request.Waits)
                return null;

            Assert.That(pair.Before, Is.Not.Null);
            Assert.That(pair.After, Is.Not.Null);
            return MakesAll ? [.. new[] { 16, 32, 48 }.Select(Make)] : [Make(request.Phase)];
        }

        public BackgroundMatte? FindMatte(
            in FrameInterpolationRequest request, VideoFramePair pair, BackgroundMatte before, BackgroundMatte after)
        {
            Mattes.Add((request.Moment, before.Values[0], after.Values[0]));
            return before;
        }

        private static InterpolatedFrame Make(int phase)
        {
            var picture = new Bitmap(MovingSquareVideo.Width, MovingSquareVideo.Height, alphaType: BitmapAlphaType.Opaque);
            var value = (byte)(100 + phase);
            picture.GetPixelSpan<Bgra8888>().Fill(new Bgra8888(value, value, value, 255));
            return new InterpolatedFrame(phase, Ref<Bitmap>.Create(picture));
        }
    }

    // Mattes whose value is the number of their frame.
    private sealed class Mattes : IBackgroundMatteProvider
    {
        public event EventHandler? MatteAdded
        {
            add { }
            remove { }
        }

        public List<int> Frames { get; } = [];

        public BackgroundMatte? FindForFile(MediaFrame frame, in BackgroundMatteRequest request)
        {
            Frames.Add(frame.Index!.Value);
            return new BackgroundMatte(1, 1, [(byte)frame.Index.Value]);
        }

        public BackgroundMatte? FindForPicture(Bitmap picture, in BackgroundMatteRequest request) => null;
    }
}

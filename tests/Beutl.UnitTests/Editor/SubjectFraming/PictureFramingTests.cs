using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Composition;
using Beutl.Editor.Components.SubjectFraming;
using Beutl.Editor.Services;
using Beutl.Graphics;
using Beutl.Graphics.Transformation;
using Beutl.Media;
using Beutl.ProjectSystem;

namespace Beutl.UnitTests.Editor.SubjectFraming;

// How a picture is moved so that the frame shows a part of it.
[TestFixture]
public sealed class PictureFramingTests
{
    private static readonly PixelSize s_wide = new(1920, 1080);
    private static readonly PixelSize s_upright = new(1080, 1920);
    private static readonly Rational s_rate = new(30, 1);

    [TestCase(false, 1, TestName = "Wide picture in an upright frame")]
    [TestCase(false, -1, TestName = "The same, flipped")]
    [TestCase(true, 1, TestName = "Upright picture in a wide frame")]
    public void The_place_that_is_wanted_comes_to_the_middle_of_the_frame(bool isUpright, int flip)
    {
        (Element element, SourceVideo video, CanonicalTransformLayoutResult layout) = CreateVideo();
        layout.Scale.ScaleX.Value = 100 * flip;
        (layout.Translate.X.Value, layout.Translate.Y.Value) = (30, 30);
        PixelSize frame = isUpright ? s_wide : s_upright;
        PictureFraming framing = PictureFraming.Create(element, video, video.FrameFit, isUpright ? s_upright : s_wide, frame)!;

        framing.Write([new(0, 0.3)], FramingWay.WhenNeeded, s_rate);

        Point place = framing.GetPlacement(MediaTime.Zero).Transform(new Point(isUpright ? 0.5f : 0.3f, isUpright ? 0.3f : 0.5f));
        Assert.Multiple(() =>
        {
            Assert.That(framing.IsVertical, Is.EqualTo(isUpright));
            Assert.That(video.FrameFit.Value, Is.EqualTo(FrameFit.Fill));
            Assert.That(place.X, Is.EqualTo(frame.Width / 2f).Within(1));
            Assert.That(place.Y, Is.EqualTo(frame.Height / 2f).Within(1), "What it was off its place on the other side would show a gap.");
        });
    }

    [Test]
    public void A_cut_jumps_and_a_movement_eases()
    {
        (Element element, SourceVideo video, CanonicalTransformLayoutResult layout) = CreateVideo();
        PictureFraming framing = PictureFraming.Create(element, video, video.FrameFit, s_wide, s_upright)!;

        framing.Write([new(1, 0.3), new(1.5, 0.5), new(3, 0.7, IsJump: true)], FramingWay.WhenNeeded, s_rate);

        KeyFrameAnimation<float> animation = layout.Translate.X.GetKeyFrameAnimation()!;
        Assert.Multiple(() =>
        {
            Assert.That(animation.KeyFrames.Select(static key => key.KeyTime.Value.ToSeconds()), Is.EqualTo(new[] { 1, 1.5, 3 }).Within(1e-6));
            Assert.That(animation.KeyFrames[1].Easing.Value, Is.InstanceOf<SineEaseInOut>());
            Assert.That(animation.Interpolate(MediaTime.FromSeconds(2.99)), Is.EqualTo(0).Within(0.1));
            Assert.That(animation.Interpolate(MediaTime.FromSeconds(3)), Is.EqualTo(-682.7f).Within(0.1));
        });
    }

    [Test]
    public void A_picture_that_grows_covers_the_frame_all_the_time()
    {
        (Element element, SourceVideo video, CanonicalTransformLayoutResult layout) = CreateVideo();
        layout.Scale.Scale.SetKeyFrameAnimation(new KeyFrameAnimation<float>
        {
            KeyFrames = { Key(0, 150), Key(4, 100) },
        });
        PictureFraming framing = PictureFraming.Create(element, video, video.FrameFit, s_wide, s_upright)!;

        framing.Write([new(0, 0.02)], FramingWay.WhenNeeded, s_rate);

        for (int i = 0; i <= 40; i++)
        {
            Matrix placement = framing.GetPlacement(MediaTime.FromSeconds(i / 10d));
            Assert.That(placement.Transform(default(Point)).X, Is.LessThanOrEqualTo(0.01), $"at {i / 10d}");
        }

        static KeyFrame<float> Key(double time, float value)
            => new() { KeyTime = { Value = MediaTime.FromSeconds(time) }, Value = { Value = value }, Easing = { Value = new SineEaseInOut() } };
    }

    [Test]
    public void What_cannot_be_moved_is_left_alone()
    {
        (Element element, SourceVideo video, CanonicalTransformLayoutResult layout) = CreateVideo();

        Assert.That(Create(s_wide), Is.Null, "It has the shape of the frame.");
        layout.Scale.Scale.Value = 150;
        Assert.That(Create(s_wide), Is.Not.Null);
        layout.Scale.Scale.Value = 40;
        Assert.That(Create(s_upright), Is.Null, "a picture in the picture");
        layout.Scale.Scale.Value = 100;
        layout.Rotation.Rotation.Value = 10;
        Assert.That(Create(s_upright), Is.Null);
        Assert.That(video.FrameFit.Value, Is.EqualTo(FrameFit.Fit));

        PictureFraming? Create(PixelSize frame) => PictureFraming.Create(element, video, video.FrameFit, s_wide, frame);
    }

    private static (Element, SourceVideo, CanonicalTransformLayoutResult) CreateVideo()
    {
        var video = new SourceVideo { FrameFit = { Value = FrameFit.Fit } };
        // Anywhere but at the start of the scene.
        var element = new Element { Start = { Value = MediaTime.FromSeconds(7) }, Length = { Value = MediaTime.FromSeconds(4) } };
        element.Objects.Add(video);
        return (element, video, CanonicalTransformLayout.Ensure(video, CompositionContext.Default));
    }
}

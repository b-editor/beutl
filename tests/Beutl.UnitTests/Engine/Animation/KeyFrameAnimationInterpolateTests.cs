using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Engine;
using Beutl.Graphics;

namespace Beutl.UnitTests.Engine.Animation;

public class KeyFrameAnimationInterpolateTests
{
    [TestCase(-1)]
    [TestCase(-0.5)]
    public void CircularEaseOut_before_zero_keeps_the_first_key_frame_value(double seconds)
    {
        KeyFrameAnimation<float> animation = CreateWidthAnimation(new CircularEaseOut());

        Assert.That(animation.Interpolate(MediaTime.FromSeconds(seconds)), Is.EqualTo(100f));
    }

    [TestCase(-1)]
    [TestCase(-0.6)]
    public void CircularEaseInOut_before_half_a_second_before_zero_keeps_the_first_key_frame_value(double seconds)
    {
        KeyFrameAnimation<float> animation = CreateWidthAnimation(new CircularEaseInOut());

        Assert.That(animation.Interpolate(MediaTime.FromSeconds(seconds)), Is.EqualTo(100f));
    }

    [TestCase(-2)]
    [TestCase(-1.5)]
    public void CircularEaseIn_before_minus_one_second_keeps_the_first_key_frame_value(double seconds)
    {
        KeyFrameAnimation<float> animation = CreateWidthAnimation(new CircularEaseIn());

        Assert.That(animation.Interpolate(MediaTime.FromSeconds(seconds)), Is.EqualTo(100f));
    }

    [TestCase(-14)]
    [TestCase(-13.5)]
    public void ElasticEaseOut_far_before_zero_keeps_the_first_key_frame_value(double seconds)
    {
        KeyFrameAnimation<float> animation = CreateWidthAnimation(new ElasticEaseOut());

        Assert.That(animation.Interpolate(MediaTime.FromSeconds(seconds)), Is.EqualTo(100f));
    }

    [TestCase(-14)]
    [TestCase(-13.5)]
    public void ExponentialEaseOut_far_before_zero_keeps_the_first_key_frame_value(double seconds)
    {
        KeyFrameAnimation<float> animation = CreateWidthAnimation(new ExponentialEaseOut());

        Assert.That(animation.Interpolate(MediaTime.FromSeconds(seconds)), Is.EqualTo(100f));
    }

    [TestCase(0, 100f)]
    [TestCase(0.5, 100f)]
    [TestCase(1, 100f)]
    [TestCase(2, 150f)]
    [TestCase(3, 200f)]
    public void Values_from_zero_through_the_last_key_frame_stay_the_same(double seconds, float expected)
    {
        KeyFrameAnimation<float> animation = CreateWidthAnimation(new CircularEaseOut());

        Assert.That(animation.Interpolate(MediaTime.FromSeconds(seconds)), Is.EqualTo(expected));
    }

    [Test]
    public void Separated_component_before_zero_keeps_the_first_key_frame_value()
    {
        var property = new AnimatableProperty<Point>(new Point(0, 0));
        property.SetAttributes("Position", []);
        var split = (IComponentAnimation<Point>)ComponentAnimations.Separate(property);
        var x = (AnimatableProperty<float>)split.Components[0];
        KeyFrameAnimation<float> animation = CreateWidthAnimation(new CircularEaseOut());
        x.SetKeyFrameAnimation(animation);

        Assert.That(animation.HierarchicalParent, Is.InstanceOf<IComponentInterpolator<float>>());
        Assert.That(animation.Interpolate(MediaTime.FromSeconds(-1)), Is.EqualTo(100f));
        Assert.That(animation.Interpolate(MediaTime.FromSeconds(-0.5)), Is.EqualTo(100f));
        Assert.That(animation.Interpolate(MediaTime.Zero), Is.EqualTo(100f));
        Assert.That(animation.Interpolate(MediaTime.FromSeconds(1)), Is.EqualTo(100f));
        Assert.That(animation.Interpolate(MediaTime.FromSeconds(3)), Is.EqualTo(200f));
    }

    private static KeyFrameAnimation<float> CreateWidthAnimation(Easing firstEasing)
    {
        var animation = new KeyFrameAnimation<float>();
        animation.KeyFrames.Add(new KeyFrame<float>
        {
            KeyTime = { Value = MediaTime.FromSeconds(1) },
            Value = { Value = 100 },
            Easing = { Value = firstEasing },
        });
        animation.KeyFrames.Add(new KeyFrame<float>
        {
            KeyTime = { Value = MediaTime.FromSeconds(3) },
            Value = { Value = 200 },
        });
        return animation;
    }
}

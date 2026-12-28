using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.UnitTests.TestInfrastructure;

namespace Beutl.UnitTests.Engine.Animation;

[TestFixture]
public class SplineEasingHelperTests
{
    // Each half is rescaled to the unit square, so mapping it back must trace the original curve on its side
    // of the split.
    [Test]
    public void SplitByT_HalvesReproduceTheOriginalCurve()
    {
        var src = new SplineEasing(0.42f, 0f, 0.58f, 1f);
        const float t = 0.4f;
        float splitValue = src.Ease(t);

        var (left, right) = SplineEasingHelper.SplitByT(src, t);

        Assert.Multiple(() =>
        {
            foreach (float x in new[] { 0.1f, 0.2f, 0.3f })
            {
                Assert.That(left.Ease(x / t) * splitValue, Is.EqualTo(src.Ease(x)).Within(2e-3), $"left at {x}");
            }

            foreach (float x in new[] { 0.5f, 0.7f, 0.9f })
            {
                Assert.That(
                    splitValue + (right.Ease((x - t) / (1 - t)) * (1 - splitValue)),
                    Is.EqualTo(src.Ease(x)).Within(2e-3),
                    $"right at {x}");
            }
        });
    }

    [TestCase(0.83f, 0.17f, 0.030f)]
    [TestCase(0.85f, 0.15f, 0.045f)]
    [TestCase(0.87f, 0.13f, 0.055f)]
    [TestCase(1f, 0.5f, 0.035f)]
    [TestCase(1f, 0f, 0.22f)]
    public void SplitByT_SteepSplinesProduceValidHalves(float x1, float x2, float tolerance)
    {
        var src = new SplineEasing(x1, 0f, x2, 1f);

        for (int frame = 1; frame < 60; frame++)
        {
            float t = frame / 60f;
            float splitValue = src.Ease(t);
            var (left, right) = SplineEasingHelper.SplitByT(src, t);

            for (int sample = 0; sample <= 120; sample++)
            {
                float x = sample / 120f;
                float actual = x <= t
                    ? left.Ease(x / t) * splitValue
                    : splitValue + right.Ease((x - t) / (1 - t)) * (1 - splitValue);
                Assert.That(actual, Is.EqualTo(src.Ease(x)).Within(tolerance),
                    $"split on frame {frame}, sampled at {x}");
            }
        }
    }

    [TestCase(0f, -0.22417511f, 0.25f)]
    [TestCase(1.22417511f, 1f, 0.75f)]
    public void SplitByT_OvershootingFallbackUsesOriginalSplitValue(float y1, float y2, float t)
    {
        var src = new SplineEasing(1f, y1, 0f, y2);
        float splitValue = src.Ease(t);
        var (left, right) = SplineEasingHelper.SplitByT(src, t);

        for (int sample = 0; sample <= 1000; sample++)
        {
            float x = sample / 1000f;
            float actual = x <= t
                ? left.Ease(x / t) * splitValue
                : splitValue + right.Ease((x - t) / (1 - t)) * (1 - splitValue);
            Assert.That(actual, Is.InRange(-0.05f, 1.05f), $"sampled at {x}");
        }
    }

    [TestCase(-1f)]
    [TestCase(2f)]
    public void SplitByT_OutOfRangeT_DoesNotThrow(float t)
    {
        var src = new SplineEasing();
        Assert.DoesNotThrow(() => SplineEasingHelper.SplitByT(src, t));
    }

    [Test]
    public void Remove_NonNumberType_FallsBackToRemoveAt()
    {
        var animation = new KeyFrameAnimation<bool>();
        animation.KeyFrames.Add(new KeyFrame<bool> { KeyTime = { Value = MediaTime.FromSeconds(0) }, Value = { Value = false } });
        animation.KeyFrames.Add(new KeyFrame<bool> { KeyTime = { Value = MediaTime.FromSeconds(1) }, Value = { Value = true } });

        SplineEasingHelper.Remove(animation, 1);

        Assert.That(animation.KeyFrames, Has.Count.EqualTo(1));
    }

    [Test]
    public void Move_NonNumberType_OnlyAdjustsKeyTime()
    {
        var animation = new KeyFrameAnimation<bool>();
        var kf = new KeyFrame<bool> { KeyTime = { Value = MediaTime.FromSeconds(1) }, Value = { Value = true } };
        animation.KeyFrames.Add(new KeyFrame<bool> { KeyTime = { Value = MediaTime.FromSeconds(0) }, Value = { Value = false } });
        animation.KeyFrames.Add(kf);

        SplineEasingHelper.Move(animation, kf, MediaTime.FromSeconds(2));

        Assert.That(kf.KeyTime.Value, Is.EqualTo(MediaTime.FromSeconds(2)));
    }

    [Test]
    public void MoveAndRemove_DoNotKeepAnUnloadedValueTypeAlive()
    {
        WeakReference type = CollectibleTypes.Use(static valueType =>
        {
            var animation = (IKeyFrameAnimation)Activator.CreateInstance(typeof(KeyFrameAnimation<>).MakeGenericType(valueType))!;
            var keyFrame = (IKeyFrame)Activator.CreateInstance(typeof(KeyFrame<>).MakeGenericType(valueType))!;
            animation.KeyFrames.Add(keyFrame);
            SplineEasingHelper.Move(animation, keyFrame, keyFrame.KeyTime.Value);
            SplineEasingHelper.Remove(animation, 0);
        });

        Assert.That(CollectibleTypes.IsCollected(type), Is.True);
    }
}

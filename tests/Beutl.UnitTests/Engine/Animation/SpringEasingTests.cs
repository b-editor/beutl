using System.Text.Json;
using System.Text.Json.Nodes;
using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Serialization;

namespace Beutl.UnitTests.Engine.Animation;

public class SpringEasingTests
{
    [Test]
    public void Defaults_AreAnUnderdampedSpringAtRest()
    {
        var easing = new SpringEasing();

        Assert.Multiple(() =>
        {
            Assert.That(easing.Mass, Is.EqualTo(SpringEasing.DefaultMass));
            Assert.That(easing.Stiffness, Is.EqualTo(SpringEasing.DefaultStiffness));
            Assert.That(easing.Damping, Is.EqualTo(SpringEasing.DefaultDamping));
            Assert.That(easing.InitialVelocity, Is.EqualTo(SpringEasing.DefaultInitialVelocity));
        });
    }

    [TestCase(-float.MaxValue)]
    [TestCase(-1f)]
    [TestCase(0f)]
    public void Ease_AtOrBeforeZero_IsZero(float progress)
    {
        Assert.That(new SpringEasing().Ease(progress), Is.EqualTo(0f));
    }

    [Test]
    public void Ease_AtNegativeInfinity_IsZero()
    {
        Assert.That(new SpringEasing().Ease(float.NegativeInfinity), Is.EqualTo(0f));
    }

    [Test]
    public void Ease_AtNaN_IsZero()
    {
        Assert.That(new SpringEasing().Ease(float.NaN), Is.EqualTo(0f));
    }

    [TestCase(1f)]
    [TestCase(1.5f)]
    [TestCase(float.MaxValue)]
    [TestCase(float.PositiveInfinity)]
    public void Ease_AtOrAfterOne_IsOne(float progress)
    {
        Assert.That(new SpringEasing().Ease(progress), Is.EqualTo(1f));
    }

    [Test]
    public void UnderdampedSpring_OvershootsThenOscillatesAroundOne()
    {
        var easing = new SpringEasing();
        float peak = Enumerable.Range(0, 1001).Select(i => easing.Ease(i / 1000f)).Max();

        Assert.Multiple(() =>
        {
            // Damping ratio 0.5 overshoots by exp(-pi * 0.5 / sqrt(0.75)) ~= 16%.
            Assert.That(peak, Is.GreaterThan(1.1f));
            Assert.That(easing.Ease(0.5f), Is.EqualTo(1.0746f).Within(1e-3));
            Assert.That(easing.Ease(0.25f), Is.GreaterThan(1f));
            Assert.That(easing.Ease(0.75f), Is.LessThan(1f));
            Assert.That(easing.Ease(0.99f), Is.EqualTo(1f).Within(0.01));
        });
    }

    [Test]
    public void LightlyDampedSpring_OvershootsFarther()
    {
        var easing = new SpringEasing { Damping = 2f };
        float peak = Enumerable.Range(0, 1001).Select(i => easing.Ease(i / 1000f)).Max();

        Assert.That(peak, Is.GreaterThan(1.6f));
    }

    [Test]
    public void UndampedSpring_OscillatesBetweenZeroAndTwo()
    {
        var easing = new SpringEasing { Damping = 0f };

        Assert.That(easing.Ease(0.25f), Is.EqualTo(1.801f).Within(1e-3));
        Assert.That(easing.Ease(0.5f), Is.EqualTo(0.7163f).Within(1e-3));
    }

    [Test]
    public void CriticallyDampedSpring_ReachesOneMonotonicallyWithoutOvershoot()
    {
        // Critical damping for mass 1, stiffness 100 is 2 * sqrt(1 * 100) = 20.
        var easing = new SpringEasing(mass: 1f, stiffness: 100f, damping: 20f);
        float previous = easing.Ease(0f);

        for (int i = 1; i <= 100; i++)
        {
            float value = easing.Ease(i / 100f);
            Assert.That(value, Is.InRange(0f, 1f), $"progress {i / 100f}");
            Assert.That(value, Is.GreaterThanOrEqualTo(previous), $"progress {i / 100f}");
            previous = value;
        }

        Assert.Multiple(() =>
        {
            Assert.That(easing.Ease(0.1f), Is.EqualTo(0.2642f).Within(1e-3));
            Assert.That(easing.Ease(0.5f), Is.EqualTo(0.9596f).Within(1e-3));
        });
    }

    [Test]
    public void OverdampedSpring_ApproachesOneMonotonicallyWithoutOvershoot()
    {
        var easing = new SpringEasing(mass: 1f, stiffness: 100f, damping: 30f);
        var critical = new SpringEasing(mass: 1f, stiffness: 100f, damping: 20f);
        float previous = easing.Ease(0f);

        for (int i = 1; i <= 100; i++)
        {
            float value = easing.Ease(i / 100f);
            Assert.That(value, Is.InRange(0f, 1f), $"progress {i / 100f}");
            Assert.That(value, Is.GreaterThanOrEqualTo(previous), $"progress {i / 100f}");
            previous = value;
        }

        Assert.Multiple(() =>
        {
            Assert.That(easing.Ease(0.5f), Is.EqualTo(0.8266f).Within(1e-3));
            Assert.That(easing.Ease(0.25f), Is.LessThan(critical.Ease(0.25f)));
        });
    }

    [Test]
    public void NearCriticalDamping_IsContinuousAcrossTheBoundary()
    {
        var justUnder = new SpringEasing(mass: 1f, stiffness: 100f, damping: 19.9f);
        var critical = new SpringEasing(mass: 1f, stiffness: 100f, damping: 20f);
        var justOver = new SpringEasing(mass: 1f, stiffness: 100f, damping: 20.1f);

        Assert.Multiple(() =>
        {
            Assert.That(justUnder.Ease(0.5f), Is.EqualTo(critical.Ease(0.5f)).Within(0.01));
            Assert.That(justOver.Ease(0.5f), Is.EqualTo(critical.Ease(0.5f)).Within(0.01));
        });
    }

    [Test]
    public void MassAndStiffness_ScaleTheMotion()
    {
        // Doubling the mass at the same stiffness slows the spring down.
        var heavier = new SpringEasing(mass: 2f, stiffness: 100f, damping: 10f);

        Assert.That(heavier.Ease(0.5f), Is.EqualTo(1.3004f).Within(1e-3));
        Assert.That(heavier.Ease(0.1f), Is.LessThan(new SpringEasing().Ease(0.1f)));
    }

    [Test]
    public void PositiveInitialVelocity_StartsMovingImmediately()
    {
        var easing = new SpringEasing { InitialVelocity = 5f };
        var negative = new SpringEasing { InitialVelocity = -5f };

        Assert.Multiple(() =>
        {
            Assert.That(easing.Ease(0.1f), Is.GreaterThan(new SpringEasing().Ease(0.1f)));
            Assert.That(easing.Ease(0.001f) / 0.001f, Is.EqualTo(5f).Within(0.1));
            Assert.That(negative.Ease(0.05f), Is.LessThan(0f));
        });
    }

    [TestCase(0f)]
    [TestCase(-1f)]
    [TestCase(float.NaN)]
    [TestCase(float.PositiveInfinity)]
    [TestCase(float.NegativeInfinity)]
    public void Mass_RejectsNonPositiveOrNonFiniteValues(float value)
    {
        var easing = new SpringEasing();

        Assert.Throws<ArgumentException>(() => easing.Mass = value);
        Assert.That(easing.Mass, Is.EqualTo(SpringEasing.DefaultMass));
    }

    [TestCase(0f)]
    [TestCase(-100f)]
    [TestCase(float.NaN)]
    [TestCase(float.PositiveInfinity)]
    [TestCase(float.NegativeInfinity)]
    public void Stiffness_RejectsNonPositiveOrNonFiniteValues(float value)
    {
        var easing = new SpringEasing();

        Assert.Throws<ArgumentException>(() => easing.Stiffness = value);
        Assert.That(easing.Stiffness, Is.EqualTo(SpringEasing.DefaultStiffness));
    }

    [TestCase(-1f)]
    [TestCase(float.NaN)]
    [TestCase(float.PositiveInfinity)]
    [TestCase(float.NegativeInfinity)]
    public void Damping_RejectsNegativeOrNonFiniteValues(float value)
    {
        var easing = new SpringEasing();

        Assert.Throws<ArgumentException>(() => easing.Damping = value);
        Assert.That(easing.Damping, Is.EqualTo(SpringEasing.DefaultDamping));
    }

    [TestCase(float.NaN)]
    [TestCase(float.PositiveInfinity)]
    [TestCase(float.NegativeInfinity)]
    public void InitialVelocity_RejectsNonFiniteValues(float value)
    {
        var easing = new SpringEasing();

        Assert.Throws<ArgumentException>(() => easing.InitialVelocity = value);
        Assert.That(easing.InitialVelocity, Is.EqualTo(SpringEasing.DefaultInitialVelocity));
    }

    [Test]
    public void Constructor_RejectsInvalidParameters()
    {
        Assert.Throws<ArgumentException>(() => new SpringEasing(mass: 0f, stiffness: 100f, damping: 10f));
        Assert.Throws<ArgumentException>(() => new SpringEasing(mass: 1f, stiffness: -1f, damping: 10f));
        Assert.Throws<ArgumentException>(() => new SpringEasing(mass: 1f, stiffness: 100f, damping: -1f));
    }

    [Test]
    public void Changed_FiresForEachSuccessfulChangeAndNotForRejectedOnes()
    {
        var easing = new SpringEasing();
        int count = 0;
        easing.Changed += (_, _) => count++;

        easing.Mass = 2f;
        easing.Stiffness = 50f;
        easing.Damping = 0f;
        easing.InitialVelocity = -1f;
        Assert.That(count, Is.EqualTo(4));

        Assert.Throws<ArgumentException>(() => easing.Mass = 0f);
        Assert.That(count, Is.EqualTo(4));
    }

    [TestCaseSource(nameof(ExtremeSprings))]
    public void ExtremeParameters_StillReturnFiniteValues(SpringEasing easing)
    {
        foreach (float progress in new[] { 0.001f, 0.1f, 0.25f, 0.5f, 0.9f, 0.99f })
        {
            Assert.That(easing.Ease(progress), Is.Not.NaN, $"progress {progress}");
            Assert.That(float.IsInfinity(easing.Ease(progress)), Is.False, $"progress {progress}");
        }
    }

    private static IEnumerable<SpringEasing> ExtremeSprings()
    {
        yield return new SpringEasing(float.MaxValue, float.MaxValue, float.MaxValue, float.MaxValue);
        yield return new SpringEasing(1e-30f, 1e30f, 1e30f, 1e30f);
        yield return new SpringEasing(1e-30f, 1e30f, 0f, 0f);
        yield return new SpringEasing(float.MaxValue, 1e-30f, 0f, float.MaxValue);
        yield return new SpringEasing(1f, 1f, float.MaxValue, 0f);
        yield return new SpringEasing(1f, 100f, 10f, float.MaxValue);
    }

    [TestCaseSource(nameof(RangeSprings))]
    public void OutputRange_ContainsEverySampledValue(SpringEasing easing)
    {
        Assert.That(easing.TryGetOutputRange(out float minimum, out float maximum), Is.True);
        for (int i = 0; i <= 1000; i++)
        {
            float value = easing.Ease(i / 1000f);
            Assert.That(value, Is.InRange(minimum, maximum), $"progress {i / 1000f}");
        }
    }

    private static IEnumerable<SpringEasing> RangeSprings()
    {
        yield return new SpringEasing();
        yield return new SpringEasing(mass: 1f, stiffness: 100f, damping: 20f);
        yield return new SpringEasing(mass: 1f, stiffness: 100f, damping: 30f);
        yield return new SpringEasing(mass: 2f, stiffness: 50f, damping: 3f, initialVelocity: -4f);
        yield return new SpringEasing(mass: 1f, stiffness: 100f, damping: 0f, initialVelocity: 5f);
    }

    [Test]
    public void OutputRange_WhenTheBoundExceedsFloatRange_ReportsUnknown()
    {
        var easing = new SpringEasing(mass: 1f, stiffness: 1f, damping: 0.1f, initialVelocity: float.MaxValue);

        Assert.That(easing.TryGetOutputRange(out _, out _), Is.False);
        Assert.That(float.IsFinite(easing.Ease(0.5f)), Is.True);
    }

    [Test]
    public void JsonSerializer_RoundTrip_PreservesTypeDiscriminatorAndParameters()
    {
        Easing source = new SpringEasing(2.5f, 80f, 7.5f, -1.25f);

        JsonObject json = JsonSerializer.SerializeToNode(source, JsonHelper.SerializerOptions)!.AsObject();
        var restored = JsonSerializer.Deserialize<Easing>(json, JsonHelper.SerializerOptions) as SpringEasing;

        Assert.Multiple(() =>
        {
            Assert.That(json.GetDiscriminator(), Is.EqualTo(typeof(SpringEasing)));
            Assert.That(restored, Is.Not.Null);
            Assert.That(restored!.Mass, Is.EqualTo(2.5f));
            Assert.That(restored.Stiffness, Is.EqualTo(80f));
            Assert.That(restored.Damping, Is.EqualTo(7.5f));
            Assert.That(restored.InitialVelocity, Is.EqualTo(-1.25f));
            Assert.That(restored.Ease(0.3f), Is.EqualTo(source.Ease(0.3f)));
        });
    }

    [Test]
    public void JsonSerializer_LegacyTypeName_RestoresDefaultSpring()
    {
        string json = JsonSerializer.Serialize(TypeFormat.ToString(typeof(SpringEasing)), JsonHelper.SerializerOptions);

        var restored = JsonSerializer.Deserialize<Easing>(json, JsonHelper.SerializerOptions) as SpringEasing;

        Assert.Multiple(() =>
        {
            Assert.That(restored, Is.Not.Null);
            Assert.That(restored!.Mass, Is.EqualTo(SpringEasing.DefaultMass));
            Assert.That(restored.Stiffness, Is.EqualTo(SpringEasing.DefaultStiffness));
            Assert.That(restored.Damping, Is.EqualTo(SpringEasing.DefaultDamping));
            Assert.That(restored.InitialVelocity, Is.EqualTo(SpringEasing.DefaultInitialVelocity));
        });
    }

    [TestCase("Mass", "0")]
    [TestCase("Mass", "-1")]
    [TestCase("Stiffness", "0")]
    [TestCase("Damping", "-0.5")]
    [TestCase("Mass", "\"NaN\"")]
    [TestCase("InitialVelocity", "\"Infinity\"")]
    public void JsonSerializer_InvalidSpringParameters_ThrowJsonException(string property, string value)
    {
        string discriminator = TypeFormat.ToString(typeof(SpringEasing));
        string json = $$"""{"$type":"{{discriminator}}","{{property}}":{{value}}}""";

        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<Easing>(json, JsonHelper.SerializerOptions));
    }

    private static KeyFrameAnimation<float> BuildAnimation()
    {
        var animation = new KeyFrameAnimation<float> { UseGlobalClock = { Value = true } };
        animation.KeyFrames.Add(new KeyFrame<float>
        {
            KeyTime = { Value = MediaTime.Zero },
            Value = { Value = 0f },
            Easing = { Value = new LinearEasing() },
        });
        animation.KeyFrames.Add(new KeyFrame<float>
        {
            KeyTime = { Value = MediaTime.FromSeconds(2) },
            Value = { Value = 100f },
            Easing = { Value = new SpringEasing(2.5f, 80f, 7.5f, -1.25f) },
        });
        return animation;
    }

    [Test]
    public void KeyFrameAnimation_RoundTrip_PreservesSpringParameters()
    {
        JsonObject json = CoreSerializer.SerializeToJsonObject(BuildAnimation());

        JsonObject easingJson = json["KeyFrames"]![1]![nameof(KeyFrame.Easing)]!.AsObject();
        var restored = (KeyFrameAnimation<float>)CoreSerializer.DeserializeFromJsonObject(json, typeof(KeyFrameAnimation<float>));
        var spring = ((KeyFrame<float>)restored.KeyFrames[1]).Easing.Value as SpringEasing;

        Assert.Multiple(() =>
        {
            Assert.That(easingJson.GetDiscriminator(), Is.EqualTo(typeof(SpringEasing)));
            Assert.That(spring, Is.Not.Null);
            Assert.That(spring!.Mass, Is.EqualTo(2.5f));
            Assert.That(spring.Stiffness, Is.EqualTo(80f));
            Assert.That(spring.Damping, Is.EqualTo(7.5f));
            Assert.That(spring.InitialVelocity, Is.EqualTo(-1.25f));
        });
    }

    [Test]
    public void KeyFrameAnimation_LegacyTypeName_RestoresDefaultSpring()
    {
        JsonObject json = CoreSerializer.SerializeToJsonObject(BuildAnimation());
        json["KeyFrames"]![1]![nameof(KeyFrame.Easing)] = TypeFormat.ToString(typeof(SpringEasing));

        var restored = (KeyFrameAnimation<float>)CoreSerializer.DeserializeFromJsonObject(json, typeof(KeyFrameAnimation<float>));
        var spring = ((KeyFrame<float>)restored.KeyFrames[1]).Easing.Value as SpringEasing;

        Assert.Multiple(() =>
        {
            Assert.That(spring, Is.Not.Null);
            Assert.That(spring!.Mass, Is.EqualTo(SpringEasing.DefaultMass));
            Assert.That(spring.Stiffness, Is.EqualTo(SpringEasing.DefaultStiffness));
            Assert.That(spring.Damping, Is.EqualTo(SpringEasing.DefaultDamping));
        });
    }

    [Test]
    public void KeyFrameAnimation_InvalidSpringParameters_FallBackToLinear()
    {
        JsonObject json = CoreSerializer.SerializeToJsonObject(BuildAnimation());
        json["KeyFrames"]![1]![nameof(KeyFrame.Easing)]!.AsObject()["Mass"] = -1f;

        var restored = (KeyFrameAnimation<float>)CoreSerializer.DeserializeFromJsonObject(json, typeof(KeyFrameAnimation<float>));

        Assert.That(((KeyFrame<float>)restored.KeyFrames[1]).Easing.Value, Is.InstanceOf<LinearEasing>());
    }
}

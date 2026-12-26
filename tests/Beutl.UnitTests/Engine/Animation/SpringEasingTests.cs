using System.Text.Json;
using System.Text.Json.Nodes;
using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Media;
using Beutl.Serialization;

namespace Beutl.UnitTests.Engine.Animation;

public class SpringEasingTests
{
    private static readonly SpringEasing s_underdamped = new(1f, 100f, 10f);
    private static readonly SpringEasing s_criticallyDamped = new(1f, 100f, 20f);
    private static readonly SpringEasing s_overdamped = new(1f, 100f, 40f);
    private static readonly SpringEasing s_undamped = new(1f, 100f, 0f);

    private static IEnumerable<SpringEasing> Regimes()
    {
        yield return s_underdamped;
        yield return s_criticallyDamped;
        yield return s_overdamped;
        yield return s_undamped;
        yield return new SpringEasing(0.5f, 30f, 2f, 3f);
        yield return new SpringEasing(4f, 10f, 90f, -2f);
    }

    [Test]
    public void Defaults_AreTheDocumentedOnes()
    {
        var spring = new SpringEasing();

        Assert.Multiple(() =>
        {
            Assert.That(spring.Mass, Is.EqualTo(1f));
            Assert.That(spring.Stiffness, Is.EqualTo(100f));
            Assert.That(spring.Damping, Is.EqualTo(10f));
            Assert.That(spring.InitialVelocity, Is.EqualTo(0f));
        });
    }

    [TestCaseSource(nameof(Regimes))]
    public void Ease_StartsAtZeroAndSettlesAtOne(SpringEasing spring)
    {
        Assert.Multiple(() =>
        {
            Assert.That(spring.Ease(0f), Is.EqualTo(0f));
            Assert.That(spring.Ease(1f), Is.EqualTo(1f));
            Assert.That(spring.Ease(-0.5f), Is.EqualTo(0f));
            Assert.That(spring.Ease(1.5f), Is.EqualTo(1f));
        });
    }

    [TestCaseSource(nameof(Regimes))]
    public void Ease_HasNoJumpAtTheEnd(SpringEasing spring)
    {
        Assert.That(Math.Abs(spring.Ease(1f) - spring.Ease(0.999f)), Is.LessThan(0.02f));
    }

    [Test]
    public void UnderdampedSpring_OvershootsAndOscillates()
    {
        float peak = Enumerable.Range(0, 1001).Max(i => s_underdamped.Ease(i / 1000f));
        // After the first peak the spring swings back under the target before settling on it.
        float trough = Enumerable.Range(500, 501).Min(i => s_underdamped.Ease(i / 1000f));

        Assert.Multiple(() =>
        {
            Assert.That(peak, Is.GreaterThan(1.1f));
            Assert.That(trough, Is.LessThan(1f).And.GreaterThan(0.9f));
        });
    }

    [Test]
    public void CriticallyDampedSpring_RisesMonotonicallyWithoutOvershoot()
    {
        float previous = float.NegativeInfinity;
        for (int i = 0; i <= 200; i++)
        {
            float value = s_criticallyDamped.Ease(i / 200f);
            Assert.That(value, Is.GreaterThanOrEqualTo(previous - 1e-6f), $"not monotonic at {i / 200f}");
            Assert.That(value, Is.LessThanOrEqualTo(1f + 1e-6f));
            previous = value;
        }
    }

    [Test]
    public void OverdampedSpring_RisesSlowerThanCriticallyDamped()
    {
        Assert.That(s_overdamped.Ease(0.5f), Is.LessThan(s_criticallyDamped.Ease(0.5f)));
    }

    [Test]
    public void UndampedSpring_MatchesTheAnalyticStepResponse()
    {
        // Mass 1, Stiffness pi^2, no damping, no initial velocity: x(t) = 1 - cos(pi t) before the
        // settle blend, which at t = 1/2 contributes (1 - x(1)) * smootherstep(1/2) = (1 - 2) * 1/2.
        var spring = new SpringEasing(1f, (float)(Math.PI * Math.PI), 0f);

        Assert.That(spring.Ease(0.5f), Is.EqualTo(0.5f).Within(0.01));
    }

    [Test]
    public void CriticallyDampedSpring_MatchesTheAnalyticStepResponse()
    {
        // Mass 1, Stiffness 100, Damping 20: x(0.1) = 1 + e^-1 * (-1 - 10 * 0.1), and the blend is negligible there.
        Assert.That(s_criticallyDamped.Ease(0.1f), Is.EqualTo(0.2642f).Within(0.002));
    }

    [Test]
    public void InitialVelocity_PushesTheStartOfTheCurve()
    {
        var still = new SpringEasing(1f, 100f, 10f, 0f);
        var thrown = new SpringEasing(1f, 100f, 10f, 5f);

        Assert.That(thrown.Ease(0.1f), Is.GreaterThan(still.Ease(0.1f)));
    }

    [TestCaseSource(nameof(Regimes))]
    public void TryGetOutputRange_CoversEverySampledValue(SpringEasing spring)
    {
        Assert.That(spring.TryGetOutputRange(out float minimum, out float maximum), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(float.IsFinite(minimum), Is.True);
            Assert.That(float.IsFinite(maximum), Is.True);
            Assert.That(minimum, Is.LessThanOrEqualTo(0f));
            Assert.That(maximum, Is.GreaterThanOrEqualTo(1f));
        });

        for (int i = 0; i <= 1000; i++)
        {
            float value = spring.Ease(i / 1000f);
            Assert.That(
                value,
                Is.GreaterThanOrEqualTo(minimum - 1e-6f).And.LessThanOrEqualTo(maximum + 1e-6f),
                $"sample {i} escaped at {value}"
            );
        }
    }

    [Test]
    public void InvalidParameters_AreRejectedWithoutChangingTheSpring()
    {
        var spring = new SpringEasing();
        Assert.Multiple(() =>
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => spring.Mass = 0f);
            Assert.Throws<ArgumentOutOfRangeException>(() => spring.Mass = -1f);
            Assert.Throws<ArgumentOutOfRangeException>(() => spring.Mass = float.NaN);
            Assert.Throws<ArgumentOutOfRangeException>(() => spring.Stiffness = 0f);
            Assert.Throws<ArgumentOutOfRangeException>(() => spring.Stiffness = float.PositiveInfinity);
            Assert.Throws<ArgumentOutOfRangeException>(() => spring.Damping = -0.1f);
            Assert.Throws<ArgumentOutOfRangeException>(() => spring.InitialVelocity = float.NaN);
            Assert.Throws<ArgumentOutOfRangeException>(() => new SpringEasing(0f, 100f, 10f));
            Assert.Throws<ArgumentOutOfRangeException>(() => new SpringEasing(1f, 100f, -1f));
        });

        Assert.Multiple(() =>
        {
            Assert.That(spring.Mass, Is.EqualTo(1f));
            Assert.That(spring.Stiffness, Is.EqualTo(100f));
            Assert.That(spring.Damping, Is.EqualTo(10f));
        });
    }

    [Test]
    public void ParameterChange_RaisesChanged()
    {
        var spring = new SpringEasing();
        int count = 0;
        spring.Changed += (_, _) => count++;

        spring.Mass = 2f;
        spring.Damping = 4f;

        Assert.That(count, Is.EqualTo(2));
    }

    [Test]
    public void Copy_IsIndependentAndValuesEqualComparesParameters()
    {
        var spring = new SpringEasing(2f, 50f, 5f, 1f);
        var copy = (SpringEasing)spring.Copy();

        Assert.Multiple(() =>
        {
            Assert.That(copy, Is.Not.SameAs(spring));
            Assert.That(spring.ValuesEqual(copy), Is.True);
            Assert.That(spring.ValuesEqual(null), Is.False);
            Assert.That(spring.ValuesEqual(new SplineEasing()), Is.False);
            Assert.That(spring.ValuesEqual(new SpringEasing(2f, 50f, 6f, 1f)), Is.False);
        });

        spring.Mass = 9f;

        Assert.Multiple(() =>
        {
            Assert.That(copy.Mass, Is.EqualTo(2f));
            Assert.That(spring.ValuesEqual(copy), Is.False);
        });
    }

    [Test]
    public void ParameterAccess_RoundTripsByName()
    {
        var spring = new SpringEasing();

        Assert.Multiple(() =>
        {
            Assert.That(spring.ParameterNames, Is.EqualTo(new[] { "Mass", "Stiffness", "Damping", "InitialVelocity" }));
            Assert.That(spring.TrySetParameter(nameof(SpringEasing.Stiffness), 42f), Is.True);
            Assert.That(spring.TryGetParameter(nameof(SpringEasing.Stiffness), out float stiffness), Is.True);
            Assert.That(stiffness, Is.EqualTo(42f));
            Assert.That(spring.TrySetParameter("Missing", 1f), Is.False);
            Assert.That(spring.TryGetParameter("Missing", out _), Is.False);
        });
    }

    [Test]
    public void ConcurrentWholeStateSwaps_AreNeverSeenTorn()
    {
        var spring = new SpringEasing();
        var states = new[]
        {
            new JsonObject
            {
                ["Mass"] = 1,
                ["Stiffness"] = 100,
                ["Damping"] = 10,
                ["InitialVelocity"] = 0,
            },
            new JsonObject
            {
                ["Mass"] = 2,
                ["Stiffness"] = 800,
                ["Damping"] = 0,
                ["InitialVelocity"] = 5,
            },
        };
        using var stopped = new ManualResetEventSlim(false);
        var writer = Task.Run(() =>
        {
            int i = 0;
            while (!stopped.IsSet)
            {
                spring.TryReadParameters(states[i++ % 2]);
            }
        });

        try
        {
            for (int iteration = 0; iteration < 20000; iteration++)
            {
                var copy = (SpringEasing)spring.Copy();
                bool isFirst =
                    copy.Mass == 1f && copy.Stiffness == 100f && copy.Damping == 10f && copy.InitialVelocity == 0f;
                bool isSecond =
                    copy.Mass == 2f && copy.Stiffness == 800f && copy.Damping == 0f && copy.InitialVelocity == 5f;
                Assert.That(
                    isFirst || isSecond,
                    Is.True,
                    $"torn state Mass={copy.Mass} Stiffness={copy.Stiffness} Damping={copy.Damping} V={copy.InitialVelocity}"
                );
                Assert.That(float.IsFinite(spring.Ease(0.37f)), Is.True);
                Assert.That(spring.TryGetOutputRange(out _, out _), Is.True);
            }
        }
        finally
        {
            stopped.Set();
            writer.Wait(TimeSpan.FromSeconds(10));
        }
    }

    [Test]
    public void JsonSerializer_RoundTripsParametersAndDiscriminator()
    {
        Easing source = new SpringEasing(2f, 250f, 3f, -1.5f);

        JsonObject json = JsonSerializer.SerializeToNode(source, JsonHelper.SerializerOptions)!.AsObject();
        var restored = JsonSerializer.Deserialize<Easing>(json, JsonHelper.SerializerOptions) as SpringEasing;

        Assert.Multiple(() =>
        {
            Assert.That(json.GetDiscriminator(), Is.EqualTo(typeof(SpringEasing)));
            Assert.That(restored, Is.Not.Null);
            Assert.That(restored!.Mass, Is.EqualTo(2f));
            Assert.That(restored.Stiffness, Is.EqualTo(250f));
            Assert.That(restored.Damping, Is.EqualTo(3f));
            Assert.That(restored.InitialVelocity, Is.EqualTo(-1.5f));
            Assert.That(restored.Ease(0.31f), Is.EqualTo(source.Ease(0.31f)));
        });
    }

    [TestCase("""{"$type":"[Beutl.Engine]Beutl.Animation.Easings:SpringEasing","Mass":0}""")]
    [TestCase("""{"$type":"[Beutl.Engine]Beutl.Animation.Easings:SpringEasing","Stiffness":-5}""")]
    [TestCase("""{"$type":"[Beutl.Engine]Beutl.Animation.Easings:SpringEasing","Damping":-0.1}""")]
    [TestCase("""{"$type":"[Beutl.Engine]Beutl.Animation.Easings:SpringEasing","Mass":"abc"}""")]
    [TestCase("""{"$type":"[Beutl.Engine]Beutl.Animation.Easings:SpringEasing","Mass":true}""")]
    public void JsonSerializer_InvalidSpringParameters_ThrowJsonException(string json)
    {
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<Easing>(json, JsonHelper.SerializerOptions));
    }

    [Test]
    public void JsonSerializer_SpringObjectWithMissingParameters_UsesDefaults()
    {
        var restored =
            JsonSerializer.Deserialize<Easing>(
                """{"$type":"[Beutl.Engine]Beutl.Animation.Easings:SpringEasing","Stiffness":400}""",
                JsonHelper.SerializerOptions
            ) as SpringEasing;

        Assert.Multiple(() =>
        {
            Assert.That(restored, Is.Not.Null);
            Assert.That(restored!.Mass, Is.EqualTo(SpringEasing.DefaultMass));
            Assert.That(restored.Stiffness, Is.EqualTo(400f));
            Assert.That(restored.Damping, Is.EqualTo(SpringEasing.DefaultDamping));
        });
    }

    [Test]
    public void KeyFrame_SerializesSpringWithDiscriminatorAndParameters()
    {
        var frame = new KeyFrame<float>
        {
            KeyTime = { Value = MediaTime.FromSeconds(1) },
            Value = { Value = 10 },
            Easing = { Value = new SpringEasing(2f, 250f, 3f, -1.5f) },
        };

        JsonObject json = CoreSerializer.SerializeToJsonObject(frame);
        JsonObject easingJson = json[nameof(KeyFrame.Easing)]!.AsObject();
        var restored = (KeyFrame<float>)CoreSerializer.DeserializeFromJsonObject(json, typeof(KeyFrame<float>));
        var spring = restored.Easing.Value as SpringEasing;

        Assert.Multiple(() =>
        {
            Assert.That(easingJson.GetDiscriminator(), Is.EqualTo(typeof(SpringEasing)));
            Assert.That(easingJson["Mass"]!.GetValue<float>(), Is.EqualTo(2f));
            Assert.That(spring, Is.Not.Null);
            Assert.That(spring!.ValuesEqual(new SpringEasing(2f, 250f, 3f, -1.5f)), Is.True);
        });
    }

    [Test]
    public void KeyFrame_SpringWithInvalidParameters_FallsBackLosslessly()
    {
        var json = new JsonObject
        {
            ["Easing"] = new JsonObject
            {
                ["$type"] = "[Beutl.Engine]Beutl.Animation.Easings:SpringEasing",
                ["Mass"] = 0,
            },
            ["KeyTime"] = "00:00:01",
            ["Value"] = 10,
        };

        var restored = (KeyFrame<float>)CoreSerializer.DeserializeFromJsonObject(json, typeof(KeyFrame<float>));

        Assert.That(restored.Easing.Value, Is.TypeOf<LinearEasing>());
    }

    [Test]
    public void SpeedIntegrator_IntegratesAStiffSpringAndSeesParameterEdits()
    {
        var spring = new SpringEasing(1f, 10000f, 2f);
        var animation = new KeyFrameAnimation<float>();
        animation.KeyFrames.Add(new KeyFrame<float> { KeyTime = { Value = MediaTime.Zero }, Value = { Value = 0 } });
        animation.KeyFrames.Add(
            new KeyFrame<float>
            {
                KeyTime = { Value = MediaTime.FromSeconds(1) },
                Value = { Value = 200 },
                Easing = { Value = spring },
            }
        );
        using var integrator = new SpeedIntegrator();

        double integrated = integrator.Integrate(MediaTime.FromSeconds(1), animation).ToSeconds();

        // Trapezoid over the same curve the animator evaluates.
        double sampled = 0;
        const int steps = 20000;
        for (int i = 0; i < steps; i++)
        {
            double a = animation.Interpolate(MediaTime.FromSeconds(i / (double)steps)) / 100d;
            double b = animation.Interpolate(MediaTime.FromSeconds((i + 1) / (double)steps)) / 100d;
            sampled += (a + b) / 2 / steps;
        }

        Assert.That(integrated, Is.EqualTo(sampled).Within(0.01), $"integrated {integrated}, sampled {sampled}");

        spring.Damping = 500f;
        double afterEdit = integrator.Integrate(MediaTime.FromSeconds(1), animation).ToSeconds();
        Assert.That(afterEdit, Is.Not.EqualTo(integrated).Within(0.001));
    }

    [Test]
    public void CoreSerializer_SpringEasingNode_CarriesParametersForNodeGraphs()
    {
        // Declared as its own sealed type, a spring is written without $type; NodeGraphMembers
        // adds the discriminator a keyframe needs to read it back as a spring, not a spline.
        JsonNode node = CoreSerializer.SerializeToJsonNode(new SpringEasing(3f, 40f, 7f, 2f))!;
        var obj = node.AsObject();

        Assert.Multiple(() =>
        {
            Assert.That(obj["Mass"]!.GetValue<float>(), Is.EqualTo(3f));
            Assert.That(obj["Damping"]!.GetValue<float>(), Is.EqualTo(7f));
        });

        obj.WriteDiscriminator(typeof(SpringEasing));

        object restored = CoreSerializer.DeserializeFromJsonNode(obj, typeof(SpringEasing))!;
        Assert.That(((SpringEasing)restored).ValuesEqual(new SpringEasing(3f, 40f, 7f, 2f)), Is.True);
    }
}

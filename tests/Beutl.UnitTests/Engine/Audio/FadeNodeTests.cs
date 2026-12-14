using System.Collections.Immutable;
using System.Text.Json.Nodes;
using Beutl.Audio;
using Beutl.Audio.Composing;
using Beutl.Audio.Graph;
using Beutl.Audio.Graph.Nodes;
using Beutl.Composition;
using Beutl.Engine;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Source;
using Beutl.Serialization;
using Beutl.UnitTests.Engine.Graphics.Rendering;

namespace Beutl.UnitTests.Engine.Audio;

[TestFixture]
public class FadeNodeTests
{
    private const int Rate = 100;

    private static FadeNode CreateNode(
        double fadeInSeconds, double fadeOutSeconds, FadeCurve curve, double durationSeconds, int channels = 1)
    {
        return new FadeNode
        {
            FadeIn = Property.CreateExpression(MediaTime.FromSeconds(fadeInSeconds)),
            FadeOut = Property.CreateExpression(MediaTime.FromSeconds(fadeOutSeconds)),
            Curve = Property.CreateExpression(curve),
            Duration = MediaTime.FromSeconds(durationSeconds)
        };
    }

    private static AudioProcessContext ContextAt(double startSeconds, int sampleCount)
        => AudioTestContexts.Exact(MediaTime.FromSeconds(startSeconds), sampleCount, Rate);

    // Zero fades must pass the audio through untouched (the graph-level bypass that keeps
    // existing projects bit-identical is covered by SoundFadeTests).
    [Test]
    public void ZeroFade_PassesInputThroughUnchanged()
    {
        using var node = CreateNode(0, 0, FadeCurve.EqualPower, 2);
        node.AddInput(new ConstantInputNode(Rate, 2, 200, 0.75f));

        using AudioBuffer result = node.Process(ContextAt(0, 200));

        Assert.That(result.GetChannelData(0).ToArray(), Is.All.EqualTo(0.75f));
        Assert.That(result.GetChannelData(1).ToArray(), Is.All.EqualTo(0.75f));
    }

    [Test]
    public void NegativeFade_IsTreatedAsZero()
    {
        using var node = CreateNode(-1, -0.5, FadeCurve.Linear, 2);
        node.AddInput(new ConstantInputNode(Rate, 1, 200, 1f));

        using AudioBuffer result = node.Process(ContextAt(0, 200));

        Assert.That(result.GetChannelData(0).ToArray(), Is.All.EqualTo(1f));
    }

    [Test]
    public void FadeIn_LinearRampsFromZeroToUnity()
    {
        using var node = CreateNode(1, 0, FadeCurve.Linear, 2);
        node.AddInput(new ConstantInputNode(Rate, 1, 200, 1f));

        using AudioBuffer result = node.Process(ContextAt(0, 200));
        float[] data = result.GetChannelData(0).ToArray();

        Assert.Multiple(() =>
        {
            Assert.That(data[0], Is.EqualTo(0f).Within(1e-6f), "first sample starts at silence");
            Assert.That(data[25], Is.EqualTo(0.25f).Within(1e-6f));
            Assert.That(data[50], Is.EqualTo(0.5f).Within(1e-6f));
            Assert.That(data[99], Is.EqualTo(0.99f).Within(1e-6f));
            Assert.That(data[100], Is.EqualTo(1f).Within(1e-6f), "reaches unity at FadeIn");
            Assert.That(data[199], Is.EqualTo(1f).Within(1e-6f));
        });
    }

    [Test]
    public void FadeOut_LinearRampsFromUnityToZero()
    {
        using var node = CreateNode(0, 1, FadeCurve.Linear, 2);
        node.AddInput(new ConstantInputNode(Rate, 1, 200, 1f));

        using AudioBuffer result = node.Process(ContextAt(0, 200));
        float[] data = result.GetChannelData(0).ToArray();

        Assert.Multiple(() =>
        {
            Assert.That(data[0], Is.EqualTo(1f).Within(1e-6f));
            Assert.That(data[100], Is.EqualTo(1f).Within(1e-6f), "still unity at Duration - FadeOut");
            Assert.That(data[150], Is.EqualTo(0.5f).Within(1e-6f));
            Assert.That(data[199], Is.EqualTo(0.01f).Within(1e-6f), "approaches zero at Duration");
        });
    }

    // A window that starts mid-clip (the ClipNode has already rebased it to clip-local time)
    // must fade according to its position inside the clip, not from the window's start.
    [Test]
    public void WindowInsideClip_FollowsClipLocalPosition()
    {
        using var node = CreateNode(0, 1, FadeCurve.Linear, 2);
        node.AddInput(new ConstantInputNode(Rate, 1, 100, 1f));

        using AudioBuffer result = node.Process(ContextAt(1.5, 100));
        float[] data = result.GetChannelData(0).ToArray();

        Assert.Multiple(() =>
        {
            Assert.That(data[0], Is.EqualTo(0.5f).Within(1e-6f));
            Assert.That(data[49], Is.EqualTo(0.01f).Within(1e-6f));
        });
    }

    [Test]
    public void FadeIn_EqualPowerMidpointIsSine()
    {
        using var node = CreateNode(1, 1, FadeCurve.EqualPower, 4);
        node.AddInput(new ConstantInputNode(Rate, 1, 400, 1f));

        using AudioBuffer result = node.Process(ContextAt(0, 400));
        float[] data = result.GetChannelData(0).ToArray();

        Assert.That(data[50], Is.EqualTo(MathF.Sin(MathF.PI / 4f)).Within(1e-6f));
        // Fade-out is the same shape played backwards: t=3.5 is its midpoint too.
        Assert.That(data[350], Is.EqualTo(MathF.Sin(MathF.PI / 4f)).Within(1e-6f));
    }

    [TestCase(FadeCurve.EqualPower)]
    [TestCase(FadeCurve.Linear)]
    [TestCase(FadeCurve.Logarithmic)]
    [TestCase(FadeCurve.SCurve)]
    public void Shape_MapsEndpointsToZeroAndOne(FadeCurve curve)
    {
        Assert.Multiple(() =>
        {
            Assert.That(FadeNode.EvaluateShape(curve, 0f), Is.EqualTo(0f).Within(1e-6f));
            Assert.That(FadeNode.EvaluateShape(curve, 1f), Is.EqualTo(1f).Within(1e-6f));
            Assert.That(FadeNode.EvaluateShape(curve, -1f), Is.EqualTo(0f).Within(1e-6f), "clamps below zero");
            Assert.That(FadeNode.EvaluateShape(curve, 2f), Is.EqualTo(1f).Within(1e-6f), "clamps above one");
        });
    }

    [Test]
    public void Shape_MidpointsMatchTheirDefinitions()
    {
        Assert.Multiple(() =>
        {
            Assert.That(FadeNode.EvaluateShape(FadeCurve.Linear, 0.5f), Is.EqualTo(0.5f).Within(1e-6f));
            Assert.That(FadeNode.EvaluateShape(FadeCurve.EqualPower, 0.5f),
                Is.EqualTo(MathF.Sqrt(2f) / 2f).Within(1e-6f));
            Assert.That(FadeNode.EvaluateShape(FadeCurve.Logarithmic, 0.5f),
                Is.EqualTo(MathF.Log(1f + (MathF.E - 1f) * 0.5f)).Within(1e-6f));
            Assert.That(FadeNode.EvaluateShape(FadeCurve.SCurve, 0.5f), Is.EqualTo(0.5f).Within(1e-6f));
            Assert.That(FadeNode.EvaluateShape(FadeCurve.SCurve, 0.25f), Is.EqualTo(0.15625f).Within(1e-6f));
            Assert.That(FadeNode.EvaluateShape(FadeCurve.SCurve, 0.75f), Is.EqualTo(0.84375f).Within(1e-6f));
        });
    }

    [Test]
    public void Shape_UnknownCurveFallsBackToLinear()
    {
        Assert.That(FadeNode.EvaluateShape((FadeCurve)999, 0.3f), Is.EqualTo(0.3f).Within(1e-6f));
    }

    // FadeIn + FadeOut (2s) exceeds the clip (1s): both scale to 0.5s, so the envelope still
    // peaks at unity where they meet, with no discontinuity and no NaN.
    [Test]
    public void OverlappingFades_AreScaledProportionallyToFit()
    {
        using var node = CreateNode(1, 1, FadeCurve.Linear, 1);
        node.AddInput(new ConstantInputNode(Rate, 1, 100, 1f));

        using AudioBuffer result = node.Process(ContextAt(0, 100));
        float[] data = result.GetChannelData(0).ToArray();

        Assert.Multiple(() =>
        {
            Assert.That(data[0], Is.EqualTo(0f).Within(1e-6f));
            Assert.That(data[25], Is.EqualTo(0.5f).Within(1e-6f));
            Assert.That(data[50], Is.EqualTo(1f).Within(1e-6f), "scaled fades meet at unity");
            Assert.That(data[75], Is.EqualTo(0.5f).Within(1e-6f));
            Assert.That(data[99], Is.EqualTo(0.02f).Within(1e-6f));
            Assert.That(data, Is.All.InRange(0f, 1f));
            foreach (float sample in data)
            {
                Assert.That(float.IsFinite(sample), Is.True);
            }
        });
    }

    [Test]
    public void ScaleFadesToFit_KeepsFittingFadesAndScalesOverlaps()
    {
        long Sec(double seconds) => MediaTime.FromSeconds(seconds).Flicks;

        Assert.Multiple(() =>
        {
            Assert.That(FadeNode.ScaleFadesToFit(Sec(1), Sec(1), Sec(4)), Is.EqualTo((Sec(1), Sec(1))));
            Assert.That(FadeNode.ScaleFadesToFit(Sec(3), Sec(1), Sec(2)), Is.EqualTo((Sec(1.5), Sec(0.5))));
            Assert.That(FadeNode.ScaleFadesToFit(0, Sec(2), Sec(1)), Is.EqualTo((0, Sec(1))));
            Assert.That(FadeNode.ScaleFadesToFit(Sec(5), Sec(5), 0), Is.EqualTo((Sec(5), Sec(5))),
                "a non-positive duration leaves the fades unchanged");
        });
    }

    // Draining past the clip end: with a fade-out the tail is held at the fade-out's zero;
    // with only a fade-in it passes at unity, as it did before fades existed.
    [Test]
    public void Flush_TailFollowsEnvelopePastClipEnd()
    {
        using (var node = CreateNode(0, 1, FadeCurve.Linear, 2))
        {
            node.AddInput(new FlushConstantNode(Rate, 1, 1f));
            using AudioBuffer tail = node.Flush(ContextAt(2, 100));
            Assert.That(tail.GetChannelData(0).ToArray(), Is.All.EqualTo(0f));
        }

        using (var node = CreateNode(1, 0, FadeCurve.Linear, 2))
        {
            node.AddInput(new FlushConstantNode(Rate, 1, 1f));
            using AudioBuffer tail = node.Flush(ContextAt(2, 100));
            Assert.That(tail.GetChannelData(0).ToArray(), Is.All.EqualTo(1f));
        }
    }

    // Flush counterpart of ConstantInputNode: ProcessTail only ever sees what Flush hands it.
    private sealed class FlushConstantNode(int sampleRate, int channels, float value) : AudioNode
    {
        public override AudioBuffer Process(AudioProcessContext context) => CreateSilentFlush(context);

        public override AudioBuffer Flush(AudioProcessContext context)
        {
            var buffer = new AudioBuffer(sampleRate, channels, context.GetSampleCount());
            for (int ch = 0; ch < channels; ch++)
                buffer.GetChannelData(ch).Fill(value);
            return buffer;
        }
    }
}

[TestFixture]
public class SoundFadeTests
{
    private readonly DecoderRegistry _decoders = TestMediaHelper.CreateRegistry();

    [Test]
    public void Defaults_AreZeroFadesWithEqualPowerCurve()
    {
        var sound = new SourceSound();

        Assert.Multiple(() =>
        {
            Assert.That(sound.FadeIn.Value, Is.EqualTo(MediaTime.Zero));
            Assert.That(sound.FadeOut.Value, Is.EqualTo(MediaTime.Zero));
            Assert.That(sound.FadeCurve.Value, Is.EqualTo(FadeCurve.EqualPower));
            Assert.That(sound.FadeIn.Name, Is.EqualTo("FadeIn"));
            Assert.That(sound.FadeOut.Name, Is.EqualTo("FadeOut"));
            Assert.That(sound.FadeCurve.Name, Is.EqualTo("FadeCurve"));
        });
    }

    private (SourceSound Sound, Sound.Resource Resource) CreateSound(double fadeInSeconds, double fadeOutSeconds)
    {
        string path = TestMediaHelper.CreateTestAudioFile(sampleRate: 44100, channels: 2, durationSeconds: 5.0);
        var source = new SoundSource();
        source.ReadFrom(new Uri(path));
        var range = new TimeRange(MediaTime.FromSeconds(1), MediaTime.FromSeconds(4));
        var sound = new SourceSound
        {
            Source = { Value = source },
            TimeRange = { Value = range },
            FadeIn = { Value = MediaTime.FromSeconds(fadeInSeconds) },
            FadeOut = { Value = MediaTime.FromSeconds(fadeOutSeconds) },
            FadeCurve = { Value = FadeCurve.Linear }
        };
        var resource = sound.ToResource(new CompositionContext(MediaTime.Zero) { Decoders = _decoders });
        return (sound, resource);
    }

    [Test]
    public void Compose_ZeroFades_ComposesNoFadeNode()
    {
        var (sound, resource) = CreateSound(0, 0);
        using var resourceOwner = resource;
        using var context = new AudioContext(44100, 2);

        sound.Compose(context, resource);

        Assert.Multiple(() =>
        {
            Assert.That(context.Nodes.OfType<FadeNode>(), Is.Empty,
                "zero fades must not add a node, keeping existing graphs unchanged");
            Assert.That(context.Nodes.OfType<ClipNode>().Count(), Is.EqualTo(1));
        });
    }

    [Test]
    public void Compose_WithFade_ComposesFadeNodeInsideClipNode()
    {
        var (sound, resource) = CreateSound(0.25, 0.5);
        using var resourceOwner = resource;
        using var context = new AudioContext(44100, 2);

        sound.Compose(context, resource);

        FadeNode fade = context.Nodes.OfType<FadeNode>().Single();
        ClipNode clip = context.Nodes.OfType<ClipNode>().Single();
        Assert.Multiple(() =>
        {
            Assert.That(clip.Inputs, Contains.Item(fade), "the fade runs inside the clip node");
            Assert.That(fade.Duration, Is.EqualTo(sound.TimeRange.Value.Duration));
            Assert.That(fade.FadeIn, Is.SameAs(sound.FadeIn));
            Assert.That(fade.FadeOut, Is.SameAs(sound.FadeOut));
            Assert.That(fade.Curve, Is.SameAs(sound.FadeCurve));
        });
    }

    [Test]
    public void Serialization_RoundTripsFadeProperties()
    {
        var (sound, resource) = CreateSound(0.25, 0.5);
        using var resourceOwner = resource;
        sound.FadeCurve.Value = FadeCurve.SCurve;

        JsonObject json = CoreSerializer.SerializeToJsonObject(sound);
        var restored = new SourceSound();
        CoreSerializer.PopulateFromJsonObject(restored, json);

        Assert.Multiple(() =>
        {
            Assert.That(json.ContainsKey("FadeIn"), Is.True);
            Assert.That(json.ContainsKey("FadeOut"), Is.True);
            Assert.That(json.ContainsKey("FadeCurve"), Is.True);
            Assert.That(restored.FadeIn.Value, Is.EqualTo(MediaTime.FromSeconds(0.25)));
            Assert.That(restored.FadeOut.Value, Is.EqualTo(MediaTime.FromSeconds(0.5)));
            Assert.That(restored.FadeCurve.Value, Is.EqualTo(FadeCurve.SCurve));
        });
    }

    // Projects saved before fades existed carry no fade keys; they must read back as defaults.
    [Test]
    public void Serialization_MissingFadeProperties_KeepDefaults()
    {
        var restored = new SourceSound();

        CoreSerializer.PopulateFromJsonObject(restored, new JsonObject());

        Assert.Multiple(() =>
        {
            Assert.That(restored.FadeIn.Value, Is.EqualTo(MediaTime.Zero));
            Assert.That(restored.FadeOut.Value, Is.EqualTo(MediaTime.Zero));
            Assert.That(restored.FadeCurve.Value, Is.EqualTo(FadeCurve.EqualPower));
        });
    }

    // End to end through the composer: the clip starts at 1s in a [0, 5s] window, and the
    // 1s fades must hug the clip's own edges (1s and 5s), not the window's.
    [Test]
    public void Composer_FadeFollowsClipEdgesOfOffsetClip()
    {
        const int rate = 44100;
        var window = new TimeRange(MediaTime.Zero, MediaTime.FromSeconds(5));

        AudioBuffer ComposeFaded(double fadeInSeconds, double fadeOutSeconds)
        {
            var (sound, resource) = CreateSound(fadeInSeconds, fadeOutSeconds);
            using var resourceOwner = resource;
            var frame = new CompositionFrame(
                ImmutableArray.Create((EngineObject.Resource)resource), window, default,
                new CompositionEligibility([sound]));
            using var composer = new Composer { SampleRate = rate };
            return composer.Compose(window, frame)!;
        }

        using AudioBuffer faded = ComposeFaded(1, 1);
        using AudioBuffer unfaded = ComposeFaded(0, 0);

        static float Peak(AudioBuffer buffer, int start, int width)
        {
            float peak = 0f;
            Span<float> data = buffer.GetChannelData(0);
            for (int i = start; i < start + width; i++)
                peak = MathF.Max(peak, MathF.Abs(data[i]));
            return peak;
        }

        int clipStart = rate; // 1s
        int clipEnd = rate * 5;

        Assert.Multiple(() =>
        {
            // Silence before the clip.
            Assert.That(Peak(faded, 0, clipStart - 200), Is.EqualTo(0f));
            // Fade-in starts at the clip's first sample and is half-way (linear) 0.5s in.
            Assert.That(MathF.Abs(faded.GetChannelData(0)[clipStart]), Is.LessThan(0.01f));
            Assert.That(Peak(faded, clipStart + rate / 2 - 200, 400),
                Is.EqualTo(Peak(unfaded, clipStart + rate / 2 - 200, 400) * 0.5f).Within(0.03f));
            // The plateau between the fades is untouched.
            Assert.That(Peak(faded, rate * 3 - 200, 400),
                Is.EqualTo(Peak(unfaded, rate * 3 - 200, 400)).Within(0.01f));
            // Fade-out ends at the clip's last sample (5s).
            Assert.That(MathF.Abs(faded.GetChannelData(0)[clipEnd - 1]), Is.LessThan(0.01f));
            Assert.That(Peak(faded, clipEnd - rate / 2 - 200, 400),
                Is.EqualTo(Peak(unfaded, clipEnd - rate / 2 - 200, 400) * 0.5f).Within(0.03f));
        });
    }
}

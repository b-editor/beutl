using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Audio;
using Beutl.Audio.Effects;
using Beutl.Audio.Graph;
using Beutl.Engine;
using Beutl.Media;
using static Beutl.Audio.Effects.ReverbParameters;
using static Beutl.UnitTests.Engine.Audio.AudioEffectAssertions;
using static Beutl.UnitTests.Engine.Audio.AudioTestContexts;
using static Beutl.UnitTests.Engine.Audio.SoundExpressionTests;

namespace Beutl.UnitTests.Engine.Audio;

[TestFixture]
public class ReverbEffectTests
{
    private const int Rate = 16000;

    [Test]
    public void Properties_and_latency()
    {
        var effect = new ReverbEffect();
        Assert.That(effect.Decay.Value, Is.EqualTo(DecayDefault));
        AssertNameAndRange(effect.Decay, "Decay", DecayMin, DecayMax);
        Assert.That(effect.Size.Value, Is.EqualTo(SizeDefault));
        AssertNameAndRange(effect.Size, "Size", SizeMin, SizeMax);
        Assert.That(effect.Damping.Value, Is.EqualTo(DampingDefault));
        AssertNameAndRange(effect.Damping, "Damping", DampingMin, DampingMax);
        Assert.That(effect.PreDelay.Value, Is.EqualTo(PreDelayDefault));
        AssertNameAndRange(effect.PreDelay, "PreDelay", PreDelayMin, PreDelayMax);
        Assert.That(effect.Mix.Value, Is.EqualTo(MixDefault));
        AssertNameAndRange(effect.Mix, "Mix", MixMin, MixMax);
        Assert.That(effect.GetLatencySamples(Rate, 7), Is.EqualTo(7));
        using var graph = new AudioContext(Rate, 1);
        var node = effect.CreateNode(graph, graph.AddNode(new Source(1)));
        Assert.That(node.GetFiniteSourceEndSample(Rate), Is.Null);
    }

    private sealed class Source(int channels, int active = 0, int impulse = 0) : AudioNode
    {
        public int Channels { get; set; } = channels;

        internal override double? GetFiniteSourceEndSample(int sampleRate) => impulse + 1;

        public override AudioBuffer Flush(AudioProcessContext context) => Process(context);

        public override AudioBuffer Process(AudioProcessContext context)
        {
            int start = (int)Math.Round(context.TimeRange.Start.ToSeconds() * context.SampleRate);
            var buffer = new AudioBuffer(context.SampleRate, Channels, context.GetSampleCount());
            for (int i = 0; i < Channels; i++)
                buffer.GetChannelData(i).Clear();

            if (impulse >= start && impulse < start + buffer.SampleCount)
                buffer.GetChannelData(active)[impulse - start] = 1;

            return buffer;
        }
    }

    private static float[] Render(ReverbEffect effect, int channels, int block, int frames = 4096)
    {
        using var graph = new AudioContext(Rate, channels);
        var node = effect.CreateNode(graph, graph.AddNode(new Source(channels)));
        var samples = new float[frames * channels];
        for (int start = 0; start < frames; start += block)
        {
            using var buffer = node.Process(AtSample(start, Math.Min(block, frames - start), Rate));
            for (int i = 0; i < channels; i++)
                buffer.GetChannelData(i).CopyTo(samples.AsSpan(i * frames + start));
        }

        return samples;
    }

    [TestCase(1)]
    [TestCase(2)]
    public void Tail_decays_and_zero_mix_is_exact(int channels)
    {
        var effect = new ReverbEffect();
        float[] samples = Render(effect, channels, 735, Rate);
        float early = samples[1..4000].Sum(v => v * v);
        Assert.That(early, Is.Positive);
        Assert.That(samples[12000..Rate].Sum(v => v * v), Is.LessThan(early));
        effect.Mix.Value = 0;
        float[] dry = new float[4096 * channels];
        dry[0] = 1;
        Assert.That(Render(effect, channels, 735), Is.EqualTo(dry));
    }

    [Test]
    public void Block_size_does_not_change_samples([Values(1, 2)] int channels,
        [Values("constant", "keyframes", "expression")] string mode)
    {
        var effect = new ReverbEffect();
        if (mode == "keyframes")
        {
            Animate(effect.Decay, 1);
            Animate(effect.Size, 60);
            Animate(effect.Damping, 80);
            Animate(effect.PreDelay, 5);
            Animate(effect.Mix, 100);
        }
        else if (mode == "expression")
        {
            effect.Mix.Expression = new AudioEffectExpressionTests.StepExpression(MediaTime.FromSeconds(0.12), 70, 10);
        }

        var expected = Render(effect, channels, 1024);
        Assert.That(expected.All(float.IsFinite), Is.True);
        foreach (int block in new[] { 735, 1 })
            Assert.That(Render(effect, channels, block), Is.EqualTo(expected), $"{channels} channels, {mode}, block {block}");
    }

    private static void Animate(IExpressionProperty<float> property, float target)
    {
        var animation = new KeyFrameAnimation<float>();
        animation.KeyFrames.Add(new KeyFrame<float> { Value = { Value = property.Value } });
        animation.KeyFrames.Add(new KeyFrame<float>
        {
            KeyTime = { Value = MediaTime.FromSeconds(0.2) },
            Value = { Value = target },
            Easing = { Value = new BackEaseOut() },
        });
        property.SetKeyFrameAnimation(animation);
    }

    [TestCase(float.NaN)]
    [TestCase(float.PositiveInfinity)]
    [TestCase(float.NegativeInfinity)]
    public void Nonfinite_expressions_use_stored_values(float value)
    {
        var effect = new ReverbEffect { Mix = { Value = 65 } };
        var expected = Render(effect, 2, 1024);
        effect.Decay.Expression = new CountingExpression<float>(value);
        effect.Size.Expression = new CountingExpression<float>(value);
        effect.Damping.Expression = new CountingExpression<float>(value);
        effect.PreDelay.Expression = new CountingExpression<float>(value);
        effect.Mix.Expression = new CountingExpression<float>(value);
        Assert.That(Render(effect, 2, 1024), Is.EqualTo(expected));
    }

    [TestCase(1)]
    [TestCase(2)]
    public void Mix_dip_to_zero_and_back_preserves_the_smoothing_ramp(int channels)
    {
        const int frames = 128;
        var animation = new KeyFrameAnimation<float>();
        foreach (var (sample, mix) in new[] { (0, 100), (32, 0), (64, 100) })
        {
            animation.KeyFrames.Add(new KeyFrame<float>
            {
                KeyTime = { Value = ExactDuration(sample, Rate) },
                Value = { Value = mix },
            });
        }

        var effect = new ReverbEffect();
        effect.Mix.SetKeyFrameAnimation(animation);
        using var graph = new AudioContext(Rate, channels);
        var node = effect.CreateNode(graph, graph.AddNode(new ConstantInputNode(Rate, channels, frames, 1)));
        using var output = node.Process(AtSample(0, frames, Rate));
        // Before the first reflection only the dry gain changes. The 10 ms smoother
        // moves by at most one time constant's reciprocal per sample.
        var data = output.GetChannelData(0);
        Assert.That(data[32], Is.GreaterThan(data[0]));
        Assert.That(data[^1], Is.LessThan(data[64]));
        for (int i = 1; i < frames; i++)
            Assert.That(Math.Abs(data[i] - data[i - 1]), Is.LessThanOrEqualTo(1f / (Rate * 0.01f)), $"sample {i}");
    }

    [Test]
    public void Empty_animated_block_does_not_hide_a_seek()
    {
        using var graph = new AudioContext(Rate, 1);
        var effect = new ReverbEffect();
        Animate(effect.Mix, 80);
        var node = effect.CreateNode(graph, graph.AddNode(new Source(1)));
        using var impulse = node.Process(AtSample(0, 1, Rate));
        using var empty = node.Process(AtSample(Rate, 0, Rate));
        Assert.That(empty.SampleCount, Is.Zero);
        using var after = node.Process(AtSample(Rate, 4096, Rate));
        Assert.That(after.GetChannelData(0).ContainsAnyExcept(0f), Is.False);
    }

    [TestCase(1, 0)]
    [TestCase(2, 0)]
    [TestCase(6, 2)]
    public void Seek_matches_continuous_render_after_silence(int channels, int active)
    {
        const int start = 7000;
        using var graph = new AudioContext(Rate, channels);
        var effect = new ReverbEffect();
        var node = effect.CreateNode(graph, graph.AddNode(new Source(channels, active, start)));
        using var continuous = node.Process(AtSample(0, start + 4096, Rate));
        using var seek = node.Process(AtSample(start, 4096, Rate));
        for (int i = 0; i < channels; i++)
            Assert.That(seek.GetChannelData(i).ToArray(), Is.EqualTo(continuous.GetChannelData(i)[start..].ToArray()));

        effect.Mix.Value = 100;
        using var wet = node.Process(AtSample(start, 1, Rate));
        Assert.That(wet.GetChannelData(active)[0], Is.Zero);
    }

    [TestCase(6, 0, 1)]
    [TestCase(6, 2, 2)]
    [TestCase(6, 3, 3)]
    [TestCase(8, 0, 1)]
    [TestCase(8, 2, 2)]
    [TestCase(8, 3, 3)]
    [TestCase(8, 4, 5)]
    [TestCase(8, 6, 7)]
    [TestCase(9, 3, 3)]
    public void Reflections_stay_in_their_pair(int channels, int active, int partner)
    {
        using var graph = new AudioContext(Rate, channels);
        var node = new ReverbEffect().CreateNode(graph, graph.AddNode(new Source(channels, active)));
        using var output = node.Process(AtSample(0, 4096, Rate));
        for (int i = 0; i < channels; i++)
        {
            var samples = output.GetChannelData(i);
            bool lfe = AudioChannelLayout.GetDefault(channels).GetSpeaker(i) == AudioSpeakers.LowFrequency;
            if (lfe && i == active)
                Assert.That(samples[0], Is.EqualTo(1));
            bool tail = !lfe && (i == active || i == partner);
            Assert.That(samples[1..].ContainsAnyExcept(0f), Is.EqualTo(tail), $"channel {i}");
        }
    }

    [Test]
    public void Format_changes_clear_the_network()
    {
        using var graph = new AudioContext(Rate, 1);
        var source = graph.AddNode(new Source(1));
        var node = new ReverbEffect().CreateNode(graph, source);
        using var first = node.Process(AtSample(0, 1, Rate));
        source.Channels = 2;
        using var stereo = node.Process(AtSample(1, 4096, Rate));
        Assert.That(stereo.GetChannelData(1).ContainsAnyExcept(0f), Is.False);
        using var next = node.Process(AtSample(0, 1, Rate));
        using var changed = node.Process(AtSample(2, 4096, Rate * 2));
        Assert.That(changed.GetChannelData(0).ContainsAnyExcept(0f), Is.False);
    }

    [TestCase(true)]
    [TestCase(false)]
    public void Drain_uses_last_mix_or_stored_mix_on_a_fresh_node(bool fresh)
    {
        using var graph = new AudioContext(Rate, 1);
        int start = fresh ? 0 : 1;
        var effect = new ReverbEffect { Mix = { Value = 75 } };
        var node = effect.CreateNode(graph, graph.AddNode(new Source(1, impulse: start)));
        if (!fresh)
        {
            effect.Mix.Value = 10;
            effect.Mix.Expression = new CountingExpression<float>(75);
            using var initial = node.Process(AtSample(0, 1, Rate));
            effect.Mix.Expression = null;
            effect.Mix.Value = 0;
        }

        using var drain = node.Flush(AtSample(start, 4096, Rate));
        Assert.That(drain.GetChannelData(0).ToArray(), Is.EqualTo(Render(new ReverbEffect { Mix = { Value = 75 } }, 1, 4096)));
    }
}

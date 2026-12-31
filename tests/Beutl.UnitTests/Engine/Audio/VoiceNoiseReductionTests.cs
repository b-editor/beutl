using System.Text.Json.Nodes;
using Beutl.Animation;
using Beutl.Audio;
using Beutl.Audio.Effects;
using Beutl.Audio.Graph;
using Beutl.Audio.Graph.Nodes;
using Beutl.Configuration;
using Beutl.Engine;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Serialization;
using Beutl.UnitTests.Engine.Graphics.Rendering;

using static Beutl.UnitTests.Engine.Audio.SpectralNoiseReducerTests;

namespace Beutl.UnitTests.Engine.Audio;

// The noise reduction that keeps only voices, with a stand-in for the model.
[TestFixture]
public class VoiceNoiseReductionTests
{
    private const int SampleRate = 48000;
    private static readonly float[] s_signal = Noise(SampleRate * 3, 0.2, 5);
    private TestVoiceIsolation _voices = null!;

    [SetUp]
    public void SetUp() => _voices = new TestVoiceIsolation();

    [Test]
    public void The_rest_is_turned_down_and_stays_on_the_voice()
    {
        NoiseReductionEffect effect = CreateEffect(20);
        using AudioContext context = CreateContext();
        AudioNode node = effect.CreateNode(context, new Source(s_signal));

        float[] output = Render(node, 0, [1000, 7, 480, 9001, 3000]);

        // A tenth of the input and nine tenths of the voice, which is a quarter of it.
        Assert.That(output, Is.EqualTo(s_signal[..output.Length].Select(sample => sample * (0.1f + 0.9f * TestVoiceIsolation.Voice))).Within(1e-6));
    }

    [Test]
    public void Without_a_reduction_the_sound_stays_exactly_as_it_is()
    {
        NoiseReductionEffect effect = CreateEffect(0);
        using AudioContext context = CreateContext();

        float[] output = Render(effect.CreateNode(context, new Source(s_signal)), 100, [5000, 5000]);

        Assert.That(output, Is.EqualTo(s_signal[100..10100]));
    }

    [Test]
    public void An_animated_reduction_is_followed_without_steps()
    {
        NoiseReductionEffect effect = CreateEffect(0);
        var animation = new KeyFrameAnimation<float>
        {
            KeyFrames =
            {
                new KeyFrame<float> { KeyTime = { Value = MediaTime.Zero }, Value = { Value = 0 } },
                new KeyFrame<float> { KeyTime = { Value = MediaTime.FromSeconds(1) }, Value = { Value = 48 } },
            },
        };
        effect.VoiceReduction.SetKeyFrameAnimation(animation);
        using AudioContext context = CreateContext();
        float[] constant = [.. Enumerable.Repeat(0.5f, SampleRate * 2)];

        float[] output = Render(effect.CreateNode(context, new Source(constant)), 0, [SampleRate + 4800]);

        Assert.Multiple(() =>
        {
            Assert.That(output[0], Is.EqualTo(0.5f).Within(1e-4));
            Assert.That(output[^1], Is.EqualTo(0.5f * TestVoiceIsolation.Voice).Within(2e-3));
            // The first samples have no voice yet that the stand-in could have heard.
            Assert.That(output.Skip(2400).Zip(output.Skip(2401), (a, b) => Math.Abs(b - a)).Max(), Is.LessThan(1e-4));
        });
    }

    [Test]
    public void Without_a_model_the_input_is_left_alone()
    {
        NoiseReductionEffect effect = CreateEffect(24);
        var source = new Source(s_signal);
        using var none = new AudioContext(SampleRate, 2);
        _voices.IsAvailable = false;
        using AudioContext unavailable = CreateContext();

        Assert.Multiple(() =>
        {
            Assert.That(effect.CreateNode(none, source), Is.SameAs(source));
            Assert.That(effect.CreateNode(unavailable, source), Is.SameAs(source));
        });
    }

    [Test]
    public void The_sound_stays_as_it_is_until_the_model_is_there()
    {
        _voices.IsInstalled = false;
        NoiseReductionEffect effect = CreateEffect(48);
        using AudioContext context = CreateContext();
        AudioNode node = effect.CreateNode(context, new Source(s_signal));

        float[] before = Render(node, 0, [4800, 4800]);
        _voices.IsInstalled = true;
        float[] after = Render(node, 9600, [4800]);

        Assert.Multiple(() =>
        {
            Assert.That(before, Is.EqualTo(s_signal[..9600]));
            Assert.That(_voices.Asked, Is.GreaterThan(1), "Asking has the model downloaded.");
            Assert.That(after, Is.EqualTo(s_signal[9600..14400].Select(sample => sample * TestVoiceIsolation.Voice)).Within(1e-2));
        });
    }

    [Test]
    public void Channels_that_are_the_same_go_through_the_model_once()
    {
        using AudioContext context = CreateContext();
        AudioNode node = CreateEffect(48).CreateNode(context, new Source(s_signal));

        Render(node, 0, [SampleRate]);

        Assert.That(_voices.Isolators, Has.Count.EqualTo(1));
    }

    [Test]
    public void A_channel_that_begins_to_differ_goes_on_from_what_both_have_been()
    {
        float[] right = [.. s_signal];
        for (int i = SampleRate; i < right.Length; i++)
            right[i] = -right[i];
        using AudioContext context = CreateContext();
        AudioNode node = CreateEffect(20).CreateNode(context, new Source(s_signal, right));

        (float[] left, float[] other) = RenderBoth(node, 0, [SampleRate + 9600]);

        const float Level = 0.1f + 0.9f * TestVoiceIsolation.Voice;
        Assert.Multiple(() =>
        {
            Assert.That(left, Is.EqualTo(s_signal[..left.Length].Select(sample => sample * Level)).Within(1e-6));
            Assert.That(other, Is.EqualTo(right[..other.Length].Select(sample => sample * Level)).Within(1e-6));
            Assert.That(_voices.Isolators.Select(isolator => isolator.Copies), Is.EqualTo(new[] { 0, 1 }));
        });
    }

    [Test]
    public void The_model_does_not_hear_a_channel_that_is_silent()
    {
        using AudioContext context = CreateContext();
        AudioNode node = CreateEffect(48).CreateNode(context, new Source(s_signal, new float[s_signal.Length]));

        (_, float[] right) = RenderBoth(node, 0, [SampleRate]);

        Assert.Multiple(() =>
        {
            Assert.That(right, Has.All.Zero);
            Assert.That(_voices.Isolators.Select(isolator => isolator.Blocks > 0), Is.EqualTo(new[] { true, false }));
        });
    }

    [Test]
    public void A_seek_starts_over_from_a_moment_before_it()
    {
        using AudioContext context = CreateContext();
        var source = new Source(s_signal);
        AudioNode node = CreateEffect(20).CreateNode(context, source);
        Render(node, 0, [4800]);
        source.Starts.Clear();

        float[] output = Render(node, SampleRate * 2, [4800]);

        Assert.Multiple(() =>
        {
            Assert.That(output, Is.EqualTo(s_signal[(SampleRate * 2)..(SampleRate * 2 + 4800)]
                .Select(sample => sample * (0.1f + 0.9f * TestVoiceIsolation.Voice))).Within(1e-6));
            Assert.That(source.Starts.Min(), Is.EqualTo(SampleRate * 3 / 2));
        });
    }

    [Test]
    public void Nothing_after_the_end_of_a_clip_is_heard()
    {
        using AudioContext context = CreateContext();
        AudioNode node = CreateEffect(48).CreateNode(context, new Source(s_signal));
        var end = MediaTime.FromSeconds(1);
        using (node.Process(Context(0, SampleRate, end))) { }

        using AudioBuffer tail = node.Flush(Context(SampleRate, 4800, end));

        Assert.That(tail.GetChannelData(0).ToArray(), Has.All.Zero);
    }

    [TestCase(44100)]
    [TestCase(96000)]
    public void Sound_at_another_rate_is_converted_for_the_model_and_back(int sampleRate)
    {
        float[] tone = [.. Enumerable.Range(0, sampleRate * 2).Select(i => 0.4f * MathF.Sin(2 * MathF.PI * 100 * i / sampleRate))];
        using var context = new AudioContext(sampleRate, 2) { Decoders = CreateContext().Decoders };
        AudioNode node = CreateEffect(48).CreateNode(context, new Source(tone));

        float[] output = Render(node, 0, [sampleRate / 2, sampleRate / 2], sampleRate);

        Assert.That(output.Skip(sampleRate / 4), Is.EqualTo(tone.Take(output.Length).Skip(sampleRate / 4).Select(sample => sample * TestVoiceIsolation.Voice)).Within(5e-3));
    }

    [Test]
    public void The_other_choice_makes_another_node_and_gives_the_isolators_back()
    {
        NoiseReductionEffect effect = CreateEffect(24);
        var source = new Source(s_signal);
        using AudioContext context = CreateContext();
        AudioNode voices = effect.CreateNode(context, source);
        Render(voices, 0, [4800]);

        effect.Keep.Value = NoiseReductionKeep.OtherSounds;
        context.BeginUpdate(context.Nodes.ToArray());
        AudioNode other = effect.CreateNode(context, source);
        context.EndUpdate();

        Assert.Multiple(() =>
        {
            Assert.That(other, Is.Not.SameAs(voices));
            Assert.That(_voices.Isolators, Has.All.Property(nameof(TestVoiceIsolation.Isolator.IsDisposed)).True);
        });
    }

    [Test]
    public void A_waveform_shows_the_sound_as_it_is_first_and_then_the_voice_which_it_knows_from_then_on()
    {
        AudioTestWaves.WithTemporaryWave(SampleRate, SampleRate * 2, i => (Tone(i), Tone(i)), source =>
        {
            DecoderRegistry decoders = TestMediaHelper.CreateRegistry();
            decoders.VoiceIsolation = _voices;
            var sound = new SourceSound { Source = { Value = source }, TimeRange = { Value = new TimeRange(MediaTime.Zero, MediaTime.FromSeconds(2)) } };
            ((AudioEffectGroup)sound.Effect.Value!).Children.Add(CreateEffect(48));

            WaveformChunk[] first = Read(sound, decoders);
            int blocks = _voices.Isolators.Sum(isolator => isolator.Blocks);
            // The panel shows the same sound as the timeline, at the same time and with another number of chunks.
            decoders.VoiceIsolation = _voices = new TestVoiceIsolation();
            ((AudioEffectGroup)sound.Effect.Value!).Children[0] = CreateEffect(47);
            Task.WhenAll(Task.Run(() => Read(sound, decoders)), Task.Run(() => Read(sound, decoders))).GetAwaiter().GetResult();
            int shared = _voices.Isolators.Sum(isolator => isolator.Blocks);
            // The second half of a cut one, further to the right.
            sound.OffsetPosition.Value = MediaTime.FromSeconds(1);
            sound.TimeRange.Value = new TimeRange(MediaTime.FromSeconds(5), MediaTime.FromSeconds(1));
            WaveformChunk[] second = Read(sound, decoders);
            // One that starts a second before the file does.
            sound.OffsetPosition.Value = MediaTime.FromSeconds(-1);
            sound.TimeRange.Value = new TimeRange(MediaTime.Zero, MediaTime.FromSeconds(2));
            WaveformChunk[] early = Read(sound, decoders);

            Assert.Multiple(() =>
            {
                Assert.That(first.Select(chunk => chunk.Index), Is.EqualTo(Enumerable.Range(0, 20).Concat(Enumerable.Range(0, 20))));
                Assert.That(first.Take(20).Select(chunk => chunk.MaxValue), Is.All.EqualTo(0.4f).Within(0.01));
                Assert.That(first.Skip(20).Select(chunk => chunk.MaxValue), Is.All.EqualTo(0.4f * TestVoiceIsolation.Voice).Within(0.01));
                Assert.That(shared, Is.EqualTo(blocks), "Both waveforms are made once.");
                Assert.That(second.Select(chunk => chunk.Index), Is.EqualTo(Enumerable.Range(0, 20)));
                Assert.That(second.Select(chunk => chunk.MaxValue), Is.All.EqualTo(0.4f * TestVoiceIsolation.Voice).Within(0.01));
                Assert.That(early.Take(10).Select(chunk => (chunk.MinValue, chunk.MaxValue)), Is.All.EqualTo((0f, 0f)));
                Assert.That(early.Skip(10).Select(chunk => chunk.MaxValue), Is.All.EqualTo(0.4f * TestVoiceIsolation.Voice).Within(0.01));
                Assert.That(_voices.Isolators.Sum(isolator => isolator.Blocks), Is.EqualTo(blocks), "Nothing goes through the model again.");
            });
        });

        static float Tone(int i) => 0.4f * MathF.Sin(2 * MathF.PI * 440 * i / SampleRate);

        static WaveformChunk[] Read(SourceSound sound, DecoderRegistry decoders)
            => sound.GetWaveformChunksAsync(decoders, 20, 4096, cacheService: null).ToArrayAsync().AsTask().GetAwaiter().GetResult();
    }

    [Test]
    public void An_effect_from_before_the_choice_keeps_the_other_sounds()
    {
        JsonObject json = CoreSerializer.SerializeToJsonObject(new NoiseReductionEffect { Keep = { Value = NoiseReductionKeep.OtherSounds }, Reduction = { Value = 18 } });
        json.Remove(nameof(NoiseReductionEffect.Keep));
        json.Remove(nameof(NoiseReductionEffect.VoiceReduction));
        JsonObject bare = CoreSerializer.SerializeToJsonObject(new NoiseReductionEffect());
        foreach (string name in new[] { "Keep", "VoiceReduction", "Reduction", "Sensitivity", "Smoothing", "Adaptation" })
            bare.Remove(name);

        var old = (NoiseReductionEffect)CoreSerializer.DeserializeFromJsonObject(json, typeof(NoiseReductionEffect));
        var written = (NoiseReductionEffect)CoreSerializer.DeserializeFromJsonObject(bare, typeof(NoiseReductionEffect));
        var saved = (NoiseReductionEffect)CoreSerializer.DeserializeFromJsonObject(
            CoreSerializer.SerializeToJsonObject(new NoiseReductionEffect { Keep = { Value = NoiseReductionKeep.VoiceOnly } }), typeof(NoiseReductionEffect));

        Assert.Multiple(() =>
        {
            Assert.That(old.Keep.Value, Is.EqualTo(NoiseReductionKeep.OtherSounds));
            Assert.That(old.Reduction.Value, Is.EqualTo(18));
            Assert.That(written.Keep.Value, Is.EqualTo(written.Keep.DefaultValue), "One that an agent writes without the choice is a new one.");
            Assert.That(saved.Keep.Value, Is.EqualTo(NoiseReductionKeep.VoiceOnly));
        });
    }

    private static NoiseReductionEffect CreateEffect(float reduction)
        => new() { Keep = { Value = NoiseReductionKeep.VoiceOnly }, VoiceReduction = { Value = reduction } };

    private AudioContext CreateContext()
        => new(SampleRate, 2) { Decoders = new DecoderRegistry(new ExtensionConfig()) { VoiceIsolation = _voices } };

    private static float[] Render(AudioNode node, int start, int[] windows, int sampleRate = SampleRate) => RenderBoth(node, start, windows, sampleRate).Left;

    private static (float[] Left, float[] Right) RenderBoth(AudioNode node, int start, int[] windows, int sampleRate = SampleRate)
    {
        List<float> left = [], right = [];
        foreach (int count in windows)
        {
            using AudioBuffer buffer = node.Process(Context(start, count, sampleRate: sampleRate));
            left.AddRange(buffer.GetChannelData(0));
            right.AddRange(buffer.GetChannelData(1));
            start += count;
        }

        return ([.. left], [.. right]);
    }

    private static AudioProcessContext Context(int start, int count, MediaTime? end = null, int sampleRate = SampleRate)
        => new(new TimeRange(MediaTime.FromSamples(start, sampleRate), AudioProcessContext.GetDurationForSampleCount(count, sampleRate)),
            sampleRate, new AnimationSampler(), null)
        {
            ProcessEndTime = end,
        };

    private sealed class Source(float[] left, float[]? right = null) : AudioNode
    {
        public List<long> Starts { get; } = [];

        public override AudioBuffer Process(AudioProcessContext context)
        {
            long start = context.TimeRange.Start.ToSamples(context.SampleRate, MidpointRounding.ToZero);
            Starts.Add(start);
            var buffer = new AudioBuffer(context.SampleRate, 2, context.GetSampleCount());
            for (int i = 0; i < buffer.SampleCount; i++)
            {
                bool isInside = start + i >= 0 && start + i < left.Length;
                buffer.GetChannelData(0)[i] = isInside ? left[start + i] : 0;
                buffer.GetChannelData(1)[i] = isInside ? (right ?? left)[start + i] : 0;
            }

            return RecordProcessedOutput(buffer);
        }
    }
}

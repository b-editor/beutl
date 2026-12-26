using System.Collections.Immutable;
using System.Reflection;
using Beutl.Audio;
using Beutl.Audio.Composing;
using Beutl.Audio.Graph;
using Beutl.Audio.Graph.Nodes;
using Beutl.Composition;
using Beutl.Engine;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Source;
using Beutl.UnitTests.Engine.Graphics.Rendering;

namespace Beutl.UnitTests.Engine.Audio;

[TestFixture]
public class SoundGroupTests
{
    private readonly DecoderRegistry _decoders = TestMediaHelper.CreateRegistry();

    // An edit composes the group again; its children keep their nodes, and with them the state of a playing stream.
    [Test]
    public void Compose_ReusesTheChildNodesOfThePreviousGraph()
    {
        string path = TestMediaHelper.CreateTestAudioFile(sampleRate: 44100, channels: 2, durationSeconds: 1.0);
        var source = new SoundSource();
        source.ReadFrom(new Uri(path));
        var range = new TimeRange(MediaTime.Zero, MediaTime.FromSeconds(1));
        var child = new SourceSound { Source = { Value = source }, TimeRange = { Value = range } };
        var group = new SoundGroup { TimeRange = { Value = range } };
        group.Children.Add(child);
        using var resource = group.ToResource(new CompositionContext(MediaTime.Zero) { Decoders = _decoders });

        var first = new AudioContext(44100, 2);
        group.Compose(first, resource);
        AudioNode[] previous = [.. first.Nodes];

        using var second = new AudioContext(44100, 2);
        second.BeginUpdate(previous);
        group.Compose(second, resource);
        second.EndUpdate();

        Assert.Multiple(() =>
        {
            Assert.That(previous.OfType<SourceNode>(), Is.Not.Empty);
            Assert.That(second.Nodes, Is.EquivalentTo(previous));
        });
    }

    // A child whose source has no audio composes no node, which left the group's mixer without inputs; the
    // first window threw instead of playing silence, and playback and export stopped (#3622).
    [Test]
    public void Compose_WithoutChildAudio_PlaysSilence()
    {
        string path = TestMediaHelper.CreateTestVideoFile(80, 80, new Rational(30, 1), 30);
        var source = new SoundSource();
        source.ReadFrom(new Uri(path));
        var range = new TimeRange(MediaTime.Zero, MediaTime.FromSeconds(1));
        var child = new SourceSound { Source = { Value = source }, TimeRange = { Value = range } };
        var group = new SoundGroup { TimeRange = { Value = range } };
        group.Children.Add(child);
        using var resource = group.ToResource(new CompositionContext(MediaTime.Zero) { Decoders = _decoders });
        var frame = new CompositionFrame(
            ImmutableArray.Create((EngineObject.Resource)resource),
            range,
            default,
            new CompositionEligibility([group])
        );
        using var composer = new Composer { SampleRate = 44100 };

        using AudioBuffer? buffer = composer.Compose(range, frame);

        Assert.That(buffer!.GetChannelData(0).ToArray(), Is.All.EqualTo(0f));
    }

    // A disabled group nested in another still played its children, so the parent played what should be silent.
    [Test]
    public void Compose_DisabledNestedGroup_PlaysSilence()
    {
        string path = TestMediaHelper.CreateTestAudioFile(sampleRate: 44100, channels: 2, durationSeconds: 1.0);
        var source = new SoundSource();
        source.ReadFrom(new Uri(path));
        var range = new TimeRange(MediaTime.Zero, MediaTime.FromSeconds(1));
        var inner = new SoundGroup { TimeRange = { Value = range }, IsEnabled = { Value = false } };
        inner.Children.Add(new SourceSound { Source = { Value = source }, TimeRange = { Value = range } });
        var outer = new SoundGroup { TimeRange = { Value = range } };
        outer.Children.Add(inner);
        using var resource = outer.ToResource(new CompositionContext(MediaTime.Zero) { Decoders = _decoders });
        var frame = new CompositionFrame(
            ImmutableArray.Create((EngineObject.Resource)resource),
            range,
            default,
            new CompositionEligibility([outer])
        );
        using var composer = new Composer { SampleRate = 44100 };

        using AudioBuffer? buffer = composer.Compose(range, frame);

        Assert.That(buffer!.GetChannelData(0).ToArray(), Is.All.EqualTo(0f));
    }

    // Nothing reads a group's taps in a scene without ducking, and each one kept up to 64 blocks of peaks (#4883).
    [Test]
    public void Compose_WithoutDucking_KeepsOnlyTheCurrentBlockInTheChildTaps()
    {
        const int rate = 44100;
        const int block = rate / 10;
        const int blocks = 70;
        string path = TestMediaHelper.CreateTestAudioFile(
            sampleRate: rate,
            channels: 2,
            durationSeconds: blocks / 10.0
        );
        var source = new SoundSource();
        source.ReadFrom(new Uri(path));
        var range = new TimeRange(MediaTime.Zero, MediaTime.FromSamples(blocks * block, rate));
        var group = new SoundGroup { TimeRange = { Value = range } };
        group.Children.Add(new SourceSound { Source = { Value = source }, TimeRange = { Value = range } });
        using var resource = group.ToResource(new CompositionContext(MediaTime.Zero) { Decoders = _decoders });
        using var composer = new Composer { SampleRate = rate };

        for (int i = 0; i < blocks; i++)
        {
            var window = new TimeRange(MediaTime.FromSamples(i * block, rate), MediaTime.FromSamples(block, rate));
            var frame = new CompositionFrame(
                ImmutableArray.Create((EngineObject.Resource)resource),
                window,
                default,
                new CompositionEligibility([group])
            );
            using AudioBuffer? buffer = composer.Compose(window, frame);
        }

        LevelTapNode tap = GetLevelTaps(composer, group).Single();
        Assert.That(tap.Segments, Has.Count.LessThanOrEqualTo(2));
    }

    private static LevelTapNode[] GetLevelTaps(Composer composer, Sound sound)
    {
        object cache = typeof(Composer)
            .GetField("_audioCache", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(composer)!;
        object?[] args = [sound, null];
        Assert.That(cache.GetType().GetMethod("TryGetValue")!.Invoke(cache, args), Is.True);
        return (LevelTapNode[])args[1]!.GetType().GetProperty("LevelTaps")!.GetValue(args[1])!;
    }
}

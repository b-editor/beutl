using System.Collections.Immutable;
using Beutl.Audio;
using Beutl.Audio.Composing;
using Beutl.Audio.Graph;
using Beutl.Composition;
using Beutl.Engine;
using Beutl.Media;
using Beutl.Media.Source;
using Beutl.UnitTests.Engine.Graphics.Rendering;

namespace Beutl.UnitTests.Engine.Audio;

public class ComposerTests
{
    [Test]
    public void Compose_EligibilityNotCaptured_Throws()
    {
        var range = new TimeRange(MediaTime.Zero, MediaTime.FromSeconds(1));
        var frame = new CompositionFrame(ImmutableArray<EngineObject.Resource>.Empty, range, default, null);
        using var composer = new Composer();

        var exception = Assert.Throws<InvalidOperationException>(() => composer.Compose(range, frame));

        Assert.That(exception!.Message, Does.Contain("eligibility snapshot"));
        Assert.That(composer.IsAudioRendering, Is.False);
    }

    [Test]
    public void Compose_EmptyFrame_ReturnsSilentBufferWithCeilingSampleCount()
    {
        // Regression test: the silence fallback allocates the same rounded-up sample count as GetSampleCount.
        const int sampleRate = 44100;
        var oneSampleTicksFloor = TimeSpan.TicksPerSecond / sampleRate;
        var range = new TimeRange(MediaTime.Zero, MediaTime.FromTimeSpan(TimeSpan.FromTicks(oneSampleTicksFloor + 1)));
        var frame = new CompositionFrame(
            ImmutableArray<EngineObject.Resource>.Empty,
            range,
            default,
            CompositionEligibility.Empty
        );

        using var composer = new Composer { SampleRate = sampleRate };
        using AudioBuffer? buffer = composer.Compose(range, frame);

        Assert.That(buffer, Is.Not.Null);
        Assert.That(buffer!.SampleRate, Is.EqualTo(sampleRate));
        Assert.That(buffer.ChannelCount, Is.EqualTo(2));
        Assert.That(buffer.SampleCount, Is.EqualTo(AudioProcessContext.GetSampleCount(range, sampleRate)));
        Assert.That(buffer.SampleCount, Is.EqualTo(2));
    }

    [Test]
    public void Compose_EmptyFrame_IntegerSecondDuration_MatchesGetSampleCount()
    {
        const int sampleRate = 48000;
        var range = new TimeRange(MediaTime.Zero, MediaTime.FromSeconds(1));
        var frame = new CompositionFrame(
            ImmutableArray<EngineObject.Resource>.Empty,
            range,
            default,
            CompositionEligibility.Empty
        );

        using var composer = new Composer { SampleRate = sampleRate };
        using AudioBuffer? buffer = composer.Compose(range, frame);

        Assert.That(buffer, Is.Not.Null);
        // ヘルパー経由で取得した値とそのまま比較し、Composer の silence fallback がヘルパーと
        // 乖離した場合 (整数秒入力でも) に検出できるようにする。
        Assert.That(buffer!.SampleCount, Is.EqualTo(AudioProcessContext.GetSampleCount(range, sampleRate)));
    }

    // Regression for #2183: a SourceSound whose media has no audio track (video-only file) loads as an
    // unreadable source (SampleRate == 0). Sound.Compose must emit silence instead of throwing from
    // CreateResampleNode(0) / AudioProcessContext.
    [Test]
    public void Compose_SourceSoundWithNoAudioTrack_ReturnsSilenceInsteadOfThrowing()
    {
        string videoPath = TestMediaHelper.CreateTestVideoFile(80, 80, new Rational(30, 1), 60);
        var source = new SoundSource();
        source.ReadFrom(new Uri(videoPath));
        var sound = new SourceSound();
        sound.Source.Value = source;

        using var resource = (SourceSound.Resource)
            sound.ToResource(new CompositionContext(MediaTime.Zero) { Decoders = TestMediaHelper.CreateRegistry() });
        var range = new TimeRange(MediaTime.Zero, MediaTime.FromSeconds(1));
        var frame = new CompositionFrame(
            ImmutableArray.Create((EngineObject.Resource)resource),
            range,
            default,
            new CompositionEligibility([sound])
        );

        const int sampleRate = 44100;
        using var composer = new Composer { SampleRate = sampleRate };

        AudioBuffer? buffer = null;
        Assert.DoesNotThrow(() => buffer = composer.Compose(range, frame));

        using (buffer)
        {
            Assert.That(buffer, Is.Not.Null);
            Assert.That(buffer!.SampleRate, Is.EqualTo(sampleRate));
            Assert.That(buffer.ChannelCount, Is.EqualTo(2));
            Assert.That(buffer.SampleCount, Is.EqualTo(AudioProcessContext.GetSampleCount(range, sampleRate)));
            Assert.Multiple(() =>
            {
                Assert.That(
                    buffer.GetChannelData(0).ToArray(),
                    Is.All.EqualTo(0f),
                    "音声トラックのないソースは無音を出力する (#2183)"
                );
                Assert.That(buffer.GetChannelData(1).ToArray(), Is.All.EqualTo(0f));
            });
        }
    }

    // The master stage only compressed above full scale at a soft ratio, so a loud mix played far past it: the
    // test tone's 0.5 peak at a 1000% gain came out at 1.4 (#3616).
    [Test]
    public void Compose_LoudSound_StaysWithinFullScale() =>
        Assert.That(ComposeLoudPeak(clampsToFullScale: true), Is.EqualTo(1f));

    // A nested scene's mix goes on through its parent's gain, so a clamp there would flatten peaks the parent's
    // gain could bring back under full scale; only the soft limiter applies.
    [Test]
    public void Compose_NestedComposer_LeavesTheCeilingToItsParent() =>
        Assert.That(ComposeLoudPeak(clampsToFullScale: false), Is.GreaterThan(1.3f));

    private static float ComposeLoudPeak(bool clampsToFullScale)
    {
        string path = TestMediaHelper.CreateTestAudioFile(sampleRate: 44100, channels: 2, durationSeconds: 1.0);
        var source = new SoundSource();
        source.ReadFrom(new Uri(path));
        var range = new TimeRange(MediaTime.Zero, MediaTime.FromSeconds(1));
        var sound = new SourceSound
        {
            Source = { Value = source },
            TimeRange = { Value = range },
            Gain = { Value = 1000f },
        };
        using var resource = sound.ToResource(
            new CompositionContext(MediaTime.Zero) { Decoders = TestMediaHelper.CreateRegistry() }
        );
        var frame = new CompositionFrame(
            ImmutableArray.Create((EngineObject.Resource)resource),
            range,
            default,
            new CompositionEligibility([sound])
        );
        using var composer = new Composer { SampleRate = 44100, ClampsToFullScale = clampsToFullScale };

        using AudioBuffer? buffer = composer.Compose(range, frame);

        return Math.Max(AudioMath.FindPeak(buffer!.GetChannelData(0)), AudioMath.FindPeak(buffer.GetChannelData(1)));
    }

    [Test]
    public void ClampToFullScale_HoldsSamplesWithinFullScaleAndSilencesNonFiniteOnes()
    {
        float[] samples = [2f, -3f, 0.5f, float.NaN, float.PositiveInfinity, float.NegativeInfinity];

        AudioMath.ClampToFullScale(samples);

        Assert.That(samples, Is.EqualTo(new[] { 1f, -1f, 0.5f, 0f, 0f, 0f }));
    }
}

using Beutl.Animation;
using Beutl.Composition;
using Beutl.Engine;
using Beutl.Media;
using Beutl.UnitTests.TestInfrastructure;

namespace Beutl.UnitTests.Engine;

internal sealed partial class AnimationSamplerTestRoot : EngineObject, IHierarchicalRoot
{
    public event EventHandler<IHierarchical>? DescendantAttached;
    public event EventHandler<IHierarchical>? DescendantDetached;

    public void OnDescendantAttached(IHierarchical descendant)
        => DescendantAttached?.Invoke(this, descendant);

    public void OnDescendantDetached(IHierarchical descendant)
        => DescendantDetached?.Invoke(this, descendant);
}

[TestFixture]
public class AnimationSamplerTests
{
    private static IProperty<float> AnimatedFloat(float from, float to, double durationSeconds)
    {
        var property = Property.CreateAnimatable(from);
        property.SetAttributes("Value", []);
        property.SetKeyFrameAnimation(TestAnimations.Linear(from, to, MediaTime.FromSeconds(durationSeconds)));
        return property;
    }

    private static (IExpressionProperty<float> Property, EngineObject Owner) AttachedAnimatedFloat(
        float from, float to, double durationSeconds, TimeRange ownerTimeRange, bool useGlobalClock)
    {
        var owner = new AnimationSamplerTestRoot { TimeRange = { Value = ownerTimeRange } };

        var property = Property.CreateAnimatable(from);
        property.SetAttributes("Value", []);
        property.SetKeyFrameAnimation(TestAnimations.Linear(from, to, MediaTime.FromSeconds(durationSeconds), useGlobalClock));
        property.SetOwnerObject(owner);
        return (property, owner);
    }

    [Test]
    public void SampleBuffer_NullProperty_Throws()
    {
        var sampler = new AnimationSampler();

        // Need to use an indirect call because of stackalloc + lambda issue
        Assert.Throws<ArgumentNullException>(() => Invoke(sampler));

        static void Invoke(AnimationSampler sampler)
        {
            Span<float> b = stackalloc float[8];
            sampler.SampleBuffer<float>(null!, new TimeRange(MediaTime.Zero, MediaTime.FromSeconds(1)), 8, b);
        }
    }

    [Test]
    public void SampleBuffer_NoAnimation_FillsWithCurrentValue()
    {
        var sampler = new AnimationSampler();
        var property = Property.CreateAnimatable(3.5f);
        property.SetAttributes("Value", []);
        property.Value = 9.5f;

        Span<float> buffer = stackalloc float[4];
        sampler.SampleBuffer(property, new TimeRange(MediaTime.Zero, MediaTime.FromSeconds(1)), 4, buffer);

        for (int i = 0; i < buffer.Length; i++)
        {
            Assert.That(buffer[i], Is.EqualTo(9.5f));
        }
    }

    [Test]
    public void SampleBuffer_KeyFrameAnimation_ProducesIncreasingSamples()
    {
        var sampler = new AnimationSampler();
        var property = AnimatedFloat(0f, 10f, 1.0);

        Span<float> buffer = stackalloc float[10];
        sampler.SampleBuffer(property, new TimeRange(MediaTime.Zero, MediaTime.FromSeconds(1)), 10, buffer);

        Assert.That(buffer[0], Is.EqualTo(0f).Within(1e-3));
        for (int i = 1; i < buffer.Length; i++)
        {
            Assert.That(buffer[i], Is.GreaterThanOrEqualTo(buffer[i - 1]));
        }
    }

    [Test]
    public void SampleBuffer_RangeOffsetMovesStartingValue()
    {
        var sampler = new AnimationSampler();
        var property = AnimatedFloat(0f, 100f, 1.0);

        Span<float> buffer = stackalloc float[1];
        sampler.SampleBuffer(property, new TimeRange(MediaTime.FromSeconds(0.5), MediaTime.FromSeconds(0.5)), 4, buffer);

        Assert.That(buffer[0], Is.EqualTo(50f).Within(1f));
    }

    [Test]
    public void SampleBuffer_EmptyOutput_DoesNothing()
    {
        var sampler = new AnimationSampler();
        var property = AnimatedFloat(0f, 10f, 1.0);

        Assert.DoesNotThrow(() => sampler.SampleBuffer(
            property, new TimeRange(MediaTime.Zero, MediaTime.FromSeconds(1)), 4, Span<float>.Empty));
    }

    // 音声グラフでは ClipNode が要素ローカル時刻に変換した context を下流に流すため、
    // AnimationSampler への range は「要素ローカル」で渡るのが production の挙動である。
    [Test]
    public void SampleBuffer_RespectsElementLocalTime_WhenUseGlobalClockIsFalse()
    {
        var sampler = new AnimationSampler();
        var (property, _) = AttachedAnimatedFloat(
            from: 0f,
            to: 100f,
            durationSeconds: 1.0,
            ownerTimeRange: new TimeRange(MediaTime.FromSeconds(5), MediaTime.FromSeconds(1)),
            useGlobalClock: false);

        Span<float> buffer = stackalloc float[10];
        // production と同じく ClipNode 通過後のローカル range (0..1s) を渡す。
        sampler.SampleBuffer(
            property,
            new TimeRange(MediaTime.Zero, MediaTime.FromSeconds(1)),
            10,
            buffer);

        // UseGlobalClock=false かつローカル時刻のキーフレーム (0s=0, 1s=100) なので 0..90 に補間されるべき。
        Assert.That(buffer[0], Is.EqualTo(0f).Within(1e-3));
        Assert.That(buffer[^1], Is.EqualTo(90f).Within(1e-3));
        for (int i = 1; i < buffer.Length; i++)
        {
            Assert.That(buffer[i], Is.GreaterThan(buffer[i - 1]));
        }
    }

    // Audio samples the keyframes the property gives video at the same times (#1818).
    [TestCase(false)]
    [TestCase(true)]
    public void SampleBuffer_MatchesTheValuesThePropertyGives(bool useGlobalClock)
    {
        var sampler = new AnimationSampler();
        var (property, owner) = AttachedAnimatedFloat(
            from: 0f,
            to: 100f,
            durationSeconds: 6.0,
            ownerTimeRange: new TimeRange(MediaTime.FromSeconds(5), MediaTime.FromSeconds(1)),
            useGlobalClock: useGlobalClock);

        Span<float> buffer = stackalloc float[10];
        sampler.SampleBuffer(property, new TimeRange(MediaTime.Zero, MediaTime.FromSeconds(1)), 10, buffer);

        for (int i = 0; i < buffer.Length; i++)
        {
            var time = owner.TimeRange.Value.Start + MediaTime.FromSeconds(i / 10.0);
            Assert.That(buffer[i], Is.EqualTo(property.Evaluate(new CompositionContext(time))), $"sample {i}");
        }
    }

    [Test]
    public void SampleBuffer_UsesGlobalTime_WhenUseGlobalClockIsTrue()
    {
        var sampler = new AnimationSampler();
        var (property, _) = AttachedAnimatedFloat(
            from: 0f,
            to: 100f,
            durationSeconds: 1.0,
            ownerTimeRange: new TimeRange(MediaTime.FromSeconds(5), MediaTime.FromSeconds(1)),
            useGlobalClock: true);

        Span<float> buffer = stackalloc float[10];
        // production と同じくローカル range (0..1s) を渡す。owner が 5s に置かれているため、
        // グローバル時刻換算では 5s..6s に相当する。キーフレームは 0s/1s に存在するので
        // 最後の値 (100) で保持されることを期待する。
        sampler.SampleBuffer(
            property,
            new TimeRange(MediaTime.Zero, MediaTime.FromSeconds(1)),
            10,
            buffer);

        for (int i = 0; i < buffer.Length; i++)
        {
            Assert.That(buffer[i], Is.EqualTo(100f).Within(1e-3));
        }
    }

    [Test]
    public void SampleBuffer_MultiKeyFrameWithFlatAndDuplicateSegments_MatchesEvaluateAt()
    {
        var sampler = new AnimationSampler();
        var anim = new KeyFrameAnimation<float>();
        anim.KeyFrames.Add(new KeyFrame<float> { KeyTime = { Value = MediaTime.FromSeconds(0.2) }, Value = { Value = 10f } });
        anim.KeyFrames.Add(new KeyFrame<float> { KeyTime = { Value = MediaTime.FromSeconds(0.4) }, Value = { Value = 50f } });
        anim.KeyFrames.Add(new KeyFrame<float> { KeyTime = { Value = MediaTime.FromSeconds(0.6) }, Value = { Value = 50f } });
        anim.KeyFrames.Add(new KeyFrame<float> { KeyTime = { Value = MediaTime.FromSeconds(0.6) }, Value = { Value = 80f } });
        anim.KeyFrames.Add(new KeyFrame<float> { KeyTime = { Value = MediaTime.FromSeconds(0.8) }, Value = { Value = 20f } });

        var property = Property.CreateAnimatable(0f);
        property.SetAttributes("Value", []);
        property.SetKeyFrameAnimation(anim);

        const int sampleRate = 100;
        Span<float> buffer = stackalloc float[100];
        sampler.SampleBuffer(property, new TimeRange(MediaTime.Zero, MediaTime.FromSeconds(1)), sampleRate, buffer);

        for (int i = 0; i < buffer.Length; i++)
        {
            float expected = anim.GetAnimatedValue(MediaTime.FromSeconds(i / (double)sampleRate));
            Assert.That(buffer[i], Is.EqualTo(expected).Within(1e-5f), $"mismatch at sample {i}");
        }
    }
}

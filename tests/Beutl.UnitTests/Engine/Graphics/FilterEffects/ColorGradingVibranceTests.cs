using Beutl.Graphics.Effects;
using Beutl.Media;
using SkiaSharp;

namespace Beutl.UnitTests.Engine.Graphics.FilterEffects;

[TestFixture]
public sealed class ColorGradingVibranceTests
{
    private static readonly SKColorF s_muted = new(0.5f, 0.4f, 0.4f, 1f);
    private static readonly SKColorF s_vivid = new(0.5f, 0.1f, 0.1f, 1f);

    [Test]
    public void VibranceWorksWithoutSaturationAndMostlyOnMutedColors()
    {
        float muted = Gain(s_muted, vibrance: 50);
        float vivid = Gain(s_vivid, vibrance: 50);

        Assert.That(vivid, Is.GreaterThan(1f));
        Assert.That(muted, Is.GreaterThan(vivid + 0.1f));
    }

    [Test]
    public void NegativeVibranceMutesColors()
        => Assert.That(Gain(s_muted, vibrance: -50), Is.LessThan(0.9f));

    [TestCase(-50f)]
    [TestCase(50f)]
    public void VibranceAddsToSaturation(float saturation)
        => Assert.That(Gain(s_muted, vibrance: 50, saturation), Is.GreaterThan(Gain(s_muted, vibrance: 0, saturation) + 0.1f));

    [TestCase(-50f)]
    [TestCase(50f)]
    public void NoSaturationStaysGray(float vibrance)
        => Assert.That(Gain(s_muted, vibrance, saturation: -100), Is.EqualTo(0f).Within(0.01f));

    // How much farther apart the channels are afterwards.
    private static float Gain(SKColorF color, float vibrance, float saturation = 0)
    {
        var effect = new ColorGrading { Vibrance = { Value = vibrance }, Saturation = { Value = saturation } };
        (float[] before, float[] after) = FilterEffectTestHarness.RunOnSolidTarget(effect, color, new PixelSize(1, 1));
        return Spread(after) / Spread(before);
    }

    private static float Spread(float[] channels) => channels[..3].Max() - channels[..3].Min();
}

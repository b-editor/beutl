using Beutl.Audio.Graph;

namespace Beutl.UnitTests.Engine.Audio;

[TestFixture]
public class AudioMathTests
{
    [TestCase(1)]
    [TestCase(7)]
    [TestCase(16)]
    [TestCase(37)]
    public void CalculateRms_AndFindPeak_MatchScalarReference(int length)
    {
        float[] samples = new float[length];
        double expectedSum = 0;
        float expectedPeak = 0;
        for (int i = 0; i < length; i++)
        {
            float s = ((i % 2 == 0) ? 1f : -1f) * (0.05f * (i + 1));
            samples[i] = s;
            expectedSum += s * s;
            expectedPeak = MathF.Max(expectedPeak, MathF.Abs(s));
        }

        float expectedRms = MathF.Sqrt((float)(expectedSum / length));
        Assert.That(AudioMath.CalculateRms(samples), Is.EqualTo(expectedRms).Within(1e-5f));
        Assert.That(AudioMath.FindPeak(samples), Is.EqualTo(expectedPeak).Within(1e-6f));
    }

    [Test]
    public void ApplyMasterStage_HandlesGainLimiterClampAndNonFiniteSamples()
    {
        float[] samples =
        [
            0f, 0.25f, -0.5f, 0.8f, 2.0f, -3.0f, 50.0f, -50.0f,
            float.NaN, float.PositiveInfinity, float.NegativeInfinity, 0.1f, -0.9f
        ];
        float[] reference = (float[])samples.Clone();

        // Scalar reference matching the documented 3-step pipeline: gain -> limiter -> clamp
        const float gain = 1.5f;
        for (int i = 0; i < reference.Length; i++)
        {
            float s = reference[i] * gain;
            float abs = MathF.Abs(s);
            if (abs > 1.0f)
            {
                float newAbs = 1.0f + ((abs - 1.0f) / 10.0f);
                s = s >= 0 ? newAbs : -newAbs;
            }
            reference[i] = float.IsFinite(s) ? Math.Clamp(s, -1f, 1f) : 0f;
        }

        AudioMath.ApplyMasterStage(samples, gain, clampToFullScale: true);

        for (int i = 0; i < samples.Length; i++)
        {
            Assert.That(samples[i], Is.EqualTo(reference[i]).Within(1e-6f), $"index {i}");
        }
    }

    [Test]
    public void ApplyLimiter_MatchesScalarFormulaForClippedAndUnclippedRegions()
    {
        float[] samples = new float[35];
        for (int i = 0; i < samples.Length; i++)
            samples[i] = (i - 17) * 0.25f;

        float[] expected = (float[])samples.Clone();
        for (int i = 0; i < expected.Length; i++)
        {
            float abs = MathF.Abs(expected[i]);
            if (abs > 1.0f)
            {
                float newAbs = 1.0f + ((abs - 1.0f) / 10.0f);
                expected[i] = expected[i] >= 0 ? newAbs : -newAbs;
            }
        }

        AudioMath.ApplyLimiter(samples, threshold: 1.0f, ratio: 10.0f);

        for (int i = 0; i < samples.Length; i++)
        {
            Assert.That(samples[i], Is.EqualTo(expected[i]).Within(1e-6f), $"index {i}");
        }
    }

    [Test]
    public void FindPeak_PreservesFinitePeakWhenLaterLaneContainsNaN()
    {
        float[] samples = new float[32];
        samples[0] = 1.0f;
        samples[4] = float.NaN;
        samples[8] = float.NaN;
        samples[16] = float.NaN;

        Assert.That(AudioMath.FindPeak(samples), Is.EqualTo(1.0f));
    }
}

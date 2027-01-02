using Beutl.Audio.Effects.Equalizer;

namespace Beutl.UnitTests.Engine.Audio;

[TestFixture]
public class BiQuadFilterTests
{
    // The default 16 kHz band sits on the Nyquist frequency of 32 kHz audio and above that of slower audio.
    [TestCase(8000)]
    [TestCase(16000)]
    [TestCase(22050)]
    [TestCase(32000)]
    public void ComputeCoefficients_NearOrAboveNyquist_StaysStable(int sampleRate)
    {
        float[] frequencies = [16000f, sampleRate * 0.5f, sampleRate * 0.5f - 2f, sampleRate * 0.499f];
        foreach (BiQuadFilterType type in Enum.GetValues<BiQuadFilterType>())
            foreach (float frequency in frequencies)
                foreach (float q in new[] { 0.1f, 0.707f, 1f, 4f, 18f })
                    foreach (float gain in new[] { -24f, -6f, 0f, 6f, 12f, 24f })
                    {
                        BiQuadFilter.ComputeCoefficients(type, frequency, q, gain, sampleRate,
                            out _, out _, out _, out float a1, out float a2);

                        // Inside the stability triangle, with room for rounding in single precision.
                        double margin = Math.Min(1.0 - Math.Abs(a2), 1.0 + a2 - Math.Abs(a1));
                        if (!(margin > 1e-4))
                            Assert.Fail($"{type} at {frequency} Hz, Q {q}, {gain} dB has a stability margin of {margin}.");
                    }
    }

    [Test]
    public void Process_DefaultTopBandOn32kHz_Decays()
    {
        var filter = new BiQuadFilter();
        filter.CalculateCoefficients(BiQuadFilterType.Peak, 16000f, 1f, 12f, 32000);

        filter.Process(1f);
        float last = 0f;
        for (int i = 0; i < 32000; i++)
            last = filter.Process(0f);

        Assert.That(Math.Abs(last), Is.LessThan(1e-4f));
    }

    [TestCase(44100)]
    [TestCase(48000)]
    public void CalculateResponseDb_TopOfRange_KeepsItsCenter(int sampleRate)
    {
        double response = BiQuadFilter.CalculateResponseDb(BiQuadFilterType.Peak, 20000f, 4f, 12f, sampleRate, 20000f);

        Assert.That(response, Is.EqualTo(12.0).Within(0.01));
    }
}

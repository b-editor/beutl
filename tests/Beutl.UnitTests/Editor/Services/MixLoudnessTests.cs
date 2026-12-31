using Beutl.Audio;
using Beutl.Editor.Services;

namespace Beutl.UnitTests.Editor.Services;

// Giving the sound of an export its loudness: what the measured mix plans for a target is what the limiter makes of it.
[TestFixture]
public sealed class MixLoudnessTests
{
    private const int Rate = 48000;

    // A quiet voice with claps, a loud mix above full scale, and one that only needs a gain.
    [TestCase(0.05, 0.7, -14, -1)]
    [TestCase(0.05, 0.7, -16, -3)]
    [TestCase(0.9, 1.8, -14, -1)]
    [TestCase(0.9, 1.8, -9, -1)]
    [TestCase(0.1, 0.1, -20, -1)]
    [TestCase(5, 5, -14, -1)]
    public void The_target_is_reached_and_no_peak_is_above_the_limit(double voice, double claps, double lufs, double limit)
    {
        using AudioBuffer mix = Mix(voice, claps);
        LoudnessPlan plan = Measure(mix).Plan(new LoudnessTarget(lufs, limit))!.Value;

        (AudioLoudnessMetrics metrics, double? told, int length) = Limit(mix, plan);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(plan.Lufs, Is.EqualTo(lufs).Within(0.01));
            Assert.That(metrics.IntegratedLufs, Is.EqualTo(lufs).Within(0.3));
            Assert.That(told, Is.EqualTo(metrics.IntegratedLufs!.Value).Within(0.01));
            Assert.That(metrics.TruePeakDbtp, Is.LessThan(limit + 0.05));
            Assert.That(length, Is.EqualTo(mix.SampleCount));
        }
    }

    [Test]
    public void A_mix_that_stays_under_the_limit_is_only_multiplied()
    {
        using AudioBuffer mix = Mix(0.1, 0.1);
        var plan = new LoudnessPlan(6, -1, 0, 0);
        var limiter = new MixLimiter(Rate, AudioChannelLayout.Stereo, plan);
        using AudioBuffer first = limiter.Process(mix);
        using AudioBuffer rest = limiter.Finish();

        float gain = (float)Math.Pow(10, 6 / 20d);
        float[] expected = [.. mix.GetChannelData(1).ToArray().Select(sample => sample * gain)];
        Assert.That(first.GetChannelData(1).ToArray().Concat(rest.GetChannelData(1).ToArray()), Is.EqualTo(expected).Within(1e-6f));
    }

    [Test]
    public void What_is_measured_is_how_loud_the_export_is_without_a_target()
    {
        using AudioBuffer mix = Mix(0.1, 0.1);
        MixLoudness loudness = Measure(mix);
        AudioLoudnessMetrics metrics = MeasureAll(mix);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(loudness.Lufs, Is.EqualTo(metrics.IntegratedLufs!.Value).Within(0.01));
            Assert.That(loudness.PeakDb, Is.EqualTo(metrics.TruePeakDbtp!.Value).Within(0.05));
        }
    }

    [Test]
    public void Silence_has_no_loudness_and_no_plan()
    {
        using var silence = new AudioBuffer(Rate, 2, Rate * 2);
        MixLoudness loudness = Measure(silence);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(loudness.Lufs, Is.Null);
            Assert.That(loudness.Plan(new LoudnessTarget(-14)), Is.Null);
        }
    }

    // Ten seconds of a tone that swells like speech, with a clap every second and a half.
    private static AudioBuffer Mix(double voice, double claps)
    {
        var random = new Random(7);
        var buffer = new AudioBuffer(Rate, 2, Rate * 10);
        Span<float> left = buffer.GetChannelData(0), right = buffer.GetChannelData(1);
        for (int i = 0; i < buffer.SampleCount; i++)
        {
            double time = (double)i / Rate;
            double swell = 0.35 + (0.65 * Math.Pow(Math.Sin(Math.PI * time * 2.3), 2));
            double sound = voice * swell * Math.Sin(2 * Math.PI * 330 * time);
            double sinceClap = time % 1.5;
            if (sinceClap < 0.05) sound += (claps - voice) * Math.Exp(-sinceClap / 0.01) * ((random.NextDouble() * 2) - 1);
            left[i] = (float)sound;
            right[i] = (float)(sound * 0.8);
        }

        return buffer;
    }

    private static MixLoudness Measure(AudioBuffer mix)
    {
        var meter = new MixLoudnessMeter(Rate, AudioChannelLayout.Stereo);
        foreach (AudioBuffer block in Split(mix)) meter.Append(block, block.SampleCount);
        return meter.Finish();
    }

    private static (AudioLoudnessMetrics Metrics, double? Told, int Length) Limit(AudioBuffer mix, LoudnessPlan plan)
    {
        var limiter = new MixLimiter(Rate, AudioChannelLayout.Stereo, plan);
        var measurement = new AudioLoudnessMeasurement(Rate, AudioChannelLayout.Stereo, new AudioLoudnessOptions());
        int length = 0;
        foreach (AudioBuffer block in Split(mix).Select(limiter.Process).Append(null!))
        {
            using AudioBuffer output = block ?? limiter.Finish();
            measurement.Append(output, output.SampleCount);
            length += output.SampleCount;
        }

        return (measurement.Finish().Overall, limiter.Loudness, length);
    }

    private static AudioLoudnessMetrics MeasureAll(AudioBuffer mix)
    {
        var measurement = new AudioLoudnessMeasurement(Rate, AudioChannelLayout.Stereo, new AudioLoudnessOptions());
        measurement.Append(mix, mix.SampleCount);
        return measurement.Finish().Overall;
    }

    // As an export reads it, with a last block that is shorter.
    private static IEnumerable<AudioBuffer> Split(AudioBuffer mix)
    {
        const int Size = 37000;
        for (int from = 0; from < mix.SampleCount; from += Size)
        {
            using var block = new AudioBuffer(Rate, 2, Math.Min(Size, mix.SampleCount - from));
            for (int channel = 0; channel < 2; channel++)
                mix.GetChannelData(channel).Slice(from, block.SampleCount).CopyTo(block.GetChannelData(channel));
            yield return block;
        }
    }
}

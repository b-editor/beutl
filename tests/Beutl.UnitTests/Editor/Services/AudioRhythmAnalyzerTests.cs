using System.Diagnostics;
using Beutl.Editor.Services;
using Beutl.Media.Decoding;
using Beutl.Media.Wave;
using NAudio.Wave;

namespace Beutl.UnitTests.Editor.Services;

public sealed class AudioRhythmAnalyzerTests
{
    [Test]
    public void AnalyzePcm_ClickTrackAt120Bpm_DetectsBeatGrid()
    {
        const int sampleRate = 44100;
        const double bpm = 120;
        float[] samples = CreateClickTrack(sampleRate, durationSeconds: 8, bpm);
        var analyzer = new AudioRhythmAnalyzer(new DecoderRegistry(new()));

        AudioRhythmAnalysis result = analyzer.AnalyzePcm(samples, sampleRate);

        double[] expectedBeats = Enumerable
            .Range(0, 16)
            .Select(index => index * 0.5)
            .ToArray();

        Assert.Multiple(() =>
        {
            Assert.That(result.EstimatedBpm, Is.EqualTo(120).Within(2));
            Assert.That(result.Confidence, Is.GreaterThan(0.5));
            Assert.That(result.StrongOnsetTimesSeconds, Has.Count.GreaterThanOrEqualTo(12));
            Assert.That(result.BeatTimesSeconds, Has.Count.GreaterThanOrEqualTo(expectedBeats.Length - 1));
        });

        foreach (double expected in expectedBeats)
        {
            double nearest = result.BeatTimesSeconds.Min(actual => Math.Abs(actual - expected));
            Assert.That(nearest, Is.LessThanOrEqualTo(0.020), $"Expected beat near {expected:F3}s.");
        }
    }

    [Test]
    public void AnalyzePcm_Silence_ReturnsNoOnsetsAndLowConfidence()
    {
        const int sampleRate = 44100;
        var analyzer = new AudioRhythmAnalyzer(new DecoderRegistry(new()));

        AudioRhythmAnalysis result = analyzer.AnalyzePcm(new float[sampleRate * 4], sampleRate);

        Assert.Multiple(() =>
        {
            Assert.That(result.EstimatedBpm, Is.EqualTo(0));
            Assert.That(result.Confidence, Is.LessThan(0.1));
            Assert.That(result.BeatTimesSeconds, Is.Empty);
            Assert.That(result.StrongOnsetTimesSeconds, Is.Empty);
        });
    }

    // The phase search scanned every onset for every beat of every candidate phase, cubic in the onset count (#4924).
    [Test]
    public void AnalyzePcm_TwentyTimesLongerClickTrack_TakesFarLessThanCubicTime()
    {
        const int sampleRate = 4000;
        float[] shortTrack = CreateClickTrack(sampleRate, durationSeconds: 60, bpm: 120);
        float[] longTrack = CreateClickTrack(sampleRate, durationSeconds: 20 * 60, bpm: 120);
        var analyzer = new AudioRhythmAnalyzer(new DecoderRegistry(new()));

        var stopwatch = Stopwatch.StartNew();
        analyzer.AnalyzePcm(shortTrack, sampleRate);
        TimeSpan shortTime = stopwatch.Elapsed;
        stopwatch.Restart();
        AudioRhythmAnalysis result = analyzer.AnalyzePcm(longTrack, sampleRate);
        TimeSpan longTime = stopwatch.Elapsed;

        Assert.Multiple(() =>
        {
            // A hop is 128 ms at this rate, so only the time is asserted, not the tempo's accuracy.
            Assert.That(result.BeatTimesSeconds, Is.Not.Empty, "The phase search ran.");
            // A ratio, not a time limit, since coverage and slow runners slow both runs alike; linear growth is 20, cubic 8000.
            Assert.That(longTime / shortTime, Is.LessThan(100), $"1 minute took {shortTime}, 20 minutes took {longTime}.");
        });
    }

    [Test]
    public void AnalyzePcm_CancelledToken_Throws()
    {
        float[] samples = CreateClickTrack(16000, durationSeconds: 4, bpm: 120);
        var analyzer = new AudioRhythmAnalyzer(new DecoderRegistry(new()));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        Assert.That(() => analyzer.AnalyzePcm(samples, 16000, cancellation.Token), Throws.InstanceOf<OperationCanceledException>());
    }

    [TestCase(1, 0)]
    [TestCase(2, 0)]
    [TestCase(6, 2)]
    [TestCase(6, 4)]
    [TestCase(9, 0)]
    public async Task AnalyzeFile_NativeChannelsUseTheStereoLeftFold(int channels, int signalChannel)
    {
        const int sampleRate = 16000;
        float[] samples = CreateClickTrack(sampleRate, 4, 120);
        string path = Path.Combine(Path.GetTempPath(), $"rhythm-channels-{Guid.NewGuid():N}.wav");
        var decoders = new DecoderRegistry(new());
        decoders.Register(new WaveDecoderInfo());
        try
        {
            using (var writer = new WaveFileWriter(path, WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, channels)))
            {
                foreach (float sample in samples)
                    for (int ch = 0; ch < channels; ch++)
                        writer.WriteSample(ch == signalChannel ? sample : 0);
            }
            var analyzer = new AudioRhythmAnalyzer(decoders);
            float gain = channels == 6 ? 0.70710677f : 1;
            var expected = analyzer.AnalyzePcm(samples.Select(value => value * gain).ToArray(), sampleRate);
            var actual = await analyzer.AnalyzeFileAsync(path, 0, 4, null, null, CancellationToken.None);
            Assert.Multiple(() =>
            {
                Assert.That(actual.SampleRate, Is.EqualTo(expected.SampleRate));
                Assert.That(actual.EstimatedBpm, Is.EqualTo(expected.EstimatedBpm));
                Assert.That(actual.Confidence, Is.EqualTo(expected.Confidence));
                Assert.That(actual.BeatTimesSeconds, Is.EqualTo(expected.BeatTimesSeconds));
                Assert.That(actual.StrongOnsetTimesSeconds, Is.EqualTo(expected.StrongOnsetTimesSeconds));
            });
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static float[] CreateClickTrack(int sampleRate, double durationSeconds, double bpm)
    {
        int sampleCount = (int)Math.Round(durationSeconds * sampleRate);
        float[] samples = new float[sampleCount];
        int beatSamples = (int)Math.Round(sampleRate * 60d / bpm);
        const int clickLength = 72;
        for (int beatStart = 0; beatStart < sampleCount; beatStart += beatSamples)
        {
            for (int i = 0; i < clickLength && beatStart + i < sampleCount; i++)
            {
                samples[beatStart + i] = (float)(1d - (i / (double)clickLength));
            }
        }

        return samples;
    }
}

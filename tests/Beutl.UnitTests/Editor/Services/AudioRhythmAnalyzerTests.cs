using System.Diagnostics;
using Beutl.Editor.Services;
using Beutl.Media.Decoding;
using Beutl.Media.Wave;
using NAudio.Wave;

namespace Beutl.UnitTests.Editor.Services;

public sealed class AudioRhythmAnalyzerTests
{
    [Test]
    public void AnalyzeFileAsync_leaves_the_callers_thread_to_the_caller()
    {
        const int sampleRate = 44100;
        string path = Path.Combine(TestContext.CurrentContext.WorkDirectory, $"rhythm-thread-{Guid.NewGuid():N}.wav");
        using (var writer = new WaveFileWriter(path, WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, 1)))
        {
            float[] samples = CreateClickTrack(sampleRate, durationSeconds: 8, 120);
            writer.WriteSamples(samples, 0, samples.Length);
        }

        try
        {
            var decoder = new RecordingDecoder();
            var decoders = new DecoderRegistry(new());
            decoders.Register(decoder);
            int caller = 0;
            Task<AudioRhythmAnalysis>? analysis = null;
            var thread = new Thread(() =>
            {
                caller = Environment.CurrentManagedThreadId;
                analysis = new AudioRhythmAnalyzer(decoders)
                    .AnalyzeFileAsync(path, null, null, null, null, CancellationToken.None)
                    .AsTask();
            });
            thread.Start();
            thread.Join();

            Assert.That(analysis!.GetAwaiter().GetResult().EstimatedBpm, Is.EqualTo(120).Within(1));
            Assert.That(decoder.OpenedOn, Is.Not.Zero.And.Not.EqualTo(caller));
        }
        finally
        {
            File.Delete(path);
        }
    }

    private sealed class RecordingDecoder : IDecoderInfo
    {
        public int OpenedOn { get; private set; }

        public string Name => "Recording wave decoder";

        public MediaReader? Open(string file, MediaOptions options)
        {
            OpenedOn = Environment.CurrentManagedThreadId;
            return BuiltInDecoders.Wave.Open(file, options);
        }

        public IEnumerable<string> VideoExtensions() => [];

        public IEnumerable<string> AudioExtensions() => BuiltInDecoders.Wave.AudioExtensions();
    }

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

    [TestCase(48000, 90.25)]
    [TestCase(48000, 120)]
    [TestCase(48000, 128.25)]
    [TestCase(48000, 174.2)]
    [TestCase(44100, 128.25)]
    [TestCase(44100, 174.2)]
    public void AnalyzePcm_FewMinutesOfClicks_KeepsEveryBeatOnTheRealGrid(int sampleRate, double bpm)
    {
        const double firstBeat = 0.137;
        const double durationSeconds = 180;
        float[] samples = CreateExactClickTrack(bpm, firstBeat, durationSeconds, sampleRate);
        var analyzer = new AudioRhythmAnalyzer(new DecoderRegistry(new()));

        AudioRhythmAnalysis result = analyzer.AnalyzePcm(samples, sampleRate);

        double[] beats = result.BeatTimesSeconds.ToArray();
        double realBeatLength = 60d / bpm;
        Assert.That(beats, Has.Length.GreaterThan(1));
        double worstError = WorstBeatErrorSeconds(beats, bpm, firstBeat);
        double reportedInterval = beats[1] - beats[0];
        double multiple = Math.Round(reportedInterval / realBeatLength);
        Assert.Multiple(() =>
        {
            Assert.That(worstError, Is.LessThanOrEqualTo(0.020), $"Tempo {bpm} at {sampleRate} Hz.");
            Assert.That(multiple, Is.GreaterThanOrEqualTo(1));
            Assert.That(reportedInterval, Is.EqualTo(multiple * realBeatLength).Within(0.001));
            Assert.That(result.EstimatedBpm * multiple, Is.EqualTo(bpm).Within(0.02));
            for (int i = 1; i < beats.Length; i++)
            {
                Assert.That(beats[i] - beats[i - 1], Is.EqualTo(reportedInterval).Within(0.001), $"Beat {i}.");
            }

            Assert.That(beats[0] - 0, Is.InRange(0, reportedInterval));
            Assert.That(durationSeconds - beats[^1], Is.InRange(0, reportedInterval));
        });
    }

    [Test]
    public void AnalyzePcm_EighthNotesAsLoudAsTheBeats_StaysOnTheEighthNoteGrid()
    {
        const double bpm = 104.13;
        const double firstBeat = 0.137;
        const double durationSeconds = 120;
        const int sampleRate = 48000;
        float[] samples = CreateExactClickTrack(
            bpm,
            firstBeat,
            durationSeconds,
            sampleRate,
            subdivisions: [1, 1]);
        var analyzer = new AudioRhythmAnalyzer(new DecoderRegistry(new()));

        AudioRhythmAnalysis result = analyzer.AnalyzePcm(samples, sampleRate);

        Assert.That(result.BeatTimesSeconds, Is.Not.Empty);
        Assert.That(
            WorstBeatErrorSeconds(result.BeatTimesSeconds, bpm, firstBeat, subdivisions: 2),
            Is.LessThanOrEqualTo(0.020));
    }

    [Test]
    public void AnalyzePcm_MissingBeatsAcrossASilentBreak_KeepsEveryBeatOnTheRealGrid()
    {
        const double bpm = 128.25;
        const double firstBeat = 0.137;
        const double durationSeconds = 180;
        const int sampleRate = 48000;
        double beatLength = 60d / bpm;
        var random = new Random(5688);
        float[] samples = CreateExactClickTrack(
            bpm,
            firstBeat,
            durationSeconds,
            sampleRate,
            includeBeat: beat =>
            {
                double time = firstBeat + (beat * beatLength);
                if (time is >= 80 and < 120)
                {
                    return false;
                }

                return random.NextDouble() >= 0.35;
            });
        var analyzer = new AudioRhythmAnalyzer(new DecoderRegistry(new()));

        AudioRhythmAnalysis result = analyzer.AnalyzePcm(samples, sampleRate);

        double[] beats = result.BeatTimesSeconds.ToArray();
        Assert.That(beats, Is.Not.Empty);
        Assert.Multiple(() =>
        {
            Assert.That(WorstBeatErrorSeconds(beats, bpm, firstBeat), Is.LessThanOrEqualTo(0.020));
            Assert.That(beats.Any(beat => beat is > 80 and < 120), "Beats inside the break.");
            Assert.That(beats.Any(beat => beat < 80), "Beats before the break.");
            Assert.That(beats.Any(beat => beat > 120), "Beats after the break.");
        });
    }

    [Test]
    public void AnalyzePcm_JitteredClicks_KeepsEveryBeatOnTheUnmovedGrid()
    {
        const double bpm = 128.25;
        const double firstBeat = 0.137;
        const double durationSeconds = 180;
        const int sampleRate = 48000;
        var random = new Random(5688);
        int beatCount = (int)Math.Ceiling(durationSeconds / (60d / bpm)) + 2;
        double[] jitters = new double[beatCount];
        for (int i = 0; i < jitters.Length; i++)
        {
            jitters[i] = ((random.NextDouble() * 2d) - 1d) * 0.012;
        }

        float[] samples = CreateExactClickTrack(
            bpm,
            firstBeat,
            durationSeconds,
            sampleRate,
            jitterSeconds: beat => jitters[beat]);
        var analyzer = new AudioRhythmAnalyzer(new DecoderRegistry(new()));

        AudioRhythmAnalysis result = analyzer.AnalyzePcm(samples, sampleRate);

        Assert.That(result.BeatTimesSeconds, Is.Not.Empty);
        Assert.That(
            WorstBeatErrorSeconds(result.BeatTimesSeconds, bpm, firstBeat),
            Is.LessThanOrEqualTo(0.020));
    }

    [Test]
    public async Task AnalyzeFile_WindowInsideLongClickTrack_ReturnsBeatsInFileSeconds()
    {
        const double bpm = 128.25;
        const double firstBeat = 0.137;
        const double durationSeconds = 150;
        const double startSeconds = 37.3;
        const double windowSeconds = 100;
        const int sampleRate = 48000;
        float[] samples = CreateExactClickTrack(bpm, firstBeat, durationSeconds, sampleRate);
        string path = Path.Combine(Path.GetTempPath(), $"rhythm-window-{Guid.NewGuid():N}.wav");
        var decoders = new DecoderRegistry(new());
        decoders.Register(new WaveDecoderInfo());
        try
        {
            using (var writer = new WaveFileWriter(path, WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, 1)))
            {
                writer.WriteSamples(samples, 0, samples.Length);
            }

            var analyzer = new AudioRhythmAnalyzer(decoders);
            AudioRhythmAnalysis result = await analyzer.AnalyzeFileAsync(
                path,
                startSeconds,
                windowSeconds,
                null,
                null,
                CancellationToken.None);

            double[] beats = result.BeatTimesSeconds.ToArray();
            double endSeconds = startSeconds + windowSeconds;
            Assert.That(beats, Has.Length.GreaterThan(1));
            double reportedInterval = beats[1] - beats[0];
            Assert.Multiple(() =>
            {
                Assert.That(WorstBeatErrorSeconds(beats, bpm, firstBeat), Is.LessThanOrEqualTo(0.020));
                Assert.That(beats[0], Is.GreaterThanOrEqualTo(startSeconds));
                Assert.That(beats[^1], Is.LessThanOrEqualTo(endSeconds));
                Assert.That(beats[0] - startSeconds, Is.LessThanOrEqualTo(reportedInterval));
                Assert.That(endSeconds - beats[^1], Is.LessThanOrEqualTo(reportedInterval));
            });
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Test]
    public async Task AnalyzeFile_WithFixedExpectedBpm_ReturnsThatTempoAndItsGrid()
    {
        const double bpm = 120.4;
        const double firstBeat = 0.137;
        const double durationSeconds = 20;
        const int sampleRate = 48000;
        float[] samples = CreateExactClickTrack(bpm, firstBeat, durationSeconds, sampleRate);
        string path = Path.Combine(Path.GetTempPath(), $"rhythm-expected-{Guid.NewGuid():N}.wav");
        var decoders = new DecoderRegistry(new());
        decoders.Register(new WaveDecoderInfo());
        try
        {
            using (var writer = new WaveFileWriter(path, WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, 1)))
            {
                writer.WriteSamples(samples, 0, samples.Length);
            }

            var analyzer = new AudioRhythmAnalyzer(decoders);
            AudioRhythmAnalysis result = await analyzer.AnalyzeFileAsync(
                path,
                null,
                null,
                120,
                120,
                CancellationToken.None);

            double[] beats = result.BeatTimesSeconds.ToArray();
            Assert.That(result.EstimatedBpm, Is.EqualTo(120));
            Assert.That(beats, Has.Length.GreaterThan(1));
            Assert.Multiple(() =>
            {
                for (int i = 1; i < beats.Length; i++)
                {
                    Assert.That(beats[i] - beats[i - 1], Is.EqualTo(0.5).Within(0.0001), $"Beat {i}.");
                }
            });
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Test]
    public void AnalyzePcm_VeryShortInputs_GiveFiniteValues()
    {
        const int sampleRate = 48000;
        var analyzer = new AudioRhythmAnalyzer(new DecoderRegistry(new()));

        float[] oneClick = CreateExactClickTrack(120, 0.6, 1, sampleRate);
        float[] twoClicks = CreateExactClickTrack(120, 0.25, 1, sampleRate);
        float[] threeSeconds = CreateExactClickTrack(120, 0.1, 3, sampleRate);

        Assert.Multiple(() =>
        {
            foreach (float[] samples in new[] { oneClick, twoClicks, threeSeconds })
            {
                AudioRhythmAnalysis result = analyzer.AnalyzePcm(samples, sampleRate);
                Assert.That(double.IsFinite(result.EstimatedBpm), Is.True);
                Assert.That(double.IsFinite(result.Confidence), Is.True);
                Assert.That(double.IsFinite(result.AnalyzedWindow.StartSeconds), Is.True);
                Assert.That(double.IsFinite(result.AnalyzedWindow.DurationSeconds), Is.True);
                Assert.That(result.BeatTimesSeconds.All(double.IsFinite), Is.True);
                Assert.That(result.StrongOnsetTimesSeconds.All(double.IsFinite), Is.True);
            }
        });
    }

    [Test]
    public void AnalyzePcm_TempoChangeInTheMiddle_ReturnsAnEvenGridInsideTheWindow()
    {
        const int sampleRate = 48000;
        const double firstBeat = 0.137;
        float[] firstHalf = CreateExactClickTrack(100, firstBeat, 60, sampleRate);
        float[] secondHalf = CreateExactClickTrack(130, firstBeat, 60, sampleRate);
        float[] samples = new float[firstHalf.Length + secondHalf.Length];
        firstHalf.CopyTo(samples, 0);
        secondHalf.CopyTo(samples, firstHalf.Length);
        var analyzer = new AudioRhythmAnalyzer(new DecoderRegistry(new()));

        AudioRhythmAnalysis result = analyzer.AnalyzePcm(samples, sampleRate);

        double[] beats = result.BeatTimesSeconds.ToArray();
        Assert.That(beats, Has.Length.GreaterThan(1));
        double interval = beats[1] - beats[0];
        Assert.Multiple(() =>
        {
            Assert.That(beats[0], Is.GreaterThanOrEqualTo(0));
            Assert.That(beats[^1], Is.LessThanOrEqualTo(120).Within(1e-9));
            for (int i = 1; i < beats.Length; i++)
            {
                Assert.That(beats[i] - beats[i - 1], Is.EqualTo(interval).Within(0.001), $"Beat {i}.");
            }
        });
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
    [Test]
    public void AnalyzePcm_GridThatStartsJustBeforeTheWindow_KeepsTheBeatAtZeroAndTheOthersInPlace()
    {
        const int sampleRate = 44100;
        const double bpm = 120;
        float[] samples = CreateExactClickTrack(bpm, 0, 8, sampleRate);
        var analyzer = new AudioRhythmAnalyzer(new DecoderRegistry(new()));

        AudioRhythmAnalysis result = analyzer.AnalyzePcm(samples, sampleRate);

        Assert.Multiple(() =>
        {
            Assert.That(result.BeatTimesSeconds[0], Is.Zero);
            // The grid that fits these clicks best starts 2 ms early. Moving all of it to 0 makes the last beat 4 ms late.
            Assert.That(WorstBeatErrorSeconds(result.BeatTimesSeconds, bpm, 0), Is.LessThanOrEqualTo(0.003));
        });
    }

    private static float[] CreateExactClickTrack(
        double bpm,
        double firstBeatSeconds,
        double durationSeconds,
        int sampleRate,
        IReadOnlyList<double>? subdivisions = null,
        Func<int, bool>? includeBeat = null,
        Func<int, double>? jitterSeconds = null)
    {
        subdivisions ??= [1d];
        int sampleCount = (int)Math.Round(durationSeconds * sampleRate);
        float[] samples = new float[sampleCount];
        double beatLength = 60d / bpm;
        const int clickLength = 72;
        for (int beat = 0; ; beat++)
        {
            double beatTime = firstBeatSeconds + (beat * beatLength);
            if (beatTime >= durationSeconds)
            {
                break;
            }

            if (includeBeat != null && !includeBeat(beat))
            {
                continue;
            }

            double jitter = jitterSeconds?.Invoke(beat) ?? 0;
            for (int subdivision = 0; subdivision < subdivisions.Count; subdivision++)
            {
                double strength = subdivisions[subdivision];
                if (strength <= 0)
                {
                    continue;
                }

                double clickTime = beatTime
                                   + (subdivision * beatLength / subdivisions.Count)
                                   + jitter;
                int clickStart = (int)Math.Round(clickTime * sampleRate);
                if (clickStart < 0 || clickStart >= sampleCount)
                {
                    continue;
                }

                for (int i = 0; i < clickLength && clickStart + i < sampleCount; i++)
                {
                    samples[clickStart + i] = (float)(strength * (1d - (i / (double)clickLength)));
                }
            }
        }

        return samples;
    }

    private static double WorstBeatErrorSeconds(
        IReadOnlyList<double> beats,
        double bpm,
        double firstBeatSeconds,
        int subdivisions = 1)
    {
        double gridInterval = 60d / bpm / subdivisions;
        double worst = 0;
        foreach (double beat in beats)
        {
            double error = Math.Abs(Math.IEEERemainder(beat - firstBeatSeconds, gridInterval));
            worst = Math.Max(worst, error);
        }

        return worst;
    }
}

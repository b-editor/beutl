using System.Diagnostics.CodeAnalysis;
using Beutl.Audio;
using Beutl.Editor.Services;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Source;

namespace Beutl.UnitTests.Editor.Services;

[TestFixture]
public sealed class AudioLoudnessAnalyzerTests
{
    // EBU Tech 3341 test signals 1 and 2.
    [TestCase(48000, -23)]
    [TestCase(48000, -33)]
    [TestCase(44100, -23)]
    [TestCase(96000, -23)]
    public void SteadySineReadsItsLevel(int sampleRate, double level)
    {
        AudioLoudnessMetrics metrics = Measure(sampleRate, Sine(sampleRate, (level, 20))).Overall;

        Assert.Multiple(() =>
        {
            Assert.That(metrics.IntegratedLufs, Is.EqualTo(level).Within(0.1));
            Assert.That(metrics.MomentaryMaxLufs, Is.EqualTo(level).Within(0.1));
            Assert.That(metrics.ShortTermMaxLufs, Is.EqualTo(level).Within(0.1));
            Assert.That(metrics.LoudnessRangeLu, Is.Zero.Within(0.1));
            Assert.That(metrics.SamplePeakDbfs, Is.EqualTo(level).Within(0.1));
            Assert.That(metrics.TruePeakDbtp, Is.EqualTo(level).Within(0.1));
            Assert.That(metrics.ClippedSamples, Is.Zero);
            Assert.That(metrics.FirstClippedSeconds, Is.Null);
            Assert.That(metrics.SilentRanges, Is.Empty);
        });
    }

    // 100 ms is not a whole number of samples at this rate.
    [Test]
    public void RateThatHopsDoNotDivideReadsTheLevel()
    {
        AudioLoudnessMetrics metrics = Measure(11025, Sine(11025, (-23, 20))).Overall;

        Assert.Multiple(() =>
        {
            Assert.That(metrics.IntegratedLufs, Is.EqualTo(-23).Within(0.1));
            Assert.That(metrics.ShortTermMaxLufs, Is.EqualTo(-23).Within(0.1));
        });
    }

    // EBU Tech 3341 test signals 3 to 5: the relative gate alone, with the absolute gate, and not cutting in.
    [Test]
    public void IntegratedLoudnessLeavesOutGatedBlocks()
    {
        Assert.Multiple(() =>
        {
            Assert.That(Integrated((-36, 10), (-23, 60), (-36, 10)), Is.EqualTo(-23).Within(0.1));
            Assert.That(Integrated((-72, 10), (-36, 10), (-23, 60), (-36, 10), (-72, 10)), Is.EqualTo(-23).Within(0.1));
            Assert.That(Integrated((-26, 20), (-20, 20.1), (-26, 20)), Is.EqualTo(-23).Within(0.1));
        });

        static double? Integrated(params (double, double)[] steps) =>
            Measure(48000, Sine(48000, steps)).Overall.IntegratedLufs;
    }

    // EBU Tech 3342 test signals 1 to 4.
    [Test]
    public void LoudnessRangeReadsTheStepsOfTheTestSignals()
    {
        Assert.Multiple(() =>
        {
            Assert.That(Range((-20, 20), (-30, 20)), Is.EqualTo(10).Within(1));
            Assert.That(Range((-20, 20), (-15, 20)), Is.EqualTo(5).Within(1));
            Assert.That(Range((-40, 20), (-20, 20)), Is.EqualTo(20).Within(1));
            Assert.That(Range((-50, 20), (-35, 20), (-20, 20), (-35, 20), (-50, 20)), Is.EqualTo(15).Within(1));
        });

        static double? Range(params (double, double)[] steps) =>
            Measure(48000, Sine(48000, steps)).Overall.LoudnessRangeLu;
    }

    // Broadband, uneven and with a pause, unlike the test signals. The expected values are those of FFmpeg's ebur128
    // filter for the same samples.
    [Test]
    public void ProgramReadsWhatFFmpegReads()
    {
        AudioLoudnessMetrics metrics = Measure(44100, Program()).Overall;

        Assert.Multiple(() =>
        {
            Assert.That(metrics.IntegratedLufs, Is.EqualTo(-15.242).Within(0.05));
            Assert.That(metrics.MomentaryMaxLufs, Is.EqualTo(-12.442).Within(0.05));
            Assert.That(metrics.ShortTermMaxLufs, Is.EqualTo(-12.734).Within(0.05));
            Assert.That(metrics.LoudnessRangeLu, Is.EqualTo(12.480).Within(0.5));
            Assert.That(metrics.SamplePeakDbfs, Is.EqualTo(20 * Math.Log10(0.694)).Within(0.02));
            Assert.That(metrics.TruePeakDbtp, Is.EqualTo(20 * Math.Log10(0.752)).Within(0.2));
            Assert.That(metrics.SilentRanges, Has.Count.EqualTo(1));
            Assert.That(metrics.SilentRanges[0].StartSeconds, Is.EqualTo(5).Within(0.02));
            Assert.That(metrics.SilentRanges[0].EndSeconds, Is.EqualTo(6).Within(0.02));
        });
    }

    [Test]
    public void ReadingsDoNotDependOnTheBlockSize()
    {
        float[][] program = Program();
        var options = new AudioLoudnessOptions { Sections = [new AudioLoudnessSection("part", 1.2345, 8.7654)] };

        AudioLoudnessAnalysis whole = Measure(44100, program, options);
        AudioLoudnessAnalysis blocks = Measure(44100, program, options, blockSizes: [333, 1024, 1, 17, 4800, 11, 2048]);

        Assert.Multiple(() =>
        {
            AssertSame(blocks.Overall, whole.Overall);
            AssertSame(blocks.Sections!.Single().Metrics, whole.Sections!.Single().Metrics);
        });

        static void AssertSame(AudioLoudnessMetrics actual, AudioLoudnessMetrics expected)
        {
            Assert.That(actual.IntegratedLufs, Is.EqualTo(expected.IntegratedLufs).Within(1e-9));
            Assert.That(actual.LoudnessRangeLu, Is.EqualTo(expected.LoudnessRangeLu).Within(1e-9));
            Assert.That(actual.SamplePeakDbfs, Is.EqualTo(expected.SamplePeakDbfs));
            Assert.That(actual.TruePeakDbtp, Is.EqualTo(expected.TruePeakDbtp));
            Assert.That(actual.SilentRanges, Is.EqualTo(expected.SilentRanges));
        }
    }

    [Test]
    public void SurroundChannelsAreWeightedAndLfeCountsForPeaksOnly()
    {
        AudioLoudnessMetrics front = MeasureChannel(0);
        AudioLoudnessMetrics lfe = MeasureChannel(3);
        AudioLoudnessMetrics surround = MeasureChannel(4);

        Assert.Multiple(() =>
        {
            Assert.That(surround.IntegratedLufs - front.IntegratedLufs, Is.EqualTo(10 * Math.Log10(1.41)).Within(0.01));
            Assert.That(lfe.IntegratedLufs, Is.Null);
            Assert.That(lfe.TruePeakDbtp, Is.EqualTo(-20).Within(0.1));
        });

        static AudioLoudnessMetrics MeasureChannel(int channel)
        {
            float[][] samples = [.. Enumerable.Range(0, 6).Select(_ => new float[48000])];
            samples[channel] = Sine(48000, (-20, 1))[0];
            return Measure(48000, samples, layout: AudioChannelLayout.Surround51).Overall;
        }
    }

    [Test]
    public void ClippedSamplesAreCountedWithTheTimeOfTheFirst()
    {
        float[][] samples = Sine(48000, (-20, 2));
        samples[1][30000] = 32767f / 32768f;
        samples[0][24000] = 1;
        samples[0][24001] = -1;

        AudioLoudnessMetrics metrics = Measure(48000, samples, new AudioLoudnessOptions { StartSeconds = 10 }).Overall;

        Assert.Multiple(() =>
        {
            Assert.That(metrics.ClippedSamples, Is.EqualTo(3));
            Assert.That(metrics.FirstClippedSeconds, Is.EqualTo(10.5).Within(1e-9));
        });
    }

    [Test]
    public void SilentRangesLeaveOutShortGapsAndEndWithTheAudio()
    {
        double[] levels = [-18, -90, -18, -90];
        double[] seconds = [1, 0.2, 1, 0.605];
        float[][] samples = Sine(48000, [.. levels.Zip(seconds)]);

        IReadOnlyList<AudioSilence> ranges = Measure(48000, samples).Overall.SilentRanges;

        Assert.That(ranges, Has.Count.EqualTo(1));
        Assert.Multiple(() =>
        {
            Assert.That(ranges[0].StartSeconds, Is.EqualTo(2.2).Within(1e-6));
            Assert.That(ranges[0].EndSeconds, Is.EqualTo(2.805).Within(1e-6));
        });
    }

    [Test]
    public void SilenceHasNoLevels()
    {
        AudioLoudnessMetrics metrics = Measure(48000, [new float[48000 * 4], new float[48000 * 4]]).Overall;

        Assert.Multiple(() =>
        {
            Assert.That(metrics.IntegratedLufs, Is.Null);
            Assert.That(metrics.MomentaryMaxLufs, Is.Null);
            Assert.That(metrics.ShortTermMaxLufs, Is.Null);
            Assert.That(metrics.LoudnessRangeLu, Is.Null);
            Assert.That(metrics.SamplePeakDbfs, Is.Null);
            Assert.That(metrics.TruePeakDbtp, Is.Null);
            Assert.That(metrics.SilentRanges, Is.EqualTo(new[] { new AudioSilence(0, 4) }));
        });
    }

    [Test]
    public void ANaNSampleDoesNotLoseTheRest()
    {
        float[][] samples = Sine(48000, (-23, 5));
        samples[0][100] = float.NaN;

        AudioLoudnessMetrics metrics = Measure(48000, samples).Overall;

        Assert.Multiple(() =>
        {
            Assert.That(metrics.IntegratedLufs, Is.EqualTo(-23).Within(0.1));
            Assert.That(metrics.TruePeakDbtp, Is.EqualTo(-23).Within(0.1));
        });
    }

    [Test]
    public void FileIsMeasuredInTheWindowWithItsSections()
    {
        // The reader converts its mono source to stereo, so NumChannels is not what it returns.
        using var file = new FakeAudioFile(48000, Sine(48000, (-14, 2), (-26, 2), (-20, 2.5)), sourceChannels: 1);

        AudioLoudnessAnalysis analysis = file.Analyze(
            new AudioLoudnessOptions
            {
                StartSeconds = 1,
                Sections =
                [
                    new AudioLoudnessSection("before", 0, 1),
                    new AudioLoudnessSection("loud", 0, 2),
                    new AudioLoudnessSection("quiet", 2, 4, "id"),
                    new AudioLoudnessSection("rest", 4, double.PositiveInfinity),
                ],
            }
        );

        Assert.Multiple(() =>
        {
            Assert.That(analysis.ChannelLayout, Is.EqualTo(AudioChannelLayout.Stereo));
            Assert.That((analysis.StartSeconds, analysis.DurationSeconds), Is.EqualTo((1d, 5.5)));
            Assert.That(
                analysis.Sections!.Select(section =>
                    (section.Name, section.Id, section.StartSeconds, section.EndSeconds)
                ),
                Is.EqualTo(new[] { ("loud", null, 1d, 2d), ("quiet", "id", 2d, 4d), ("rest", (string?)null, 4d, 6.5) })
            );
            Assert.That(
                analysis.Sections!.Select(section => section.Metrics.IntegratedLufs),
                Is.EqualTo(new double?[] { -14, -26, -20 }).Within(0.1)
            );
        });
    }

    // A 5.1 file without speaker positions, such as a WAV with no channel mask, is 5.1 to the mix as well.
    [TestCase(3, null)]
    [TestCase(4, -21.52)]
    public void FileWithoutSpeakerPositionsIsWeightedInTheDefaultOrder(int channel, double? expected)
    {
        float[][] samples = [.. Enumerable.Range(0, 6).Select(_ => new float[48000 * 2])];
        samples[channel] = Sine(48000, (-20, 2))[0];
        using var file = new FakeAudioFile(48000, samples, layout: AudioChannelLayout.Discrete(6));

        double? loudness = file.Analyze(new AudioLoudnessOptions()).Overall.IntegratedLufs;

        Assert.That(loudness, expected is { } value ? Is.EqualTo(value).Within(0.1) : Is.Null);
    }

    [Test]
    public void FileWindowEndsAtItsDuration()
    {
        using var file = new FakeAudioFile(48000, Sine(48000, (-14, 2), (-26, 4)));

        AudioLoudnessAnalysis analysis = file.Analyze(
            new AudioLoudnessOptions { StartSeconds = 2.5, DurationSeconds = 1.5 }
        );

        Assert.Multiple(() =>
        {
            Assert.That(analysis.DurationSeconds, Is.EqualTo(1.5));
            Assert.That(analysis.Overall.IntegratedLufs, Is.EqualTo(-26).Within(0.1));
            Assert.That(analysis.Sections, Is.Null);
        });
    }

    [Test]
    public void FileThatStopsDecodingIsNotMeasuredUpToThere()
    {
        using var file = new FakeAudioFile(48000, Sine(48000, (-14, 5)), failsFrom: 3 * 48000);

        Assert.That(
            () => file.Analyze(new AudioLoudnessOptions()),
            Throws.InstanceOf<UnsupportedMediaException>().With.Message.Contains("00:00:03")
        );
    }

    private static AudioLoudnessAnalysis Measure(
        int sampleRate,
        float[][] samples,
        AudioLoudnessOptions? options = null,
        AudioChannelLayout? layout = null,
        int[]? blockSizes = null
    )
    {
        var measurement = new AudioLoudnessMeasurement(
            sampleRate,
            layout ?? AudioChannelLayout.Stereo,
            options ?? new AudioLoudnessOptions()
        );
        int block = 0;
        for (int offset = 0; offset < samples[0].Length; )
        {
            int length = Math.Min(blockSizes?[block++ % blockSizes.Length] ?? sampleRate, samples[0].Length - offset);
            using AudioBuffer buffer = Slice(sampleRate, samples, offset, length);
            measurement.Append(buffer, length);
            offset += length;
        }

        return measurement.Finish();
    }

    private static AudioBuffer Slice(int sampleRate, float[][] samples, int offset, int length)
    {
        var buffer = new AudioBuffer(sampleRate, samples.Length, length);
        for (int channel = 0; channel < samples.Length; channel++)
        {
            samples[channel].AsSpan(offset, length).CopyTo(buffer.GetChannelData(channel));
        }

        return buffer;
    }

    // The EBU test signals: a 1 kHz stereo sine whose peak level in dBFS is also its loudness in LUFS.
    private static float[][] Sine(int sampleRate, params (double Level, double Seconds)[] steps)
    {
        var samples = new List<float>();
        foreach ((double level, double seconds) in steps)
        {
            double amplitude = Math.Pow(10, level / 20);
            int count = (int)Math.Round(seconds * sampleRate);
            for (int i = 0; i < count; i++)
            {
                samples.Add((float)(amplitude * Math.Sin(2 * Math.PI * 1000 * samples.Count / sampleRate)));
            }
        }

        return
        [
            [.. samples],
            [.. samples],
        ];
    }

    // Syllables of noise with a bass and a treble, a pause after 5 s, and a louder end.
    private static float[][] Program()
    {
        const int sampleRate = 44100;
        float[][] samples = [new float[sampleRate * 12], new float[sampleRate * 12]];
        uint random = 5115;
        double low = 0;
        for (int i = 0; i < samples[0].Length; i++)
        {
            random = unchecked((random * 1664525) + 1013904223);
            double noise = (random / 4294967295.0 * 2) - 1;
            low += 0.15 * (noise - low);
            double t = i / (double)sampleRate;
            double level = t switch
            {
                < 5 => 0.15,
                < 6 => 0,
                _ => 0.6,
            };
            level *= 0.2 + (0.8 * Math.Abs(Math.Sin(Math.PI * 2.3 * t)));
            double bass = 0.3 * Math.Sin(2 * Math.PI * 82.4 * t);
            samples[0][i] = (float)(level * (low + bass + (0.3 * noise)));
            samples[1][i] = (float)(level * (low - (0.5 * bass) + (0.2 * Math.Sin(2 * Math.PI * 3200 * t))));
        }

        return samples;
    }

    // A file whose decoder returns the given samples, and fails from a position on when asked to.
    private sealed class FakeAudioFile : IDecoderInfo, IDisposable
    {
        private readonly string _path = Path.GetTempFileName();
        private readonly DecoderRegistry _decoders = new(new());
        private readonly int _sampleRate;
        private readonly float[][] _samples;
        private readonly int _sourceChannels;
        private readonly int _failsFrom;
        private readonly AudioChannelLayout _layout;

        public FakeAudioFile(
            int sampleRate,
            float[][] samples,
            int sourceChannels = 2,
            int failsFrom = int.MaxValue,
            AudioChannelLayout? layout = null
        )
        {
            _sampleRate = sampleRate;
            _samples = samples;
            _sourceChannels = sourceChannels;
            _failsFrom = failsFrom;
            _layout = layout ?? AudioChannelLayout.Stereo;
            _decoders.Register(this);
        }

        public string Name => "Fake";

        public AudioLoudnessAnalysis Analyze(AudioLoudnessOptions options) =>
            new AudioLoudnessAnalyzer(_decoders).AnalyzeFile(_path, options, CancellationToken.None);

        public IEnumerable<string> AudioExtensions() => [Path.GetExtension(_path)];

        public IEnumerable<string> VideoExtensions() => [];

        public MediaReader? Open(string file, MediaOptions options) => new Reader(this);

        public void Dispose() => File.Delete(_path);

        private sealed class Reader(FakeAudioFile file) : MediaReader
        {
            public override VideoStreamInfo VideoInfo => throw new NotSupportedException();

            public override AudioStreamInfo AudioInfo { get; } =
                new(
                    "fake",
                    new Rational(file._samples[0].Length, file._sampleRate),
                    file._sampleRate,
                    file._sourceChannels
                )
                {
                    ChannelLayout = file._layout,
                };

            public override bool HasVideo => false;

            public override bool HasAudio => true;

            public override bool ReadVideo(int frame, [NotNullWhen(true)] out Ref<Bitmap>? image)
            {
                image = null;
                return false;
            }

            public override bool ReadAudio(int start, int length, [NotNullWhen(true)] out AudioBuffer? sound)
            {
                sound = null;
                if (start >= file._failsFrom)
                    return false;

                int available = Math.Max(0, file._samples[0].Length - start);
                sound = Slice(
                    file._sampleRate,
                    file._samples,
                    Math.Min(start, file._samples[0].Length),
                    Math.Min(length, available)
                );
                return true;
            }
        }
    }
}

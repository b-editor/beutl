using Beutl.Audio;
using Beutl.Editor.Services;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.UnitTests.Engine.Graphics.Rendering;
using NAudio.Wave;

namespace Beutl.UnitTests.Editor.Services;

[TestFixture]
public sealed class BpmEstimateServiceTests
{
    private const int SampleRate = 44100;
    private const double TrimSeconds = 0.25;
    private const double ClipStartSeconds = 3;
    private const double SourceSeconds = 8;
    private readonly List<string> _files = [];
    private DecoderRegistry _decoders = null!;

    [SetUp]
    public void SetUp() => _decoders = TestMediaHelper.CreateRegistry();

    [TearDown]
    public void TearDown()
    {
        foreach (string file in _files)
        {
            File.Delete(file);
        }

        _files.Clear();
    }

    [TestCase(120)]
    [TestCase(110)]
    public async Task A_trimmed_clip_keeps_its_beats_on_the_grid(double bpm)
    {
        // No recorded music fixture with a known tempo ships with the tests, so this follows the analyzer's
        // existing click-track fixture instead.
        string path = CreateClickTrack(bpm, SourceSeconds);
        (Scene scene, Element element) = CreateClip(path);
        double beatLength = 60 / bpm;
        // The source's first beat is at 0, so after dropping the first TrimSeconds the next one is at beatLength.
        double firstBeatInScene = ClipStartSeconds + (beatLength - TrimSeconds);

        BpmEstimate? estimate = await BpmEstimateService.AnalyzeAsync(
            scene,
            element,
            TestFonts.Manager,
            _decoders,
            CancellationToken.None
        );

        Assert.That(estimate, Is.Not.Null);
        Assert.Multiple(() =>
        {
            Assert.That(estimate!.Value.Bpm, Is.EqualTo(bpm).Within(1));
            Assert.That(
                Math.Abs(Math.IEEERemainder(firstBeatInScene - estimate.Value.FirstBeatOffsetSeconds, beatLength)),
                Is.LessThanOrEqualTo(1d / 30),
                "The first beat in scene time must sit on a grid line."
            );
        });
    }

    // The thread that owns the scene is the UI thread: it neither composes the audio nor lets a later edit in.
    [Test]
    public async Task The_clip_is_composed_away_from_the_scenes_thread_as_it_was_when_asked()
    {
        (Scene scene, Element element) = CreateClip(CreateClickTrack(120, SourceSeconds));
        var owner = new BusyContext();
        SynchronizationContext? previous = SynchronizationContext.Current;
        Task<BpmEstimate?> estimating;
        SynchronizationContext.SetSynchronizationContext(owner);
        try
        {
            estimating = BpmEstimateService.AnalyzeAsync(
                scene,
                element,
                TestFonts.Manager,
                _decoders,
                CancellationToken.None
            );
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }

        element.Objects.OfType<SourceSound>().Single().Gain.Value = 0;
        element.Start.Value = MediaTime.FromSeconds(5);

        BpmEstimate? estimate = await estimating.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Multiple(() =>
        {
            Assert.That(owner.Posted, Is.Zero);
            Assert.That(estimate?.Bpm, Is.EqualTo(120).Within(1));
            Assert.That(
                Math.Abs(
                    Math.IEEERemainder(
                        ClipStartSeconds + (0.5 - TrimSeconds) - estimate!.Value.FirstBeatOffsetSeconds,
                        0.5
                    )
                ),
                Is.LessThanOrEqualTo(1d / 30)
            );
        });
    }

    [Test]
    public async Task A_clip_without_audio_is_not_analyzed()
    {
        var scene = new Scene(1280, 720, "bpm-silent") { Duration = { Value = MediaTime.FromSeconds(10) } };
        var element = new Element { Length = { Value = MediaTime.FromSeconds(2) } };
        scene.Children.Add(element);

        BpmEstimate? estimate = await BpmEstimateService.AnalyzeAsync(
            scene,
            element,
            TestFonts.Manager,
            _decoders,
            CancellationToken.None
        );

        Assert.That(estimate, Is.Null);
    }

    [Test]
    public async Task A_clip_keeps_its_tempo_and_grid_over_the_first_minute()
    {
        const double bpm = 128.25;
        const double sourceSeconds = 65;
        const double clipSeconds = 62;
        const int sampleRate = 48000;
        string path = CreateClickTrack(bpm, sourceSeconds, sampleRate);
        (Scene scene, Element element) = CreateClip(path, clipSeconds, sceneSeconds: 70, sampleRate: sampleRate);

        BpmEstimate? estimate = await BpmEstimateService.AnalyzeAsync(
            scene,
            element,
            TestFonts.Manager,
            _decoders,
            CancellationToken.None
        );

        Assert.That(estimate, Is.Not.Null);
        double gridBeatLength = 60d / estimate!.Value.Bpm;
        double realBeatLength = 60d / bpm;
        // The source's first beat is at 0, so in scene time the grid starts at ClipStartSeconds - TrimSeconds.
        double realBeatBase = ClipStartSeconds - TrimSeconds;
        double windowEnd = ClipStartSeconds + BpmEstimateService.MaxAnalysisSeconds;
        double worstError = 0;
        for (int beat = 0; ; beat++)
        {
            double realBeat = realBeatBase + (beat * realBeatLength);
            if (realBeat > windowEnd)
            {
                break;
            }

            if (realBeat < ClipStartSeconds)
            {
                continue;
            }

            double error = Math.Abs(
                Math.IEEERemainder(realBeat - estimate.Value.FirstBeatOffsetSeconds, gridBeatLength)
            );
            worstError = Math.Max(worstError, error);
        }

        Assert.Multiple(() =>
        {
            Assert.That(estimate.Value.Bpm, Is.EqualTo(bpm).Within(0.02));
            Assert.That(worstError, Is.LessThanOrEqualTo(0.030));
        });
    }

    [Test]
    public void An_estimate_turns_the_grid_on_but_keeps_its_subdivisions()
    {
        var current = new BpmGridOptions(90, 6, MediaTime.FromSeconds(1), false);

        BpmGridOptions applied = BpmEstimateService.ApplyTo(current, 128.0, 0.4375);

        Assert.Multiple(() =>
        {
            Assert.That(applied.Bpm, Is.EqualTo(128.0));
            Assert.That(applied.Offset, Is.EqualTo(MediaTime.FromSeconds(0.4375)));
            Assert.That(applied.IsEnabled, Is.True);
            Assert.That(applied.Subdivisions, Is.EqualTo(6));
        });
    }

    [Test]
    public void An_offset_wraps_into_one_beat_from_any_scene_time()
    {
        Assert.Multiple(() =>
        {
            Assert.That(BpmEstimateService.MapOffsetSeconds(3.25, 0.5), Is.EqualTo(0.25).Within(1e-9));
            Assert.That(BpmEstimateService.MapOffsetSeconds(3.21875, 0.46875), Is.EqualTo(0.40625).Within(1e-9));
            Assert.That(BpmEstimateService.MapOffsetSeconds(-0.1, 0.5), Is.EqualTo(0.4).Within(1e-9));
            Assert.That(BpmEstimateService.MapOffsetSeconds(1, 0), Is.Zero);
        });
    }

    // A thread that takes nothing posted to it, as a UI thread held by something else.
    private sealed class BusyContext : SynchronizationContext
    {
        private int _posted;

        public int Posted => Volatile.Read(ref _posted);

        public override void Post(SendOrPostCallback d, object? state) => Interlocked.Increment(ref _posted);
    }

    private (Scene Scene, Element Element) CreateClip(
        string path,
        double clipSeconds = SourceSeconds - TrimSeconds,
        double sceneSeconds = 12,
        int sampleRate = SampleRate
    )
    {
        var scene = new Scene(1280, 720, "bpm")
        {
            Duration = { Value = MediaTime.FromSeconds(sceneSeconds) },
            SampleRate = { Value = sampleRate },
        };
        var project = new Project();
        project.Items.Add(scene);
        var element = new Element
        {
            Start = { Value = MediaTime.FromSeconds(ClipStartSeconds) },
            Length = { Value = MediaTime.FromSeconds(clipSeconds) },
        };
        var sound = new SourceSound
        {
            Source = { Value = SoundSource.Open(path) },
            OffsetPosition = { Value = MediaTime.FromSeconds(TrimSeconds) },
        };
        element.AddObject(sound);
        scene.Children.Add(element);
        return (scene, element);
    }

    // Float PCM with a short click on every beat.
    private string CreateClickTrack(double bpm, double durationSeconds, int sampleRate = SampleRate)
    {
        string path = Path.Combine(
            TestContext.CurrentContext.WorkDirectory,
            $"bpm-click-{bpm:F0}-{Guid.NewGuid():N}.wav"
        );
        float[] samples = CreateClickSamples(bpm, durationSeconds, sampleRate);
        using (var writer = new WaveFileWriter(path, WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, 1)))
        {
            writer.WriteSamples(samples, 0, samples.Length);
        }

        _files.Add(path);
        return path;
    }

    private static float[] CreateClickSamples(double bpm, double durationSeconds, int sampleRate)
    {
        int sampleCount = (int)Math.Round(durationSeconds * sampleRate);
        var samples = new float[sampleCount];
        double beatLength = 60d / bpm;
        const int clickLength = 72;
        for (int beat = 0; ; beat++)
        {
            double beatTime = beat * beatLength;
            if (beatTime >= durationSeconds)
            {
                break;
            }

            int beatStart = (int)Math.Round(beatTime * sampleRate);
            for (int i = 0; i < clickLength && beatStart + i < sampleCount; i++)
            {
                samples[beatStart + i] = (float)(1d - (i / (double)clickLength));
            }
        }

        return samples;
    }
}

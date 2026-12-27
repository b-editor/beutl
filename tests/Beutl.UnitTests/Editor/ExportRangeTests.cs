using System.Globalization;
using Beutl.Audio;
using Beutl.Editor;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Media;
using Beutl.Media.Source;
using Beutl.Models;
using Beutl.ProjectSystem;

namespace Beutl.UnitTests.Editor;

// An export renders the frames that the preview plays: from the frame of the scene's rate nearest the start, up to the
// end of the scene (#6258).
[TestFixture]
public sealed class ExportRangeTests
{
    // start and end are counted in frames of the scene's rate.
    [TestCase("30", 99.4, 300, 99, 201)]
    [TestCase("30", 99.4, 300.6, 99, 202)]
    [TestCase("30", 99.5, 300, 100, 200)]
    [TestCase("30", 99.5, 300.4, 100, 200)]
    [TestCase("30", 99.7, 300, 100, 200)]
    [TestCase("30", 99.7, 300.6, 100, 201)]
    [TestCase("30", 100, 300, 100, 200)]
    [TestCase("30", 100, 300.4, 100, 200)]
    [TestCase("30000/1001", 99.4, 300.6, 99, 202)]
    [TestCase("30000/1001", 99.7, 300, 100, 200)]
    public void Starts_on_the_nearest_frame_and_keeps_the_end(
        string rateText, double start, double end, int firstFrame, int frames)
    {
        Rational rate = Rational.Parse(rateText, CultureInfo.InvariantCulture);
        Scene scene = CreateScene(rate, Frames(start, rate), Frames(end, rate) - Frames(start, rate));

        TimeRange range = ExportRange.From(scene);

        PlaybackRange playback = PlaybackRange.From(scene.Start.Value, scene.Start.Value, scene.Duration.Value, rate);
        Assert.Multiple(() =>
        {
            Assert.That(range.Start, Is.EqualTo(MediaTime.FromFrames(firstFrame, rate)));
            Assert.That(range.End, Is.EqualTo(scene.Start.Value + scene.Duration.Value));
            Assert.That(ExportRange.FrameCount(scene, range, rate), Is.EqualTo(frames));
            Assert.That(playback.EndFrame - playback.StartFrame, Is.EqualTo(frames));
        });
    }

    // At the scene's rate an export holds the frames that the preview plays, from the same first one, also where a frame
    // is not a whole number of flicks (29, 59, 2997/100). Starts and ends step through tenths of a frame.
    [TestCase("30")]
    [TestCase("30000/1001")]
    [TestCase("29")]
    [TestCase("59")]
    [TestCase("2997/100")]
    public void Holds_the_preview_frames_at_the_scene_rate(string rateText)
    {
        Rational rate = Rational.Parse(rateText, CultureInfo.InvariantCulture);
        var tenths = new Rational(rate.Numerator * 10, rate.Denominator);
        Scene scene = CreateScene(rate, MediaTime.Zero, MediaTime.Zero);
        var mismatches = new List<string>();
        for (int start = 0; start < 200; start++)
        {
            foreach (int length in new[] { 3, 8, 15, 148, 1000 })
            {
                scene.Start.Value = MediaTime.FromFrames(start, tenths);
                scene.Duration.Value = MediaTime.FromFrames(start + length, tenths) - scene.Start.Value;
                PlaybackRange preview = PlaybackRange.From(scene.Start.Value, scene.Start.Value, scene.Duration.Value, rate);
                // A scene with no frame in the preview keeps its own range; see A_scene_shorter_than_a_frame_keeps_a_frame.
                if (preview.EndFrame <= preview.StartFrame)
                    continue;

                TimeRange range = ExportRange.From(scene);
                long frames = ExportRange.FrameCount(scene, range, rate);
                if (range.Start != MediaTime.FromFrames(preview.StartFrame, rate)
                    || frames != preview.EndFrame - preview.StartFrame)
                {
                    mismatches.Add(
                        $"{start}+{length} tenths: {frames} frames from {range.Start} for {preview.StartFrame}..{preview.EndFrame}");
                }
            }
        }

        Assert.That(mismatches, Is.Empty);
    }

    // A scene shorter than a frame can lose its only frame when its start is rounded, and then keeps its own range.
    [TestCase(0.5, 0.6, 0.5)]
    [TestCase(0.4, 0.3, 0)]
    public void A_scene_shorter_than_a_frame_keeps_a_frame(double start, double duration, double rangeStart)
    {
        var rate = new Rational(30);
        Scene scene = CreateScene(rate, Frames(start, rate), Frames(duration, rate));

        TimeRange range = ExportRange.From(scene);

        Assert.Multiple(() =>
        {
            Assert.That(range.Start, Is.EqualTo(Frames(rangeStart, rate)));
            Assert.That(range.End, Is.EqualTo(scene.Start.Value + scene.Duration.Value));
            Assert.That(ExportRange.FrameCount(scene, range, rate), Is.EqualTo(1));
        });
    }

    // A time from an old file can be a tick short of its frame.
    [Test]
    public void A_start_a_tick_short_of_a_frame_exports_the_frames_of_that_frame()
    {
        var rate = new Rational(30000, 1001);
        MediaTime frame = MediaTime.FromFrames(100, rate);
        Scene scene = CreateScene(rate, frame - MediaTime.FromTimeSpan(TimeSpan.FromTicks(1)), MediaTime.FromFrames(200, rate));

        TimeRange range = ExportRange.From(scene);

        Assert.Multiple(() =>
        {
            Assert.That(range.Start, Is.EqualTo(frame));
            Assert.That(ExportRange.FrameCount(scene, range, rate), Is.EqualTo(200));
        });
    }

    [Test]
    public void Rounds_on_the_scene_rate_whatever_rate_the_export_has()
    {
        var rate = new Rational(30);
        Scene scene = CreateScene(rate, Frames(99.7, rate), Frames(200.3, rate));

        TimeRange range = ExportRange.From(scene);

        Assert.Multiple(() =>
        {
            // Rounded at the export's 60 fps, the start would be its frame 199, half a scene frame early.
            Assert.That(range.Start, Is.EqualTo(MediaTime.FromFrames(100, rate)));
            Assert.That(ExportRange.FrameCount(scene, range, new Rational(60)), Is.EqualTo(400));
        });
    }

    [TestCase("30")]
    [TestCase("30000/1001")]
    [TestCase("29")]
    [TestCase("59")]
    [TestCase("2997/100")]
    public void Subrange_overload_matches_exporting_a_snapshot_with_that_range(string rateText)
    {
        Rational rate = Rational.Parse(rateText, CultureInfo.InvariantCulture);
        var tenths = new Rational(rate.Numerator * 10, rate.Denominator);
        // The scene itself has a different start and duration so the sub-range overload cannot read them by mistake.
        Scene scene = CreateScene(rate, Frames(17.3, rate), Frames(99.6, rate));
        Scene snapshot = CreateScene(rate, MediaTime.Zero, MediaTime.Zero);
        int[] lengths = [1, 3, 5, 6, 8, 10, 15, 20, 37];

        for (int start = 0; start < 30; start++)
        {
            foreach (int length in lengths)
            {
                MediaTime rangeStart = MediaTime.FromFrames(start, tenths);
                MediaTime rangeDuration = MediaTime.FromFrames(start + length, tenths) - rangeStart;
                var range = new TimeRange(rangeStart, rangeDuration);
                snapshot.Start.Value = range.Start;
                snapshot.Duration.Value = range.Duration;

                TimeRange actual = ExportRange.From(scene, range);
                TimeRange expected = ExportRange.From(snapshot);

                Assert.That(
                    actual,
                    Is.EqualTo(expected),
                    $"rate={rateText}, start={start}/10 frames, length={length}/10 frames");
            }
        }
    }

    [Test]
    public void Subrange_overload_matches_whole_scene_and_guards_null_scene()
    {
        var rate = new Rational(30);
        Scene scene = CreateScene(rate, Frames(1.7, rate), Frames(10.4, rate));
        var whole = new TimeRange(scene.Start.Value, scene.Duration.Value);

        Assert.Multiple(() =>
        {
            Assert.That(ExportRange.From(scene, whole), Is.EqualTo(ExportRange.From(scene)));
            Assert.Throws<ArgumentNullException>(() => ExportRange.From(null!));
            Assert.Throws<ArgumentNullException>(() => ExportRange.From(null!, whole));
        });
    }

    [TestCase(true, false, 30)]
    [TestCase(false, true, 30)]
    [TestCase(true, true, 30)]
    [TestCase(true, false, 60)]
    [TestCase(false, true, 60)]
    [TestCase(true, true, 60)]
    public void CollectRenderableSources_with_rounded_subrange_matches_snapshot_export_preflight(
        bool includeVideo, bool includeAudio, int exportFps)
    {
        var sceneRate = new Rational(30);
        var exportRate = new Rational(exportFps);
        string root = Path.Combine(TestContext.CurrentContext.WorkDirectory, $"export-range-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            string videoPath = Path.Combine(root, "missing.mov");
            string soundPath = Path.Combine(root, "missing.wav");
            var expectedWhenPresent = new List<string>();
            if (includeVideo) expectedWhenPresent.Add(videoPath);
            if (includeAudio) expectedWhenPresent.Add(soundPath);

            // Start rounds up from 1.7 frames to frame 2: media ending at frame 2 is outside the exported range.
            var roundUpRange = new TimeRange(Frames(1.7, sceneRate), MediaTime.FromSeconds(3));
            Scene roundUpScene = CreateMediaScene(sceneRate, Frames(0.2, sceneRate), MediaTime.FromSeconds(10),
                MediaTime.FromFrames(2, sceneRate), root, videoPath, soundPath);
            Scene roundUpSnapshot = CreateMediaScene(sceneRate, roundUpRange.Start, roundUpRange.Duration,
                MediaTime.FromFrames(2, sceneRate), root, videoPath, soundPath);

            IReadOnlySet<string> roundUpFromSubrange = ExportSourceValidator.CollectRenderableSources(
                roundUpScene, ExportRange.From(roundUpScene, roundUpRange), includeVideo, includeAudio, exportRate);
            IReadOnlySet<string> roundUpFromSnapshot = ExportSourceValidator.CollectRenderableSources(
                roundUpSnapshot, ExportRange.From(roundUpSnapshot), includeVideo, includeAudio, exportRate);

            // Start rounds down from 1.4 frames to frame 1: media covering frame 1 (ending at 1.3) is inside the exported range.
            var roundDownRange = new TimeRange(Frames(1.4, sceneRate), MediaTime.FromSeconds(3));
            Scene roundDownScene = CreateMediaScene(sceneRate, Frames(0.2, sceneRate), MediaTime.FromSeconds(10),
                Frames(1.3, sceneRate), root, videoPath, soundPath);
            Scene roundDownSnapshot = CreateMediaScene(sceneRate, roundDownRange.Start, roundDownRange.Duration,
                Frames(1.3, sceneRate), root, videoPath, soundPath);

            IReadOnlySet<string> roundDownFromSubrange = ExportSourceValidator.CollectRenderableSources(
                roundDownScene, ExportRange.From(roundDownScene, roundDownRange), includeVideo, includeAudio, exportRate);
            IReadOnlySet<string> roundDownFromSnapshot = ExportSourceValidator.CollectRenderableSources(
                roundDownSnapshot, ExportRange.From(roundDownSnapshot), includeVideo, includeAudio, exportRate);

            Assert.Multiple(() =>
            {
                Assert.That(roundUpFromSubrange, Is.Empty, "rounded-up start at frame 2 skips [0, 2 frames)");
                Assert.That(roundUpFromSubrange, Is.EquivalentTo(roundUpFromSnapshot));
                Assert.That(roundDownFromSubrange, Is.EquivalentTo(expectedWhenPresent), "rounded-down start at frame 1 includes [0, 1.3 frames)");
                Assert.That(roundDownFromSubrange, Is.EquivalentTo(roundDownFromSnapshot));
            });
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static Scene CreateMediaScene(
        Rational rate, MediaTime start, MediaTime duration, MediaTime mediaEnd, string root, string videoPath, string soundPath)
    {
        Scene scene = CreateScene(rate, start, duration);
        var videoSource = new VideoSource();
        videoSource.ReadFrom(new Uri(videoPath));
        scene.Children.Add(CreateElement(root, new SourceVideo { Source = { Value = videoSource } }, mediaEnd));

        var soundSource = new SoundSource();
        soundSource.ReadFrom(new Uri(soundPath));
        scene.Children.Add(CreateElement(root, new SourceSound { Source = { Value = soundSource } }, mediaEnd));
        return scene;
    }

    private static Element CreateElement(string root, EngineObject obj, MediaTime length)
    {
        var element = new Element
        {
            Start = { Value = MediaTime.Zero },
            Length = { Value = length },
            IsEnabled = { Value = true },
            Uri = new Uri(Path.Combine(root, $"{Guid.NewGuid():N}.layer")),
        };
        element.AddObject(obj);
        return element;
    }

    private static Scene CreateScene(Rational rate, MediaTime start, MediaTime duration)
        => new(32, 32, "export-range")
        {
            FrameRate = { Value = rate },
            Start = { Value = start },
            Duration = { Value = duration },
        };

    private static MediaTime Frames(double frames, Rational rate)
        => new((long)Math.Round(MediaTime.FromFrames(1, rate).Flicks * frames));
}
